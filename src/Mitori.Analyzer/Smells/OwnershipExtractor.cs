using System.Text;
using System.Text.RegularExpressions;
using ClangSharp.Interop;
using Mitori.Analyzer.Clang;
using Mitori.Analyzer.Flow;
using Mitori.Analyzer.Parsing;
using Mitori.Analyzer.Performance;
using Mitori.Protocol;
using static Mitori.Localization.Text;

namespace Mitori.Analyzer.Smells;

/// <summary>
/// 関数の本体を読み、new した所・delete した所・ポインタを渡した所と、ファイル名らしい文字列を控える（OwnershipFacts）。
/// </summary>
/// <remarks>
/// <para>読むのは、この .cpp が受け持つファイルの関数だけ。外部のライブラリ（externals・imgui など）のフォルダは読まない。</para>
/// <para>
/// new の結果がどこへ行くかは、new の式から上へ（括弧・キャスト・?: を飛ばして）たどって決める。
/// 代入・変数の初期化なら、その変数。return なら、この関数が持ち主を渡す関数。unique_ptr などのコンストラクタ・reset ならスマートポインタ（出さない）。
/// push_back などならコンテナ。それ以外の関数の引数なら「渡した先しだい」。
/// </para>
/// <para>
/// ローカル変数は、同じ関数の中で delete・return・別の変数への代入・コンテナ・スマートポインタ・関数の引数のどこへ行ったかも控える。
/// 関数をまたぐ判定（メンバ変数の delete が別のファイルにある、など）は、索引の全部の .cpp の材料を合わせて LeakChecker が行う。
/// </para>
/// </remarks>
internal sealed partial class OwnershipExtractor
{
    private const int MaxItemsPerFile = 20000;

    private static readonly HashSet<string> ContainerAdds = new(StringComparer.Ordinal)
    {
        "push_back", "emplace_back", "push_front", "emplace_front", "insert", "emplace", "push", "emplace_hint", "try_emplace",
    };

    private static readonly Regex SmartType = new(@"\b(unique_ptr|shared_ptr|weak_ptr|ComPtr|auto_ptr|scoped_ptr|intrusive_ptr)\b", RegexOptions.Compiled);
    private static readonly Regex ReleaseName = new(@"^(Safe_?|safe_?)?(Delete|delete|Destroy|destroy|Free|free|Dispose|dispose|SafeDelete|SAFE_DELETE)", RegexOptions.Compiled);
    private static readonly Regex ArrayNew = new(@"^\s*(::)?\s*new\s+[^\(\{\[]*\[", RegexOptions.Compiled);
    private static readonly Regex PlacementNew = new(@"^\s*(::)?\s*new\s*\(", RegexOptions.Compiled);

