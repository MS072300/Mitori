using System.Diagnostics;
using Mitori.Analyzer.Indexing;
using Mitori.Analyzer.Parsing;
using Mitori.Protocol;
using Mitori.Protocol.Graphs;
using static Mitori.Localization.Text;

namespace Mitori.Analyzer.Includes;

/// <summary>
/// 今のファイルの #include グラフ。下に「#include している先」、上に「このファイルを #include している元」。
/// </summary>
/// <remarks>
/// 下は今の解析（未保存の変更も入る）、上はプロジェクトの索引（ほかの .cpp がこのヘッダを読んでいるか）から作る。
/// システムヘッダ（&lt;vector&gt; や &lt;Windows.h&gt;）は葉として出すだけで、その中はたどらない。
/// 箱には「直接 #include している数」と、ヘッダなら「何個の .cpp が読んでいるか」を出す（変えたときに作り直しになる .cpp の数）。
/// </remarks>
internal static class IncludeGraphBuilder
{
    public static IncludeGraphResult Build(TranslationUnitCache cache, ProjectIndex project, IncludeGraphRequest request, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var result = new IncludeGraphResult();
        try
        {
            var acquired = cache.Acquire(request.Parse);
            if (!acquired.Succeeded)
            {
                result.Message = acquired.FailureMessage;
                return result;
            }

            var translationUnit = acquired.TranslationUnit;
            result.ParseErrorCount = TranslationUnitParser.CountErrors(translationUnit);
            result.Scope = project.DescribeScope();

            var root = Clang.ClangInterop.NormalizePath(acquired.FilePath);
            var live = IncludeScanner.Scan(translationUnit);
            (result.TotalFiles, result.UserFiles) = IncludeScanner.CountFiles(translationUnit, live);
            cancellationToken.ThrowIfCancellationRequested();

            // 今のファイルから読めるファイルの #include は今の解析を、それ以外は索引を使う。
            var liveFiles = new HashSet<string>(live.Select(e => e.From), StringComparer.OrdinalIgnoreCase) { root };
            var edges = live
                .Concat(project.Includes.Where(e => !liveFiles.Contains(e.From)))
                .Where(e => request.ShowSystemHeaders || !e.ToSystem)
                .Distinct()
                .ToList();

            var walker = new Walker(edges, root, request);
            walker.Run();
            result.Truncated = walker.Truncated;
            result.Graph = CreateGraph(walker, edges, root);
            result.Succeeded = true;
            return result;
        }
        finally
        {
            result.ElapsedMilliseconds = stopwatch.Elapsed.TotalMilliseconds;
        }
    }

    private sealed class Walker
    {
        private readonly ILookup<string, IncludeEdge> outgoing;
        private readonly ILookup<string, IncludeEdge> incoming;
        private readonly string root;
        private readonly IncludeGraphRequest request;

        public Walker(List<IncludeEdge> edges, string root, IncludeGraphRequest request)
        {
            outgoing = edges.ToLookup(e => e.From, StringComparer.OrdinalIgnoreCase);
            incoming = edges.ToLookup(e => e.To, StringComparer.OrdinalIgnoreCase);
            this.root = root;
            this.request = request;
        }

        /// <summary>出すファイルと、その役割（root / down / up）。</summary>
        public Dictionary<string, string> Roles { get; } = new(StringComparer.OrdinalIgnoreCase);

        public HashSet<IncludeEdge> Edges { get; } = new();

        public HashSet<string> System { get; } = new(StringComparer.OrdinalIgnoreCase);

        public bool Truncated { get; private set; }

        public void Run()
        {
            Roles[root] = "root";
            var down = new List<string> { root };
            var up = new List<string> { root };

            // 1 段ずつ、上（#include している元）を先に入れる。下はシステムヘッダで数がふくらみやすいため。
            for (var depth = 0; depth < Math.Max(request.DownDepth, request.UpDepth); depth++)
            {
                if (depth < request.UpDepth)
                {
                    up = Expand(up, f => incoming[f], e => e.From, "up");
                }

                if (depth < request.DownDepth)
                {
                    down = Expand(down, f => outgoing[f], e => e.To, "down");
                }
            }

            // 出したファイルどうしの #include は、たどった順に関係なく全部描く（A.h も B.h も C.h を読む、など）。
            foreach (var file in Roles.Keys.Where(f => !System.Contains(f)))
            {
                foreach (var edge in outgoing[file].Where(e => Roles.ContainsKey(e.To)))
                {
                    Edges.Add(edge);
                }
            }
        }

