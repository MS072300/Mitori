using ClangSharp.Interop;
using Mitori.Analyzer.Clang;
using Mitori.Analyzer.Diagrams;
using Mitori.Analyzer.Parsing;
using Mitori.Protocol;
using Mitori.Protocol.Classes;

namespace Mitori.Analyzer.Classes;

/// <summary>
/// 仮想関数表の 1 枠。「最初に virtual にした関数」で枠を見分け、派生で上書きされると Implementation が入れ替わる。
/// </summary>
internal sealed record VirtualSlot(
    string Key,
    string MethodName,
    string Name,
    string IntroducedIn,
    string IntroducedInKey,
    CXCursor Implementation,
    string ImplementedIn,
    string ImplementedInKey,
    bool IsPure,
    bool IsImplicit);

/// <summary>
/// クラスの仮想関数を、基底から順にたどって組み立てる。
/// 基底クラスはカーソルから直接たどるので、Windows SDK の IUnknown のようなシステムヘッダのクラスの仮想関数も含む。
/// </summary>
/// <remarks>
/// 枠の見分け方:
/// clang_getOverriddenCursors で「この関数が上書きしている基底の関数」をさかのぼり、それ以上さかのぼれない関数（最初に virtual にした関数）の USR を枠の名前にする。
/// 多重継承で 2 つの基底の関数を同時に上書きしているときは、2 つの枠を両方とも上書きする。
/// デストラクタは名前がクラスごとに違うので、まとめて "~" の 1 枠として扱う。
/// </remarks>
internal sealed unsafe class VirtualTable
{
    public const string DestructorSlot = "~";

    private readonly SourceTextCache text;
    private readonly Dictionary<string, List<VirtualSlot>> slotsByClass = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> rootsByMethod = new(StringComparer.Ordinal);

    public VirtualTable(SourceTextCache text)
    {
        this.text = text;
    }

    /// <summary>このクラスから見える仮想関数の枠。基底の分が先、このクラスで増やした分が後。</summary>
    public IReadOnlyList<VirtualSlot> SlotsOf(CXCursor cls)
    {
        var key = ClassIndex.KeyOf(cls) ?? ClassNameOf(cls);
        if (slotsByClass.TryGetValue(key, out var cached))
        {
            return cached;
        }

        // 壊れたコードで継承が循環していても止まるよう、先に空で登録しておく。
        var slots = new List<VirtualSlot>();
        slotsByClass[key] = slots;

        var name = ClassNameOf(cls);
        var positions = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var baseClass in BasesOf(cls))
        {
            foreach (var slot in SlotsOf(baseClass))
            {
                if (positions.TryAdd(slot.Key, slots.Count))
                {
                    slots.Add(slot);
                }
            }
        }

        var declaresDestructor = false;
        foreach (var method in MethodsOf(cls))
        {
            if (!method.CXXMethod_IsVirtual)
            {
                continue;
            }

            var isDestructor = method.Kind == CXCursorKind.CXCursor_Destructor;
            declaresDestructor |= isDestructor;

            var roots = RootsOf(method);
            var overridesBase = roots.Any(positions.ContainsKey);
            if (!overridesBase)
            {
                var slotKey = isDestructor ? DestructorSlot : Usr(method);
                if (positions.TryAdd(slotKey, slots.Count))
                {
                    slots.Add(new VirtualSlot(
                        slotKey,
                        ClangInterop.Take(method.Spelling),
                        ClangInterop.Take(method.DisplayName),
                        name,
                        key,
                        method,
                        name,
                        key,
                        method.CXXMethod_IsPureVirtual,
                        IsImplicit: false));
                }

                continue;
            }

            foreach (var root in roots)
            {
                if (positions.TryGetValue(root, out var position))
                {
                    slots[position] = slots[position] with
                    {
                        Implementation = method,
                        ImplementedIn = name,
                        ImplementedInKey = key,
                        IsPure = method.CXXMethod_IsPureVirtual,
                        IsImplicit = false,
                    };
                }
            }
        }

        // デストラクタを書いていなくても、基底のデストラクタが virtual なら、コンパイラが作るデストラクタで上書きされる。
        if (!declaresDestructor && positions.TryGetValue(DestructorSlot, out var destructor))
        {
            slots[destructor] = slots[destructor] with
            {
                ImplementedIn = name,
                ImplementedInKey = key,
                IsPure = false,
                IsImplicit = true,
            };
        }