    // ファイル名らしい文字列: 素材の拡張子で終わる・よくある素材のフォルダで始まる・区切り（/ か \）を含む。
    private static readonly Regex AssetExtension = new(
        @"\.(png|jpe?g|bmp|tga|dds|hdr|exr|gif|obj|mtl|gltf|glb|fbx|wav|mp3|ogg|flac|hlsl|hlsli|fx|cso|csv|json|txt|xml|ini|dat|bin|ttf|otf|fwshow|fwpreset|lua|yaml|yml)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex AssetFolder = new(@"^(\./)?(resources|resource|assets|asset|data|shaders|shader|textures|sounds|models|audio|sprites)([/\\]|$)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex PathCharacters = new(@"^[\w\-.\s/\\:()&#!'^,+~@]+$", RegexOptions.Compiled);

    private readonly SourceTextCache source;
    private readonly StatementText text;
    private readonly HashSet<string> owned;
    private readonly CancellationToken cancellationToken;
    private readonly OwnershipFacts facts = new();
    private readonly HashSet<string> literalSeen = new(StringComparer.Ordinal);
    private int count;

    // 今読んでいる関数。
    private string function = "";
    private string functionName = "";
    private readonly List<OwnAlloc> functionAllocs = new();
    private readonly List<OwnFlow> functionFlows = new();

    private OwnershipExtractor(SourceTextCache source, HashSet<string> owned, CancellationToken cancellationToken)
    {
        this.source = source;
        text = new StatementText(source);
        this.owned = owned;
        this.cancellationToken = cancellationToken;
    }

    /// <summary>受け持つファイルの関数から読む。何も無ければ null。</summary>
    public static OwnershipFacts? Extract(CXTranslationUnit translationUnit, SourceTextCache source, HashSet<string> owned, CancellationToken cancellationToken)
    {
        var extractor = new OwnershipExtractor(source, owned, cancellationToken);
        extractor.VisitDeclarations(translationUnit.Cursor);
        extractor.FlushDebugOnly();
        return extractor.facts.IsEmpty ? null : extractor.facts;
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
                    RecordTuning(cursor, isLocal: false);
                    return CXChildVisitResult.CXChildVisit_Continue;

                case CXCursorKind.CXCursor_FunctionDecl:
                case CXCursorKind.CXCursor_CXXMethod:
                case CXCursorKind.CXCursor_Constructor:
                case CXCursorKind.CXCursor_Destructor:
                case CXCursorKind.CXCursor_ConversionFunction:
                case CXCursorKind.CXCursor_FunctionTemplate:
                    if (cursor.IsDefinition && text.LocationOf(cursor) is { } at && owned.Contains(at.FilePath) && !FrameCostExtractor.IsExternalPath(at.FilePath))
                    {
                        RunFunction(cursor);
                    }

                    return CXChildVisitResult.CXChildVisit_Continue;

                case CXCursorKind.CXCursor_VarDecl:
                    // グローバル変数の初期化（Foo* g = new Foo; や const char* path = "…";）。
                    if (text.LocationOf(cursor) is { } where && owned.Contains(where.FilePath) && !FrameCostExtractor.IsExternalPath(where.FilePath))
                    {
                        RecordTuning(cursor, isLocal: false);
                        function = "";
                        functionName = L("（グローバル）");
                        Walk(cursor, new List<CXCursor>(), null);
                        Flush();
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
        var isClassMember = parent.Kind is CXCursorKind.CXCursor_ClassDecl or CXCursorKind.CXCursor_StructDecl or CXCursorKind.CXCursor_ClassTemplate;
        functionName = isClassMember ? $"{ClangInterop.Take(parent.Spelling)}::{name}" : name;

        if (text.LocationOf(declaration) is { } start)
        {
            declaration.Extent.End.GetExpansionLocation(out _, out var endLine, out _, out _);
            facts.Functions.Add(new FunctionSpan
            {
                Usr = function,
                Name = functionName,
                FilePath = start.FilePath,
                StartLine = start.Line,
                EndLine = Math.Max(start.Line, (int)endLine),
            });
        }

        if (declaration.Kind == CXCursorKind.CXCursor_CXXMethod && declaration.CXXMethod_IsStatic && name.StartsWith("Create", StringComparison.Ordinal))
        {
            facts.DefinedCreates.Add(function);
        }

        // コンストラクタの初期化子（: member_(new X)）は、MemberRef のあとに式が来る。
        string? initTarget = null;
        foreach (var child in Children(declaration))
        {
            if (child.Kind == CXCursorKind.CXCursor_MemberRef)
            {
                RecordFieldWrite(child, child);
                initTarget = KeyOfDeclaration(child.Referenced) is { } key ? key.Key : null;
                continue;
            }

            if (child.Kind == CXCursorKind.CXCursor_CompoundStmt || IsExpression(child))
            {
                Walk(child, new List<CXCursor>(), child.Kind == CXCursorKind.CXCursor_CompoundStmt ? null : initTarget);
            }

            initTarget = null;
        }

        Flush();
    }

    /// <summary>関数を読み終えたら、ローカル変数の行き先を整理して控える。</summary>
    private void Flush()
    {
        FlushPairs();
        FlushResources();
        imguiWindow = "";

        // new（か関数の戻り値）を受けたローカル変数。
        var allocated = functionAllocs.Where(a => a.Target == "local").Select(a => a.Key).ToHashSet(StringComparer.Ordinal);

        // return したローカル変数に new を入れていたら、この関数は持ち主を渡す関数。
        var returned = functionFlows.Where(f => f.Kind == "return").Select(f => f.From).ToHashSet(StringComparer.Ordinal);
        foreach (var alloc in functionAllocs)
        {
            if (alloc.Target == "local" && returned.Contains(alloc.Key) && function.Length > 0)
            {
                if (alloc.Kind == "new")
                {
                    AddDistinct(facts.Factories, function);
                }
                else if (alloc.CalleeUsr is { Length: > 0 } callee)
                {
                    facts.FactoryVias.Add(new FactoryVia { Function = function, Callee = callee });
                }

                continue;
            }

            if (count++ < MaxItemsPerFile)
            {
                facts.Allocs.Add(alloc);
            }
        }

        foreach (var flow in functionFlows)
        {
            var keep = flow.From.StartsWith("L:", StringComparison.Ordinal) || flow.From.StartsWith("P:", StringComparison.Ordinal)
                ? allocated.Contains(flow.From)
                : flow.Kind is "assign" or "container" or "alias" or "smart";
            if (keep && count++ < MaxItemsPerFile)
            {
                facts.Flows.Add(flow);
            }
        }

        functionAllocs.Clear();
        functionFlows.Clear();
    }

    // ---- 式を読む ----

    private void Walk(CXCursor cursor, List<CXCursor> parents, string? initTarget)
    {
        cancellationToken.ThrowIfCancellationRequested();
        switch (cursor.Kind)
        {
            case CXCursorKind.CXCursor_CXXNewExpr:
                OnNew(cursor, parents, initTarget);
                break;

            case CXCursorKind.CXCursor_CXXDeleteExpr:
                OnDelete(cursor);
                break;

            case CXCursorKind.CXCursor_CallExpr:
                OnCall(cursor, parents, initTarget);
                break;

            case CXCursorKind.CXCursor_BinaryOperator when cursor.BinaryOperatorKind == CXBinaryOperatorKind.CXBinaryOperator_Assign:
                OnAssign(cursor);
                break;

            case CXCursorKind.CXCursor_VarDecl:
                OnVariable(cursor);
                break;

            case CXCursorKind.CXCursor_ReturnStmt:
                OnReturn(cursor);
                RecordReturnForPairs(cursor);
                break;

            case CXCursorKind.CXCursor_CXXForRangeStmt:
                OnRangeFor(cursor);
                break;

            case CXCursorKind.CXCursor_StringLiteral:
                OnLiteral(cursor, null, 0);
                break;

            case CXCursorKind.CXCursor_DeclRefExpr:
            case CXCursorKind.CXCursor_MemberRefExpr:
                OnFieldUse(cursor, parents);
                break;

            case CXCursorKind.CXCursor_BinaryOperator when cursor.BinaryOperatorKind == CXBinaryOperatorKind.CXBinaryOperator_And:
                OnButtonMask(cursor);
                break;
        }

        // ラムダ式の中の return・Begin は、別の関数のものとして数えない。
        var isLambda = cursor.Kind == CXCursorKind.CXCursor_LambdaExpr;
        if (isLambda)
        {
            lambdaDepth++;
        }

        parents.Add(cursor);
        foreach (var child in Children(cursor))
        {
            Walk(child, parents, initTarget);
        }

        parents.RemoveAt(parents.Count - 1);
        if (isLambda)
        {
            lambdaDepth--;
        }
    }

    private void OnNew(CXCursor newExpr, List<CXCursor> parents, string? initTarget)
    {
        var newText = text.Of(newExpr) ?? "";
        if (PlacementNew.IsMatch(newText))
        {
            return;
        }

        var isArray = ArrayNew.IsMatch(newText);
        var created = ClangInterop.Take(newExpr.Type.PointeeType.Spelling);
        RecordSceneNew(newExpr, created[(created.LastIndexOf("::", StringComparison.Ordinal) + 1)..].TrimStart(':'), parents);
        var (consumer, slot) = Consumer(newExpr, parents);
        Record(newExpr, consumer, slot, initTarget, isArray, kind: "new", callee: null);
    }

    /// <summary>new（か持ち主を渡す関数の呼び出し）の結果の行き先を控える。</summary>
    private void Record(CXCursor expression, CXCursor? consumer, CXCursor? slot, string? initTarget, bool isArray, string kind, CXCursor? callee)
    {
        string target;
        VariableKey? key = null;
        string? calleeName = callee is { } c ? ClangInterop.Take(c.Spelling) : null;

        if (consumer is not { } p)
        {
            if (initTarget is not null)
            {
                key = new VariableKey(initTarget, initTarget.Substring(initTarget.LastIndexOf('@') + 1), "member", false, "");
                target = "member";
            }
            else
            {
                target = "none";
            }
        }
        else
        {
            switch (p.Kind)
            {
                case CXCursorKind.CXCursor_BinaryOperator when p.BinaryOperatorKind == CXBinaryOperatorKind.CXBinaryOperator_Assign:
                {
                    var children = Children(p);
                    if (children.Count < 2 || slot is not { } s || !ClangInterop.AreEqual(children[1], s))
                    {
                        return;
                    }

                    key = KeyOf(children[0]);
                    if (key is null)
                    {
                        return;
                    }

                    if (SmartType.IsMatch(key.Value.TypeText))
                    {
                        return;
                    }

                    target = key.Value.IsContainer ? "container" : key.Value.Kind;
                    break;
                }

                case CXCursorKind.CXCursor_VarDecl:
                {
                    key = KeyOfDeclaration(p);
                    if (key is null || SmartType.IsMatch(key.Value.TypeText))
                    {
                        return;
                    }

                    target = key.Value.Kind;
                    break;
                }

                case CXCursorKind.CXCursor_ReturnStmt:
                    if (kind == "new" && function.Length > 0)
                    {
                        AddDistinct(facts.Factories, function);
                    }
                    else if (kind == "call" && callee is { } returnedCallee && function.Length > 0)
                    {
                        facts.FactoryVias.Add(new FactoryVia { Function = function, Callee = ClangInterop.Take(returnedCallee.Usr) });
                    }

                    return;

                case CXCursorKind.CXCursor_CallExpr:
                {
                    var name = ClangInterop.Take(p.Spelling);
                    var typeText = ClangInterop.Take(p.Type.Spelling);
                    if (SmartType.IsMatch(typeText) || SmartType.IsMatch(name) || name is "reset" or "make_unique" or "make_shared")
                    {
                        return;
                    }

                    if (name == "operator=")
                    {
                        var arguments = Children(p).Where(IsExpression).ToList();
                        key = arguments.Count >= 2 ? KeyOf(arguments.First(a => !IsCalleeReference(a))) : null;
                        if (key is null || SmartType.IsMatch(key.Value.TypeText))
                        {
                            return;
                        }

                        target = key.Value.IsContainer ? "container" : key.Value.Kind;
                        break;
                    }

                    if (ContainerAdds.Contains(name) && ObjectOfMemberCall(p) is { } container)
                    {
                        key = KeyOf(container);
                        if (key is null || SmartType.IsMatch(key.Value.TypeText))
                        {
                            return;
                        }

                        key = key.Value with { IsContainer = true };
                        target = "container";
                        break;
                    }

                    target = "arg";
                    calleeName = name;
                    break;
                }

                default:
                    target = "none";
                    break;
            }
        }

        if (kind == "call" && target is "none" or "arg")
        {
            // 戻り値を使い捨てているだけ（GetInstance()->Foo() など）。持ち主を渡す関数かどうかも分からないので控えない。
            return;
        }

        var at = text.LocationOf(expression);
        functionAllocs.Add(new OwnAlloc
        {
            Key = key?.Key ?? "",
            Name = key?.Name ?? "",
            Target = target,
            IsArray = isArray,
            Kind = kind,
            CalleeUsr = callee is { } cc ? ClangInterop.Take(cc.Usr) : null,
            CalleeName = calleeName,
            LooksLikeFactory = callee is { } f && LooksLikeFactory(f),
            Function = function,
            FunctionName = functionName,
            Location = at,
            Text = LineText(at),
        });
    }

    private void OnDelete(CXCursor deleteExpr)
    {
        var deleteText = text.Of(deleteExpr) ?? "";
        if (FirstExpression(deleteExpr) is not { } operand || KeyOf(operand) is not { } key)
        {
            return;
        }

        var at = text.LocationOf(deleteExpr);
        facts.Releases.Add(new OwnRelease
        {
            Key = key.Key,
            IsArray = Regex.IsMatch(deleteText, @"^\s*(::)?\s*delete\s*\[\s*\]"),
            Kind = "delete",
            FunctionName = functionName,
            Location = at,
            Text = LineText(at),
        });
    }

    private void OnCall(CXCursor call, List<CXCursor> parents, string? initTarget)
    {
        var callee = call.Referenced;
        var name = ClangInterop.Take(call.Spelling);
        var isConstructor = callee.Kind == CXCursorKind.CXCursor_Constructor;
        var arguments = Children(call).Where(IsExpression).ToList();
        if (name.StartsWith("operator", StringComparison.Ordinal))
        {
            // 演算子の呼び出し（a = b・v[i] など）は、呼ぶ関数が引数の間に入る。
            arguments = arguments.Where(a => !IsCalleeReference(a)).ToList();
        }
        else if (!isConstructor && arguments.Count > 0)
        {
            // 先頭は呼ぶ関数（DeclRef か、メンバ関数なら MemberRefExpr）。
            arguments.RemoveAt(0);
        }

        // 引数のファイル名らしい文字列（2 つ以上あれば、つないで試すため同じ組にする）。
        var at = text.LocationOf(call);
        var group = at is null ? null : $"{at.FilePath}:{at.Line}:{at.Column}";
        for (var i = 0; i < arguments.Count; i++)
        {
            if (FindLiteral(arguments[i], 0) is { } literal)
            {
                OnLiteral(literal, group, i);
            }
        }

        // 関数の戻り値で持ち主を受け取る（x = Sprite::Create(...); など）。
        if (!isConstructor && IsUserFunction(callee) && ReturnsClassPointer(callee) && !LooksLikeAccessor(name))
        {
            var (consumer, slot) = Consumer(call, parents);
            Record(call, consumer, slot, initTarget, isArray: false, kind: "call", callee: callee);
        }

        // 引数に渡したローカル変数（delete する関数・スマートポインタ・コンテナ・ほかの関数）。
        var typeText = ClangInterop.Take(call.Type.Spelling);
        var smart = SmartType.IsMatch(typeText) || SmartType.IsMatch(name) || name == "reset";
        var releasing = ReleaseName.IsMatch(name) || name.Contains("Delete", StringComparison.Ordinal);
        var adding = ContainerAdds.Contains(name) ? ObjectOfMemberCall(call) is { } container ? KeyOf(container) : null : null;
        foreach (var argument in arguments)
        {
            if (KeyOf(argument, allowAddressOf: true) is not { } key || key.IsContainer)
            {
                continue;
            }

            var where = text.LocationOf(argument);
            if (releasing)
            {
                facts.Releases.Add(new OwnRelease { Key = key.Key, Kind = "call", FunctionName = functionName, Location = where, Text = LineText(where) });
            }
            else if (smart)
            {
                AddFlow(key.Key, null, "smart", name, where);
            }
            else if (adding is { } c && !SmartType.IsMatch(c.TypeText))
            {
                AddFlow(key.Key, c.Key, "container", name, where);
            }
            else if (IsPointer(argument))
            {
                AddFlow(key.Key, null, "arg", name, where);
            }
        }

        if (!isConstructor && !name.StartsWith("operator", StringComparison.Ordinal))
        {
            OnCodeCall(call, callee, name, arguments, parents);
        }
    }

    private void OnAssign(CXCursor assign)
    {
        var children = Children(assign);
        if (children.Count >= 2)
        {
            RecordFieldWrite(children[0], assign);
        }

        if (children.Count < 2 || KeyOf(children[1]) is not { } from || KeyOf(children[0]) is not { } to || from.IsContainer)
        {
            return;
        }

        AddFlow(from.Key, to.Key, to.IsContainer ? "container" : "assign", null, text.LocationOf(assign));
    }

    private void OnVariable(CXCursor variable)
    {
        if (KeyOfDeclaration(variable) is not { } to)
        {
            return;
        }

        if (to.Kind == "local")
        {
            RecordTuning(variable, isLocal: true);
        }

        var expressions = Children(variable).Where(IsExpression).ToList();
        if (expressions.Count == 0 || KeyOf(expressions[^1]) is not { } from || from.IsContainer)
        {
            return;
        }

        AddFlow(from.Key, to.Key, SmartType.IsMatch(to.TypeText) ? "smart" : "assign", null, text.LocationOf(variable));
    }

    private void OnReturn(CXCursor statement)
    {
        if (FirstExpression(statement) is { } value && (KeyOf(value) ?? KeyOfObject(value)) is { } key && !key.IsContainer)
        {
            AddFlow(key.Key, null, "return", null, text.LocationOf(statement));
        }
    }

    private void OnRangeFor(CXCursor loop)
    {
        // for (Enemy* e : enemies_) { delete e; } … e はコンテナの中身。
        var children = Children(loop);
        var variables = children.Where(c => c.Kind == CXCursorKind.CXCursor_VarDecl).ToList();
        var ranges = children.Where(IsExpression).ToList();
        if (variables.Count == 0 || ranges.Count == 0)
        {
            return;
        }

        var variable = variables[0];
        var range = ranges[0];

        if (KeyOfDeclaration(variable) is { } element && KeyOf(range) is { } container)
        {
            AddFlow(container.Key, element.Key, "alias", null, text.LocationOf(loop));
        }
    }

    private void AddFlow(string from, string? to, string kind, string? callee, SourceLocation? at)
    {
        functionFlows.Add(new OwnFlow { From = from, To = to, Kind = kind, CalleeName = callee, FunctionName = functionName, Location = at, Text = LineText(at) });
    }

    // ---- ファイル名らしい文字列 ----

    private void OnLiteral(CXCursor literal, string? group, int index)
    {
        if (count >= MaxItemsPerFile || text.LocationOf(literal) is not { } at || !owned.Contains(at.FilePath) || FrameCostExtractor.IsExternalPath(at.FilePath))
        {
            return;
        }

        var seenKey = $"{at.FilePath}:{at.Line}:{at.Column}";
        if (!literalSeen.Add(seenKey))
        {
            return;
        }

        var spelling = ClangInterop.Take(literal.Spelling);
        if (ParseLiteral(spelling) is not { } parsed)
        {
            return;
        }

        if (!LooksLikePath(parsed.Value))
        {
            AddWord(parsed.Value);
            return;
        }

        count++;
        facts.Literals.Add(new PathLiteral { Value = parsed.Value, Prefix = parsed.Prefix, Location = at, Group = group, Index = index });
    }

    /// <summary>引数の式の中の文字列（std::string への変換などの包みをはがす）。</summary>
    private static CXCursor? FindLiteral(CXCursor cursor, int depth)
    {
        if (cursor.Kind == CXCursorKind.CXCursor_StringLiteral)
        {
            return cursor;
        }

        if (depth > 6)
        {
            return null;
        }

        var children = Children(cursor).Where(IsExpression).ToList();
        return children.Count == 1 ? FindLiteral(children[0], depth + 1) : null;
    }

    public static (string Prefix, string Value)? ParseLiteral(string spelling)
    {
        var quote = spelling.IndexOf('"');
        if (quote < 0 || !spelling.EndsWith('"') || spelling.Length < quote + 2)
        {
            return null;
        }

        var prefix = spelling[..quote];
        if (prefix.EndsWith("R", StringComparison.Ordinal))
        {
            // 生の文字列 R"(...)"。
            var body = spelling[(quote + 1)..^1];
            var open = body.IndexOf('(');
            var close = body.LastIndexOf(')');
            return open >= 0 && close > open ? (prefix[..^1], body[(open + 1)..close]) : null;
        }

        var value = new StringBuilder();
        var raw = spelling[(quote + 1)..^1];
        for (var i = 0; i < raw.Length; i++)
        {
            if (raw[i] == '\\' && i + 1 < raw.Length)
            {
                var next = raw[++i];
                value.Append(next switch { 'n' => '\n', 't' => '\t', '0' => '\0', _ => next });
                continue;
            }

            value.Append(raw[i]);
        }

        return (prefix, value.ToString());
    }

    public static bool LooksLikePath(string value)
    {
        if (value.Length < 3 || value.Length > 260 || value.StartsWith('.') && !value.StartsWith("./", StringComparison.Ordinal) && !value.StartsWith("../", StringComparison.Ordinal)
            || value.Contains('%') || value.Contains('{') || value.Contains('\n') || value.Contains('*') || value.Contains("://", StringComparison.Ordinal)
            || !PathCharacters.IsMatch(value))
        {
            return false;
        }

        return AssetExtension.IsMatch(value) || AssetFolder.IsMatch(value)
            || (value.Contains('/') || value.Contains('\\')) && !value.Contains(' ') && Regex.IsMatch(value, @"[A-Za-z]");
    }

    // ---- 変数のキー ----

    internal readonly record struct VariableKey(string Key, string Name, string Kind, bool IsContainer, string TypeText);

    /// <summary>式が指す変数（x・this-&gt;x・obj-&gt;x・v[i] はコンテナ v）。変数でなければ null。</summary>
    private VariableKey? KeyOf(CXCursor expression, bool allowAddressOf = false)
    {
        var e = Strip(expression);
        switch (e.Kind)
        {
            case CXCursorKind.CXCursor_DeclRefExpr:
            case CXCursorKind.CXCursor_MemberRefExpr:
                return KeyOfDeclaration(e.Referenced);

            case CXCursorKind.CXCursor_ArraySubscriptExpr:
            {
                return FirstExpression(e) is { } base_ && KeyOf(base_) is { } key ? key with { IsContainer = true } : null;
            }

            case CXCursorKind.CXCursor_CallExpr when ClangInterop.Take(e.Spelling) == "operator[]":
            {
                foreach (var child in Children(e).Where(IsExpression))
                {
                    if (!IsCalleeReference(child) && KeyOf(child) is { } key)
                    {
                        return key with { IsContainer = true };
                    }
                }

                return null;
            }

            case CXCursorKind.CXCursor_UnaryOperator when allowAddressOf && e.UnaryOperatorKind == CXUnaryOperatorKind.CXUnaryOperator_AddrOf:
            {
                return FirstExpression(e) is { } inner ? KeyOf(inner) : null;
            }

            default:
                return null;
        }
    }

    private static VariableKey? KeyOfDeclaration(CXCursor declaration)
    {
        if (declaration.Kind is not (CXCursorKind.CXCursor_VarDecl or CXCursorKind.CXCursor_FieldDecl or CXCursorKind.CXCursor_ParmDecl))
        {
            return null;
        }

        var usr = ClangInterop.Take(declaration.Usr);
        if (usr.Length == 0)
        {
            return null;
        }

        var name = ClangInterop.Take(declaration.Spelling);
        var typeText = ClangInterop.Take(declaration.Type.Spelling);
        var isContainer = Regex.IsMatch(typeText, @"\b(vector|list|deque|array|map|unordered_map|set|unordered_set|forward_list)\s*<") || declaration.Type.CanonicalType.kind is CXTypeKind.CXType_ConstantArray;
        if (declaration.Kind == CXCursorKind.CXCursor_FieldDecl)
        {
            return new VariableKey("M:" + usr, name, "member", isContainer, typeText);
        }

        if (declaration.Kind == CXCursorKind.CXCursor_ParmDecl)
        {
            return new VariableKey("P:" + usr, name, "param", isContainer, typeText);
        }

        var parent = declaration.SemanticParent;
        var isLocal = parent.Kind is CXCursorKind.CXCursor_FunctionDecl or CXCursorKind.CXCursor_CXXMethod or CXCursorKind.CXCursor_Constructor
            or CXCursorKind.CXCursor_Destructor or CXCursorKind.CXCursor_FunctionTemplate or CXCursorKind.CXCursor_ConversionFunction
            or CXCursorKind.CXCursor_LambdaExpr;
        if (isLocal && clang.Cursor_getStorageClass(declaration) != CX_StorageClass.CX_SC_Static)
        {
            return new VariableKey("L:" + usr, name, "local", isContainer, typeText);
        }

        return new VariableKey("G:" + usr, name, "global", isContainer, typeText);
    }

    /// <summary>括弧・キャスト・暗黙の変換をはがした中身。</summary>
    private static CXCursor Strip(CXCursor expression)
    {
        var e = expression;
        for (var i = 0; i < 8; i++)
        {
            if (e.Kind is not (CXCursorKind.CXCursor_UnexposedExpr or CXCursorKind.CXCursor_ParenExpr or CXCursorKind.CXCursor_CStyleCastExpr
                or CXCursorKind.CXCursor_CXXStaticCastExpr or CXCursorKind.CXCursor_CXXReinterpretCastExpr or CXCursorKind.CXCursor_CXXConstCastExpr
                or CXCursorKind.CXCursor_CXXFunctionalCastExpr))
            {
                break;
            }

            var inner = Children(e).Where(IsExpression).ToList();
            if (inner.Count != 1)
            {
                break;
            }

            e = inner[0];
        }

        return e;
    }

    /// <summary>式の値を受け取る所（括弧・キャスト・?: を飛ばした、すぐ上）と、そこへつながる子。</summary>
    private static (CXCursor? Consumer, CXCursor? Slot) Consumer(CXCursor expression, List<CXCursor> parents)
    {
        var slot = expression;
        for (var i = parents.Count - 1; i >= 0; i--)
        {
            var p = parents[i];
            if (p.Kind is CXCursorKind.CXCursor_UnexposedExpr or CXCursorKind.CXCursor_ParenExpr or CXCursorKind.CXCursor_CStyleCastExpr
                or CXCursorKind.CXCursor_CXXStaticCastExpr or CXCursorKind.CXCursor_CXXReinterpretCastExpr or CXCursorKind.CXCursor_ConditionalOperator
                or CXCursorKind.CXCursor_CXXFunctionalCastExpr)
            {
                slot = p;
                continue;
            }

            return (p, slot);
        }

        return (null, null);
    }

    /// <summary>メンバ関数の呼び出し（v.push_back(x)）の、呼び出し先のオブジェクト（v）。</summary>
    private static CXCursor? ObjectOfMemberCall(CXCursor call)
    {
        if (FirstExpression(call) is { } first && Strip(first) is { Kind: CXCursorKind.CXCursor_MemberRefExpr } member)
        {
            return FirstExpression(member);
        }

        return null;
    }

    private static bool IsCalleeReference(CXCursor cursor)
    {
        var e = Strip(cursor);
        return e.Kind == CXCursorKind.CXCursor_DeclRefExpr && e.Referenced.Kind is CXCursorKind.CXCursor_FunctionDecl or CXCursorKind.CXCursor_CXXMethod;
    }

    private static bool IsPointer(CXCursor expression) =>
        expression.Type.CanonicalType.kind is CXTypeKind.CXType_Pointer;

    private static bool IsUserFunction(CXCursor callee) =>
        callee.Kind is CXCursorKind.CXCursor_FunctionDecl or CXCursorKind.CXCursor_CXXMethod && !callee.Location.IsInSystemHeader;

    private static bool ReturnsClassPointer(CXCursor callee)
    {
        var result = callee.ResultType.CanonicalType;
        return result.kind == CXTypeKind.CXType_Pointer && result.PointeeType.CanonicalType.kind == CXTypeKind.CXType_Record;
    }

    private static bool LooksLikeAccessor(string name) =>
        name.StartsWith("Get", StringComparison.Ordinal) || name.StartsWith("get", StringComparison.Ordinal) || name.StartsWith("Find", StringComparison.Ordinal)
        || name.StartsWith("find", StringComparison.Ordinal) || name.StartsWith("operator", StringComparison.Ordinal) || name.Contains("Instance", StringComparison.Ordinal)
        || name is "data" or "begin" or "end" or "front" or "back" or "top" or "at" or "c_str" or "this";

    /// <summary>static・名前が Create で始まる・自分のクラスの生ポインタを返す（KamataEngine の Sprite::Create など）。</summary>
    private static bool LooksLikeFactory(CXCursor callee)
    {
        if (callee.Kind != CXCursorKind.CXCursor_CXXMethod || !callee.CXXMethod_IsStatic || !ClangInterop.Take(callee.Spelling).StartsWith("Create", StringComparison.Ordinal))
        {
            return false;
        }

        var pointee = callee.ResultType.CanonicalType.PointeeType.Declaration;
        return ClangInterop.Take(pointee.Usr) is { Length: > 0 } usr && usr == ClangInterop.Take(callee.SemanticParent.Usr);
    }

    private string LineText(SourceLocation? at)
    {
        var line = at is null ? null : source.GetLineText(at.FilePath, at.Line);
        return line is null ? "" : StatementText.Shorten(line.Trim(), 140);
    }

    private static void AddDistinct(List<string> list, string value)
    {
        if (!list.Contains(value))
        {
            list.Add(value);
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

    private static CXCursor? FirstExpression(CXCursor cursor)
    {
        foreach (var child in Children(cursor))
        {
            if (IsExpression(child))
            {
                return child;
            }
        }

        return null;
    }

    private static bool IsExpression(CXCursor cursor) =>
        cursor.Kind >= CXCursorKind.CXCursor_FirstExpr && cursor.Kind <= CXCursorKind.CXCursor_LastExpr;
}
