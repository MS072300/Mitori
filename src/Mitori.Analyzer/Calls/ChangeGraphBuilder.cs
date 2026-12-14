using System.Diagnostics;
using System.Text.RegularExpressions;
using Mitori.Analyzer.Indexing;
using Mitori.Analyzer.Smells;
using Mitori.Protocol;
using Mitori.Protocol.Graphs;
using static Mitori.Localization.Text;

namespace Mitori.Analyzer.Calls;

/// <summary>
/// 「変更の図」。git diff で変えた行を、索引の関数の範囲に当てて「変えた関数」を決め、
/// 索引の呼び出し（FrameFacts.Calls）で、それを呼ぶ関数・それが呼ぶ関数をつなぐ。
/// 変えた関数 = 橙の太枠、新しく足した関数 = 緑の太枠、まわりの関数 = 普通の枠。
/// </summary>
internal static class ChangeGraphBuilder
{
    private const int MaxNodes = 80;
    private static readonly Regex HunkHeader = new(@"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@", RegexOptions.Compiled);
    private static readonly HashSet<string> SourceExtensions = new(StringComparer.OrdinalIgnoreCase) { ".cpp", ".cc", ".cxx", ".c", ".h", ".hpp", ".hh", ".hxx", ".inl" };

    public static ChangeGraphResult Build(ProjectIndex project, ChangeGraphRequest request, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var start = File.Exists(request.SolutionFile) ? Path.GetDirectoryName(Path.GetFullPath(request.SolutionFile))! : request.SolutionFile;
        if (string.IsNullOrEmpty(start) || GitRepository.Find(start) is not { } git)
        {
            return new ChangeGraphResult { Message = L("git のリポジトリが見つかりません（.sln のフォルダか、その上に .git が要ります）。") };
        }

        if (project.GetStatus().TotalFiles == 0)
        {
            return new ChangeGraphResult { Message = L("索引がまだありません。索引ができてから押してください。") };
        }

        var baseName = Regex.IsMatch(request.Base, @"^[\w~^./\-]+$") ? request.Base : "HEAD";

        // 変えた行（新しい側の行番号）。added = 足しただけの行、touched = 変えた・消した所。
        var changes = new Dictionary<string, FileChange>(StringComparer.OrdinalIgnoreCase);
        var diff = git.Git($"-c core.quotepath=false diff {baseName} --unified=0 --no-color --no-ext-diff --no-renames");
        if (diff is null)
        {
            return new ChangeGraphResult { Message = F($"git diff {baseName} が失敗しました（コミットが 1 つも無い・{baseName} が無い など）。") };
        }

        FileChange? current = null;
        foreach (var line in diff.Split('\n'))
        {
            if (line.StartsWith("+++ ", StringComparison.Ordinal))
            {
                var path = line[4..].Trim();
                current = null;
                if (path.StartsWith("b/", StringComparison.Ordinal) && SourceExtensions.Contains(Path.GetExtension(path)))
                {
                    var full = Path.GetFullPath(Path.Combine(git.Root, path[2..].Replace('/', '\\')));
                    current = changes.TryGetValue(full, out var existing) ? existing : changes[full] = new FileChange(full);
                }
            }
            else if (current is not null && HunkHeader.Match(line) is { Success: true } hunk)
            {
                var oldCount = hunk.Groups[2].Success ? int.Parse(hunk.Groups[2].Value) : 1;
                var newStart = int.Parse(hunk.Groups[3].Value);
                var newCount = hunk.Groups[4].Success ? int.Parse(hunk.Groups[4].Value) : 1;
                if (newCount == 0)
                {
                    // 消しただけ: 消した所の前後の行を「変えた」とする。
                    current.Touched.Add(Math.Max(1, newStart));
                    current.Touched.Add(newStart + 1);
                    current.Removed += oldCount;
                }
                else
                {
                    for (var i = 0; i < newCount; i++)
                    {
                        (oldCount == 0 ? current.Added : current.Touched).Add(newStart + i);
                    }

                    current.Removed += oldCount;
                }
            }
        }

        // まだ git に入っていない新しいファイルは、全部の行を足した行とする。
        if (baseName == "HEAD" && git.Git("-c core.quotepath=false ls-files -z -o --exclude-standard") is { } untracked)
        {
            foreach (var item in untracked.Split('\0', StringSplitOptions.RemoveEmptyEntries).Where(p => SourceExtensions.Contains(Path.GetExtension(p))))
            {
                var full = Path.GetFullPath(Path.Combine(git.Root, item.Replace('/', '\\')));
                var change = changes[full] = new FileChange(full) { IsNew = true };
                try
                {
                    var count = File.ReadLines(full).Count();
                    for (var i = 1; i <= count; i++)
                    {
                        change.Added.Add(i);
                    }
                }
                catch (IOException)
                {
                }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (changes.Count == 0)
        {
            return new ChangeGraphResult
            {
                Succeeded = true,
                Message = baseName == "HEAD" ? L("コミットしていない C++ の変更はありません。") : F($"{baseName} からの C++ の変更はありません。"),
            };
        }

        // 関数の範囲（ヘッダの関数は何個もの .cpp に出てくるので 1 つに）。
        var facts = project.OwnershipFacts;
        var spans = facts.SelectMany(f => f.Functions)
            .GroupBy(s => s.Usr, StringComparer.Ordinal)
            .Select(g => g.First())
            .ToList();
        var spansByFile = spans.GroupBy(s => s.FilePath, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var spanByUsr = spans.ToDictionary(s => s.Usr, StringComparer.Ordinal);

        var changed = new Dictionary<string, (FunctionSpan Span, int Lines, bool IsAdded)>(StringComparer.Ordinal);
        var outside = new List<string>();
        foreach (var change in changes.Values.OrderBy(c => c.Path, StringComparer.OrdinalIgnoreCase))
        {
            var functions = spansByFile.GetValueOrDefault(change.Path) ?? new List<FunctionSpan>();
            var lines = change.Added.Concat(change.Touched).Distinct().OrderBy(l => l).ToList();
            var notInFunction = new List<int>();
            foreach (var line in lines)
            {
                // 入れ子（ラムダ・ローカルクラス）があれば、いちばん内側の関数。
                var owner = functions.Where(f => f.StartLine <= line && line <= f.EndLine).OrderBy(f => f.EndLine - f.StartLine).FirstOrDefault();
                if (owner is null)
                {
                    notInFunction.Add(line);
                    continue;
                }

                var previous = changed.TryGetValue(owner.Usr, out var value) ? value : (owner, 0, true);
                changed[owner.Usr] = (owner, previous.Item2 + 1, previous.Item3 && change.Added.Contains(line));
            }

            if (notInFunction.Count > 0)
            {
                var shown = string.Join(", ", notInFunction.Take(8)) + (notInFunction.Count > 8 ? " …" : "");
                outside.Add(F($"{Path.GetRelativePath(git.Root, change.Path)}  {notInFunction.Count} 行（{shown} 行目）{((change.IsNew ? L("  新しいファイル") : ""))}"));
            }
        }

        // 足しただけの行でも、関数の一部だけなら「変えた」。関数の最初から最後まで足した行なら「新しい関数」。
        foreach (var usr in changed.Keys.ToList())
        {
            var (span, lines, isAdded) = changed[usr];
            changed[usr] = (span, lines, isAdded && lines >= span.EndLine - span.StartLine + 1);
        }

        // まわりの関数: 呼び出しを、変えた関数から Depth 段まで。
        var calls = project.FrameFacts.SelectMany(f => f.Calls)
            .Where(c => c.Caller.Length > 0 && c.Callee.Length > 0)
            .GroupBy(c => (c.Caller, c.Callee))
            .Select(g => g.First())
            .ToList();
        var callersOf = calls.ToLookup(c => c.Callee, StringComparer.Ordinal);
        var calleesOf = calls.ToLookup(c => c.Caller, StringComparer.Ordinal);

        var included = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var usr in changed.Keys.OrderByDescending(u => changed[u].Lines))
        {
            if (included.Count >= MaxNodes)
            {
                break;
            }

            included[usr] = "changed";
        }

        var hidden = 0;
        void Expand(Func<string, IEnumerable<string>> next, string role)
        {
            var frontier = included.Where(p => p.Value == "changed").Select(p => p.Key).ToList();
            for (var depth = 0; depth < Math.Max(0, request.Depth); depth++)
            {
                var following = new List<string>();
                foreach (var usr in frontier)
                {
                    foreach (var neighbor in next(usr).Where(spanByUsr.ContainsKey))
                    {
                        if (included.ContainsKey(neighbor))
                        {
                            continue;
                        }

                        if (included.Count >= MaxNodes)
                        {
                            hidden++;
                            continue;
                        }

                        included[neighbor] = role;
                        following.Add(neighbor);
                    }
                }

                frontier = following;
            }
        }

        Expand(usr => callersOf[usr].Select(c => c.Caller), "caller");
        Expand(usr => calleesOf[usr].Select(c => c.Callee), "callee");

        var graph = new Graph { Title = baseName == "HEAD" ? L("変更の図（コミットしていない変更）") : F($"変更の図（{baseName} から）"), Kind = GraphKind.CallGraph };
        var duplicated = included.Keys.Select(u => spanByUsr.TryGetValue(u, out var s) ? s.Name : u).GroupBy(n => n).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var (usr, role) in included)
        {
            var span = spanByUsr.GetValueOrDefault(usr) ?? changed.GetValueOrDefault(usr).Span;
            if (span is null)
            {
                continue;
            }

            var node = new GraphNode
            {
                Id = usr,
                Usr = usr,
                Label = duplicated.Contains(span.Name) ? span.Name + Paren(Path.GetFileName(span.FilePath)) : span.Name,
                Shape = NodeShape.Box,
                Location = new SourceLocation { FilePath = span.FilePath, Line = span.StartLine, Column = 1 },
            };
            node.Attributes["role"] = role;
            var place = $"{Path.GetFileName(span.FilePath)}:{span.StartLine}";
            if (changed.TryGetValue(usr, out var change))
            {
                node.Attributes["change"] = change.IsAdded ? "added" : "changed";
                node.Attributes["detail"] = $"{place}{Gap}{(change.IsAdded ? L("新しい関数") : F($"{change.Lines} 行変更"))}";
            }
            else
            {
                node.Attributes["detail"] = $"{place}{Gap}{(role == "caller" ? L("変えた関数を呼んでいる") : L("変えた関数が呼んでいる"))}";
            }

            graph.Nodes.Add(node);
        }

        var ids = graph.Nodes.Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var call in calls.Where(c => ids.Contains(c.Caller) && ids.Contains(c.Callee) && c.Caller != c.Callee))
        {
            graph.Edges.Add(new GraphEdge
            {
                SourceId = call.Caller,
                TargetId = call.Callee,
                Kind = EdgeKind.Call,
                Location = call.Location,
            });
        }

        var added = changed.Values.Count(c => c.IsAdded);
        return new ChangeGraphResult
        {
            Succeeded = true,
            Graph = graph.Nodes.Count == 0 ? null : graph,
            ChangedFunctions = changed.Values
                .OrderBy(c => c.Span.FilePath, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.Span.StartLine)
                .Select(c => $"{c.Span.Name}{Paren($"{Path.GetFileName(c.Span.FilePath)}:{c.Span.StartLine}")}  {(c.IsAdded ? L("新しい関数") : F($"{c.Lines} 行変更"))}")
                .ToList(),
            OutsideFunctions = outside,
            ElapsedMilliseconds = stopwatch.Elapsed.TotalMilliseconds,
            Message = F($"変えた関数 {changed.Count - added} 個・新しい関数 {added} 個（{changes.Count} ファイル）{((outside.Count > 0 ? F($"・関数の外の変更 {outside.Count} ファイル（宣言・メンバ変数・#include など）") : ""))}{((hidden > 0 ? F($"・図に入りきらない関数 {hidden} 個は省略") : ""))}{((changed.Count == 0 && changes.Count > 0 ? L("（変えた行が索引の関数の中にありません。索引ができているか確かめてください）") : ""))}"),
        };
    }

    private sealed class FileChange
    {
        public FileChange(string path)
        {
            Path = path;
        }

        public string Path { get; }
        public HashSet<int> Added { get; } = new();
        public HashSet<int> Touched { get; } = new();
        public int Removed { get; set; }
        public bool IsNew { get; set; }
    }
}
