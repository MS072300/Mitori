using System.Globalization;
using System.Text.RegularExpressions;
using ClangSharp.Interop;
using Mitori.Analyzer.Clang;
using Mitori.Analyzer.Flow;
using Mitori.Analyzer.Parsing;
using Mitori.Analyzer.Performance;
using static Mitori.Localization.Text;

namespace Mitori.Analyzer.Smells;

/// <summary>
/// 関数の本体を読み、「エラーは出ないけど動きがおかしい」を探す材料（PitfallFacts）を控える。
/// 控えるのは、D3D12・DXGI・memcpy・通信の関数の呼び出しと、名前からそれらに関係しそうなユーザーの関数の呼び出し、
/// D3D12 の構造体やポインタの先への代入、return、ローカル変数、気になる文字列。
/// </summary>
/// <remarks>読むのは、この .cpp が受け持つファイルの関数だけ。外部のライブラリ（externals・imgui など）のフォルダは読まない。</remarks>
internal sealed class PitfallExtractor
{
    private const int MaxEventsPerFile = 30000;
    private const int MaxArgs = 8;
    private const int MaxText = 160;

    private static readonly HashSet<string> ApiNames = new(StringComparer.Ordinal)
    {
        "memcpy", "memcpy_s", "memmove", "memmove_s", "memset", "UpdateSubresources", "WaitForSingleObject", "WaitForSingleObjectEx",
        "WaitForMultipleObjects", "XMMatrixTranspose", "ImGui_ImplDX12_Init", "D3DCompileFromFile", "D3DCompile", "D3DCompile2",
        "CreateThread", "_beginthreadex", "_beginthread", "URLDownloadToFileA", "URLDownloadToFileW", "URLDownloadToFile",
        "swap", "_CrtSetDbgFlag", "_CrtDumpMemoryLeaks", "_CrtSetBreakAlloc", "VerifySsl", "enable_server_certificate_verification",
        "SetEvent", "Sleep",
    };

    // cpr・cpp-httplib の、返事が来るまで待つ呼び出し。
    private static readonly HashSet<string> HttpLibraryVerbs = new(StringComparer.Ordinal) { "Get", "Post", "Put", "Delete", "Patch", "Head" };
    private static readonly HashSet<string> HttpLibraryClasses = new(StringComparer.Ordinal) { "cpr", "Client", "SSLClient", "ClientImpl", "Session" };

    private static readonly Regex NetworkName = new(@"^(WinHttp|Internet|HttpSendRequest|HttpOpenRequest|HttpQueryInfo|HttpAddRequestHeaders|curl_)", RegexOptions.Compiled);

    // 名前からして関係しそうなユーザーの関数（自作のラッパー）。
    private static readonly Regex UserInterest = new(
        @"(?i)(^draw|descriptor|wait|flush|sync|fence|transpose|createbuffer|bufferresource|uploadbuffer|barrier|transition|upload|signal|http|download)",
        RegexOptions.Compiled);

    private static readonly Regex SecretValue = new(
        @"^(sk-[A-Za-z0-9_\-]{20,}|AIza[0-9A-Za-z\-_]{30,}|gh[pousr]_[A-Za-z0-9]{30,}|xox[abprs]-[A-Za-z0-9\-]{10,}|AKIA[0-9A-Z]{16}|eyJ[A-Za-z0-9_\-]{20,}\.[A-Za-z0-9_\-]{10,}\..*)$",
        RegexOptions.Compiled);

    private static readonly Regex SecretName = new(@"(?i)(api_?key|apikey|secret|token|passw(or)?d|private_?key|access_?key|bearer)", RegexOptions.Compiled);
    private static readonly Regex RootName = new(@"^[\s(*&]*(?:this\s*->\s*)?([A-Za-z_]\w*)", RegexOptions.Compiled);

    private readonly SourceTextCache source;
    private readonly StatementText text;
    private readonly HashSet<string> owned;
    private readonly CancellationToken cancellationToken;
    private readonly PitfallFacts facts = new();
    private readonly Dictionary<string, bool> external = new(StringComparer.OrdinalIgnoreCase);

    private string function = "";
    private string functionName = "";
    private int order;
    private int count;

    private readonly record struct Context(int Conditions, string? Loop, bool InThread);

    private PitfallExtractor(SourceTextCache source, HashSet<string> owned, CancellationToken cancellationToken)
    {
        this.source = source;
        text = new StatementText(source);
        this.owned = owned;
        this.cancellationToken = cancellationToken;
    }

