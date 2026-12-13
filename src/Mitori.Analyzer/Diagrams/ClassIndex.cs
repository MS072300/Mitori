using System.Text.Json.Serialization;
using ClangSharp.Interop;
using Mitori.Analyzer.Clang;
using Mitori.Analyzer.Classes;
using Mitori.Analyzer.Parsing;
using Mitori.Protocol;
using Mitori.Protocol.Graphs;
using static Mitori.Localization.Text;

namespace Mitori.Analyzer.Diagrams;

/// <summary>クラス 1 つ分の情報。クラス図・オーバーライド一覧・メモリ配置で共通に使う。</summary>
internal sealed class ClassModel
{
    public required string Key { get; init; }
    public required string Name { get; init; }
    public required string QualifiedName { get; init; }
    public required ClassKind Kind { get; init; }
    public bool IsAbstract { get; init; }
    public SourceLocation? Location { get; init; }

    /// <summary>名前空間（例: "KamataEngine"、入れ子なら "A::B"）。グローバルなら空文字列。</summary>
    public string Namespace { get; init; } = "";

    /// <summary>sizeof / alignof（MSVC と同じ規則）。テンプレートなど決まらないものは null。索引にも保存する（詳細欄で使う）。</summary>
    public long? Size { get; init; }
    public long? Alignment { get; init; }

    /// <summary>
    /// クラスの定義のカーソル。翻訳単位を解放するまで有効（1 回の依頼の中でだけ使う）。
    /// プロジェクトの索引（ほかのファイル）から来たクラスには無い（IsLive が false）。
    /// </summary>
    [JsonIgnore]
    public CXCursor Cursor { get; init; }

    /// <summary>今解析している翻訳単位から作ったクラスか（Cursor が使えるか）。</summary>
    [JsonIgnore]
    public bool IsLive { get; init; }

    public List<BaseModel> Bases { get; init; } = new();
    public List<MemberModel> Fields { get; init; } = new();
    public List<MemberModel> Methods { get; init; } = new();

    /// <summary>メンバ変数の型として持っているクラス。</summary>
    public List<TypeUse> Uses { get; init; } = new();

    /// <summary>
    /// このクラスに書かれた仮想関数と、それぞれが属する枠（VirtualTable の Key）。
    /// 索引にも保存して、ほかのファイルの派生クラスがどの関数を上書きしているかを、構文木なしで調べられるようにする。
    /// </summary>
    public List<VirtualMethodModel> VirtualMethods { get; init; } = new();

    /// <summary>
    /// 数値だけでできた構造体なら、その並び（シェーダーの cbuffer・StructuredBuffer と比べる候補）。それ以外は null。
    /// </summary>
    public List<Gpu.GpuRun>? GpuRuns { get; init; }

    /// <summary>索引に入れる写し。構文木はすぐ破棄するので、カーソルを持たせない。</summary>
    public ClassModel ToExternal() => new()
    {
        Key = Key,
        Name = Name,
        QualifiedName = QualifiedName,
        Kind = Kind,
        IsAbstract = IsAbstract,
        Location = Location,
        Namespace = Namespace,
        Size = Size,
        Alignment = Alignment,
        Bases = Bases,
        Fields = Fields,
        Methods = Methods,
        Uses = Uses,
        VirtualMethods = VirtualMethods,
        GpuRuns = GpuRuns,
    };
}

/// <summary>仮想関数 1 つ。Roots は、この関数が上書きしている（または自分で作った）枠。Usr は呼び出しグラフで、仮想呼び出しの行き先を探すのに使う。</summary>
internal sealed record VirtualMethodModel(string Name, List<string> Roots, SourceLocation? Location, string Usr);

/// <summary>メンバ変数の持ち方（いちばん外側の書き方）。</summary>
internal enum Ownership
{
    /// <summary>値（Enemy、Enemy[4]、std::vector&lt;Enemy&gt;）。</summary>
    Value,

    /// <summary>std::unique_ptr。</summary>
    Unique,

    /// <summary>std::shared_ptr・ComPtr など、参照カウントで共有するもの。</summary>
    Shared,

    /// <summary>生ポインタ・参照・std::weak_ptr。</summary>
    Pointer,
}

internal enum ClassKind
{
    Class,
    Struct,
    Template,
}

/// <summary>基底クラス 1 つ。Key は、対象がインデックスに無い（システムヘッダのクラスなど）と見つからない。Location は「: public Base」と書いた場所。</summary>
internal sealed record BaseModel(string Key, string Name, string Access, bool IsVirtual, SourceLocation? Location = null);

