using ClangSharp.Interop;
using Mitori.Analyzer.Calls;
using Mitori.Analyzer.Clang;
using Mitori.Analyzer.Parsing;
using Mitori.Protocol;
using Mitori.Protocol.Symbols;

namespace Mitori.Analyzer.References;

/// <summary>
/// 構文木全体をたどり、シンボルへの参照を集めて、読み取り・書き込み・呼び出しなどに分類する。
/// 2 つの使い方がある:
/// ・追跡: 1 つのシンボルへの参照だけを集める（コンストラクタ）。
/// ・索引: プロジェクト全体の索引を作るため、すべてのシンボルへの参照を集める（ForAllSymbols）。
/// </summary>
/// <remarks>
/// 分類には「その参照を囲んでいる式」を見る必要がある（x = 1 の左辺なら書き込み、など）。
/// libclang の訪問コールバックは直接の親しか教えてくれないので、祖先までのスタックを自分で持つ。
/// システムヘッダ（MSVC、Windows SDK）の中は読み飛ばす。
/// </remarks>
internal sealed class ReferenceCollector
{
    /// <summary>参照されているシンボル 1 つ分の情報。</summary>
    private sealed record Symbol(string Usr, string Name, TargetCategory Category);

    // 追跡のときの対象。索引のときは null（すべてのシンボルが対象）。
    private readonly Symbol? target;
    private readonly CXCursor targetCanonical;

    // 索引のとき、そのファイルの中を見るか。ほかの .cpp の索引ですでに見たヘッダは飛ばす（同じヘッダを何度も数えない）。
    private readonly Func<string, bool>? includeFile;

    // 関数への参照だけを集めるか（呼び出しグラフ用。変数や型の参照を作らない分だけ速い）。
    private readonly bool onlyFunctions;

    private readonly SourceTextCache text;
    private readonly CancellationToken cancellationToken;

    private readonly List<Frame> stack = new();
    private readonly Dictionary<(string Usr, string Path, int Line, int Column), SymbolReference> found = new();
    private readonly Dictionary<IntPtr, string?> filePaths = new();

    // 索引のとき、出てきた関数の名前と場所（呼び出しグラフの箱に出す）。
    private readonly Dictionary<string, FunctionModel> functions = new(StringComparer.Ordinal);

    public ReferenceCollector(CXCursor target, SymbolInfo targetInfo, SourceTextCache text, CancellationToken cancellationToken)
    {
        targetCanonical = target.CanonicalCursor;
        this.target = new Symbol(targetInfo.Usr, ClangInterop.Take(target.Spelling), Categorize(target.Kind));
        this.text = text;
        this.cancellationToken = cancellationToken;
    }

    private ReferenceCollector(Func<string, bool> includeFile, bool onlyFunctions, SourceTextCache text, CancellationToken cancellationToken)
    {
        this.includeFile = includeFile;
        this.onlyFunctions = onlyFunctions;
        this.text = text;
        this.cancellationToken = cancellationToken;
    }

    /// <summary>索引用。すべてのシンボル（ローカル変数・引数は除く）への参照を集める。</summary>
    /// <param name="includeFile">そのファイルの中を見るか。見ないファイルの中は、構文木をたどること自体を飛ばす。</param>
    /// <param name="onlyFunctions">関数への参照（呼び出し・アドレス取得・宣言）だけを集める。</param>
    public static ReferenceCollector ForAllSymbols(SourceTextCache text, Func<string, bool> includeFile, CancellationToken cancellationToken, bool onlyFunctions = false) =>
        new(includeFile, onlyFunctions, text, cancellationToken);