    public static PitfallFacts? Extract(CXTranslationUnit translationUnit, SourceTextCache source, HashSet<string> owned, CancellationToken cancellationToken)
    {
        var extractor = new PitfallExtractor(source, owned, cancellationToken);
        extractor.VisitDeclarations(translationUnit.Cursor);
        return extractor.facts.IsEmpty ? null : extractor.facts;
    }

    private bool IsOurs(CXCursor cursor) =>
        text.LocationOf(cursor) is { } at && owned.Contains(at.FilePath) && !IsExternal(at.FilePath);

    private bool IsExternal(string path)
    {
        if (!external.TryGetValue(path, out var value))
        {
            external[path] = value = FrameCostExtractor.IsExternalPath(path);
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

                case CXCursorKind.CXCursor_FieldDecl:
                    if (IsOurs(cursor))
                    {
                        function = "";
                        functionName = ClangInterop.Take(cursor.SemanticParent.Spelling);
                        RecordVar(cursor, new Context(0, null, false), isLocal: false);
                    }

                    return CXChildVisitResult.CXChildVisit_Continue;

                case CXCursorKind.CXCursor_FunctionDecl:
                case CXCursorKind.CXCursor_CXXMethod:
                case CXCursorKind.CXCursor_Constructor:
                case CXCursorKind.CXCursor_Destructor:
                case CXCursorKind.CXCursor_ConversionFunction:
                case CXCursorKind.CXCursor_FunctionTemplate:
                    if (cursor.IsDefinition && IsOurs(cursor))
                    {
                        RunFunction(cursor);
                    }

                    return CXChildVisitResult.CXChildVisit_Continue;

                case CXCursorKind.CXCursor_VarDecl:
                    if (IsOurs(cursor))
                    {
                        function = "";
                        functionName = L("（グローバル）");
                        order = 0;
                        RecordVar(cursor, new Context(0, null, false), isLocal: false);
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
        order = 0;

        foreach (var child in Children(declaration))
        {
            if (child.Kind is CXCursorKind.CXCursor_CompoundStmt or CXCursorKind.CXCursor_MemberRef || IsExpression(child))
            {
                Walk(child, new Context(0, null, false));
            }
        }
    }

    // ---- 文と式をたどる ----

    private void Walk(CXCursor cursor, Context context)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (count >= MaxEventsPerFile)
        {
            return;
        }

        switch (cursor.Kind)
        {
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
            case CXCursorKind.CXCursor_ConditionalOperator:
            {
                var index = 0;
                foreach (var child in StatementParts.Children(cursor))
                {
                    Walk(child, index++ == 0 ? context : context with { Conditions = context.Conditions + 1 });
                }

                return;
            }

            case CXCursorKind.CXCursor_ForStmt:
            case CXCursorKind.CXCursor_WhileStmt:
            case CXCursorKind.CXCursor_DoStmt:
            case CXCursorKind.CXCursor_CXXForRangeStmt:
            {
                var at = text.LocationOf(cursor);
                var inside = context with { Loop = at is null ? "?" : $"{at.FilePath}:{at.Line}" };
                foreach (var child in StatementParts.Children(cursor))
                {
                    Walk(child, inside);
                }

                return;
            }

            case CXCursorKind.CXCursor_CallExpr:
                RecordCall(cursor, context);
                return;

            case CXCursorKind.CXCursor_BinaryOperator when cursor.BinaryOperatorKind == CXBinaryOperatorKind.CXBinaryOperator_Assign:
            case CXCursorKind.CXCursor_CompoundAssignOperator:
            {
                var children = Children(cursor);
                if (children.Count == 2)
                {
                    RecordAssign(cursor, children[0], children[1], OperatorText(cursor), context);
                }

                break;
            }

            case CXCursorKind.CXCursor_VarDecl:
                RecordVar(cursor, context, isLocal: true);
                return;

            case CXCursorKind.CXCursor_ReturnStmt:
            {
                var value = Children(cursor).FirstOrDefault();
                if (!value.IsNull && text.Of(value) is { } returned)
                {
                    Add(new PitAssign
                    {
                        Function = function,
                        FunctionName = functionName,
                        Order = order++,
                        Loop = context.Loop,
                        Conditional = context.Conditions > 0,
                        InThread = context.InThread,
                        Location = text.LocationOf(cursor),
                        Text = LineOf(cursor),
                        Op = "return",
                        Rhs = Short(returned),
                    });
                }

                break;
            }

            case CXCursorKind.CXCursor_StringLiteral:
                RecordLiteral(cursor, context, "");
                return;
        }

        foreach (var child in Children(cursor))
        {
            Walk(child, context);
        }
    }

    private void WalkOptional(CXCursor? cursor, Context context)
    {
        if (cursor is { } c)
        {
            Walk(c, context);
        }
    }

    // ---- 控える ----

    private void RecordCall(CXCursor call, Context context)
    {
        var callee = call.Referenced;
        var children = Children(call);
        if (callee.IsNull)
        {
            foreach (var child in children)
            {
                Walk(child, context);
            }

            return;
        }

        var name = ClangInterop.Take(callee.Spelling);
        var parent = ClangInterop.Take(callee.SemanticParent.Spelling);

        // ComPtr などの代入（operator=）は、代入として控える。
        if (name == "operator=" && call.NumArguments == 2)
        {
            RecordAssign(call, call.GetArgument(0), call.GetArgument(1), "=", context);
            foreach (var child in children)
            {
                Walk(child, context);
            }

            return;
        }

        var system = callee.Location.IsInSystemHeader;
        var calleeFile = text.LocationOf(callee)?.FilePath;
        var user = !system && calleeFile is not null && !IsExternal(calleeFile) && !name.StartsWith("operator", StringComparison.Ordinal);
        var thread = IsThreadCreator(name, parent);

        // スレッドに渡したラムダの中で呼んだユーザーの関数は、全部控える（そこから先はメインのスレッドではない）。
        if (IsInteresting(name, parent, user) || thread || context.InThread && user)
        {
            var args = new List<string>();
            var values = new List<string?>();
            var argCount = Math.Max(0, call.NumArguments);
            for (var i = 0; i < argCount && i < MaxArgs; i++)
            {
                var argument = call.GetArgument((uint)i);
                args.Add(Short(text.Of(argument) ?? ""));
                values.Add(Evaluate(argument));
            }

            Add(new PitCall
            {
                Function = function,
                FunctionName = functionName,
                Order = order++,
                Loop = context.Loop,
                Conditional = context.Conditions > 0,
                InThread = context.InThread,
                Location = text.LocationOf(call),
                Text = LineOf(call),
                Name = name,
                Parent = parent,
                Receiver = ReceiverOf(children, name),
                Args = args,
                Values = values,
                Extra = ExtraOf(call, name, parent),
                User = user,
                Callee = user ? ClangInterop.Take(callee.Usr) : "",
            });
        }

        var inner = thread ? context with { InThread = true } : context;
        foreach (var child in children)
        {
            Walk(child, inner);
        }
    }

    private static bool IsInteresting(string name, string parent, bool user)
    {
        if (parent.StartsWith("ID3D12", StringComparison.Ordinal) || parent.StartsWith("IDXGI", StringComparison.Ordinal)
            || parent.StartsWith("IDxc", StringComparison.Ordinal) || parent.StartsWith("CD3DX12", StringComparison.Ordinal))
        {
            return true;
        }

        if (ApiNames.Contains(name) || NetworkName.IsMatch(name))
        {
            return true;
        }

        if (HttpLibraryVerbs.Contains(name) && HttpLibraryClasses.Contains(parent))
        {
            return true;
        }

        return user && UserInterest.IsMatch(name);
    }

    private static bool IsThreadCreator(string name, string parent) =>
        parent is "thread" or "jthread" && name is "thread" or "jthread"
        || name is "async" or "CreateThread" or "_beginthreadex" or "_beginthread" or "QueueUserWorkItem" or "TrySubmitThreadpoolCallback";

    /// <summary>メンバ関数の呼び出しなら、-> や . の前の式。</summary>
    private string ReceiverOf(List<CXCursor> children, string name)
    {
        if (children.Count == 0 || children[0].Kind != CXCursorKind.CXCursor_MemberRefExpr)
        {
            return "";
        }

        var member = text.Of(children[0]) ?? "";
        member = StatementText.CollapseSpaces(member).Trim();
        if (!member.EndsWith(name, StringComparison.Ordinal))
        {
            return "";
        }

        var receiver = member[..^name.Length].TrimEnd();
        if (receiver.EndsWith("->", StringComparison.Ordinal))
        {
            receiver = receiver[..^2];
        }
        else if (receiver.EndsWith(".", StringComparison.Ordinal))
        {
            receiver = receiver[..^1];
        }

        return Short(receiver.Trim());
    }

    /// <summary>呼び出しの種類ごとの補足（memcpy の型と大きさ・Map の入れ先）。</summary>
    private string ExtraOf(CXCursor call, string name, string parent)
    {
        var parts = new List<string>();
        if (name is "memcpy" or "memcpy_s" or "memmove" or "memmove_s" or "memset" && call.NumArguments >= 3)
        {
            var dst = Unwrap(call.GetArgument(0));
            AddPointee(parts, "dst", dst.Type);
            if (name is "memcpy" or "memmove")
            {
                AddPointee(parts, "src", Unwrap(call.GetArgument(1)).Type);
            }
            else if (name is "memcpy_s" or "memmove_s" && call.NumArguments >= 4)
            {
                AddPointee(parts, "src", Unwrap(call.GetArgument(2)).Type);
            }

            var sizeIndex = name is "memcpy_s" or "memmove_s" ? 3u : 2u;
            if (call.NumArguments > sizeIndex && SizeofPointer(call.GetArgument(sizeIndex)) is { } operand)
            {
                parts.Add("sizeofptr=" + operand);
            }
        }
        else if (name == "Map" && parent.StartsWith("ID3D12", StringComparison.Ordinal) && call.NumArguments >= 3)
        {
            // Map(0, nullptr, reinterpret_cast<void**>(&data_)) の data_ と、その型。
            var target = FindPointerRef(call.GetArgument(2));
            if (target is { } t)
            {
                var pointee = t.Type.CanonicalType.PointeeType;
                parts.Add("target=" + ClangInterop.Take(t.Spelling));
                parts.Add("type=" + ClangInterop.Take(t.Type.PointeeType.Spelling));
                if (pointee.SizeOf > 0)
                {
                    parts.Add("size=" + pointee.SizeOf.ToString(CultureInfo.InvariantCulture));
                }
            }
        }

        return string.Join(";", parts);
    }

    private static void AddPointee(List<string> parts, string key, CXType type)
    {
        var canonical = type.CanonicalType;
        if (canonical.kind is not (CXTypeKind.CXType_Pointer or CXTypeKind.CXType_ConstantArray))
        {
            return;
        }

        var pointee = canonical.kind == CXTypeKind.CXType_Pointer ? canonical.PointeeType : canonical.ArrayElementType;
        if (pointee.kind == CXTypeKind.CXType_Void)
        {
            return;
        }

        var spelling = ClangInterop.Take(pointee.Spelling);
        parts.Add($"{key}={spelling}:{pointee.SizeOf}");
        if (key == "dst" && pointee.kind == CXTypeKind.CXType_Record && clang.isPODType(pointee) == 0)
        {
            parts.Add("nonpod=" + spelling);
        }
    }

    /// <summary>sizeof(ポインタの変数) なら、その変数の名前。</summary>
    private string? SizeofPointer(CXCursor size)
    {
        string? found = null;
        void Visit(CXCursor cursor)
        {
            if (found is not null)
            {
                return;
            }

            if (cursor.Kind == CXCursorKind.CXCursor_UnaryExpr && (text.Of(cursor) ?? "").TrimStart().StartsWith("sizeof", StringComparison.Ordinal))
            {
                foreach (var child in Children(cursor))
                {
                    var inner = Unwrap(child);
                    if (IsExpression(inner) && inner.Type.CanonicalType.kind == CXTypeKind.CXType_Pointer)
                    {
                        found = Short(text.Of(inner) ?? "");
                        return;
                    }
                }

                return;
            }

            foreach (var child in Children(cursor))
            {
                Visit(child);
            }
        }

        Visit(size);
        return found;
    }

    /// <summary>式の中の、ポインタの型の変数・メンバ（&amp;data_ の data_）。</summary>
    private static CXCursor? FindPointerRef(CXCursor expression)
    {
        CXCursor? found = null;
        void Visit(CXCursor cursor)
        {
            if (found is not null)
            {
                return;
            }

            if (cursor.Kind is CXCursorKind.CXCursor_DeclRefExpr or CXCursorKind.CXCursor_MemberRefExpr
                && cursor.Type.CanonicalType.kind == CXTypeKind.CXType_Pointer
                && cursor.Type.CanonicalType.PointeeType.kind != CXTypeKind.CXType_Void)
            {
                found = cursor;
                return;
            }

            foreach (var child in Children(cursor))
            {
                Visit(child);
            }
        }

        Visit(expression);
        return found;
    }

    private void RecordAssign(CXCursor at, CXCursor left, CXCursor right, string op, Context context)
    {
        var lhs = StatementText.CollapseSpaces(text.Of(left) ?? "").Trim();
        if (lhs.Length == 0)
        {
            return;
        }

        var rootName = RootName.Match(lhs) is { Success: true } m ? m.Groups[1].Value : "";
        var rootType = rootName.Length > 0 ? TypeOfRoot(left, rootName) : "";
        var rhs = Short(text.Of(right) ?? "");

        // 控えるのは、D3D12 の構造体・ハンドルへの代入と、ポインタの先への書き込み（定数バッファを Map した先など）と、
        // リソース・ComPtr への代入。それ以外は判定に使わないので控えない。
        var interesting = rootType.Contains("D3D12", StringComparison.Ordinal) || rootType.Contains("CD3DX12", StringComparison.Ordinal)
            || rootType.Contains("ComPtr", StringComparison.Ordinal) || rootType.Contains("ID3D12", StringComparison.Ordinal)
            || lhs.Contains("->", StringComparison.Ordinal) && !lhs.StartsWith("this->", StringComparison.Ordinal)
            || lhs.StartsWith("*", StringComparison.Ordinal)
            || rootType.EndsWith("*", StringComparison.Ordinal) && lhs.Contains('[', StringComparison.Ordinal)
            || SecretName.IsMatch(rootName) && rhs.StartsWith("\"", StringComparison.Ordinal)
            || rhs.Contains("IGNORE", StringComparison.Ordinal);
        if (interesting)
        {
            Add(new PitAssign
            {
                Function = function,
                FunctionName = functionName,
                Order = order++,
                Loop = context.Loop,
                Conditional = context.Conditions > 0,
                InThread = context.InThread,
                Location = text.LocationOf(at),
                Text = LineOf(at),
                Lhs = Short(lhs),
                Rhs = rhs,
                Op = op,
                Root = rootName,
                RootType = rootType,
                LhsType = ClangInterop.Take(left.Type.CanonicalType.Spelling),
                Value = Evaluate(right),
            });
        }

        // "this->" で始まる代入（this->x_ = ...）は x_ へのポインタの書き込みではないが、根元は x_。
        if (right.Kind == CXCursorKind.CXCursor_StringLiteral || Unwrap(right).Kind == CXCursorKind.CXCursor_StringLiteral)
        {
            RecordLiteral(Unwrap(right), context, rootName);
        }
    }

    /// <summary>左辺の中で、名前が rootName の変数・メンバの型。</summary>
    private static string TypeOfRoot(CXCursor left, string rootName)
    {
        var type = "";
        void Visit(CXCursor cursor)
        {
            if (cursor.Kind is CXCursorKind.CXCursor_DeclRefExpr or CXCursorKind.CXCursor_MemberRefExpr
                && ClangInterop.Take(cursor.Spelling) == rootName)
            {
                type = ClangInterop.Take(cursor.Type.Spelling);
            }

            foreach (var child in Children(cursor))
            {
                Visit(child);
            }
        }

        Visit(left);
        return type;
    }

    private void RecordVar(CXCursor declaration, Context context, bool isLocal)
    {
        var name = ClangInterop.Take(declaration.Spelling);
        var type = ClangInterop.Take(declaration.Type.Spelling);
        CXCursor? initializer = null;
        foreach (var child in Children(declaration))
        {
            if (IsExpression(child))
            {
                initializer = child;
            }
        }

        var init = initializer is { } i ? Short(text.Of(i) ?? "") : "";
        var interesting = type.Contains("D3D12", StringComparison.Ordinal) || type.Contains("ComPtr", StringComparison.Ordinal)
            || type.Contains("CD3DX12", StringComparison.Ordinal) || type.Contains("XMMATRIX", StringComparison.Ordinal)
            || declaration.Type.CanonicalType.kind == CXTypeKind.CXType_Pointer
            || init.Contains("IGNORE", StringComparison.Ordinal);
        if (interesting && name.Length > 0)
        {
            Add(new PitVar
            {
                Function = function,
                FunctionName = functionName,
                Order = order++,
                Loop = context.Loop,
                Conditional = context.Conditions > 0,
                InThread = context.InThread,
                Location = text.LocationOf(declaration),
                Text = LineOf(declaration),
                Name = name,
                Type = type,
                Init = init,
                IsLocal = isLocal,
            });
        }

        if (initializer is { } value)
        {
            var bare = Unwrap(value);
            if (bare.Kind == CXCursorKind.CXCursor_StringLiteral)
            {
                RecordLiteral(bare, context, name);
            }
            else
            {
                Walk(value, context);
            }
        }
    }

    private void RecordLiteral(CXCursor literal, Context context, string variable)
    {
        var raw = text.Of(literal) ?? "";
        var value = Regex.Replace(raw, @"^(u8|u|U|L)?R?""|""$", "");
        string? kind = null;
        if (value is "-Zpr" or "/Zpr")
        {
            kind = "zpr";
        }
        else if (value is "-Zpc" or "/Zpc")
        {
            kind = "zpc";
        }
        else if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            kind = "url";
        }
        else if (SecretValue.IsMatch(value) || variable.Length > 0 && SecretName.IsMatch(variable) && value.Length >= 12 && !value.Contains(' '))
        {
            kind = "secret";
        }

        if (kind is null)
        {
            return;
        }

        Add(new PitLiteral
        {
            Function = function,
            FunctionName = functionName,
            Order = order++,
            Loop = context.Loop,
            Conditional = context.Conditions > 0,
            InThread = context.InThread,
            Location = text.LocationOf(literal),
            Text = kind == "secret" ? "" : LineOf(literal),
            Kind = kind,
            // API キーらしいものは、索引のファイルに丸ごと残さない（先頭だけ）。
            Value = kind == "secret" ? value[..Math.Min(6, value.Length)] + "…" : Short(value),
            Variable = variable,
        });
    }

