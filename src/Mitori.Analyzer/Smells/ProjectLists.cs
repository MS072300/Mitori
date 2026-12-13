using System.Diagnostics;
using Mitori.Analyzer.Indexing;
using Mitori.Protocol;
using Mitori.Protocol.Graphs;
using Mitori.Protocol.Smells;
using static Mitori.Localization.Text;

namespace Mitori.Analyzer.Smells;

/// <summary>
/// 「一覧」タブ。索引を作るときに控えた材料（OwnershipFacts.Lists）を、種類ごとに並べて、重複などに印を付ける。
/// clang で解析し直さないので速い。
/// </summary>
internal static class ProjectLists
{
    public static ProjectListResult Build(ProjectIndex project, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var status = project.GetStatus();
        var facts = project.OwnershipFacts.SelectMany(f => f.Lists).ToList();
        cancellationToken.ThrowIfCancellationRequested();

        // ヘッダは何個もの .cpp から読まれるので、同じ場所・同じ中身は 1 つに。
        facts = facts
            .GroupBy(f => $"{f.Kind}|{f.Location?.FilePath}|{f.Location?.Line}|{f.Location?.Column}|{f.A}|{f.B}|{f.C}", StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        var rows = new List<ProjectListRow>();
        rows.AddRange(InputRows(facts.Where(f => f.Kind == ProjectListKinds.Input).ToList()));
        rows.AddRange(CollisionRows(facts.Where(f => f.Kind == ProjectListKinds.Collision).ToList()));
        rows.AddRange(ImGuiRows(facts.Where(f => f.Kind == ProjectListKinds.ImGui).ToList()));
        rows.AddRange(TuningRows(facts.Where(f => f.Kind == ProjectListKinds.Tuning).ToList(), facts.Where(f => f.Kind == ProjectListKinds.ImGui).ToList()));
        var scenes = facts.Where(f => f.Kind == ProjectListKinds.Scene).ToList();
        rows.AddRange(scenes.Select(s => Row(s, s.A, s.B, s.C == "new" ? "new " + s.B : s.C, s.D)));

        var counts = rows.GroupBy(r => r.Kind).ToDictionary(g => g.Key, g => g.Count());
        string Count(string kind, string label) => $"{label} {counts.GetValueOrDefault(kind)}";
        return new ProjectListResult
        {
            Succeeded = status.TotalFiles > 0,
            Rows = rows,
            SceneGraph = SceneGraph(scenes),
            IndexedFiles = status.IndexedFiles,
            TotalFiles = status.TotalFiles,
            ElapsedMilliseconds = stopwatch.Elapsed.TotalMilliseconds,
            Message = status.TotalFiles == 0
                ? L("索引がまだありません。ソリューションを開いて、索引ができてから押してください。")
                : F($"{(string.Join(L("・"), Count(ProjectListKinds.Input, L("キー")), Count(ProjectListKinds.Collision, L("当たり判定")), Count(ProjectListKinds.ImGui, "ImGui"),
                      Count(ProjectListKinds.Tuning, L("調整値")), Count(ProjectListKinds.Scene, L("シーン切り替え"))))}（索引 {status.IndexedFiles} / {status.TotalFiles} ファイル）"),
        };
    }

    private static ProjectListRow Row(ListFact fact, string group, string name, string detail, string extra) => new()
    {
        Kind = fact.Kind,
        Group = group,
        Name = name,
        Detail = detail,
        Extra = extra,
        FunctionName = fact.FunctionName,
        Location = fact.Location,
        Text = fact.Text,
    };

    // ---- キー操作: シーン（クラス）ごと。同じシーンで同じキーを別の所でも見ていたら印 ----

    private static IEnumerable<ProjectListRow> InputRows(List<ListFact> facts)
    {
        foreach (var group in facts.GroupBy(f => (Owner: f.D, Key: f.A)).OrderBy(g => g.Key.Owner, StringComparer.OrdinalIgnoreCase).ThenBy(g => g.Key.Key, StringComparer.Ordinal))
        {
            var functions = group.Select(f => f.FunctionName).Distinct(StringComparer.Ordinal).ToList();
            var styles = group.Select(f => f.C).Distinct(StringComparer.Ordinal).ToList();
            var note = "";
            var warning = false;
            if (group.Count() > 1 && functions.Count > 1)
            {
                note = F($"同じシーンの {functions.Count} 個の関数で見ている（{string.Join(L("・"), functions.Select(ShortFunction))}）。1 回押すと両方動かないか確かめる");
                warning = styles.Contains(L("押した瞬間")) && functions.Count > 1;
            }
            else if (styles.Count > 1)
            {
                note = F($"{string.Join(L("と"), styles)}の両方で見ている");
            }

            foreach (var fact in group)
            {
                var row = Row(fact, fact.D, fact.A, fact.C, fact.B + "()");
                row.Note = note;
                row.IsWarning = warning;
                yield return row;
            }
        }
    }

    private static string ShortFunction(string name)
    {
        var separator = name.LastIndexOf("::", StringComparison.Ordinal);
        return separator >= 0 ? name[(separator + 2)..] : name;
    }

    // ---- 当たり判定: 組み合わせ（順番は問わない）ごと ----

    private static IEnumerable<ProjectListRow> CollisionRows(List<ListFact> facts)
    {
        foreach (var group in facts.GroupBy(f => string.CompareOrdinal(f.A, f.B) <= 0 ? (f.A, f.B) : (f.B, f.A))
                     .OrderBy(g => g.Key.Item1, StringComparer.OrdinalIgnoreCase).ThenBy(g => g.Key.Item2, StringComparer.OrdinalIgnoreCase))
        {
            var count = group.Count();
            foreach (var fact in group)
            {
                var row = Row(fact, group.Key.Item1, $"{group.Key.Item1} × {group.Key.Item2}", fact.C + "()", fact.FunctionName);
                row.Note = count > 1 ? F($"この組み合わせを {count} か所で判定") : "";
                yield return row;
            }
        }
    }

    // ---- ImGui: ウィンドウごと。同じウィンドウに同じラベルがあれば印（ID がぶつかって片方しか動かない） ----

    private static IEnumerable<ProjectListRow> ImGuiRows(List<ListFact> facts)
    {
        foreach (var window in facts.GroupBy(f => f.A, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var labels = window.Where(f => f.B != "Begin" && f.C.Length > 0 && !f.C.Contains("##", StringComparison.Ordinal) && f.C.IndexOfAny(new[] { '(', '?', '+' }) < 0)
                .GroupBy(f => f.C, StringComparer.Ordinal)
                .Where(g => g.Select(f => $"{f.Location?.FilePath}:{f.Location?.Line}").Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
                .Select(g => g.Key)
                .ToHashSet(StringComparer.Ordinal);
            foreach (var fact in window)
            {
                var row = Row(fact, fact.A, fact.B == "Begin" ? F($"ウィンドウ「{fact.A}」") : fact.C, fact.B, fact.D);
                if (labels.Contains(fact.C))
                {
                    row.Note = L("同じウィンドウに同じラベルがある。ImGui はラベルを ID に使うので、片方しか動かないことがある（\"名前##1\" のように ## で区別する）。ループで作るなら PushID(i) で囲めば問題ない");
                    row.IsWarning = true;
                }

                yield return row;
            }
        }
    }

    // ---- 調整値: クラスごと。ImGui で変えられるものに印 ----

    private static IEnumerable<ProjectListRow> TuningRows(List<ListFact> facts, List<ListFact> imgui)
    {
        var editable = imgui.Where(f => f.Key.Length > 0).GroupBy(f => f.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        foreach (var fact in facts.OrderBy(f => f.D, StringComparer.OrdinalIgnoreCase).ThenBy(f => f.Location?.Line ?? 0))
        {
            var row = Row(fact, fact.D, fact.A, fact.B, fact.C);
            if (fact.Key.Length > 0 && editable.TryGetValue(fact.Key, out var widget))
            {
                row.Note = widget.A.StartsWith("（", StringComparison.Ordinal) ? F($"ImGui の「{widget.C}」{widget.A}で変えられる") : F($"ImGui の「{widget.C}」（{widget.A}）で変えられる");
            }

            yield return row;
        }
    }

    // ---- シーンの切り替えの図 ----

    private static Graph? SceneGraph(List<ListFact> scenes)
    {
        if (scenes.Count == 0)
        {
            return null;
        }

        var graph = new Graph { Title = L("シーンの切り替え"), Kind = GraphKind.StateMachine };
        var nodes = new Dictionary<string, GraphNode>(StringComparer.Ordinal);
        void Node(string name, SourceLocation? at)
        {
            if (!nodes.ContainsKey(name))
            {
                var isStart = name == L("開始");
                nodes[name] = new GraphNode
                {
                    Id = "scene:" + name,
                    Label = name,
                    Shape = isStart ? NodeShape.Ellipse : NodeShape.Terminal,
                    Location = at,
                    Attributes = { ["role"] = isStart ? "start" : "state" },
                };
            }
        }

        foreach (var pair in scenes.GroupBy(s => (s.A, s.B)))
        {
            var first = pair.First();
            Node(first.A, null);
            Node(first.B, null);
            var conditions = pair.Select(s => s.D).Where(d => d.Length > 0).Distinct(StringComparer.Ordinal).ToList();
            graph.Edges.Add(new GraphEdge
            {
                SourceId = "scene:" + first.A,
                TargetId = "scene:" + first.B,
                Kind = EdgeKind.Flow,
                Label = conditions.Count == 0 ? null : conditions[0] + (conditions.Count > 1 ? F($" ほか {conditions.Count - 1}") : ""),
                Description = $"{first.FunctionName}: {first.Text}" + (conditions.Count > 0 ? F($"\n条件: {(string.Join(" / ", conditions))}") : ""),
                Location = first.Location,
            });
        }

        graph.Nodes.AddRange(nodes.Values);
        return graph;
    }
}
