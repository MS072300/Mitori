using ClangSharp.Interop;
using Mitori.Analyzer.Clang;
using Mitori.Analyzer.Flow;
using Mitori.Analyzer.Parsing;
using Mitori.Protocol;
using static Mitori.Localization.Text;

namespace Mitori.Analyzer.Performance;

/// <summary>
/// 関数の本体を読み、呼び出し（条件の中か・ループの中か付き）・重い処理・メインループを控える（FrameFacts）。
/// </summary>
/// <remarks>
/// <para>
/// 読むのは、この .cpp が受け持つファイルの関数だけ。外部のライブラリ（externals・imgui など）のフォルダの関数は読まない
/// （直せない所の結果は出しても役に立たず、索引も大きくなるため）。
/// </para>
/// <para>
/// 「条件の中」は、if の then・else、switch の中、?: の 2・3 番目、&amp;&amp;・|| の右、ラムダの中。
/// メインループの中の呼び出しは、ループに入った所から数え直す（ループの外の if は関係ない）。
/// </para>
/// </remarks>
internal sealed class FrameCostExtractor
{
    private const int MaxCallsPerFile = 20000;

    private static readonly string[] ExternalFolders =
    {
        "externals", "external", "thirdparty", "third_party", "3rdparty", "vendor", "imgui", "directxtex", "directxtk", "jolt", "assimp", "imguizmo",
    };

    private static readonly HashSet<string> MessagePump = new(StringComparer.Ordinal)
    {
        "PeekMessage", "PeekMessageW", "PeekMessageA", "DispatchMessage", "DispatchMessageW", "DispatchMessageA", "ProcessMessage",
    };

    private static readonly HashSet<string> GetMessageNames = new(StringComparer.Ordinal) { "GetMessage", "GetMessageW", "GetMessageA" };

    private static readonly HashSet<string> GpuMethods = new(StringComparer.Ordinal)
    {
        "CreateCommittedResource", "CreateCommittedResource1", "CreateCommittedResource2", "CreateCommittedResource3",
        "CreatePlacedResource", "CreatePlacedResource1", "CreatePlacedResource2", "CreateReservedResource", "CreateReservedResource1",
        "CreateHeap", "CreateHeap1", "CreateDescriptorHeap", "CreateRootSignature", "CreateGraphicsPipelineState", "CreateComputePipelineState",
        "CreatePipelineState", "CreateCommandQueue", "CreateCommandQueue1", "CreateCommandAllocator", "CreateCommandList", "CreateCommandList1",
        "CreateFence", "CreateQueryHeap", "CreateCommandSignature", "CreateSwapChain", "CreateSwapChainForHwnd", "CreateSwapChainForCoreWindow",
    };

    private static readonly HashSet<string> GpuFunctions = new(StringComparer.Ordinal)
    {
        "D3D12CreateDevice", "CreateDXGIFactory", "CreateDXGIFactory1", "CreateDXGIFactory2",
        "D3D12SerializeRootSignature", "D3D12SerializeVersionedRootSignature", "D3DX12SerializeVersionedRootSignature",
        "CreateTexture", "CreateTextureEx",
    };

    private static readonly HashSet<string> ShaderFunctions = new(StringComparer.Ordinal)
    {
        "D3DCompile", "D3DCompile2", "D3DCompileFromFile", "DxcCreateInstance",
    };

    private static readonly HashSet<string> FileFunctions = new(StringComparer.Ordinal)
    {
        "LoadFromWICFile", "LoadFromDDSFile", "LoadFromTGAFile", "LoadFromHDRFile", "LoadFromEXRFile", "GetMetadataFromWICFile",
        "GetMetadataFromDDSFile", "GenerateMipMaps", "fopen", "_wfopen", "fopen_s", "_wfopen_s", "CreateFileW", "CreateFileA", "CreateFile2",
        "mmioOpen", "mmioOpenW", "mmioOpenA", "MFCreateSourceReaderFromURL", "LoadImageW", "LoadImageA", "stbi_load",
    };

    private static readonly HashSet<string> OsFunctions = new(StringComparer.Ordinal)
    {
        "CreateEvent", "CreateEventW", "CreateEventA", "CreateEventEx", "CreateEventExW", "CreateEventExA", "CreateThread", "_beginthreadex",
        "CreateWindowExW", "CreateWindowExA",
    };