    /// <summary>たどったファイル（システムヘッダを除く）。追跡では「今のファイルから読める範囲」、索引では「この .cpp が受け持ったファイル」。</summary>
    public HashSet<string> VisitedFiles { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>集めた参照すべて（索引用。並べ替えない）。</summary>
    public IEnumerable<SymbolReference> AllResults => found.Values;

    /// <summary>参照・宣言に出てきた関数（索引用）。定義を見たものは定義の場所を持つ。</summary>
    public IEnumerable<FunctionModel> Functions => functions.Values;

    private enum TargetCategory
    {
        Value,        // 変数・メンバ変数・引数
        Function,     // 関数・メソッド
        Type,         // クラス・構造体・列挙型・typedef・名前空間
        EnumConstant, // 列挙子
        Macro,
        Other,
    }

    /// <summary>スタックの 1 段。</summary>
    private sealed class Frame
    {
        public Frame(CXCursor cursor, int indexInParent)
        {
            Cursor = cursor;
            IndexInParent = indexInParent;
        }

        public CXCursor Cursor { get; }

        /// <summary>親の何番目の子か（0 始まり、ソース上の順）。二項演算子の左辺 (0) か右辺 (1) かの判定に使う。</summary>
        public int IndexInParent { get; }

        public int ChildCount { get; set; }
    }

    public void Run(CXTranslationUnit translationUnit)
    {
        stack.Clear();
        stack.Add(new Frame(translationUnit.Cursor, 0));
        ClangInterop.VisitChildren(translationUnit.Cursor, Visit);
    }

    /// <summary>メインファイルを先頭に、ファイル・行・列の順で並べて返す。</summary>
    public List<SymbolReference> GetResults(string mainFilePath) =>
        found.Values
            .OrderBy(r => string.Equals(r.Location.FilePath, mainFilePath, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(r => r.Location.FilePath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.Location.Line)
            .ThenBy(r => r.Location.Column)
            .ToList();

    private CXChildVisitResult Visit(CXCursor cursor, CXCursor parent)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // 兄弟や親の兄弟へ移ったら、その分スタックを戻す。
        while (stack.Count > 1 && !ClangInterop.AreEqual(stack[^1].Cursor, parent))
        {
            stack.RemoveAt(stack.Count - 1);
        }

        var index = stack[^1].ChildCount++;

        if (cursor.Location.IsInSystemHeader)
        {
            return CXChildVisitResult.CXChildVisit_Continue;
        }

        if (FileOf(cursor) is { } path)
        {
            if (includeFile is not null && !includeFile(path))
            {
                return CXChildVisitResult.CXChildVisit_Continue;
            }

            VisitedFiles.Add(path);
        }

        stack.Add(new Frame(cursor, index));
        Inspect(cursor);
        return CXChildVisitResult.CXChildVisit_Recurse;
    }

    /// <summary>カーソルのあるファイル。ファイルの名前を作るのは重いので、ファイルごとに 1 回だけ作る。</summary>
    private string? FileOf(CXCursor cursor)
    {
        cursor.Location.GetFileLocation(out var file, out _, out _, out _);
        if (file.Handle == IntPtr.Zero)
        {
            return null;
        }

        if (!filePaths.TryGetValue(file.Handle, out var path))
        {
            path = ClangInterop.NormalizePath(ClangInterop.Take(file.Name));
            filePaths[file.Handle] = path;
        }

        return path;
    }

    private void Inspect(CXCursor cursor)
    {
        if (cursor.IsDeclaration || cursor.Kind == CXCursorKind.CXCursor_MacroDefinition)
        {
            if (!cursor.IsImplicit && Match(cursor) is { } declared)
            {
                Add(cursor, declared, cursor.IsDefinition || cursor.Kind == CXCursorKind.CXCursor_MacroDefinition
                    ? ReferenceKind.Definition
                    : ReferenceKind.Declaration);
                NoteFunction(cursor, declared, cursor.IsDefinition);
            }

            return;
        }

        switch (cursor.Kind)
        {
            case CXCursorKind.CXCursor_DeclRefExpr:
            case CXCursorKind.CXCursor_MemberRefExpr:
            case CXCursorKind.CXCursor_MemberRef:
            case CXCursorKind.CXCursor_TypeRef:
            case CXCursorKind.CXCursor_TemplateRef:
            case CXCursorKind.CXCursor_NamespaceRef:
            case CXCursorKind.CXCursor_VariableRef:
            case CXCursorKind.CXCursor_OverloadedDeclRef:
            case CXCursorKind.CXCursor_MacroExpansion:
                var declaration = cursor.Referenced;
                if (Match(declaration) is { } referenced)
                {
                    Add(cursor, referenced, Classify(cursor, referenced.Category));
                    NoteFunction(declaration, referenced, isDefinition: false);
                }

                break;

            // コンストラクタの呼び出し（Player p(1); や new Player()）は、名前の参照ではなく CallExpr として現れる。
            case CXCursorKind.CXCursor_CallExpr:
                var callee = cursor.Referenced;
                if (!callee.IsNull && callee.Kind == CXCursorKind.CXCursor_Constructor && Match(callee) is { } constructor)
                {
                    Add(cursor, constructor, ReferenceKind.Call);
                    NoteFunction(callee, constructor, isDefinition: false);
                }

                break;
        }
    }

    /// <summary>
    /// 索引のとき、関数の名前と場所を控える。呼び出し先がほかのファイルで定義されていても、名前は出せるようにする。
    /// 定義を見たら、宣言で控えた場所を定義の場所に置き換える。
    /// </summary>
    private void NoteFunction(CXCursor function, Symbol symbol, bool isDefinition)
    {
        if (target is not null || symbol.Category != TargetCategory.Function)
        {
            return;
        }

        if (functions.TryGetValue(symbol.Usr, out var existing) && (existing.IsDefinition || !isDefinition))
        {
            return;
        }

        functions[symbol.Usr] = FunctionModel.From(function, symbol.Usr, isDefinition, text);
    }

    /// <summary>集める対象のシンボルなら、その情報。追跡では対象そのものか、索引では索引に入れるシンボルか。</summary>
    private Symbol? Match(CXCursor cursor)
    {
        if (cursor.IsNull || cursor.IsInvalid)
        {
            return null;
        }

        if (target is not null)
        {
            return IsTarget(cursor) ? target : null;
        }

        var category = Categorize(cursor.Kind);
        if (category == TargetCategory.Other
            || (onlyFunctions && category != TargetCategory.Function)
            || cursor.IsImplicit || cursor.Location.IsInSystemHeader || IsLocal(cursor))
        {
            return null;
        }

        var usr = ClangInterop.Take(cursor.Usr);
        return string.IsNullOrEmpty(usr) ? null : new Symbol(usr, ClangInterop.Take(cursor.Spelling), category);
    }

    /// <summary>
    /// ローカル変数・引数・テンプレート引数。使われるのはそのファイルの中だけなので、索引には入れない
    /// （追跡は、今開いているファイルの解析だけで全部見つかる）。
    /// </summary>
    private static bool IsLocal(CXCursor cursor)
    {
        switch (cursor.Kind)
        {
            case CXCursorKind.CXCursor_ParmDecl:
            case CXCursorKind.CXCursor_NonTypeTemplateParameter:
            case CXCursorKind.CXCursor_TemplateTypeParameter:
                return true;

            case CXCursorKind.CXCursor_VarDecl:
                return cursor.SemanticParent.Kind is
                    CXCursorKind.CXCursor_FunctionDecl or
                    CXCursorKind.CXCursor_CXXMethod or
                    CXCursorKind.CXCursor_Constructor or
                    CXCursorKind.CXCursor_Destructor or
                    CXCursorKind.CXCursor_ConversionFunction or
                    CXCursorKind.CXCursor_FunctionTemplate or
                    CXCursorKind.CXCursor_LambdaExpr;

            default:
                return false;
        }
    }

    private bool IsTarget(CXCursor cursor)
    {
        if (ClangInterop.AreEqual(cursor.CanonicalCursor, targetCanonical))
        {
            return true;
        }

        // テンプレートの実体化などで別のカーソルになっていても、名前と USR が同じなら同じシンボル。
        // USR の取得は文字列を作るので、先に名前で絞る。
        return ClangInterop.Take(cursor.Spelling) == target!.Name
            && ClangInterop.Take(cursor.Usr) == target.Usr;
    }

    private ReferenceKind Classify(CXCursor cursor, TargetCategory category) => category switch
    {
        TargetCategory.Function => IsAddressTaken() ? ReferenceKind.AddressOf : ReferenceKind.Call,
        TargetCategory.Type => IsInBaseSpecifier() ? ReferenceKind.Override : ReferenceKind.TypeUsage,
        // コンストラクタの初期化子 ": hp(100)" のメンバ名は MemberRef になる。初期化なので書き込み。
        TargetCategory.Value when cursor.Kind == CXCursorKind.CXCursor_MemberRef => ReferenceKind.Write,
        TargetCategory.Value => ClassifyAccess(),
        _ => ReferenceKind.Read,
    };

    /// <summary>
    /// 変数の参照が、読み取り・書き込み・読み書き・アドレス取得のどれかを判定する。
    /// 参照から外側の式へ向かってスタックをたどり、最初に「意味のある」親で決める。
    /// </summary>
    private ReferenceKind ClassifyAccess()
    {
        var i = stack.Count - 1;

        // 括弧や暗黙の型変換を除いた、直前の「本物の」式。配列か pointer かの判定に使う。
        var concrete = stack[i].Cursor;

        while (i > 0)
        {
            var node = stack[i];
            var parent = stack[i - 1].Cursor;

            switch (parent.Kind)
            {
                // 括弧と、暗黙の型変換など libclang が詳細を見せない式は素通りする。
                case CXCursorKind.CXCursor_UnexposedExpr:
                case CXCursorKind.CXCursor_ParenExpr:
                    i--;
                    continue;

                // a.b / a->b の a の側にいる。
                case CXCursorKind.CXCursor_MemberRefExpr:
                {
                    // p->b に何かしても、変わるのは p が指す先で、p 自身は読まれるだけ。
                    if (parent.IsArrow)
                    {
                        return ReferenceKind.Read;
                    }

                    // obj.Func() … const メソッドなら obj は変わらない。非 const なら変わりうる。
                    var member = parent.Referenced;
                    if (member.Kind is CXCursorKind.CXCursor_CXXMethod or CXCursorKind.CXCursor_ConversionFunction)
                    {
                        return member.CXXMethod_IsConst ? ReferenceKind.Read : ReferenceKind.ReadWrite;
                    }

                    // a.b に起きることは a にも起きる（a.b = 1 は a の書き換え）。
                    concrete = parent;
                    i--;
                    continue;
                }

                // a[i] の a の側なら a に起きることとして続ける。添字の側なら読み取り。
                case CXCursorKind.CXCursor_ArraySubscriptExpr:
                    if (node.IndexInParent != 0)
                    {
                        return ReferenceKind.Read;
                    }

                    // ポインタ p に対する p[i] = 1 は、p ではなく p が指す先の書き換え。
                    if (concrete.Type.CanonicalType.kind == CXTypeKind.CXType_Pointer)
                    {
                        return ReferenceKind.Read;
                    }

                    concrete = parent;
                    i--;
                    continue;

                case CXCursorKind.CXCursor_BinaryOperator:
                case CXCursorKind.CXCursor_CompoundAssignOperator:
                {
                    if (node.IndexInParent != 0)
                    {
                        return ReferenceKind.Read;
                    }

                    var op = parent.BinaryOperatorKind;
                    if (op == CXBinaryOperatorKind.CXBinaryOperator_Assign)
                    {
                        return ReferenceKind.Write;
                    }

                    return IsCompoundAssignment(op) ? ReferenceKind.ReadWrite : ReferenceKind.Read;
                }

                case CXCursorKind.CXCursor_UnaryOperator:
                    return parent.UnaryOperatorKind switch
                    {
                        CXUnaryOperatorKind.CXUnaryOperator_PreInc => ReferenceKind.ReadWrite,
                        CXUnaryOperatorKind.CXUnaryOperator_PostInc => ReferenceKind.ReadWrite,
                        CXUnaryOperatorKind.CXUnaryOperator_PreDec => ReferenceKind.ReadWrite,
                        CXUnaryOperatorKind.CXUnaryOperator_PostDec => ReferenceKind.ReadWrite,
                        CXUnaryOperatorKind.CXUnaryOperator_AddrOf => ReferenceKind.AddressOf,
                        _ => ReferenceKind.Read,
                    };

                case CXCursorKind.CXCursor_CallExpr:
                    return ClassifyArgument(parent, node.Cursor);

                // int& r = x; … 非 const 参照で束縛すると、以降 r 経由で書き換えられうる。
                case CXCursorKind.CXCursor_VarDecl:
                {
                    var type = parent.Type.CanonicalType;
                    return type.kind == CXTypeKind.CXType_LValueReference && !type.PointeeType.IsConstQualified
                        ? ReferenceKind.AddressOf
                        : ReferenceKind.Read;
                }

                default:
                    return ReferenceKind.Read;
            }
        }

        return ReferenceKind.Read;
    }

    /// <summary>関数呼び出しの引数として渡されている場合の判定。</summary>
    private static ReferenceKind ClassifyArgument(CXCursor call, CXCursor argument)
    {
        var argumentIndex = -1;
        for (var j = 0; j < call.NumArguments; j++)
        {
            // 暗黙の型変換を挟むとカーソルは別物になるが、ソース上の範囲は同じになる。
            if (clang.equalRanges(call.GetArgument((uint)j).Extent, argument.Extent) != 0)
            {
                argumentIndex = j;
                break;
            }
        }

        var callee = call.Referenced;
        if (argumentIndex < 0 || callee.IsNull)
        {
            return ReferenceKind.Read;
        }

        // メンバ関数の演算子（s = t の operator= など）は、引数 0 番が「演算子を呼ばれる側のオブジェクト」。
        if (callee.Kind == CXCursorKind.CXCursor_CXXMethod && call.NumArguments == callee.NumArguments + 1)
        {
            if (argumentIndex == 0)
            {
                if (ClangInterop.Take(callee.Spelling) == "operator=")
                {
                    return ReferenceKind.Write;
                }

                return callee.CXXMethod_IsConst ? ReferenceKind.Read : ReferenceKind.ReadWrite;
            }

            argumentIndex--;
        }

        // 可変長引数 (...) の部分など、対応する引数宣言が無い。
        if (argumentIndex >= callee.NumArguments)
        {
            return ReferenceKind.Read;
        }

        var parameterType = callee.GetArgument((uint)argumentIndex).Type.CanonicalType;
        return parameterType.kind switch
        {
            // 非 const 参照で受ける関数は、中で書き換えられる。
            CXTypeKind.CXType_LValueReference => parameterType.PointeeType.IsConstQualified ? ReferenceKind.Read : ReferenceKind.AddressOf,
            // 右辺値参照（std::move して渡す）は、中身を持っていかれる。
            CXTypeKind.CXType_RValueReference => ReferenceKind.ReadWrite,
            _ => ReferenceKind.Read,
        };
    }

    /// <summary>&amp;Func のように関数のアドレスを取っているか。</summary>
    private bool IsAddressTaken()
    {
        for (var i = stack.Count - 2; i >= 0; i--)
        {
            var cursor = stack[i].Cursor;
            if (cursor.Kind is CXCursorKind.CXCursor_UnexposedExpr or CXCursorKind.CXCursor_ParenExpr)
            {
                continue;
            }

            return cursor.Kind == CXCursorKind.CXCursor_UnaryOperator
                && cursor.UnaryOperatorKind == CXUnaryOperatorKind.CXUnaryOperator_AddrOf;
        }

        return false;
    }

    /// <summary>class Player : public Entity の Entity の部分か。</summary>
    private bool IsInBaseSpecifier() =>
        stack.Count >= 2 && stack[^2].Cursor.Kind == CXCursorKind.CXCursor_CXXBaseSpecifier;

    private static bool IsCompoundAssignment(CXBinaryOperatorKind op) => op is
        CXBinaryOperatorKind.CXBinaryOperator_MulAssign or
        CXBinaryOperatorKind.CXBinaryOperator_DivAssign or
        CXBinaryOperatorKind.CXBinaryOperator_RemAssign or
        CXBinaryOperatorKind.CXBinaryOperator_AddAssign or
        CXBinaryOperatorKind.CXBinaryOperator_SubAssign or
        CXBinaryOperatorKind.CXBinaryOperator_ShlAssign or
        CXBinaryOperatorKind.CXBinaryOperator_ShrAssign or
        CXBinaryOperatorKind.CXBinaryOperator_AndAssign or
        CXBinaryOperatorKind.CXBinaryOperator_XorAssign or
        CXBinaryOperatorKind.CXBinaryOperator_OrAssign;

    private void Add(CXCursor cursor, Symbol symbol, ReferenceKind kind)
    {
        var location = ClangInterop.ToLocation(cursor.Location, text);
        if (location is null)
        {
            return;
        }

        // 同じ位置が 2 回見つかることがある（暗黙のコードなど）。より「強い」種類を残す。
        var key = (symbol.Usr, location.FilePath, location.Line, location.Column);
        if (found.TryGetValue(key, out var existing) && Priority(existing.Kind) >= Priority(kind))
        {
            return;
        }

        var container = FindContainer();
        found[key] = new SymbolReference
        {
            Usr = symbol.Usr,
            Kind = kind,
            Location = location,
            ContainerUsr = container?.Usr,
            ContainerName = container?.Name,
            LineText = text.GetLineText(location.FilePath, location.Line),
            AccessExpression = symbol.Category == TargetCategory.Value ? GetAccessExpression(cursor, symbol.Name) : null,
        };
    }

    /// <summary>
    /// その場所で値を読むための式。p.hp の hp を参照しているなら "p.hp"、メンバ関数の中の hp なら "hp"。
    /// 参照のカーソルが覆うソースの範囲を、そのまま式として使う。
    /// </summary>
    private string? GetAccessExpression(CXCursor cursor, string targetName)
    {
        // 宣言やコンストラクタの初期化子 (": hp(100)") は、名前そのもので読める。
        if (cursor.Kind is not (CXCursorKind.CXCursor_DeclRefExpr or CXCursorKind.CXCursor_MemberRefExpr))
        {
            return targetName;
        }

        var extent = cursor.Extent;
        extent.Start.GetFileLocation(out var startFile, out var startLine, out var startColumn, out _);
        extent.End.GetFileLocation(out var endFile, out var endLine, out var endColumn, out _);
        if (startFile.Handle == IntPtr.Zero || startFile.Handle != endFile.Handle)
        {
            return targetName;
        }

        var expression = text.GetText(
            ClangInterop.NormalizePath(ClangInterop.Take(startFile.Name)),
            (int)startLine, (int)startColumn, (int)endLine, (int)endColumn);

        // マクロの中などで範囲がおかしくなったときは、名前だけにしておく。
        return string.IsNullOrWhiteSpace(expression) || expression!.Length > 120 || expression.Contains(';')
            ? targetName
            : expression;
    }

    /// <summary>参照を囲んでいる関数（無ければクラス）。</summary>
    private (string Usr, string Name)? FindContainer()
    {
        (string, string)? fallback = null;

        for (var i = stack.Count - 2; i >= 1; i--)
        {
            var cursor = stack[i].Cursor;
            switch (cursor.Kind)
            {
                case CXCursorKind.CXCursor_FunctionDecl:
                case CXCursorKind.CXCursor_CXXMethod:
                case CXCursorKind.CXCursor_Constructor:
                case CXCursorKind.CXCursor_Destructor:
                case CXCursorKind.CXCursor_ConversionFunction:
                case CXCursorKind.CXCursor_FunctionTemplate:
                    return (ClangInterop.Take(cursor.Usr), QualifiedName(cursor));

                case CXCursorKind.CXCursor_ClassDecl:
                case CXCursorKind.CXCursor_StructDecl:
                case CXCursorKind.CXCursor_UnionDecl:
                case CXCursorKind.CXCursor_ClassTemplate:
                    fallback ??= (ClangInterop.Take(cursor.Usr), QualifiedName(cursor));
                    break;
            }
        }

        return fallback;
    }

    private static string QualifiedName(CXCursor cursor)
    {
        var qualified = ClangInterop.Take(cursor.QualifiedName);
        return string.IsNullOrEmpty(qualified) ? ClangInterop.Take(cursor.Spelling) : qualified;
    }

    private static int Priority(ReferenceKind kind) => kind switch
    {
        ReferenceKind.Definition => 9,
        ReferenceKind.Declaration => 8,
        ReferenceKind.Write => 7,
        ReferenceKind.ReadWrite => 6,
        ReferenceKind.AddressOf => 5,
        ReferenceKind.Call => 4,
        ReferenceKind.Override => 3,
        ReferenceKind.TypeUsage => 2,
        _ => 1,
    };

    private static TargetCategory Categorize(CXCursorKind kind) => kind switch
    {
        CXCursorKind.CXCursor_VarDecl or
        CXCursorKind.CXCursor_FieldDecl or
        CXCursorKind.CXCursor_ParmDecl or
        CXCursorKind.CXCursor_NonTypeTemplateParameter => TargetCategory.Value,

        CXCursorKind.CXCursor_FunctionDecl or
        CXCursorKind.CXCursor_CXXMethod or
        CXCursorKind.CXCursor_Constructor or
        CXCursorKind.CXCursor_Destructor or
        CXCursorKind.CXCursor_ConversionFunction or
        CXCursorKind.CXCursor_FunctionTemplate => TargetCategory.Function,

        CXCursorKind.CXCursor_ClassDecl or
        CXCursorKind.CXCursor_StructDecl or
        CXCursorKind.CXCursor_UnionDecl or
        CXCursorKind.CXCursor_EnumDecl or
        CXCursorKind.CXCursor_TypedefDecl or
        CXCursorKind.CXCursor_TypeAliasDecl or
        CXCursorKind.CXCursor_TypeAliasTemplateDecl or
        CXCursorKind.CXCursor_ClassTemplate or
        CXCursorKind.CXCursor_ClassTemplatePartialSpecialization or
        CXCursorKind.CXCursor_TemplateTypeParameter or
        CXCursorKind.CXCursor_Namespace or
        CXCursorKind.CXCursor_NamespaceAlias => TargetCategory.Type,

        CXCursorKind.CXCursor_EnumConstantDecl => TargetCategory.EnumConstant,
        CXCursorKind.CXCursor_MacroDefinition => TargetCategory.Macro,
        _ => TargetCategory.Other,
    };
}
