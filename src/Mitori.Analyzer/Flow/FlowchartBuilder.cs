using System.Diagnostics;
using ClangSharp.Interop;
using Mitori.Analyzer.Calls;
using Mitori.Analyzer.Clang;
using Mitori.Analyzer.Parsing;
using Mitori.Analyzer.References;
using Mitori.Protocol;
using Mitori.Protocol.Graphs;
using static Mitori.Localization.Text;

namespace Mitori.Analyzer.Flow;

/// <summary>
/// カーソル位置の関数のフローチャートを組み立てる。
/// </summary>
/// <remarks>
/// 構文木の文を上から順にたどり、「まだ行き先の決まっていない線の端」（Pending）を持ち回る。
/// 次の箱ができたら、待っている端をすべてそこへつなぐ。分岐では端が増え、合流は「同じ箱に複数の線が入る」ことで表す。
///
/// 箱の形: 開始・終了・return・throw = 角丸、分岐（if・ループ・switch・try）= 左右のとがった六角形、それ以外 = 四角。
/// 分岐の無い文の並びは 1 つの四角にまとめる（MergeStatements）。
/// </remarks>
internal static class FlowchartBuilder
{
    /// <summary>まとめた四角に入れる行の上限。超えたら次の四角にする（縦に長くなりすぎないように）。</summary>
    private const int MaxLinesPerBox = 8;

    private const int MaxLineLength = 70;

    public static FlowchartResult Build(TranslationUnitCache cache, FlowchartRequest request, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var result = new FlowchartResult();
        try
        {
            var acquired = cache.Acquire(request.Parse);
            if (!acquired.Succeeded)
            {
                result.Message = acquired.FailureMessage;
                return result;
            }

            var translationUnit = acquired.TranslationUnit;
            var text = new SourceTextCache(acquired.FilePath, request.Parse.UnsavedContent);
            result.ParseErrorCount = TranslationUnitParser.CountErrors(translationUnit);

            if (FindFunction(translationUnit, acquired.FilePath, request.Line, request.Column, text) is not { } function)
            {
                result.Message = F($"カーソル位置に、本体のある関数が見つかりません。関数の中にカーソルを置いてください。（宣言だけの関数は、定義のあるファイルで開いてください）");
                return result;
            }

            var body = FunctionMetricsCalculator.BodyOf(function)!.Value;
            var model = FunctionModel.From(function, ClangInterop.Take(function.Usr), isDefinition: true, text);
            var builder = new Builder(new StatementText(text), request, cancellationToken);
            var graph = builder.Run(function, body, model);
            if (builder.TooLarge)
            {
                result.Message = F($"{model.Name} は大きすぎるので描きません（箱が {request.MaxNodes} 個を超えます）。関数を分けるか、「複雑度」の一覧で中を確かめてください。");
                result.Metrics = FunctionMetricsCalculator.Measure(function, text);
                return result;
            }

            result.Graph = graph;
            result.Metrics = FunctionMetricsCalculator.Measure(function, text);
            result.NsChart = NsChartBuilder.Build(body, new StatementText(text), request.MergeStatements, cancellationToken);
            result.Succeeded = true;
            return result;
        }
        finally
        {
            result.ElapsedMilliseconds = stopwatch.Elapsed.TotalMilliseconds;
        }
    }

