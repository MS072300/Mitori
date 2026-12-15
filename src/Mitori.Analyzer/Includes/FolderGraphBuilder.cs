using System.Diagnostics;
using Mitori.Analyzer.Indexing;
using Mitori.Protocol.Graphs;
using static Mitori.Localization.Text;

namespace Mitori.Analyzer.Includes;

/// <summary>
/// フォルダ単位の依存図。索引の #include を、ファイルのあるフォルダ（.sln のフォルダから数えて Depth 段目まで）ごとにまとめる。
/// 線の数字は、そのフォルダからそのフォルダへの #include の行の数。
/// 互いに #include し合っているフォルダ（Engine が Game を、Game が Engine を）は橙の枠にして、Cycles に出す。
/// エンジンとゲームのように「下の層が上の層を知らない」はずの分け方が崩れていないかを見るためのもの。
/// </summary>
/// <remarks>
/// ヘッダとソースを include と src に分けたフォルダ（Engine/include/3d と Engine/src/3d）は、同じまとまり（Engine/3d）にする。
/// 分けたままだと、まとまりがすべて 2 つずつ出て、いちばん太い線が「.cpp が自分のヘッダを読む」（src/3d → include/3d）になり、
/// 見たい層の関係（3d → math）が埋もれるため。同じフォルダに include と src の両方があるときだけまとめる
/// （src しか無いなら、src はふつうのフォルダとして残す。無いフォルダ名を出さないため）。
/// </remarks>
internal static class FolderGraphBuilder
{
    private static readonly HashSet<string> HeaderFolders = new(StringComparer.OrdinalIgnoreCase) { "include", "includes", "inc" };
    private static readonly HashSet<string> SourceFolders = new(StringComparer.OrdinalIgnoreCase) { "src", "source", "sources" };

    private static string RootFolder => L("（直下）");

    public static FolderGraphResult Build(ProjectIndex project, FolderGraphRequest request, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var result = new FolderGraphResult();
        try
        {
            if (project.GetStatus().TotalFiles == 0)
            {
                result.Message = L("索引がまだありません。索引ができてから押してください。");
                return result;
            }

            var solution = request.SolutionFile.Length > 0 ? request.SolutionFile : project.SolutionPath ?? "";
            var root = solution.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(Path.GetFullPath(solution)) : solution;
            if (string.IsNullOrEmpty(root))
            {
                result.Message = L("ソリューションのフォルダが分かりません。");
                return result;
            }

            var depth = Math.Max(1, request.Depth);
            var files = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            var counts = new Dictionary<(string From, string To), int>();
            var examples = new Dictionary<(string From, string To), List<string>>();
            var seen = new HashSet<(string, string, int)>();
            var split = new SplitFolders(root);

            foreach (var include in project.Includes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (include.ToSystem || !seen.Add((include.From.ToLowerInvariant(), include.To.ToLowerInvariant(), include.Line)))
                {
                    continue;
                }

                var from = FolderOf(root, include.From, depth, request.ShowOutside, split);
                var to = FolderOf(root, include.To, depth, request.ShowOutside, split);
                if (from is null || to is null)
                {
                    continue;
                }

                Add(files, from, include.From);
                Add(files, to, include.To);
                if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var key = (from, to);
                counts[key] = counts.TryGetValue(key, out var count) ? count + 1 : 1;
                if (!examples.TryGetValue(key, out var list))
                {
                    examples[key] = list = new List<string>();
                }

                if (list.Count < 6)
                {
                    list.Add($"{Path.GetFileName(include.From)}:{include.Line} → {Path.GetFileName(include.To)}");
                }
            }

            if (files.Count == 0)
            {
                result.Message = L("#include が索引にありません。索引ができてから押してください。");
                return result;
            }

            var inCycle = FindCycles(files.Keys, counts.Keys);
            var graph = new Graph { Kind = GraphKind.IncludeGraph, Title = F($"{Path.GetFileName(root)} のフォルダの依存") };
            foreach (var (folder, members) in files.OrderBy(f => f.Key, StringComparer.OrdinalIgnoreCase))
            {
                var node = new GraphNode
                {
                    Id = folder,
                    Label = F($"{folder}\n{members.Count} ファイル"),
                    Shape = NodeShape.Box,
                };
                node.Attributes["role"] = "folder";
                node.Attributes["detail"] = string.Join("\n", members.Select(Path.GetFileName).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).Take(30))
                    + (members.Count > 30 ? F($"\n…ほか {members.Count - 30} 個") : "");
                if (inCycle.Contains(folder))
                {
                    node.Attributes["change"] = "changed";
                }

                graph.Nodes.Add(node);
            }

            foreach (var ((from, to), count) in counts.OrderByDescending(c => c.Value))
            {
                var mutual = counts.ContainsKey((to, from));
                graph.Edges.Add(new GraphEdge
                {
                    SourceId = from,
                    TargetId = to,
                    Kind = EdgeKind.Include,
                    Label = count + (mutual ? " ⇄" : ""),
                    Description = F($"{from} → {to}: #include {count} 行{((mutual ? L("（逆向きもある）") : ""))}\n{(string.Join("\n", examples[(from, to)]))}{((count > examples[(from, to)].Count ? F($"\n…ほか {count - examples[(from, to)].Count} 行") : ""))}"),
                });

                if (mutual && string.Compare(from, to, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    result.Cycles.Add(F($"{from} ⇄ {to}（{from} → {to} が {count} 行、{to} → {from} が {counts[(to, from)]} 行）"));
                }
            }

            foreach (var group in LargerCycles(files.Keys, counts.Keys))
            {
                result.Cycles.Add(F($"{(string.Join(" → ", group))} → {group[0]}（ぐるっと回って戻る）"));
            }

            result.Graph = graph;
            result.Message = result.Cycles.Count == 0
                ? F($"フォルダ {graph.Nodes.Count} 個・線 {graph.Edges.Count} 本。互いに #include し合うフォルダはありません。")
                : F($"フォルダ {graph.Nodes.Count} 個・線 {graph.Edges.Count} 本。互いに #include し合うフォルダが {result.Cycles.Count} 組あります（橙の枠）。");
            if (split.Merged.Count > 0)
            {
                result.Message += F($" {(string.Join(L("・"), split.Merged.OrderBy(m => m, StringComparer.OrdinalIgnoreCase)))} の include と src は、同じ名前のフォルダを 1 つにまとめています。");
            }
            result.Succeeded = true;
            return result;
        }
        finally
        {
            result.ElapsedMilliseconds = stopwatch.Elapsed.TotalMilliseconds;
        }
    }