/// <summary>
/// クラス図の 1 行分のメンバ。Code は C++ の宣言のまま、Simple は「しくみ」表示用に省略した書き方。
/// IsNoise は、「しくみ」表示では出さないもの（デストラクタ、= default / = delete、代入演算子）。
/// </summary>
internal sealed record MemberModel(string Code, string Simple, SourceLocation? Location, bool IsNoise);

/// <summary>メンバ変数がほかのクラスを持っていること。TypeText はメンバ変数の型（書いたとおり）、Location はその宣言。</summary>
internal sealed record TypeUse(string TargetKey, EdgeKind Kind, string FieldName, bool IsMany, string TypeText = "", SourceLocation? Location = null);

/// <summary>
/// 解析したファイルと、#include しているヘッダ（システムヘッダを除く）に定義されたクラスを集める。
/// 関数の本体には潜らないので、ファイルが大きくても軽い。
/// </summary>
internal sealed unsafe class ClassIndex
{
    /// <summary>標準ライブラリのテンプレートの、既定値で埋まる補助の引数。</summary>
    private static readonly HashSet<string> HelperTemplates = new(StringComparer.Ordinal)
    {
        "allocator", "default_delete", "less", "greater", "hash", "equal_to", "char_traits", "polymorphic_allocator",
    };

    private readonly SourceTextCache text;
    private readonly CancellationToken cancellationToken;
    private readonly Dictionary<string, ClassModel> classes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> rootsMemo = new(StringComparer.Ordinal);

    private ClassIndex(SourceTextCache text, CancellationToken cancellationToken)
    {
        this.text = text;
        this.cancellationToken = cancellationToken;
    }

    public IReadOnlyDictionary<string, ClassModel> Classes => classes;

    /// <summary>プロジェクトの索引から足したクラスの数。</summary>
    public int ExternalCount { get; private set; }

    /// <summary>
    /// プロジェクトの索引（ほかの .cpp を解析した結果）のクラスを足す。
    /// 今のファイルから読めるクラスは、今のファイルの解析結果（未保存の変更も入っている）を優先する。
    /// </summary>
    public void AddExternal(IEnumerable<ClassModel> external)
    {
        foreach (var model in external)
        {
            if (classes.TryAdd(model.Key, model))
            {
                ExternalCount++;
            }
        }
    }

    /// <summary>プロジェクトの索引のクラスだけで作る（構文木を持たない問い合わせ用）。</summary>
    public static ClassIndex FromExternal(IEnumerable<ClassModel> external)
    {
        var index = new ClassIndex(new SourceTextCache(null, null), CancellationToken.None);
        index.AddExternal(external);
        return index;
    }

    public static ClassIndex Build(CXTranslationUnit translationUnit, SourceTextCache text, CancellationToken cancellationToken)
    {
        var index = new ClassIndex(text, cancellationToken);
        index.VisitContainer(translationUnit.Cursor);
        return index;
    }

    /// <summary>
    /// クラスを指すカーソル（宣言・前方宣言・テンプレートの特殊化）から、インデックスのキーを作る。
    /// どの宣言から来ても、同じクラスなら同じキーになるようにする。
    /// </summary>
    public static string? KeyOf(CXCursor cursor)
    {
        if (cursor.IsNull || cursor.IsInvalid)
        {
            return null;
        }

        // std::vector<int> のような特殊化は、元のテンプレート (std::vector) にまとめる。
        var template = cursor.SpecializedCursorTemplate;
        if (!template.IsNull && !template.IsInvalid)
        {
            cursor = template;
        }

        var usr = ClangInterop.Take(cursor.Usr);
        return string.IsNullOrEmpty(usr) ? null : usr;
    }

    /// <summary>
    /// 入れ子のクラスなら、それを囲んでいるクラスのキー（Boss::SpawnSettings → Boss）。入れ子でなければ null。
    /// USR は外側のクラスの USR で始まる（c:@S@Boss@S@SpawnSettings）ので、後ろから @ で切って探す。
    /// </summary>
    public string? OuterOf(string key)
    {
        for (var current = key; ;)
        {
            var at = current.LastIndexOf('@');
            if (at <= 2)
            {
                return null;
            }

            current = current.Substring(0, at);
            if (Classes.ContainsKey(current))
            {
                return current;
            }
        }
    }

    public static bool IsClassKind(CXCursorKind kind) => kind is
        CXCursorKind.CXCursor_ClassDecl or
        CXCursorKind.CXCursor_StructDecl or
        CXCursorKind.CXCursor_ClassTemplate;