    /// <summary>カーソルを含む関数の定義。関数名の上（呼び出しの上）なら、その関数の定義がこのファイルから読めればそれ。</summary>
    private static CXCursor? FindFunction(CXTranslationUnit translationUnit, string filePath, int line, int column, SourceTextCache text)
    {
        // 関数の中なら、その関数（中で呼んでいる関数の上にカーソルがあっても、外側の関数を描く）。
        foreach (var function in FunctionMetricsCalculator.DefinitionsInMainFile(translationUnit))
        {
            function.Extent.Start.GetFileLocation(out _, out var startLine, out _, out _);
            function.Extent.End.GetFileLocation(out _, out var endLine, out _, out _);
            if (line >= startLine && line <= endLine)
            {
                // ラムダ式は関数の中にあるが、DefinitionsInMainFile には出てこないので、外側の関数になる。
                return function;
            }
        }

        // 宣言（ヘッダのメンバ関数の宣言など）の上なら、定義がこの翻訳単位にあればそれ。
        if (ReferenceFinder.ResolveTarget(translationUnit, filePath, line, column, text) is { } symbol
            && FunctionModel.IsFunctionKind(symbol.Kind))
        {
            var definition = symbol.Definition;
            if (!definition.IsNull && FunctionMetricsCalculator.BodyOf(definition) is not null)
            {
                return definition;
            }
        }

        return null;
    }

    /// <summary>行き先の決まっていない線の端。From の箱から、Label を付けて次の箱へつなぐ。</summary>
    private readonly record struct Pending(string From, string? Label);

    /// <summary>ループ・switch の中の break / continue の行き先を集める。</summary>
    private sealed class JumpScope
    {
        public JumpScope(bool isLoop, string? continueTarget)
        {
            IsLoop = isLoop;
            ContinueTarget = continueTarget;
        }

        public bool IsLoop { get; }
        public string? ContinueTarget { get; }
        public List<Pending> Breaks { get; } = new();
        public List<Pending> Continues { get; } = new();
    }

    private sealed class Builder
    {
        private readonly StatementText text;
        private readonly FlowchartRequest request;
        private readonly CancellationToken cancellationToken;
        private readonly Graph graph = new() { Kind = GraphKind.Flowchart };
        private readonly List<JumpScope> scopes = new();
        private readonly Dictionary<string, string> labels = new(StringComparer.Ordinal);
        private readonly List<(string From, string Label)> gotos = new();

        // まとめ中の四角（次の単純な文を足せる四角）。待っている端がこの四角だけのときに足せる。
        private GraphNode? openBox;
        private List<string>? openLines;

        public Builder(StatementText text, FlowchartRequest request, CancellationToken cancellationToken)
        {
            this.text = text;
            this.request = request;
            this.cancellationToken = cancellationToken;
        }

        public bool TooLarge { get; private set; }

        public Graph Run(CXCursor function, CXCursor body, FunctionModel model)
        {
            var parameters = Enumerable.Range(0, Math.Max(0, function.NumArguments))
                .Select(i => function.GetArgument((uint)i))
                .Select(a => StatementText.CollapseSpaces($"{ClangInterop.Take(a.Type.Spelling)} {ClangInterop.Take(a.Spelling)}".Trim()));
            var start = AddNode(NodeShape.Terminal, $"{model.Name}({string.Join(", ", parameters)})", text.LocationOf(function), "start");

            // 関数の最後の行。デバッガで止まった行がこの関数の中かを、VS 側で判断するのに使う。
            function.Extent.End.GetFileLocation(out _, out var lastLine, out _, out _);
            start.Attributes["lastLine"] = lastLine.ToString(System.Globalization.CultureInfo.InvariantCulture);
            graph.Title = F($"{model.Signature} のフローチャート");
            graph.Subject = model.Signature;

            var ends = Statement(body, new List<Pending> { new(start.Id, null) });

            // 最後まで来たら終わり（void の関数・コンストラクタなど）。全部の道が return していれば描かない。
            if (ends.Count > 0)
            {
                var end = AddNode(NodeShape.Terminal, L("終わり"), EndLocation(body), "end");
                Connect(ends, end.Id);
            }

            foreach (var (from, label) in gotos)
            {
                if (labels.TryGetValue(label, out var target))
                {
                    AddEdge(from, target, null);
                }
            }

            return graph;
        }

        // ---- 文 ----

        /// <summary>文 1 つをたどり、その後ろへ続く端を返す（return などで先へ続かなければ空）。</summary>
        private List<Pending> Statement(CXCursor statement, List<Pending> incoming)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TooLarge)
            {
                return incoming;
            }