    private void Add(PitCall call)
    {
        facts.Calls.Add(call);
        count++;
    }

    private void Add(PitAssign assign)
    {
        facts.Assigns.Add(assign);
        count++;
    }

    private void Add(PitVar variable)
    {
        facts.Vars.Add(variable);
        count++;
    }

    private void Add(PitLiteral literal)
    {
        facts.Literals.Add(literal);
        count++;
    }

    // ---- 小道具 ----

    private string LineOf(CXCursor cursor)
    {
        var at = text.LocationOf(cursor);
        var line = at is null ? "" : (source.GetLineText(at.FilePath, at.Line) ?? "").Trim();
        return StatementText.Shorten(StatementText.CollapseSpaces(line), MaxText);
    }

    private static string Short(string value) => StatementText.Shorten(StatementText.CollapseSpaces(value).Trim(), MaxText);

    private static string OperatorText(CXCursor cursor) => cursor.BinaryOperatorKind switch
    {
        CXBinaryOperatorKind.CXBinaryOperator_Assign => "=",
        CXBinaryOperatorKind.CXBinaryOperator_AddAssign => "+=",
        CXBinaryOperatorKind.CXBinaryOperator_SubAssign => "-=",
        CXBinaryOperatorKind.CXBinaryOperator_MulAssign => "*=",
        _ => "op=",
    };