    private static void Add(Dictionary<string, HashSet<string>> files, string folder, string path)
    {
        if (!files.TryGetValue(folder, out var set))
        {
            files[folder] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        set.Add(path);
    }

    /// <summary>ファイルのフォルダ（.sln のフォルダから数えて depth 段目まで）。外なら "外: …"（出さないなら null）。</summary>
    private static string? FolderOf(string root, string path, int depth, bool showOutside, SplitFolders split)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (directory is null)
        {
            return null;
        }

        var relative = Path.GetRelativePath(root, directory);
        if (relative == ".")
        {
            return RootFolder;
        }

        var parts = relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        if (parts[0] == "..")
        {
            if (!showOutside)
            {
                return null;
            }

            var outside = parts.SkipWhile(p => p == "..").Take(depth).ToList();
            return F($"外: {((outside.Count == 0 ? L("（上のフォルダ）") : string.Join("/", outside)))}");
        }

        parts = split.Merge(parts);
        return parts.Length == 0 ? RootFolder : string.Join("/", parts.Take(depth));
    }

    /// <summary>include と src に分けたフォルダを見つけて、その段を外す。</summary>
    private sealed class SplitFolders
    {
        private readonly string root;
        private readonly Dictionary<string, bool> hasBoth = new(StringComparer.OrdinalIgnoreCase);

        public SplitFolders(string root) => this.root = root;

        /// <summary>include と src をまとめたフォルダ（Engine。.sln のフォルダそのものなら「（直下）」）。</summary>
        public HashSet<string> Merged { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>["Engine", "include", "3d"] → ["Engine", "3d"]（Engine に include と src の両方があるとき）。</summary>
        public string[] Merge(string[] parts)
        {
            for (var i = 0; i < parts.Length; i++)
            {
                if (!HeaderFolders.Contains(parts[i]) && !SourceFolders.Contains(parts[i]))
                {
                    continue;
                }

                var parent = string.Join("/", parts.Take(i));
                if (!hasBoth.TryGetValue(parent, out var both))
                {
                    hasBoth[parent] = both = HasBoth(i == 0 ? root : Path.Combine(root, Path.Combine(parts.Take(i).ToArray())));
                }

                if (both)
                {
                    Merged.Add(parent.Length == 0 ? RootFolder : parent);
                    return parts.Take(i).Concat(parts.Skip(i + 1)).ToArray();
                }
            }

            return parts;
        }

        private static bool HasBoth(string directory)
        {
            try
            {
                var names = Directory.EnumerateDirectories(directory).Select(Path.GetFileName).ToList();
                return names.Any(n => n is not null && HeaderFolders.Contains(n)) && names.Any(n => n is not null && SourceFolders.Contains(n));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    /// <summary>強連結成分（互いに行き来できるフォルダのまとまり）に入っているフォルダ。</summary>
    private static HashSet<string> FindCycles(IEnumerable<string> folders, IEnumerable<(string From, string To)> edges)
    {
        var members = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var component in Components(folders, edges).Where(c => c.Count > 1))
        {
            members.UnionWith(component);
        }

        return members;
    }

    /// <summary>3 つ以上のフォルダが輪になっているまとまり（2 つの ⇄ は別に出すので除く）。</summary>
    private static IEnumerable<List<string>> LargerCycles(IEnumerable<string> folders, IEnumerable<(string From, string To)> edges) =>
        Components(folders, edges).Where(c => c.Count > 2);

    /// <summary>Tarjan の方法で強連結成分を求める。</summary>
    private static List<List<string>> Components(IEnumerable<string> folders, IEnumerable<(string From, string To)> edges)
    {
        var next = edges.ToLookup(e => e.From, e => e.To, StringComparer.OrdinalIgnoreCase);
        var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var low = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var onStack = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<string>();
        var components = new List<List<string>>();
        var counter = 0;

        void Visit(string v)
        {
            index[v] = low[v] = counter++;
            stack.Push(v);
            onStack.Add(v);
            foreach (var w in next[v])
            {
                if (!index.ContainsKey(w))
                {
                    Visit(w);
                    low[v] = Math.Min(low[v], low[w]);
                }
                else if (onStack.Contains(w))
                {
                    low[v] = Math.Min(low[v], index[w]);
                }
            }

            if (low[v] == index[v])
            {
                var component = new List<string>();
                string w;
                do
                {
                    w = stack.Pop();
                    onStack.Remove(w);
                    component.Add(w);
                }
                while (!string.Equals(w, v, StringComparison.OrdinalIgnoreCase));

                component.Reverse();
                components.Add(component);
            }
        }

        foreach (var folder in folders)
        {
            if (!index.ContainsKey(folder))
            {
                Visit(folder);
            }
        }

        return components;
    }
}