    private static readonly HashSet<string> AllocFunctions = new(StringComparer.Ordinal)
    {
        "malloc", "calloc", "realloc", "_aligned_malloc", "make_unique", "make_shared",
    };

    private static readonly HashSet<string> LogFunctions = new(StringComparer.Ordinal) { "OutputDebugStringA", "OutputDebugStringW", "OutputDebugString" };

    private readonly SourceTextCache source;
    private readonly StatementText text;
    private readonly HashSet<string> owned;
    private readonly CancellationToken cancellationToken;
    private readonly FrameFacts facts = new();
    private readonly Dictionary<string, bool> external = new(StringComparer.OrdinalIgnoreCase);

    private string function = "";
    private string functionName = "";

    private readonly record struct Context(int Conditions, int Loops, string? GameLoop);

    private FrameCostExtractor(SourceTextCache source, HashSet<string> owned, CancellationToken cancellationToken)
    {
        this.source = source;
        text = new StatementText(source);
        this.owned = owned;
        this.cancellationToken = cancellationToken;
    }

    /// <summary>受け持つファイルの関数から読む。何も無ければ null。</summary>
    public static FrameFacts? Extract(CXTranslationUnit translationUnit, SourceTextCache source, HashSet<string> owned, CancellationToken cancellationToken)
    {
        var extractor = new FrameCostExtractor(source, owned, cancellationToken);
        extractor.VisitDeclarations(translationUnit.Cursor);
        return extractor.facts.IsEmpty ? null : extractor.facts;
    }

    /// <summary>外部のライブラリのフォルダ（externals・imgui など）にあるファイルか。</summary>
    public static bool IsExternalPath(string path)
    {
        var parts = path.Replace('/', '\\').Split('\\');
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i].ToLowerInvariant();
            if (i < parts.Length - 1 && ExternalFolders.Contains(part))
            {
                return true;
            }