    /// <summary>暗黙の型変換・括弧を飛ばした中身。</summary>
    private static CXCursor Unwrap(CXCursor cursor)
    {
        var current = cursor;
        for (var i = 0; i < 8 && current.Kind is CXCursorKind.CXCursor_UnexposedExpr or CXCursorKind.CXCursor_ParenExpr; i++)
        {
            var children = Children(current);
            if (children.Count != 1)
            {
                break;
            }

            current = children[0];
        }

        return current;
    }

    /// <summary>定数式を clang に計算させる（整数と小数）。</summary>
    private static string? Evaluate(CXCursor cursor)
    {
        if (!IsExpression(cursor))
        {
            return null;
        }

        var result = cursor.Evaluate;
        if (result.Handle == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            return result.Kind switch
            {
                CXEvalResultKind.CXEval_Int => (result.IsUnsignedInt ? (long)result.AsUnsigned : result.AsLongLong).ToString(CultureInfo.InvariantCulture),
                CXEvalResultKind.CXEval_Float => result.AsDouble.ToString("R", CultureInfo.InvariantCulture),
                _ => null,
            };
        }
        finally
        {
            result.Dispose();
        }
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

    private static bool IsExpression(CXCursor cursor) => clang.isExpression(cursor.Kind) != 0;
}