    /// <summary>
    /// 型をたどって、その中に出てくるユーザーのクラスを集める。持ち方は、いちばん外側の書き方で決める
    /// （std::vector&lt;std::unique_ptr&lt;Enemy&gt;&gt; は unique_ptr、std::unique_ptr&lt;Enemy&gt;* はポインタ）。
    /// std::vector&lt;Enemy&gt; / Enemy[4] は「複数持つ」。
    /// </summary>
    public void CollectClassesInType(CXType type, Ownership ownership, bool many, List<(string Key, Ownership Ownership, bool Many)> output, int depth = 0)
    {
        if (depth > 6)
        {
            return;
        }

        var canonical = type.CanonicalType;
        switch (canonical.kind)
        {
            case CXTypeKind.CXType_Pointer:
            case CXTypeKind.CXType_LValueReference:
            case CXTypeKind.CXType_RValueReference:
                CollectClassesInType(canonical.PointeeType, ownership == Ownership.Value ? Ownership.Pointer : ownership, many, output, depth + 1);
                return;

            case CXTypeKind.CXType_ConstantArray:
            case CXTypeKind.CXType_IncompleteArray:
                CollectClassesInType(canonical.ElementType, ownership, true, output, depth + 1);
                return;

            case CXTypeKind.CXType_Record:
                break;

            default:
                return;
        }

        var declaration = canonical.Declaration;
        if (declaration.IsNull)
        {
            return;
        }

        if (!declaration.Location.IsInSystemHeader)
        {
            if (KeyOf(declaration) is { } key)
            {
                output.Add((key, ownership, many));
            }

            return;
        }

        // std::unique_ptr / std::vector / Microsoft::WRL::ComPtr などは、中身の型を見る。
        var name = ClangInterop.Take(declaration.Spelling);
        if (HelperTemplates.Contains(name))
        {
            // unique_ptr<T, default_delete<T>> や vector<T, allocator<T>> の、隠れた引数。中の T を二重に数えないように飛ばす。
            return;
        }

        var isPointerLike = name.IndexOf("ptr", StringComparison.OrdinalIgnoreCase) >= 0;
        var inner = ownership != Ownership.Value || !isPointerLike ? ownership
            : name == "unique_ptr" ? Ownership.Unique
            : name == "weak_ptr" ? Ownership.Pointer
            : Ownership.Shared; // shared_ptr・ComPtr・CComPtr など、参照カウントで共有するもの
        var isSingle = isPointerLike || name is "optional" or "pair" or "tuple" or "atomic" or "reference_wrapper";

        // ポインタのように振る舞うものは、1 つ目の引数（指している型）だけ見る。
        var count = isPointerLike ? Math.Min(1, clang.Type_getNumTemplateArguments(canonical)) : clang.Type_getNumTemplateArguments(canonical);
        for (var i = 0; i < count; i++)
        {
            var argument = clang.Type_getTemplateArgumentAsType(canonical, (uint)i);
            if (argument.kind != CXTypeKind.CXType_Invalid)
            {
                CollectClassesInType(argument, inner, many || !isSingle, output, depth + 1);
            }
        }
    }