            if (i == parts.Length - 1 && (part.StartsWith("imgui", StringComparison.Ordinal) || part.StartsWith("d3dx12", StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }

    private bool IsExternal(string path)
    {
        if (!external.TryGetValue(path, out var value))
        {
            external[path] = value = IsExternalPath(path);
        }

        return value;
    }

    // ---- 関数を探す ----

    private void VisitDeclarations(CXCursor parent)
    {
        ClangInterop.VisitChildren(parent, (cursor, _) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (cursor.Location.IsInSystemHeader)
            {
                return CXChildVisitResult.CXChildVisit_Continue;
            }

            switch (cursor.Kind)
            {
                case CXCursorKind.CXCursor_Namespace:
                case CXCursorKind.CXCursor_LinkageSpec:
                case CXCursorKind.CXCursor_ClassDecl:
                case CXCursorKind.CXCursor_StructDecl:
                case CXCursorKind.CXCursor_ClassTemplate:
                    return CXChildVisitResult.CXChildVisit_Recurse;

                case CXCursorKind.CXCursor_FunctionDecl:
                case CXCursorKind.CXCursor_CXXMethod:
                case CXCursorKind.CXCursor_Constructor:
                case CXCursorKind.CXCursor_Destructor:
                case CXCursorKind.CXCursor_ConversionFunction:
                case CXCursorKind.CXCursor_FunctionTemplate:
                    if (cursor.IsDefinition && text.LocationOf(cursor) is { } at && owned.Contains(at.FilePath) && !IsExternal(at.FilePath))
                    {
                        RunFunction(cursor);
                    }

                    return CXChildVisitResult.CXChildVisit_Continue;

                default:
                    return CXChildVisitResult.CXChildVisit_Continue;
            }
        });
    }

    private void RunFunction(CXCursor declaration)
    {
        function = ClangInterop.Take(declaration.Usr);
        if (function.Length == 0)
        {
            return;
        }

        var name = ClangInterop.Take(declaration.Spelling);
        var parent = declaration.SemanticParent;
        functionName = parent.Kind is CXCursorKind.CXCursor_ClassDecl or CXCursorKind.CXCursor_StructDecl or CXCursorKind.CXCursor_ClassTemplate
            ? $"{ClangInterop.Take(parent.Spelling)}::{name}"
            : name;

        foreach (var child in Children(declaration))
        {
            // コンストラクタの初期化子（: member_(new X)）も読む。
            if (child.Kind is CXCursorKind.CXCursor_CompoundStmt or CXCursorKind.CXCursor_MemberRef || IsExpression(child))
            {
                Walk(child, new Context(0, 0, null));
            }
        }
    }

    // ---- 文と式をたどる ----

    private void Walk(CXCursor cursor, Context context)
    {
        cancellationToken.ThrowIfCancellationRequested();
        switch (cursor.Kind)
        {
            case CXCursorKind.CXCursor_CompoundStmt:
            {
                // if (SUCCEEDED(hr)) return; や if (読み込み済み) return cache; のあと（早期 return の先）は、めったに通らない道なので条件の中とみなす。
                // if (!ptr) return; のような、ふだんは通り抜けるだけの確かめは数えない（数えると、ほとんどの関数が「条件しだい」になる）。
                // メインループの本体の if (ProcessMessage()) break; は、ゲームの終わりなので数えない。
                var current = context;
                var loopTop = context.GameLoop is not null && context.Loops == 0;
                foreach (var child in StatementParts.Children(cursor))
                {
                    Walk(child, current);
                    if (!loopTop && child.Kind == CXCursorKind.CXCursor_IfStmt && BranchExits(child))
                    {
                        current = current with { Conditions = current.Conditions + 1 };
                    }
                }

                return;
            }

            case CXCursorKind.CXCursor_IfStmt:
            {
                var (condition, then, otherwise) = StatementParts.If(cursor);
                var first = (cursor.HasInitStorage ? 1 : 0) + (cursor.HasVarStorage ? 1 : 0);
                for (var i = 0; i < first; i++)
                {
                    WalkOptional(StatementParts.Child(cursor, i), context);
                }

                WalkOptional(condition, context);
                var inside = context with { Conditions = context.Conditions + 1 };
                WalkOptional(then, inside);
                WalkOptional(otherwise, inside);
                return;
            }

            case CXCursorKind.CXCursor_SwitchStmt:
            {
                var body = StatementParts.Body(cursor);
                foreach (var child in StatementParts.Children(cursor))
                {
                    Walk(child, body is { } b && ClangInterop.AreEqual(b, child) ? context with { Conditions = context.Conditions + 1 } : context);
                }

                return;
            }

            case CXCursorKind.CXCursor_ConditionalOperator:
            {
                var index = 0;
                foreach (var child in StatementParts.Children(cursor))
                {
                    Walk(child, index++ == 0 ? context : context with { Conditions = context.Conditions + 1 });
                }

                return;
            }

            case CXCursorKind.CXCursor_BinaryOperator
                when cursor.BinaryOperatorKind is CXBinaryOperatorKind.CXBinaryOperator_LAnd or CXBinaryOperatorKind.CXBinaryOperator_LOr:
            {
                var index = 0;
                foreach (var child in Children(cursor))
                {
                    Walk(child, index++ == 0 ? context : context with { Conditions = context.Conditions + 1 });
                }

                return;
            }

            case CXCursorKind.CXCursor_ForStmt:
            case CXCursorKind.CXCursor_WhileStmt:
            case CXCursorKind.CXCursor_DoStmt:
            case CXCursorKind.CXCursor_CXXForRangeStmt:
                WalkLoop(cursor, context);
                return;

            case CXCursorKind.CXCursor_LambdaExpr:
                // ラムダの中身は、いつ呼ばれるか分からない。条件の中とみなす。
                foreach (var child in Children(cursor))
                {
                    if (child.Kind == CXCursorKind.CXCursor_CompoundStmt)
                    {
                        Walk(child, context with { Conditions = context.Conditions + 1 });
                    }
                }

                return;

            case CXCursorKind.CXCursor_CallExpr:
                RecordCall(cursor, context);
                break;

            case CXCursorKind.CXCursor_CXXNewExpr:
                AddOp(cursor, "alloc", "new", context);
                break;
        }

        foreach (var child in Children(cursor))
        {
            Walk(child, context);
        }
    }

    /// <summary>成功・読み込み済み・見つかった、で抜ける確かめの印（このあとは、失敗・初回だけの道）。</summary>
    private static readonly string[] RarePathGuards =
    {
        "SUCCEEDED", "S_OK", "find(", "contains(", "count(", "end()", "oaded", "nitialized", "reated", "ache", "exists(",
    };

    /// <summary>if の then か else が、return・break・continue・throw・goto で抜け、その条件が「成功・読み込み済み」の確かめか。</summary>
    private bool BranchExits(CXCursor statement)
    {
        var (condition, then, otherwise) = StatementParts.If(statement);
        if (!(then is { } a && Exits(a) || otherwise is { } b && Exits(b)))
        {
            return false;
        }

        var head = text.Of(statement) ?? "";
        var end = then is { } t ? (text.Of(t) is { Length: > 0 } body ? head.IndexOf(body, StringComparison.Ordinal) : -1) : -1;
        var conditionText = condition is { } c ? text.Of(c) ?? "" : end > 0 ? head[..end] : head;
        return RarePathGuards.Any(g => conditionText.Contains(g, StringComparison.Ordinal));
    }

    private bool Exits(CXCursor statement)
    {
        switch (statement.Kind)
        {
            case CXCursorKind.CXCursor_ReturnStmt:
            case CXCursorKind.CXCursor_BreakStmt:
            case CXCursorKind.CXCursor_ContinueStmt:
            case CXCursorKind.CXCursor_GotoStmt:
            case CXCursorKind.CXCursor_CXXThrowExpr:
                return true;

            case CXCursorKind.CXCursor_CompoundStmt:
                return StatementParts.Children(statement).LastOrDefault() is { IsNull: false } last && Exits(last);

            default:
                return (text.Of(statement) ?? "").TrimStart().StartsWith("throw", StringComparison.Ordinal);
        }
    }

    private void WalkOptional(CXCursor? cursor, Context context)
    {
        if (cursor is { } c)
        {
            Walk(c, context);
        }
    }

    private void WalkLoop(CXCursor loop, Context context)
    {
        var body = StatementParts.Body(loop);
        string? gameLoop = null;
        if (context.GameLoop is null && body is { } b && GameLoopReason(loop, b) is { } reason && text.LocationOf(loop) is { } at)
        {
            gameLoop = $"{at.FilePath}:{at.Line}";
            facts.Loops.Add(new GameLoopFact { Key = gameLoop, Function = function, FunctionName = functionName, Location = at, Reason = reason });
        }

        foreach (var child in StatementParts.Children(loop))
        {
            if (body is { } bodyCursor && ClangInterop.AreEqual(bodyCursor, child))
            {
                Walk(child, gameLoop is not null ? new Context(0, 0, gameLoop) : context with { Loops = context.Loops + 1 });
            }
            else
            {
                // 条件・増分は、ループの本体と同じ回数だけ通る（初期化は 1 回だが、分けずに扱う）。
                Walk(child, context);
            }
        }
    }

    /// <summary>
    /// メインループか。PeekMessage・ProcessMessage などを本体で呼ぶループ（条件で GetMessage を呼ぶものは、メッセージを回すだけのループなので除く）、
    /// または while (true)・for (;;) の形で、本体で Update と Draw（Render）の付く関数を両方呼ぶループ。
    /// </summary>
    private static string? GameLoopReason(CXCursor loop, CXCursor body)
    {
        var bodyNames = CalledNames(body);
        var headNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var child in StatementParts.Children(loop))
        {
            if (!ClangInterop.AreEqual(child, body))
            {
                headNames.UnionWith(CalledNames(child));
            }
        }

        if (headNames.Overlaps(GetMessageNames) || headNames.Overlaps(MessagePump))
        {
            return null;
        }

        if (bodyNames.FirstOrDefault(MessagePump.Contains) is { } pump)
        {
            return F($"本体で {pump} を呼んでいる");
        }

        if (loop.Kind == CXCursorKind.CXCursor_CXXForRangeStmt)
        {
            return null;
        }

        var update = bodyNames.FirstOrDefault(n => n.Contains("Update", StringComparison.Ordinal));
        var draw = bodyNames.FirstOrDefault(n => n.Contains("Draw", StringComparison.Ordinal) || n.Contains("Render", StringComparison.Ordinal));
        return update is not null && draw is not null ? F($"本体で {update} と {draw} を呼んでいる") : null;
    }

