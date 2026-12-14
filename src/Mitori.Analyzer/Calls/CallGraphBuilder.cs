using System.Diagnostics;
using ClangSharp.Interop;
using Mitori.Analyzer.Clang;
using Mitori.Analyzer.Diagrams;
using Mitori.Analyzer.Indexing;
using Mitori.Analyzer.Parsing;
using Mitori.Analyzer.References;
using Mitori.Protocol.Graphs;
using Mitori.Protocol.Symbols;
using static Mitori.Localization.Text;

namespace Mitori.Analyzer.Calls;

/// <summary>
/// カーソル位置の関数を中心に、呼び出しグラフ（Graph）を組み立てる。
/// </summary>
/// <remarks>
/// 材料は追跡と同じ「参照」の一覧。呼び出し（Call）の参照には「どの関数の中で書かれたか」が付いているので、
/// それを「呼ぶ側 → 呼ばれる側」の線にする。今のファイルから読める範囲は今解析した結果（未保存の変更も入っている）、
/// それ以外はプロジェクトの索引を使う。
///
/// 仮想関数: entity->Update() の参照は Entity::Update を指すが、実行時には Player::Update などに行く。
/// FollowVirtual なら、Entity::Update から上書きした関数へ点線をつなぐ（呼ぶ側をたどるときは逆向きに、
/// Player::Update の上に Entity::Update を置き、その呼び出し元へ続ける）。
///
/// 範囲: 中心から、上（呼ぶ側）と下（呼ばれる側）にそれぞれ指定の段数まで。合計 MaxNodes まで、中心に近いものから入れる。
/// 仮想関数の行き先は、同じ段として扱う（呼び出しそのものは 1 回なので）。
/// </remarks>
internal static class CallGraphBuilder
{
    public const string RoleAttribute = "role";