        return slots;
    }

    /// <summary>
    /// この関数が属する枠（最初に virtual にした関数の USR）。上書きしていなければ自分自身。
    /// 多重継承で複数の基底の関数を上書きしていれば複数になる。
    /// </summary>
    public HashSet<string> RootsOf(CXCursor method) => ComputeRoots(method, rootsByMethod);

    /// <summary>RootsOf の本体。memo は同じ関数を何度もさかのぼらないための控え（呼び出し側が持つ）。</summary>
    public static HashSet<string> ComputeRoots(CXCursor method, Dictionary<string, HashSet<string>> memo)
    {
        if (method.Kind == CXCursorKind.CXCursor_Destructor)
        {
            return new HashSet<string>(StringComparer.Ordinal) { DestructorSlot };
        }

        var usr = Usr(method);
        if (memo.TryGetValue(usr, out var cached))
        {
            return cached;
        }

        var roots = new HashSet<string>(StringComparer.Ordinal);
        memo[usr] = roots;

        var overridden = Overridden(method);
        if (overridden.Count == 0)
        {
            roots.Add(usr);
        }
        else
        {
            foreach (var parent in overridden)
            {
                roots.UnionWith(ComputeRoots(parent, memo));
            }
        }

        return roots;
    }

    /// <summary>
    /// 派生クラス（今のファイルから読めるクラスと、プロジェクトの索引のクラス）のうち、それぞれの枠を自分で上書きしているもの。
    /// 結果のキーは枠、値は上書きしているクラス（中心に近い順）。
    /// 索引のクラスには構文木が無いので、索引を作るときに控えておいた VirtualMethods で調べる。
    /// </summary>
    public static Dictionary<string, List<OverriderInfo>> FindOverriders(ClassIndex index, string classKey, IReadOnlyCollection<string> slotKeys)
    {
        var result = new Dictionary<string, List<OverriderInfo>>(StringComparer.Ordinal);
        var wanted = new HashSet<string>(slotKeys, StringComparer.Ordinal);

        foreach (var derived in DerivedClasses(index, classKey))
        {
            foreach (var method in derived.VirtualMethods)
            {
                foreach (var root in method.Roots)
                {
                    if (!wanted.Contains(root))
                    {
                        continue;
                    }

                    if (!result.TryGetValue(root, out var list))
                    {
                        result[root] = list = new List<OverriderInfo>();
                    }

                    if (!list.Any(o => o.ClassName == derived.QualifiedName))
                    {
                        list.Add(new OverriderInfo { ClassName = derived.QualifiedName, Location = method.Location });
                    }
                }
            }
        }

        return result;
    }

    /// <summary>派生クラスを、近い順（子 → 孫）に。</summary>
    public static List<ClassModel> DerivedClasses(ClassIndex index, string classKey)
    {
        var derivedOf = index.Classes.Values
            .SelectMany(c => c.Bases.Select(b => (Base: b.Key, Derived: c)))
            .ToLookup(p => p.Base, p => p.Derived);

        var result = new List<ClassModel>();
        var seen = new HashSet<string>(StringComparer.Ordinal) { classKey };
        var pending = new Queue<string>();
        pending.Enqueue(classKey);
        while (pending.Count > 0)
        {
            foreach (var derived in derivedOf[pending.Dequeue()].OrderBy(c => c.QualifiedName, StringComparer.Ordinal))
            {
                if (seen.Add(derived.Key))
                {
                    result.Add(derived);
                    pending.Enqueue(derived.Key);
                }
            }
        }

        return result;
    }

    /// <summary>
    /// 間違いの可能性があるところを探す。
    /// ・仮想関数を持ち、派生クラスがある（または抽象クラスな）のに、デストラクタが public で virtual でない。
    /// ・基底の仮想関数と同じ名前なのに、引数か const が違って上書きになっていない（基底の関数を隠している）。
    /// </summary>
    public List<ClassWarning> Check(ClassModel model, bool hasDerived)
    {
        var warnings = new List<ClassWarning>();
        var cls = model.Cursor;
        var slots = SlotsOf(cls);

        if (slots.Count > 0 && !slots.Any(s => s.Key == DestructorSlot) && (hasDerived || model.IsAbstract))
        {
            // default(CXCursor) は「null カーソル」と同じ値ではない（IsNull が false になる）ので、見つからないことは null で表す。
            var destructor = MethodsOf(cls).Where(m => m.Kind == CXCursorKind.CXCursor_Destructor).Cast<CXCursor?>().FirstOrDefault();

            // protected なデストラクタは「基底のポインタでは delete させない」という意図なので、注意しない。
            var isPublic = destructor is not { } d || d.CXXAccessSpecifier == CX_CXXAccessSpecifier.CX_CXXPublic;
            if (isPublic)
            {
                warnings.Add(new ClassWarning
                {
                    Message = $"{model.Name} は仮想関数を持っていますが、デストラクタが virtual ではありません。"
                        + $"{model.Name}* で指している派生クラスのオブジェクトを delete すると、派生クラスのデストラクタが呼ばれません"
                        + $"（unique_ptr<{model.Name}> でも同じ）。virtual ~{model.Name}() = default; を足してください。",
                    Location = destructor is { } found ? ClangInterop.ToLocation(found.Location, text) : model.Location,
                });
            }
        }

        // 基底から受け継いだ枠（このクラスで増やした分を除く）を、関数名で引けるようにする。
        var inherited = new List<VirtualSlot>();
        foreach (var baseClass in BasesOf(cls))
        {
            inherited.AddRange(SlotsOf(baseClass));
        }

        foreach (var method in MethodsOf(cls))
        {
            if (method.Kind != CXCursorKind.CXCursor_CXXMethod || method.CXXMethod_IsStatic || Overridden(method).Count > 0)
            {
                continue;
            }

            var name = ClangInterop.Take(method.Spelling);
            var hidden = inherited.FirstOrDefault(s => s.MethodName == name && s.Key != DestructorSlot);
            if (hidden is null)
            {
                continue;
            }

            warnings.Add(new ClassWarning
            {
                Message = $"{ClangInterop.Take(method.DisplayName)}{ConstText(method)} は、{hidden.IntroducedIn} の仮想関数 "
                    + $"{hidden.Name}{ConstText(hidden.Implementation)} と引数か const が違うため、上書きになっていません。"
                    + "別の関数として扱われ、基底クラスのポインタから呼ぶと基底の実装が動きます。上書きのつもりなら override を付けるとコンパイラが確かめます。",
                Location = ClangInterop.ToLocation(method.Location, text),
            });
        }

        return warnings;
    }

    /// <summary>override / final と書いてあるか。</summary>
    public static (bool Override, bool Final) Keywords(CXCursor method)
    {
        var hasOverride = false;
        var hasFinal = false;
        ClangInterop.VisitChildren(method, (child, parent) =>
        {
            hasOverride |= child.Kind == CXCursorKind.CXCursor_CXXOverrideAttr;
            hasFinal |= child.Kind == CXCursorKind.CXCursor_CXXFinalAttr;
            return CXChildVisitResult.CXChildVisit_Continue;
        });

        return (hasOverride, hasFinal);
    }

    /// <summary>
    /// 表示用のクラス名。テンプレートの特殊化は "Base&lt;int&gt;" のように型引数まで出す。
    /// </summary>
    public static string ClassNameOf(CXCursor cls)
    {
        if (cls.Kind != CXCursorKind.CXCursor_ClassTemplate)
        {
            var spelling = ClangInterop.Take(cls.Type.Spelling);
            if (!string.IsNullOrEmpty(spelling))
            {
                return spelling;
            }
        }

        var qualified = ClangInterop.Take(cls.QualifiedName);
        return string.IsNullOrEmpty(qualified) ? ClangInterop.Take(cls.Spelling) : qualified;
    }

    /// <summary>直接の基底クラスの定義。</summary>
    public static List<CXCursor> BasesOf(CXCursor cls)
    {
        var bases = new List<CXCursor>();
        ClangInterop.VisitChildren(cls, (child, parent) =>
        {
            if (child.Kind == CXCursorKind.CXCursor_CXXBaseSpecifier && DefinitionOfBase(child) is { } definition)
            {
                bases.Add(definition);
            }

            return CXChildVisitResult.CXChildVisit_Continue;
        });

        return bases;
    }

    /// <summary>基底クラス指定（: public Base）が指すクラスの定義。型が決まらない（テンプレート引数に依存する）ときは null。</summary>
    public static CXCursor? DefinitionOfBase(CXCursor specifier)
    {
        var declaration = specifier.Type.CanonicalType.Declaration;
        if (declaration.IsNull || declaration.IsInvalid)
        {
            return null;
        }

        var definition = declaration.Definition;
        return definition.IsNull || definition.IsInvalid ? declaration : definition;
    }

    /// <summary>クラスの中に書かれたメンバ関数とデストラクタ（クラスの外に書いた定義ではなく、中の宣言）。</summary>
    public static List<CXCursor> MethodsOf(CXCursor cls)
    {
        var methods = new List<CXCursor>();
        ClangInterop.VisitChildren(cls, (child, parent) =>
        {
            if (child.Kind is CXCursorKind.CXCursor_CXXMethod or CXCursorKind.CXCursor_Destructor)
            {
                methods.Add(child);
            }

            return CXChildVisitResult.CXChildVisit_Continue;
        });

        return methods;
    }

    private static List<CXCursor> Overridden(CXCursor method)
    {
        var result = new List<CXCursor>();
        if (method.Kind is not (CXCursorKind.CXCursor_CXXMethod or CXCursorKind.CXCursor_Destructor))
        {
            return result;
        }

        CXCursor* overridden = null;
        uint count = 0;
        clang.getOverriddenCursors(method, &overridden, &count);
        if (overridden is null)
        {
            return result;
        }

        try
        {
            for (var i = 0; i < (int)count; i++)
            {
                result.Add(overridden[i]);
            }
        }
        finally
        {
            clang.disposeOverriddenCursors(overridden);
        }

        return result;
    }

    private static string Usr(CXCursor method)
    {
        var usr = ClangInterop.Take(method.Usr);
        return string.IsNullOrEmpty(usr) ? ClangInterop.Take(method.DisplayName) : usr;
    }

    private static string ConstText(CXCursor method) =>
        !method.IsNull && method.CXXMethod_IsConst ? " const" : "";
}