    private static HashSet<string> CalledNames(CXCursor cursor)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        ClangInterop.VisitChildren(cursor, (child, _) =>
        {
            if (child.Kind == CXCursorKind.CXCursor_LambdaExpr)
            {
                return CXChildVisitResult.CXChildVisit_Continue;
            }

            if (child.Kind == CXCursorKind.CXCursor_CallExpr)
            {
                names.Add(ClangInterop.Take(child.Spelling));
            }

            return CXChildVisitResult.CXChildVisit_Recurse;
        });
        if (cursor.Kind == CXCursorKind.CXCursor_CallExpr)
        {
            names.Add(ClangInterop.Take(cursor.Spelling));
        }

        return names;
    }

    // ---- 控える ----

    private void RecordCall(CXCursor call, Context context)
    {
        var callee = call.Referenced;
        if (callee.IsNull)
        {
            return;
        }

        var name = ClangInterop.Take(callee.Spelling);
        var parent = ClangInterop.Take(callee.SemanticParent.Spelling);
        if (Classify(callee, name, parent) is { } kind)
        {
            AddOp(call, kind, name, context);
            return;
        }

        if (callee.Location.IsInSystemHeader || callee.IsImplicit || name.StartsWith("operator", StringComparison.Ordinal)
            || facts.Calls.Count >= MaxCallsPerFile)
        {
            return;
        }

        var usr = ClangInterop.Take(callee.Usr);
        if (usr.Length == 0)
        {
            return;
        }

        facts.Calls.Add(new FrameCallSite
        {
            Caller = function,
            Callee = usr,
            Location = text.LocationOf(call),
            Conditional = context.Conditions > 0,
            InLoop = context.Loops > 0,
            GameLoop = context.GameLoop,
        });
    }

    /// <summary>重い処理なら、その種類。</summary>
    private static string? Classify(CXCursor callee, string name, string parent)
    {
        if (parent.StartsWith("ID3D12", StringComparison.Ordinal) || parent.StartsWith("IDXGI", StringComparison.Ordinal))
        {
            return GpuMethods.Contains(name) ? "gpu" : null;
        }

        if (parent.StartsWith("IDxcCompiler", StringComparison.Ordinal) && name == "Compile"
            || parent.StartsWith("IDxcUtils", StringComparison.Ordinal) && name is "LoadFile" or "CreateDefaultIncludeHandler")
        {
            return "shader";
        }

        if (callee.Kind == CXCursorKind.CXCursor_Constructor
            && parent is "basic_ifstream" or "basic_ofstream" or "basic_fstream")
        {
            return "file";
        }

        if (name == "open" && parent is "basic_ifstream" or "basic_ofstream" or "basic_fstream")
        {
            return "file";
        }

        if (name == "ReadFile" && parent == "Importer")
        {
            return "file";
        }

        // ここから先は、名前空間の外か std・DirectX の関数だけ（ユーザーの同じ名前のメンバ関数を拾わないため）。
        if (callee.Kind is CXCursorKind.CXCursor_CXXMethod or CXCursorKind.CXCursor_Constructor)
        {
            return null;
        }

        if (GpuFunctions.Contains(name))
        {
            return "gpu";
        }

        if (ShaderFunctions.Contains(name))
        {
            return "shader";
        }

        if (FileFunctions.Contains(name))
        {
            return "file";
        }

        if (OsFunctions.Contains(name))
        {
            return "os";
        }

        if (AllocFunctions.Contains(name) && (parent is "std" or "" || parent.StartsWith("std", StringComparison.Ordinal) || callee.Location.IsInSystemHeader))
        {
            return "alloc";
        }

        return LogFunctions.Contains(name) ? "log" : null;
    }

    private void AddOp(CXCursor cursor, string kind, string name, Context context)
    {
        var at = text.LocationOf(cursor);
        var line = at is null ? "" : (source.GetLineText(at.FilePath, at.Line) ?? "").Trim();
        facts.Ops.Add(new FrameOp
        {
            Function = function,
            Kind = kind,
            Name = name,
            Text = StatementText.Shorten(StatementText.CollapseSpaces(line), 160),
            Location = at,
            Conditional = context.Conditions > 0,
            InLoop = context.Loops > 0,
            GameLoop = context.GameLoop,
        });
    }

    private static List<CXCursor> Children(CXCursor cursor)
    {
        var children = new List<CXCursor>();
        ClangInterop.VisitChildren(cursor, (child, _) =>
        {
            children.Add(child);
            return CXChildVisitResult.CXChildVisit_Continue;
        });
        return children;
    }

    private static bool IsExpression(CXCursor cursor) =>
        cursor.Kind >= CXCursorKind.CXCursor_FirstExpr && cursor.Kind <= CXCursorKind.CXCursor_LastExpr;
}