    /// <summary>名前空間など、クラスを含みうる入れ物の中を見る。</summary>
    private void VisitContainer(CXCursor container)
    {
        ClangInterop.VisitChildren(container, (cursor, _) =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            // 標準ライブラリや Windows SDK のクラスは図に出さない（数が多すぎて、肝心のクラスが埋もれる）。
            if (cursor.Location.IsInSystemHeader)
            {
                return CXChildVisitResult.CXChildVisit_Continue;
            }

            switch (cursor.Kind)
            {
                case CXCursorKind.CXCursor_Namespace:
                case CXCursorKind.CXCursor_LinkageSpec:
                case CXCursorKind.CXCursor_UnexposedDecl:
                    return CXChildVisitResult.CXChildVisit_Recurse;

                case var kind when IsClassKind(kind) && cursor.IsDefinition:
                    AddClass(cursor);
                    return CXChildVisitResult.CXChildVisit_Continue;

                default:
                    return CXChildVisitResult.CXChildVisit_Continue;
            }
        });
    }

    private void AddClass(CXCursor cursor)
    {
        if (cursor.IsAnonymous || KeyOf(cursor) is not { } key || classes.ContainsKey(key))
        {
            return;
        }

        var name = ClangInterop.Take(cursor.Spelling);
        var qualifiedName = ClangInterop.Take(cursor.QualifiedName);

        // テンプレートや、中身が決まらない型では負の値（エラー）が返る。
        long? size = null, alignment = null;
        if (cursor.Kind != CXCursorKind.CXCursor_ClassTemplate)
        {
            var type = cursor.Type;
            var bytes = type.SizeOf;
            var align = type.AlignOf;
            if (bytes >= 0 && align >= 0)
            {
                size = bytes;
                alignment = align;
            }
        }

        var model = new ClassModel
        {
            Key = key,
            Name = name,
            QualifiedName = string.IsNullOrEmpty(qualifiedName) ? name : qualifiedName,
            Kind = cursor.Kind switch
            {
                CXCursorKind.CXCursor_StructDecl => ClassKind.Struct,
                CXCursorKind.CXCursor_ClassTemplate => ClassKind.Template,
                _ => ClassKind.Class,
            },
            IsAbstract = cursor.Kind != CXCursorKind.CXCursor_ClassTemplate && cursor.CXXRecord_IsAbstract,
            Location = ClangInterop.ToLocation(cursor.Location, text),
            Namespace = NamespaceOf(cursor),
            Size = size,
            Alignment = alignment,
            GpuRuns = size is not null ? Gpu.CppGpuLayout.Build(cursor) : null,
            Cursor = cursor,
            IsLive = true,
        };
        classes.Add(key, model);

        var nested = new List<CXCursor>();
        ClangInterop.VisitChildren(cursor, (child, _) =>
        {
            switch (child.Kind)
            {
                case CXCursorKind.CXCursor_CXXBaseSpecifier:
                    AddBase(model, child, text);
                    break;

                case CXCursorKind.CXCursor_FieldDecl:
                    AddField(model, child, isStatic: false);
                    break;

                case CXCursorKind.CXCursor_VarDecl:
                    // クラスの中の VarDecl は static メンバ変数。
                    AddField(model, child, isStatic: true);
                    break;

                case CXCursorKind.CXCursor_CXXMethod:
                case CXCursorKind.CXCursor_Constructor:
                case CXCursorKind.CXCursor_Destructor:
                case CXCursorKind.CXCursor_ConversionFunction:
                case CXCursorKind.CXCursor_FunctionTemplate:
                    model.Methods.Add(new MemberModel(
                        FormatMethod(child),
                        SimpleFormatter.FormatMethod(child, AccessSymbol(child.CXXAccessSpecifier), IsOverride(child)),
                        ClangInterop.ToLocation(child.Location, text),
                        IsNoise: SimpleFormatter.IsNoiseMethod(child)));

                    if (child.Kind is CXCursorKind.CXCursor_CXXMethod or CXCursorKind.CXCursor_Destructor && child.CXXMethod_IsVirtual)
                    {
                        model.VirtualMethods.Add(new VirtualMethodModel(
                            ClangInterop.Take(child.DisplayName),
                            VirtualTable.ComputeRoots(child, rootsMemo).ToList(),
                            ClangInterop.ToLocation(child.Location, text),
                            ClangInterop.Take(child.Usr)));
                    }

                    break;

                case var kind when IsClassKind(kind) && child.IsDefinition:
                    nested.Add(child);
                    break;
            }

            return CXChildVisitResult.CXChildVisit_Continue;
        });

        // 入れ子のクラスも、ほかのクラスと同じように図に出せるようにする。
        foreach (var child in nested)
        {
            AddClass(child);
        }
    }

    /// <summary>外側の名前空間を "A::B" の形で。入れ子のクラスの外側のクラスは含めない。</summary>
    private static string NamespaceOf(CXCursor cursor)
    {
        var names = new List<string>();
        for (var parent = cursor.SemanticParent; !parent.IsNull && !parent.IsTranslationUnit; parent = parent.SemanticParent)
        {
            if (parent.Kind == CXCursorKind.CXCursor_Namespace)
            {
                var name = ClangInterop.Take(parent.Spelling);
                names.Insert(0, string.IsNullOrEmpty(name) ? L("(無名)") : name);
            }
        }

        return string.Join("::", names);
    }

    private static void AddBase(ClassModel model, CXCursor specifier, SourceTextCache text)
    {
        var type = specifier.Type;
        var declaration = type.CanonicalType.Declaration;
        if (KeyOf(declaration) is not { } key)
        {
            return;
        }

        model.Bases.Add(new BaseModel(
            key,
            ClangInterop.Take(type.Spelling),
            AccessSymbol(specifier.CXXAccessSpecifier),
            specifier.IsVirtualBase,
            ClangInterop.ToLocation(specifier.Location, text)));
    }

    private void AddField(ClassModel model, CXCursor field, bool isStatic)
    {
        var name = ClangInterop.Take(field.Spelling);
        var type = ClangInterop.Take(field.Type.Spelling);
        var access = AccessSymbol(field.CXXAccessSpecifier);
        var staticWord = isStatic ? "static " : "";
        var location = ClangInterop.ToLocation(field.Location, text);
        model.Fields.Add(new MemberModel(
            $"{access} {staticWord}{type} {name}",
            $"{access} {staticWord}{name} : {SimpleFormatter.FormatType(field.Type)}",
            location,
            IsNoise: false));

        var found = new List<(string Key, Ownership Ownership, bool Many)>();
        CollectClassesInType(field.Type, Ownership.Value, many: false, found);
        foreach (var (key, ownership, many) in found.Distinct())
        {
            // 自分自身へのポインタ（連結リストの next など）も、関連として描く。
            model.Uses.Add(new TypeUse(key, EdgeKindOf(ownership, isStatic), name, many, staticWord + type, location));
        }
    }

    /// <summary>
    /// 持ち方から UML の線を決める。基準は「誰が寿命を決めるか」。
    /// 値・unique_ptr = コンポジション（持ち主と一緒に消える）、shared_ptr・ComPtr = 集約（共有して持ち、独立して残る）、
    /// 生ポインタ・参照・weak_ptr = 関連（指しているだけ）。static メンバはインスタンスが持つものではないので関連にする。
    /// </summary>
    private static EdgeKind EdgeKindOf(Ownership ownership, bool isStatic)
    {
        if (isStatic)
        {
            return EdgeKind.Association;
        }

        return ownership switch
        {
            Ownership.Value or Ownership.Unique => EdgeKind.Composition,
            Ownership.Shared => EdgeKind.Aggregation,
            _ => EdgeKind.Association,
        };
    }

    /// <summary>例: "+ virtual void Update(float dt) const override"、"# Enemy(Vector3 pos)"、"+ void Draw() = 0"</summary>
    internal static string FormatMethod(CXCursor method)
    {
        var isConstructorLike = method.Kind is CXCursorKind.CXCursor_Constructor or CXCursorKind.CXCursor_Destructor or CXCursorKind.CXCursor_ConversionFunction;
        var isOverride = IsOverride(method);
        var isVirtual = method.CXXMethod_IsVirtual && !isOverride;

        var parameters = new List<string>();
        var count = method.NumArguments;
        for (var i = 0; i < count; i++)
        {
            var argument = method.GetArgument((uint)i);
            var argumentName = ClangInterop.Take(argument.Spelling);
            var argumentType = ClangInterop.Take(argument.Type.Spelling);
            parameters.Add(string.IsNullOrEmpty(argumentName) ? argumentType : $"{argumentType} {argumentName}");
        }

        var returnType = isConstructorLike ? "" : ClangInterop.Take(method.ResultType.Spelling) + " ";
        var prefix = (method.CXXMethod_IsStatic ? "static " : "") + (isVirtual ? "virtual " : "");
        var suffix = (method.CXXMethod_IsConst ? " const" : "")
            + (isOverride ? " override" : "")
            + (method.CXXMethod_IsPureVirtual ? " = 0" : "");

        // テンプレートのメンバ関数は NumArguments が取れないことがあるので、表示名（引数の型入り）を使う。
        var signature = count >= 0
            ? $"{ClangInterop.Take(method.Spelling)}({string.Join(", ", parameters)})"
            : ClangInterop.Take(method.DisplayName);

        return $"{AccessSymbol(method.CXXAccessSpecifier)} {prefix}{returnType}{signature}{suffix}";
    }

    /// <summary>基底クラスの仮想関数を上書きしているか（override と書いていなくても判定する）。</summary>
    private static bool IsOverride(CXCursor method)
    {
        if (method.Kind != CXCursorKind.CXCursor_CXXMethod)
        {
            return false;
        }

        CXCursor* overridden = null;
        uint count = 0;
        clang.getOverriddenCursors(method, &overridden, &count);
        if (overridden is not null)
        {
            clang.disposeOverriddenCursors(overridden);
        }

        return count > 0;
    }

    /// <summary>UML の書き方: + public / # protected / - private。</summary>
    private static string AccessSymbol(CX_CXXAccessSpecifier access) => access switch
    {
        CX_CXXAccessSpecifier.CX_CXXPublic => "+",
        CX_CXXAccessSpecifier.CX_CXXProtected => "#",
        CX_CXXAccessSpecifier.CX_CXXPrivate => "-",
        _ => " ",
    };
}
