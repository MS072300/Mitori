using System.Diagnostics;
using Mitori.Analyzer.Indexing;
using Mitori.Protocol.Graphs;
using Mitori.Protocol.Symbols;

namespace Mitori.Analyzer.Calls;

/// <summary>
/// 構造図（ストラクチャチャート）。main（WinMain）から、呼ぶ関数を上から下へ、段ごとに書いてある順でたどる。
/// 呼び出しグラフ（カーソル位置の関数が中心）と違い、プログラム全体を「機能の分け方」として 1 枚で見るためのもの。
/// </summary>
/// <remarks>
/// 線の名前は、その関数の中で何番目に呼ぶか。ループの中なら ↻、if などの中なら ◇ を付ける（構造図の書き方に合わせる）。
/// 同じ関数を何か所から呼んでいても箱は 1 つ（共通の部品）。自分を呼び出した関数へ戻る線（再帰）は描かない。
/// </remarks>
internal static class StructureChartBuilder
{
    private static readonly string[] EntryPoints = { "wWinMain", "WinMain", "_tWinMain", "main", "wmain" };

    public static StructureChartResult Build(ProjectIndex project, StructureChartRequest request, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var result = new StructureChartResult();
        try
        {
            if (project.GetStatus().TotalFiles == 0)
            {
                result.Message = "索引がまだありません。索引ができてから押してください。";
                return result;
            }

            var data = project.Calls;
            var functions = data.Functions;
            var calls = data.Calls
                .GroupBy(c => (c.Usr, c.ContainerUsr, c.Location.FilePath.ToLowerInvariant(), c.Location.Line, c.Location.Column))
                .Select(g => g.First())
                .Where(c => !(functions.TryGetValue(c.Usr, out var f) && f.IsLambda) && !(functions.TryGetValue(c.ContainerUsr!, out var g) && g.IsLambda))
                .ToList();
            var byCaller = calls.ToLookup(c => c.ContainerUsr!, StringComparer.Ordinal);

            var root = FindRoot(functions.Values, byCaller, request.RootName);
            if (root is null)
            {
                result.Message = request.RootName.Length > 0
                    ? $"{request.RootName} が索引に見つかりません（中で関数を呼んでいる、本体のある関数の名前を「クラス::関数」の形で）。"
                    : "WinMain・main が索引に見つかりません。索引ができているか、main のある .cpp がソリューションに入っているか確かめてください。";
                return result;
            }

            var trivial = request.HideTrivial ? SequenceDiagramBuilder.TrivialFunctions(calls, functions, root.Usr) : new HashSet<string>(StringComparer.Ordinal);
            var contexts = SequenceDiagramBuilder.CallContexts(project);
            var graph = new Graph { Kind = GraphKind.CallGraph, Title = root.Name + " からの構造図" };
            var nodes = new Dictionary<string, GraphNode>(StringComparer.Ordinal);
            var depthOf = new Dictionary<string, int>(StringComparer.Ordinal);
            var edges = new HashSet<(string, string)>();

            GraphNode AddNode(FunctionModel function, int depth)
            {
                var node = new GraphNode { Id = function.Usr, Label = function.Name, Shape = NodeShape.Box, Location = function.Location, Usr = function.Usr };
                node.Attributes[CallGraphBuilder.RoleAttribute] = depth == 0 ? "root" : "callee";
                nodes[function.Usr] = node;
                depthOf[function.Usr] = depth;
                graph.Nodes.Add(node);
                return node;
            }

            AddNode(root, 0);
            var level = new List<string> { root.Usr };
            for (var depth = 0; depth < request.Depth && level.Count > 0; depth++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var next = new List<string>();
                foreach (var caller in level)
                {
                    var order = 0;
                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var call in byCaller[caller].OrderBy(c => c.Location.FilePath, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.Location.Line).ThenBy(c => c.Location.Column))
                    {
                        if (trivial.Contains(call.Usr))
                        {
                            result.HiddenTrivialCount++;
                            continue;
                        }

                        if (call.Usr == caller || !functions.TryGetValue(call.Usr, out var callee) || !seen.Add(call.Usr))
                        {
                            continue;
                        }

                        order++;
                        if (!nodes.ContainsKey(call.Usr))
                        {
                            if (nodes.Count >= request.MaxNodes)
                            {
                                result.Truncated = true;
                                continue;
                            }

                            AddNode(callee, depth + 1);
                            next.Add(call.Usr);
                        }
                        else if (depthOf[call.Usr] <= depth && IsAncestor(call.Usr, caller, graph))
                        {
                            // 呼び出し元へ戻る線（再帰）は描かない。
                            continue;
                        }

                        if (edges.Add((caller, call.Usr)))
                        {
                            contexts.TryGetValue((caller, call.Usr, call.Location.FilePath.ToLowerInvariant(), call.Location.Line), out var context);
                            graph.Edges.Add(new GraphEdge
                            {
                                SourceId = caller,
                                TargetId = call.Usr,
                                Kind = EdgeKind.Call,
                                Label = order + (context.InLoop ? " ↻" : "") + (context.Conditional ? " ◇" : ""),
                                Description = $"{functions[caller].Name} の中で {order} 番目に呼ぶ"
                                    + (context.InLoop ? "（ループの中）" : "") + (context.Conditional ? "（if などの中）" : "")
                                    + "\n" + call.LineText,
                                Location = call.Location,
                            });
                        }
                    }
                }

                level = next;
            }

            // 最後の段で、さらに中で関数を呼んでいる関数には「↓ さらに n 個」を付ける。
            foreach (var usr in level)
            {
                var more = byCaller[usr].Select(c => c.Usr).Where(u => u != usr && !trivial.Contains(u) && functions.ContainsKey(u)).Distinct().Count();
                if (more > 0)
                {
                    nodes[usr].Label += $"\n↓ さらに {more} 個";
                }
            }

            result.Graph = graph;
            result.RootId = root.Usr;
            result.Succeeded = true;
            return result;
        }
        finally
        {
            result.ElapsedMilliseconds = stopwatch.Elapsed.TotalMilliseconds;
        }
    }

    private static FunctionModel? FindRoot(IEnumerable<FunctionModel> functions, ILookup<string, SymbolReference> byCaller, string rootName)
    {
        var candidates = functions.Where(f => f.IsDefinition && byCaller.Contains(f.Usr)).ToList();
        if (rootName.Length > 0)
        {
            return candidates.FirstOrDefault(f => f.Name == rootName)
                ?? candidates.FirstOrDefault(f => f.Name.EndsWith("::" + rootName, StringComparison.Ordinal));
        }

        foreach (var name in EntryPoints)
        {
            if (candidates.FirstOrDefault(f => f.Name == name) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>target が from の上（from に至る線の元）にあるか。</summary>
    private static bool IsAncestor(string target, string from, Graph graph)
    {
        var parents = graph.Edges.ToLookup(e => e.TargetId, e => e.SourceId, StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>();
        pending.Push(from);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (current == target)
            {
                return true;
            }

            if (visited.Add(current))
            {
                foreach (var parent in parents[current])
                {
                    pending.Push(parent);
                }
            }
        }

        return false;
    }
}