        private List<string> Expand(List<string> frontier, Func<string, IEnumerable<IncludeEdge>> next, Func<IncludeEdge, string> other, string role)
        {
            var added = new List<string>();
            foreach (var file in frontier)
            {
                // システムヘッダの中はたどらない。
                if (System.Contains(file))
                {
                    continue;
                }

                foreach (var edge in next(file).OrderBy(e => e.ToSystem).ThenBy(e => e.Line))
                {
                    var target = other(edge);
                    if (Roles.ContainsKey(target))
                    {
                        continue;
                    }

                    if (Roles.Count >= request.MaxNodes)
                    {
                        Truncated = true;
                        return added;
                    }

                    Roles[target] = role;
                    if (edge.ToSystem && role == "down")
                    {
                        System.Add(target);
                    }

                    added.Add(target);
                }
            }

            return added;
        }
    }

    private static Graph CreateGraph(Walker walker, List<IncludeEdge> edges, string root)
    {
        var graph = new Graph
        {
            Kind = GraphKind.IncludeGraph,
            Title = F($"{Path.GetFileName(root)} の #include グラフ"),
        };

        var outgoing = edges.ToLookup(e => e.From, StringComparer.OrdinalIgnoreCase);
        var incoming = edges.Where(e => !e.ToSystem).ToLookup(e => e.To, StringComparer.OrdinalIgnoreCase);

        // 同じ名前のファイル（別のフォルダの Math.h など）が 2 つ以上あるときだけ、フォルダ名を付けて見分ける。
        var duplicated = walker.Roles.Keys.GroupBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1).SelectMany(g => g).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var (file, role) in walker.Roles)
        {
            var isSystem = walker.System.Contains(file);
            var name = Path.GetFileName(file);
            var node = new GraphNode
            {
                Id = file,
                Label = duplicated.Contains(file) ? $"{Path.GetFileName(Path.GetDirectoryName(file))}/{name}" : name,
                Shape = isSystem ? NodeShape.Ellipse : NodeShape.Box,
                Location = isSystem ? null : new SourceLocation { FilePath = file, Line = 1, Column = 1 },
            };
            node.Attributes["role"] = role;
            node.Attributes["signature"] = file;
            if (isSystem)
            {
                node.Attributes["system"] = "true";
            }
            else
            {
                var notes = new List<string>();
                var direct = outgoing[file].Select(e => e.To).Distinct(StringComparer.OrdinalIgnoreCase).Count();
                if (direct > 0)
                {
                    notes.Add(F($"#include {direct} 個"));
                }

                if (!IsSource(file))
                {
                    var sources = SourcesReading(file, incoming);
                    if (sources > 0)
                    {
                        notes.Add(F($".cpp {sources} 個が読む"));
                    }
                }

                node.Attributes["detail"] = string.Join("　", notes);
            }

            graph.Nodes.Add(node);
        }

        foreach (var edge in walker.Edges)
        {
            graph.Edges.Add(new GraphEdge
            {
                SourceId = edge.From,
                TargetId = edge.To,
                Kind = EdgeKind.Include,
                Description = F($"{Path.GetFileName(edge.From)} の {edge.Line} 行目: #include {(edge.ToSystem ? "<" + edge.Spelling + ">" : "\"" + edge.Spelling + "\"")}"),
                Location = new SourceLocation { FilePath = edge.From, Line = edge.Line, Column = 1 },
            });
        }

        return graph;
    }

    private static bool IsSource(string file) =>
        Path.GetExtension(file).ToLowerInvariant() is ".cpp" or ".cc" or ".cxx" or ".c";

    /// <summary>このヘッダを（間接的にでも）読んでいる .cpp の数。ヘッダを変えると、これだけの .cpp がコンパイルし直しになる。</summary>
    private static int SourcesReading(string header, ILookup<string, IncludeEdge> incoming)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { header };
        var queue = new Queue<string>();
        queue.Enqueue(header);
        var sources = 0;
        while (queue.Count > 0)
        {
            foreach (var edge in incoming[queue.Dequeue()])
            {
                if (seen.Add(edge.From))
                {
                    if (IsSource(edge.From))
                    {
                        sources++;
                    }

                    queue.Enqueue(edge.From);
                }
            }
        }

        return sources;
    }
}