            switch (statement.Kind)
            {
                case CXCursorKind.CXCursor_CompoundStmt:
                    foreach (var child in StatementParts.Children(statement))
                    {
                        incoming = Statement(child, incoming);
                    }

                    return incoming;

                case CXCursorKind.CXCursor_NullStmt:
                case CXCursorKind.CXCursor_DeclStmt when IsEmptyDeclaration(statement):
                    return incoming;

                case CXCursorKind.CXCursor_IfStmt:
                    return If(statement, incoming);

                case CXCursorKind.CXCursor_ForStmt:
                case CXCursorKind.CXCursor_WhileStmt:
                case CXCursorKind.CXCursor_CXXForRangeStmt:
                    return Loop(statement, incoming);

                case CXCursorKind.CXCursor_DoStmt:
                    return DoWhile(statement, incoming);

                case CXCursorKind.CXCursor_SwitchStmt:
                    return Switch(statement, incoming);

                case CXCursorKind.CXCursor_CXXTryStmt:
                    return Try(statement, incoming);

                case CXCursorKind.CXCursor_ReturnStmt:
                case CXCursorKind.CXCursor_CXXThrowExpr:
                {
                    var node = AddNode(NodeShape.Terminal, Line(statement), text.LocationOf(statement), statement.Kind == CXCursorKind.CXCursor_ReturnStmt ? "return" : "throw");
                    Connect(incoming, node.Id);
                    return new List<Pending>();
                }

                case CXCursorKind.CXCursor_BreakStmt:
                case CXCursorKind.CXCursor_ContinueStmt:
                    return Jump(statement, incoming);

                case CXCursorKind.CXCursor_GotoStmt:
                {
                    var node = AddNode(NodeShape.Box, Line(statement), text.LocationOf(statement), "goto");
                    Connect(incoming, node.Id);
                    // "goto retry;" の retry。
                    var words = (text.Of(statement) ?? "").TrimEnd(';').Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (words.Length >= 2)
                    {
                        gotos.Add((node.Id, words[1]));
                    }
                    return new List<Pending>();
                }

                case CXCursorKind.CXCursor_LabelStmt:
                {
                    var before = graph.Nodes.Count;
                    CloseBox();
                    var ends = StatementParts.Child(statement, 0) is { } sub ? Statement(sub, incoming) : incoming;
                    if (graph.Nodes.Count > before)
                    {
                        labels[ClangInterop.Take(statement.Spelling)] = graph.Nodes[before].Id;
                    }

                    return ends;
                }

                case CXCursorKind.CXCursor_UnexposedStmt when statement.NumChildren == 1 && StatementParts.Child(statement, 0) is { } inner:
                    // [[likely]] などの属性付きの文。
                    return Statement(inner, incoming);

                case CXCursorKind.CXCursor_CaseStmt:
                case CXCursorKind.CXCursor_DefaultStmt:
                    // switch の中でしか出てこないはず（Switch で扱う）。念のため中身だけたどる。
                    return StatementParts.CaseBody(statement) is { } body ? Statement(body, incoming) : incoming;

                default:
                    return Simple(statement, incoming);
            }
        }

        /// <summary>分岐の無い文。前の四角に足せるなら足し、無理なら新しい四角を作る。</summary>
        private List<Pending> Simple(CXCursor statement, List<Pending> incoming)
        {
            var line = Line(statement);

            // throw は式なので、一時オブジェクトの後片付けの式に包まれていると種類では見分けられない。書き出しで見る。
            if (line.StartsWith("throw", StringComparison.Ordinal) && (line.Length == 5 || !char.IsLetterOrDigit(line[5])))
            {
                var thrown = AddNode(NodeShape.Terminal, line, text.LocationOf(statement), "throw");
                Connect(incoming, thrown.Id);
                return new List<Pending>();
            }

            if (request.MergeStatements
                && openBox is not null && openLines is not null
                && openLines.Count < MaxLinesPerBox
                && incoming.Count == 1 && incoming[0].From == openBox.Id && incoming[0].Label is null)
            {
                openLines.Add(line);
                UpdateBox(openBox, openLines, statement);
                return incoming;
            }

            var lines = new List<string> { line };
            var node = AddNode(NodeShape.Box, line, text.LocationOf(statement), "process");
            node.Attributes["full"] = text.Of(statement) ?? line;
            Connect(incoming, node.Id);
            openBox = node;
            openLines = lines;
            return new List<Pending> { new(node.Id, null) };
        }

        private void UpdateBox(GraphNode node, List<string> lines, CXCursor added)
        {
            node.Label = string.Join("\n", lines);
            node.Attributes["full"] = node.Attributes.GetValueOrDefault("full") + "\n" + (text.Of(added) ?? lines[^1]);
        }

        private void CloseBox()
        {
            openBox = null;
            openLines = null;
        }

        private List<Pending> If(CXCursor statement, List<Pending> incoming)
        {
            var (condition, then, otherwise) = StatementParts.If(statement);
            var label = condition is { } c ? (text.Of(c) ?? "?") : Header(statement, then);
            var decision = AddNode(NodeShape.Diamond, Shorten(label) + " ?", text.LocationOf(statement), "if");
            decision.Attributes["full"] = "if (" + label + ")";
            Connect(incoming, decision.Id);

            var ends = then is { } t ? Statement(t, new List<Pending> { new(decision.Id, L("はい")) }) : new List<Pending> { new(decision.Id, L("はい")) };
            CloseBox();
            var elseEnds = otherwise is { } e ? Statement(e, new List<Pending> { new(decision.Id, L("いいえ")) }) : new List<Pending> { new(decision.Id, L("いいえ")) };
            CloseBox();
            return ends.Concat(elseEnds).ToList();
        }

        /// <summary>for・while・範囲 for。条件の六角形から「くり返す」で本体へ、本体の終わりから六角形へ戻る。</summary>
        private List<Pending> Loop(CXCursor statement, List<Pending> incoming)
        {
            var body = StatementParts.Body(statement);
            var header = Header(statement, body);
            var decision = AddNode(NodeShape.Diamond, Shorten(header), text.LocationOf(statement), "loop");
            decision.Attributes["full"] = header;
            Connect(incoming, decision.Id);

            var scope = new JumpScope(isLoop: true, continueTarget: decision.Id);
            scopes.Add(scope);
            var ends = body is { } b ? Statement(b, new List<Pending> { new(decision.Id, L("くり返す")) }) : new List<Pending> { new(decision.Id, L("くり返す")) };
            scopes.RemoveAt(scopes.Count - 1);
            CloseBox();

            Connect(ends.Concat(scope.Continues).ToList(), decision.Id);
            return new List<Pending> { new(decision.Id, L("終わり")) }.Concat(scope.Breaks).ToList();
        }

        /// <summary>do-while。本体を先に通り、最後の条件の六角形から本体の始めへ戻る。</summary>
        private List<Pending> DoWhile(CXCursor statement, List<Pending> incoming)
        {
            var body = StatementParts.Body(statement);
            var condition = StatementParts.Child(statement, 1);
            var label = "while (" + (condition is { } c ? text.Of(c) : "?") + ")";

            var scope = new JumpScope(isLoop: true, continueTarget: null);
            scopes.Add(scope);
            CloseBox();
            var first = graph.Nodes.Count;
            var ends = body is { } b ? Statement(b, incoming) : incoming;
            scopes.RemoveAt(scopes.Count - 1);
            CloseBox();

            var decision = AddNode(NodeShape.Diamond, Shorten(label), condition is { } at ? text.LocationOf(at) : text.LocationOf(statement), "loop");
            decision.Attributes["full"] = "do { … } " + label;
            Connect(ends.Concat(scope.Continues).ToList(), decision.Id);
            if (graph.Nodes.Count - 1 > first)
            {
                AddEdge(decision.Id, graph.Nodes[first].Id, L("くり返す"));
            }

            return new List<Pending> { new(decision.Id, L("終わり")) }.Concat(scope.Breaks).ToList();
        }

        /// <summary>
        /// switch。六角形から case ごとに線を出す。case の中身は書いた順につなぐので、break を書かなければ次の case へ流れる（fallthrough）。
        /// </summary>
        private List<Pending> Switch(CXCursor statement, List<Pending> incoming)
        {
            var body = StatementParts.Body(statement);
            var header = Header(statement, body);
            var decision = AddNode(NodeShape.Diamond, Shorten(header), text.LocationOf(statement), "switch");
            decision.Attributes["full"] = header;
            Connect(incoming, decision.Id);

            var scope = new JumpScope(isLoop: false, continueTarget: null);
            scopes.Add(scope);
            var flowing = new List<Pending>();
            var hasDefault = false;
            var statements = body is { } b && b.Kind == CXCursorKind.CXCursor_CompoundStmt ? StatementParts.Children(b).ToList() : body is { } single ? new List<CXCursor> { single } : new();
            foreach (var child in statements)
            {
                if (child.Kind is CXCursorKind.CXCursor_CaseStmt or CXCursorKind.CXCursor_DefaultStmt)
                {
                    // case 1: case 2: f(); は、case の中に case が入れ子になっている。ラベルをまとめて 1 本の線にする。
                    var names = new List<string>();
                    var current = child;
                    while (current.Kind is CXCursorKind.CXCursor_CaseStmt or CXCursorKind.CXCursor_DefaultStmt)
                    {
                        if (current.Kind == CXCursorKind.CXCursor_DefaultStmt)
                        {
                            names.Add("default");
                            hasDefault = true;
                        }
                        else
                        {
                            names.Add(StatementParts.Child(current, 0) is { } value ? Shorten(text.Of(value) ?? "case") : "case");
                        }

                        if (StatementParts.CaseBody(current) is not { } inner)
                        {
                            break;
                        }

                        current = inner;
                    }

                    CloseBox();
                    var entry = flowing.Append(new Pending(decision.Id, string.Join(", ", names))).ToList();
                    flowing = current.Kind is CXCursorKind.CXCursor_CaseStmt or CXCursorKind.CXCursor_DefaultStmt ? entry : Statement(current, entry);
                }
                else
                {
                    flowing = Statement(child, flowing);
                }
            }

            scopes.RemoveAt(scopes.Count - 1);
            CloseBox();
            var ends = flowing.Concat(scope.Breaks).ToList();
            if (!hasDefault)
            {
                ends.Add(new Pending(decision.Id, L("どれでもない")));
            }

            return ends;
        }

        /// <summary>try。六角形から「通常」で try の中へ、「catch (…)」で各 catch へ。どこで例外が出るかは描かない。</summary>
        private List<Pending> Try(CXCursor statement, List<Pending> incoming)
        {
            var decision = AddNode(NodeShape.Diamond, "try", text.LocationOf(statement), "try");
            Connect(incoming, decision.Id);
            var ends = new List<Pending>();
            foreach (var child in StatementParts.Children(statement))
            {
                CloseBox();
                if (child.Kind == CXCursorKind.CXCursor_CXXCatchStmt)
                {
                    var handler = StatementParts.Children(child).LastOrDefault();
                    var label = Shorten(Header(child, handler.IsNull ? null : handler));
                    ends.AddRange(handler.IsNull ? new List<Pending> { new(decision.Id, label) } : Statement(handler, new List<Pending> { new(decision.Id, label) }));
                }
                else
                {
                    ends.AddRange(Statement(child, new List<Pending> { new(decision.Id, L("通常")) }));
                }
            }

            CloseBox();
            return ends;
        }

        private List<Pending> Jump(CXCursor statement, List<Pending> incoming)
        {
            var isBreak = statement.Kind == CXCursorKind.CXCursor_BreakStmt;
            var scope = isBreak ? scopes.LastOrDefault() : scopes.LastOrDefault(s => s.IsLoop);
            if (scope is null)
            {
                return Simple(statement, incoming);
            }

            // break / continue は箱にせず、線の行き先で表す（線に名前を付けて、どこで抜けたか分かるようにする）。
            var marked = incoming.Select(p => new Pending(p.From, p.Label is null ? (isBreak ? "break" : "continue") : F($"{p.Label}・{((isBreak ? "break" : "continue"))}"))).ToList();
            if (isBreak)
            {
                scope.Breaks.AddRange(marked);
            }
            else if (scope.ContinueTarget is { } target)
            {
                Connect(marked, target);
            }
            else
            {
                scope.Continues.AddRange(marked);
            }

            CloseBox();
            return new List<Pending>();
        }

        // ---- 箱と線 ----

        private GraphNode AddNode(NodeShape shape, string label, SourceLocation? location, string role)
        {
            if (shape != NodeShape.Box || !request.MergeStatements)
            {
                CloseBox();
            }

            var node = new GraphNode
            {
                Id = "n" + graph.Nodes.Count,
                Label = label,
                Shape = shape,
                Location = location,
            };
            node.Attributes["role"] = role;
            graph.Nodes.Add(node);
            if (graph.Nodes.Count > request.MaxNodes)
            {
                TooLarge = true;
            }

            return node;
        }

        private void Connect(List<Pending> pending, string target)
        {
            foreach (var p in pending)
            {
                AddEdge(p.From, target, p.Label);
            }
        }

        private void AddEdge(string from, string to, string? label)
        {
            graph.Edges.Add(new GraphEdge { SourceId = from, TargetId = to, Kind = EdgeKind.Flow, Label = label });
        }

        // ---- 文字列 ----

        /// <summary>文 1 行。宣言文だけ末尾の ; が範囲に入るので、そろえるために全部外す。</summary>
        private string Line(CXCursor statement) => Shorten((text.Of(statement) ?? ClangInterop.Take(statement.KindSpelling)).TrimEnd(';', ' '));

        private static string Shorten(string value) => StatementText.Shorten(value, MaxLineLength);

        /// <summary>"for (int i = 0; i &lt; n; ++i)" のように、文の始めから本体の手前まで。本体の { は含めない。</summary>
        private string Header(CXCursor statement, CXCursor? body)
        {
            var header = body is { } b ? text.Between(statement.Extent.Start, b.Extent.Start) : text.Of(statement);
            return StatementText.CollapseSpaces((header ?? ClangInterop.Take(statement.KindSpelling)).TrimEnd('{', ' '));
        }

        private SourceLocation? EndLocation(CXCursor body)
        {
            var location = ClangInterop.ToLocation(body.Extent.End, text.Source);
            if (location is not null)
            {
                location.Column = Math.Max(1, location.Column - 1);
            }

            return location;
        }

        /// <summary>using 宣言・型の宣言だけの文（処理ではない）。</summary>
        private static bool IsEmptyDeclaration(CXCursor statement)
        {
            // 宣言文の Stmt としての子は初期化の式なので、宣言そのものは libclang の子でたどる。
            var declarations = new List<CXCursorKind>();
            ClangInterop.VisitChildren(statement, (child, parent) =>
            {
                declarations.Add(child.Kind);
                return CXChildVisitResult.CXChildVisit_Continue;
            });

            return declarations.Count > 0 && declarations.All(kind => kind is
                CXCursorKind.CXCursor_TypedefDecl or
                CXCursorKind.CXCursor_TypeAliasDecl or
                CXCursorKind.CXCursor_UsingDeclaration or
                CXCursorKind.CXCursor_UsingDirective or
                CXCursorKind.CXCursor_StaticAssert or
                CXCursorKind.CXCursor_StructDecl or
                CXCursorKind.CXCursor_ClassDecl or
                CXCursorKind.CXCursor_EnumDecl);
        }
    }
}