    public static CallGraphResult Build(TranslationUnitCache cache, ProjectIndex project, CallGraphRequest request, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var result = new CallGraphResult();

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
            result.Scope = project.DescribeScope();

            if (FindRootFunction(translationUnit, acquired.FilePath, request.Line, request.Column, text) is not { } root)
            {
                result.Message = L("カーソル位置に関数が見つかりません。関数名の上・呼び出しの上・関数の中のどれかにカーソルを置いてください。");
                return result;
            }

            var rootUsr = ClangInterop.Take(root.Usr);
            var calls = CollectCalls(translationUnit, text, project, cancellationToken, out var functions);
            if (!functions.ContainsKey(rootUsr))
            {
                functions[rootUsr] = FunctionModel.From(root, rootUsr, root.IsDefinition, text);
            }

            VirtualDispatch? dispatch = null;
            if (request.FollowVirtual)
            {
                var classes = ClassIndex.Build(translationUnit, text, cancellationToken);
                classes.AddExternal(project.Classes);
                dispatch = new VirtualDispatch(classes);
            }

            var walker = new Walker(calls, functions, dispatch, request, rootUsr);
            walker.Run();

            result.Graph = CreateGraph(walker, functions, rootUsr);
            result.RootId = rootUsr;
            result.Truncated = walker.Truncated;
            result.HiddenTrivialCount = walker.HiddenTrivialCount;
            result.Succeeded = true;
            return result;
        }
        finally
        {
            result.ElapsedMilliseconds = stopwatch.Elapsed.TotalMilliseconds;
        }
    }

    /// <summary>
    /// 中心にする関数。関数名の上 → その関数。呼び出しの上 → 呼ばれている関数。
    /// それ以外（関数の中の、変数の上や空白）→ その位置を含む関数。
    /// </summary>
    internal static CXCursor? FindRootFunction(CXTranslationUnit translationUnit, string filePath, int line, int column, SourceTextCache text)
    {
        if (ReferenceFinder.ResolveTarget(translationUnit, filePath, line, column, text) is { } symbol
            && FunctionModel.IsFunctionKind(symbol.Kind))
        {
            return symbol;
        }

        CXCursor? best = null;
        // 2 つ目の引数を _ にすると、下の out _ がその引数を指してしまう（引数が 1 つだけ _ だと破棄にならない）。
        ClangInterop.VisitChildren(translationUnit.Cursor, (cursor, parent) =>
        {
            if (!cursor.Location.IsFromMainFile)
            {
                return CXChildVisitResult.CXChildVisit_Continue;
            }

            cursor.Extent.Start.GetFileLocation(out _, out var startLine, out _, out _);
            cursor.Extent.End.GetFileLocation(out _, out var endLine, out _, out _);
            if (line < startLine || line > endLine)
            {
                return CXChildVisitResult.CXChildVisit_Continue;
            }

            switch (cursor.Kind)
            {
                case CXCursorKind.CXCursor_Namespace:
                case CXCursorKind.CXCursor_LinkageSpec:
                case var kind when ClassIndex.IsClassKind(kind):
                    return CXChildVisitResult.CXChildVisit_Recurse;

                case var kind when FunctionModel.IsFunctionKind(kind):
                    // 関数の中のラムダ式などは見ず、外側の関数にする。
                    best = cursor;
                    return CXChildVisitResult.CXChildVisit_Break;

                default:
                    return CXChildVisitResult.CXChildVisit_Continue;
            }
        });

        return best;
    }

    /// <summary>今のファイルから読める範囲の呼び出し（今解析した結果）と、それ以外のファイルの呼び出し（索引）を合わせる。</summary>
    internal static List<SymbolReference> CollectCalls(
        CXTranslationUnit translationUnit, SourceTextCache text, ProjectIndex project, CancellationToken cancellationToken,
        out Dictionary<string, FunctionModel> functions)
    {
        var collector = ReferenceCollector.ForAllSymbols(text, _ => true, cancellationToken, onlyFunctions: true);
        collector.Run(translationUnit);

        var indexed = project.Calls;
        functions = new Dictionary<string, FunctionModel>(indexed.Functions, StringComparer.Ordinal);
        foreach (var function in collector.Functions)
        {
            // 今の解析は未保存の変更も入っているので、場所はこちらを優先する。ただし定義の場所を知っているほうを選ぶ。
            functions[function.Usr] = functions.TryGetValue(function.Usr, out var current) && current.IsDefinition && !function.IsDefinition
                ? current
                : function;
        }

        return collector.AllResults
            .Where(r => r.Kind == ReferenceKind.Call && r.ContainerUsr is not null)
            .Concat(indexed.Calls.Where(r => !collector.VisitedFiles.Contains(r.Location.FilePath)))
            .ToList();
    }

    /// <summary>中心から上下にたどって、図に出す関数と線を決める。</summary>
    private sealed class Walker
    {
        private readonly ILookup<string, SymbolReference> callsByCaller;
        private readonly ILookup<string, SymbolReference> callsByCallee;
        private readonly List<SymbolReference> trivialCalls;
        private readonly HashSet<string> trivial;
        private readonly VirtualDispatch? dispatch;
        private readonly CallGraphRequest request;
        private readonly string root;
        private readonly int limit;

        public Walker(List<SymbolReference> calls, Dictionary<string, FunctionModel> functions, VirtualDispatch? dispatch, CallGraphRequest request, string root)
        {
            // 同じ呼び出しが今の解析と索引の両方に入ることはない（ファイルで分けている）が、念のため場所で重複を除く。
            var distinct = calls
                .GroupBy(c => (c.Usr, c.ContainerUsr, c.Location.FilePath.ToLowerInvariant(), c.Location.Line, c.Location.Column))
                .Select(g => g.First())
                .Where(c => !IsLambda(c.Usr, functions) && !IsLambda(c.ContainerUsr!, functions))
                .ToList();

            // 細かい関数: 演算子と、3 行以内でほかの関数を呼ばない関数（ゲッター・セッターなど）。
            // 短くても何かを呼んでいる関数（void Fire() { Spawn(); }）は、省くと流れが途切れるので残す。
            var callers = distinct.Select(c => c.ContainerUsr!).ToHashSet(StringComparer.Ordinal);
            trivial = request.HideTrivial
                ? functions.Values
                    .Where(f => f.Usr != root && (f.IsOperator || (f.BodyLines is > 0 and <= 3 && !callers.Contains(f.Usr))))
                    .Select(f => f.Usr)
                    .ToHashSet(StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);

            trivialCalls = distinct.Where(c => trivial.Contains(c.Usr)).ToList();
            var kept = distinct.Where(c => !trivial.Contains(c.Usr)).ToList();
            callsByCaller = kept.ToLookup(c => c.ContainerUsr!, StringComparer.Ordinal);
            callsByCallee = kept.ToLookup(c => c.Usr, StringComparer.Ordinal);
            this.dispatch = dispatch;
            this.request = request;
            this.root = root;
            limit = Math.Max(1, request.MaxNodes);
        }

        /// <summary>省いた細かい関数のうち、図に出ている関数から呼ばれていたものの数。</summary>
        public int HiddenTrivialCount =>
            trivialCalls.Where(c => Roles.ContainsKey(c.ContainerUsr!)).Select(c => c.Usr).Distinct(StringComparer.Ordinal).Count();

        /// <summary>図に出す関数と、その役割（root / caller / callee）。中心に近い順。</summary>
        public Dictionary<string, string> Roles { get; } = new(StringComparer.Ordinal);

        /// <summary>線と、その呼び出しの場所（仮想関数の行き先の線は空）。</summary>
        public Dictionary<(string From, string To, EdgeKind Kind), List<SymbolReference>> Edges { get; } = new();

        /// <summary>自分自身を呼んでいる（再帰）関数。</summary>
        public HashSet<string> Recursive { get; } = new(StringComparer.Ordinal);

        /// <summary>呼び出し元・呼び出し先のうち、図に出しきれなかった数（関数ごと）。</summary>
        public Dictionary<string, int> HiddenCallers { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, int> HiddenCallees { get; } = new(StringComparer.Ordinal);

        public bool Truncated { get; private set; }

        /// <summary>
        /// 1 段ずつ、上（呼ぶ側）と下（呼ばれる側）を交互に広げる。上限に達したとき、どちらか一方だけが図を埋めないように。
        /// 同じ段では呼ぶ側を先にする。呼ぶ側はふつう数個で、「どこから呼ばれるか」は呼ばれる側の 1 つより大事なため
        /// （Update のように何十個も呼ぶ関数で、呼ばれる側が上限を使い切ってしまわないように）。
        /// </summary>
        public void Run()
        {
            Roles[root] = "root";
            var calleeSeen = new HashSet<string>(StringComparer.Ordinal) { root };
            var callerSeen = new HashSet<string>(StringComparer.Ordinal) { root };
            var calleeFrontier = request.CalleeDepth > 0 ? new List<string> { root } : new List<string>();
            var callerFrontier = request.CallerDepth > 0 ? new List<string> { root } : new List<string>();

            for (var depth = 0; calleeFrontier.Count > 0 || callerFrontier.Count > 0; depth++)
            {
                callerFrontier = ExpandCallers(callerFrontier, depth, callerSeen);
                calleeFrontier = ExpandCallees(calleeFrontier, depth, calleeSeen);
            }
        }

        private List<string> ExpandCallees(List<string> frontier, int depth, HashSet<string> seen)
        {
            var next = new List<string>();
            var current = new List<string>(frontier);
            var deeper = depth < request.CalleeDepth;

            for (var i = 0; i < current.Count; i++)
            {
                var function = current[i];

                // 仮想関数なら、上書きした関数も同じ段に足す（呼び出し 1 回の行き先の候補なので）。
                if (dispatch is not null)
                {
                    foreach (var target in dispatch.TargetsOf(function).Where(t => !trivial.Contains(t)))
                    {
                        if (TryAdd(target, "callee"))
                        {
                            AddEdge(function, target, EdgeKind.Override, Array.Empty<SymbolReference>());
                            if (seen.Add(target))
                            {
                                current.Add(target);
                            }
                        }
                    }
                }

                var groups = callsByCaller[function].GroupBy(c => c.Usr).OrderBy(g => FirstPosition(g)).ToList();
                if (!deeper)
                {
                    // これ以上たどらない関数にも、呼び出し先があることは数で示す。
                    var hidden = groups.Count(g => g.Key != function && !Roles.ContainsKey(g.Key));
                    if (hidden > 0)
                    {
                        HiddenCallees[function] = hidden;
                    }

                    continue;
                }

                foreach (var group in groups)
                {
                    if (group.Key == function)
                    {
                        Recursive.Add(function);
                        continue;
                    }

                    if (TryAdd(group.Key, "callee"))
                    {
                        AddEdge(function, group.Key, EdgeKind.Call, group);
                        if (seen.Add(group.Key))
                        {
                            next.Add(group.Key);
                        }
                    }
                    else
                    {
                        HiddenCallees[function] = HiddenCallees.GetValueOrDefault(function) + 1;
                    }
                }
            }

            return next;
        }

        private List<string> ExpandCallers(List<string> frontier, int depth, HashSet<string> seen)
        {
            var next = new List<string>();
            var current = new List<string>(frontier);
            var deeper = depth < request.CallerDepth;

            for (var i = 0; i < current.Count; i++)
            {
                var function = current[i];

                // Player::Update を直接呼ぶ所が無くても、基底の Entity::Update 経由で呼ばれる。基底の関数を上に置いて続ける。
                if (dispatch is not null)
                {
                    foreach (var source in dispatch.SourcesOf(function))
                    {
                        if (TryAdd(source, "caller"))
                        {
                            AddEdge(source, function, EdgeKind.Override, Array.Empty<SymbolReference>());
                            if (seen.Add(source))
                            {
                                current.Add(source);
                            }
                        }
                    }
                }

                var groups = callsByCallee[function].GroupBy(c => c.ContainerUsr!).OrderBy(g => FirstPosition(g)).ToList();
                if (!deeper)
                {
                    var hidden = groups.Count(g => g.Key != function && !Roles.ContainsKey(g.Key));
                    if (hidden > 0)
                    {
                        HiddenCallers[function] = hidden;
                    }

                    continue;
                }

                foreach (var group in groups)
                {
                    if (group.Key == function)
                    {
                        Recursive.Add(function);
                        continue;
                    }

                    if (TryAdd(group.Key, "caller"))
                    {
                        AddEdge(group.Key, function, EdgeKind.Call, group);
                        if (seen.Add(group.Key))
                        {
                            next.Add(group.Key);
                        }
                    }
                    else
                    {
                        HiddenCallers[function] = HiddenCallers.GetValueOrDefault(function) + 1;
                    }
                }
            }

            return next;
        }

        /// <summary>図に入れる。もう入っていれば true（線だけ足す）。上限に達していれば false。</summary>
        private bool TryAdd(string usr, string role)
        {
            if (Roles.ContainsKey(usr))
            {
                return true;
            }

            if (Roles.Count >= limit)
            {
                Truncated = true;
                return false;
            }

            Roles[usr] = role;
            return true;
        }

        private void AddEdge(string from, string to, EdgeKind kind, IEnumerable<SymbolReference> sites)
        {
            var key = (from, to, kind);
            if (!Edges.TryGetValue(key, out var list))
            {
                Edges[key] = list = new List<SymbolReference>();
            }

            list.AddRange(sites);
        }

        /// <summary>関数の中で最初に呼んでいる位置。呼び出し先を、コードに書いた順に並べるため。</summary>
        private static (string, int, int) FirstPosition(IEnumerable<SymbolReference> group)
        {
            var first = group.OrderBy(c => c.Location.FilePath, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.Location.Line)
                .ThenBy(c => c.Location.Column)
                .First();
            return (first.Location.FilePath.ToLowerInvariant(), first.Location.Line, first.Location.Column);
        }

        private static bool IsLambda(string usr, Dictionary<string, FunctionModel> functions) =>
            functions.TryGetValue(usr, out var function) && function.IsLambda;
    }

    private static Graph CreateGraph(Walker walker, Dictionary<string, FunctionModel> functions, string rootUsr)
    {
        var graph = new Graph { Kind = GraphKind.CallGraph };

        // 名前が同じ関数（オーバーロード）が図に 2 つ以上あるときだけ、引数の型で見分ける。
        string NameOf(string usr) => functions.TryGetValue(usr, out var f) ? f.Name : usr;
        var duplicated = walker.Roles.Keys.GroupBy(NameOf).Where(g => g.Count() > 1).SelectMany(g => g).ToHashSet(StringComparer.Ordinal);

        foreach (var (usr, role) in walker.Roles)
        {
            functions.TryGetValue(usr, out var function);
            var node = new GraphNode
            {
                Id = usr,
                Usr = usr,
                Label = function is null ? usr : duplicated.Contains(usr) ? function.Signature : function.Name,
                Shape = NodeShape.Box,
                Location = function?.Location,
            };
            node.Attributes[RoleAttribute] = role;
            node.Attributes["signature"] = function?.Signature ?? usr;

            var notes = new List<string>();
            if (function?.Location is { } location)
            {
                // 定義（本体）が見つからない関数は、宣言の場所を出す。ライブラリの関数や、索引がまだの .cpp にある関数。
                notes.Add($"{Path.GetFileName(location.FilePath)}:{location.Line}" + (function.IsDefinition || function.IsPure ? "" : L("（宣言）")));
            }

            if (function?.IsVirtual == true)
            {
                node.Attributes["virtual"] = "true";
                notes.Add(function.IsPure ? L("純粋仮想") : "virtual");
            }

            if (walker.Recursive.Contains(usr))
            {
                node.Attributes["recursive"] = "true";
                notes.Add(L("再帰"));
            }

            if (walker.HiddenCallers.TryGetValue(usr, out var callers))
            {
                notes.Add(F($"↑ ほか {callers} 件"));
            }

            if (walker.HiddenCallees.TryGetValue(usr, out var callees))
            {
                notes.Add(F($"↓ ほか {callees} 件"));
            }

            node.Attributes["detail"] = string.Join(Gap, notes);
            graph.Nodes.Add(node);
        }

        foreach (var ((from, to, kind), sites) in walker.Edges)
        {
            var sorted = sites
                .DistinctBy(s => (s.Location.FilePath.ToLowerInvariant(), s.Location.Line, s.Location.Column))
                .OrderBy(s => s.Location.FilePath, StringComparer.OrdinalIgnoreCase)
                .ThenBy(s => s.Location.Line)
                .ToList();

            graph.Edges.Add(new GraphEdge
            {
                SourceId = from,
                TargetId = to,
                Kind = kind,
                Label = kind == EdgeKind.Call && sorted.Count > 1 ? $"×{sorted.Count}" : null,
                Description = kind == EdgeKind.Call
                    ? DescribeCalls(NameOf(from), NameOf(to), sorted)
                    : F($"仮想関数: {NameOf(from)} の呼び出しは、実際のオブジェクトが {ClassPart(NameOf(to))}（とその派生）なら {NameOf(to)} に行く"),
                Location = sorted.FirstOrDefault()?.Location,
            });
        }

        graph.Title = F($"{((functions.TryGetValue(rootUsr, out var root) ? root.Signature : rootUsr))} の呼び出しグラフ");
        return graph;
    }

    /// <summary>"Game::Player::Update" → "Game::Player"。</summary>
    private static string ClassPart(string name)
    {
        var separator = name.LastIndexOf("::", StringComparison.Ordinal);
        return separator < 0 ? name : name[..separator];
    }

    /// <summary>呼び出しの線の説明。呼んでいる行を最大 8 行まで並べる（ダブルクリックで最初の行へ移動）。</summary>
    private static string DescribeCalls(string caller, string callee, List<SymbolReference> sites)
    {
        const int MaxLines = 8;
        var lines = sites.Take(MaxLines)
            .Select(s => F($"・{Path.GetFileName(s.Location.FilePath)}:{s.Location.Line}　{s.LineText}"));
        var more = sites.Count > MaxLines ? F($"\n…ほか {sites.Count - MaxLines} か所") : "";
        return F($"{caller} が {callee} を呼んでいる（{sites.Count} か所）\n{(string.Join("\n", lines))}{more}");
    }
}
