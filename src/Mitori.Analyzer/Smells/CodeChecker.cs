using Mitori.Protocol;
using Mitori.Protocol.Smells;

namespace Mitori.Analyzer.Smells;

/// <summary>
/// 索引の材料から、度とラジアンの取り違え・対で呼ぶ関数の呼び忘れ（コード）と、名前を付けていない D3D12 のリソース（D3D12）を出す。
/// </summary>
internal static class CodeChecker
{
    private const int MaxEvidence = 40;

    public static List<SmellFinding> Check(IReadOnlyList<OwnershipFacts> facts, CancellationToken cancellationToken)
    {
        var findings = new List<SmellFinding>();
        CheckAngles(facts, findings);
        cancellationToken.ThrowIfCancellationRequested();
        CheckPairs(facts, findings);
        cancellationToken.ThrowIfCancellationRequested();
        CheckResourceNames(facts, findings);
        CheckAsserts(facts, findings);
        CheckDebugOnly(facts, findings);
        return findings;
    }

    // ---- 度とラジアン ----

    private static void CheckAngles(IReadOnlyList<OwnershipFacts> facts, List<SmellFinding> findings)
    {
        foreach (var use in facts.SelectMany(f => f.Angles))
        {
            var place = use.Parameter.Length > 0 ? $"{use.Callee} の {use.Parameter}" : use.Callee;
            var (title, reason) = use.Why switch
            {
                "number" => (
                    $"ラジアンを受け取る {place} に {use.Argument} を渡している",
                    $"{use.Callee} の角度はラジアン（180° = 3.14159…）。{use.Argument} を度のつもりで書いているなら、ラジアンでは何周も回った角度になる"
                    + $"（{use.Argument} ラジアン ≒ {ToDegrees(use.Argument)}°）。DirectX::XMConvertToRadians({use.Argument}) か、× (π / 180) で直す。"),
                "radian-to-degree" => (
                    $"度を受け取る {place} に、ラジアンらしい {use.Argument} を渡している",
                    $"引数の名前（{use.Parameter}）は度を受け取るように見えるが、渡している変数の名前（{use.Argument}）はラジアンを表しているように見える。"
                    + "どちらかが違っていると、角度が 57 倍（または 1/57）になる。XMConvertToDegrees で直すか、名前を合わせる。"),
                _ => (
                    $"ラジアンを受け取る {place} に、度らしい {use.Argument} を渡している",
                    $"{use.Callee} の角度はラジアン。変数の名前（{use.Argument}）が度を表しているなら、角度が 57 倍になる。"
                    + $"DirectX::XMConvertToRadians({use.Argument}) で直す。中身がもうラジアンなら、名前を直すと読み違えない。"),
            };

            findings.Add(new SmellFinding
            {
                Level = SmellLevel.Warning,
                Category = SmellCategories.Code,
                Title = title + (use.FunctionName.Length > 0 ? $"（{use.FunctionName}）" : ""),
                Reason = reason,
                Location = use.Location,
                Key = $"angle|{use.Callee}|{use.Argument}|{use.FunctionName}",
                Evidence = { new SmellEvidence { Kind = "渡した所", Text = use.Text, Location = use.Location } },
            });
        }
    }

    private static string ToDegrees(string literal)
    {
        var text = literal.Trim().TrimEnd('f', 'F', 'l', 'L', 'u', 'U');
        return double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value)
            ? (value * 180 / Math.PI).ToString("F0", System.Globalization.CultureInfo.InvariantCulture)
            : "?";
    }

    // ---- 対で呼ぶ関数 ----

    private static void CheckPairs(IReadOnlyList<OwnershipFacts> facts, List<SmellFinding> findings)
    {
        foreach (var issue in facts.SelectMany(f => f.PairIssues))
        {
            var (title, reason) = issue.Kind switch
            {
                "conditional-end" => (
                    $"{issue.Begin} が true のときだけ {issue.End} を呼んでいる（{issue.FunctionName}）",
                    $"{issue.Begin} は、false が返ったとき（ウィンドウを畳んだとき・隠れているとき）でも {issue.End} を呼ぶ決まり。"
                    + $"今の書き方だと、ウィンドウを畳んだ瞬間に ImGui の assert で止まる。{issue.End} を if の外（後ろ）へ出す。"),
                "unchecked-begin" => (
                    $"{issue.Begin} の戻り値を見ずに {issue.End} を呼んでいる（{issue.FunctionName}）",
                    $"{issue.Begin} は true が返ったときだけ {issue.End} を呼ぶ決まり（ImGui::Begin・BeginChild と逆）。"
                    + $"false のとき（メニューが閉じているときなど）に {issue.End} を呼ぶと assert で止まる。if ({issue.Begin}(…)) {{ …; {issue.End}(); }} にする。"),
                _ => (
                    $"{issue.Begin} のあと、{issue.End} の前で return している（{issue.FunctionName}）",
                    $"この return を通ると {issue.End} が呼ばれない。"
                    + (issue.End.StartsWith("ImGui::", StringComparison.Ordinal)
                        ? "ImGui は次のフレームの最初（か ImGui::Render）で、閉じていない Begin・Push を見つけて assert で止まる。"
                        : issue.End.EndsWith("Unmap", StringComparison.Ordinal) ? "Map したままになる（D3D12 では問題にならないこともあるが、Unmap する前提の書き方なら漏れ）。"
                        : "ロックを外さないまま抜けるので、次に lock したところで止まる（デッドロック）。")
                    + $"return の前に {issue.End} を呼ぶか、return しない書き方にする。"),
            };

            findings.Add(new SmellFinding
            {
                Level = SmellLevel.Problem,
                Category = SmellCategories.Code,
                Title = title,
                Reason = reason,
                Location = issue.Location,
                Key = $"pair|{issue.Kind}|{issue.Begin}|{issue.FunctionName}|{issue.Location?.Line}",
                Evidence =
                {
                    new SmellEvidence { Kind = "始めた所", Text = issue.BeginText, Location = issue.BeginLocation },
                    new SmellEvidence { Kind = issue.Kind == "return" ? "return" : "終えた所", Text = issue.Text, Location = issue.Location },
                },
            });
        }

        // 終えていない回数が残る関数。Begin と End を別の関数に分けている（ほかの関数で End の方が多い）なら出さない。
        foreach (var group in facts.SelectMany(f => f.PairUses).GroupBy(u => u.End, StringComparer.Ordinal))
        {
            var uses = group.ToList();
            if (uses.Any(u => u.Ends > u.Begins))
            {
                continue;
            }

            foreach (var use in uses.Where(u => u.Open > 0 && u.Ends >= 0))
            {
                var name = use.FunctionName;
                var shortName = name[(name.LastIndexOf(':') + 1)..];
                if (shortName.Contains("Begin", StringComparison.Ordinal) || shortName.Contains("Start", StringComparison.Ordinal)
                    || shortName.StartsWith("Pre", StringComparison.Ordinal) || shortName.Contains("Push", StringComparison.Ordinal))
                {
                    continue;
                }

                findings.Add(new SmellFinding
                {
                    Level = SmellLevel.Warning,
                    Category = SmellCategories.Code,
                    Title = $"{use.Begin} に対する {use.End} が {use.Open} 回足りない（{name}）",
                    Reason = $"関数の中で {use.Begin} を {use.Begins} 回、{use.End} を {use.Ends} 回呼んでいる（上から順に数えて、閉じていないものが {use.Open} 個残る）。"
                        + "ImGui は閉じていない Begin・Push を見つけると assert で止まる。if の片方だけで閉じていないか、閉じる方を書き忘れていないかを確かめる。"
                        + "分岐で数が変わるだけで、実際にはどの道でも閉じているなら、この件は出さないにしてよい。",
                    Location = use.Location,
                    Key = $"pair|open|{use.End}|{name}",
                    Evidence = { new SmellEvidence { Kind = "閉じていない所", Text = use.Text, Location = use.Location } },
                });
            }
        }
    }

    // ---- Release でだけ壊れる所 ----

    private static void CheckAsserts(IReadOnlyList<OwnershipFacts> facts, List<SmellFinding> findings)
    {
        foreach (var group in facts.SelectMany(f => f.Asserts).Where(a => a.Location is not null)
                     .GroupBy(a => $"{a.Location!.FilePath}:{a.Location.Line}", StringComparer.OrdinalIgnoreCase))
        {
            var items = group.ToList();
            var first = items[0];
            var calls = items.Where(a => a.Kind == "call").Select(a => a.What + "()").Distinct().ToList();
            var assigns = items.Where(a => a.Kind == "assign").Select(a => a.What).Distinct().ToList();
            var parts = new List<string>();
            if (calls.Count > 0)
            {
                parts.Add($"{string.Join("・", calls)} を呼んでいる");
            }

            if (assigns.Count > 0)
            {
                parts.Add($"{string.Join("・", assigns)} で値を変えている");
            }

            var what = string.Join("・", parts);
            findings.Add(new SmellFinding
            {
                Level = SmellLevel.Problem,
                Category = SmellCategories.Code,
                Title = $"assert の中で {what}（Release では消える）（{first.FunctionName}）",
                Reason = "assert は Release ビルド（NDEBUG）では中身ごと消える。中で呼んだ関数・代入も実行されなくなるので、Debug では動くのに Release では"
                    + (calls.Count > 0 ? $" {string.Join("・", calls)} が呼ばれず、" : " 値が入らず、")
                    + "初期化されないまま進む。先に変数へ受けてから assert で確かめる（HRESULT hr = device->Create…(…); assert(SUCCEEDED(hr));）。",
                Location = first.Location,
                Key = $"assert|{first.FunctionName}|{first.Text}",
                Evidence = { new SmellEvidence { Kind = "assert", Text = first.Text, Location = first.Location } },
            });
        }
    }

    private static void CheckDebugOnly(IReadOnlyList<OwnershipFacts> facts, List<SmellFinding> findings)
    {
        foreach (var item in facts.SelectMany(f => f.DebugOnly).GroupBy(d => d.Key, StringComparer.Ordinal).Select(g => g.First()))
        {
            var pointer = item.TypeText.Contains('*') || item.TypeText.Contains("ptr<", StringComparison.Ordinal);
            findings.Add(new SmellFinding
            {
                Level = pointer ? SmellLevel.Problem : SmellLevel.Warning,
                Category = SmellCategories.Code,
                Title = $"{item.Name} を #ifdef _DEBUG の中でだけ作っているのに、外で使っている（{item.FunctionName}）",
                Reason = "Release ビルドでは #ifdef _DEBUG（USE_IMGUI・#ifndef NDEBUG も同じ）の中が丸ごと消える。中でだけ代入・Initialize している変数は、Release では"
                    + (pointer ? " nullptr のまま（か不定の値）で使われ、落ちる。" : " 作られないまま使われる。")
                    + "作る所を #ifdef の外に出すか、使う所も #ifdef の中に入れるか、if (" + item.Name + ") で確かめてから使う。",
                Location = item.Location,
                Key = "debug-only|" + item.Key,
                Evidence =
                {
                    new SmellEvidence { Kind = "作る（Debug だけ）", Text = item.WriteText, Location = item.WriteLocation },
                    new SmellEvidence { Kind = "使う", Text = item.Text, Location = item.Location },
                },
            });
        }
    }

    // ---- D3D12 のリソースの名前 ----

    private static void CheckResourceNames(IReadOnlyList<OwnershipFacts> facts, List<SmellFinding> findings)
    {
        var creates = facts.SelectMany(f => f.Resources).ToList();
        if (creates.Count == 0)
        {
            return;
        }

        var named = facts.SelectMany(f => f.NamedKeys).ToHashSet(StringComparer.Ordinal);
        var factories = facts.SelectMany(f => f.ResourceFactories).ToHashSet(StringComparer.Ordinal);
        var flows = facts.SelectMany(f => f.ResourceFlows).Where(f => f.To is not null)
            .GroupBy(f => f.From, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(f => f.To!).ToList(), StringComparer.Ordinal);

        bool IsNamed(string key)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal) { key };
            var queue = new Queue<string>();
            queue.Enqueue(key);
            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                if (named.Contains(current))
                {
                    return true;
                }

                if (flows.TryGetValue(current, out var next))
                {
                    foreach (var to in next.Where(seen.Add))
                    {
                        queue.Enqueue(to);
                    }
                }
            }

            return false;
        }

        // リソースを返す関数の中で名前を付けていれば、呼んだ側はみな名前が付いている。
        var namingFactories = creates.Where(c => factories.Contains(c.Function) && c.Key.StartsWith("L:", StringComparison.Ordinal) && IsNamed(c.Key))
            .Select(c => c.Function).ToHashSet(StringComparer.Ordinal);

        var unnamed = creates
            .Where(c => !(factories.Contains(c.Function) && c.Key.StartsWith("L:", StringComparison.Ordinal)))
            .Where(c => !(c.CalleeUsr is { } callee && namingFactories.Contains(callee)))
            .Where(c => !IsNamed(c.Key))
            .Where(c => c.Location is not null)
            .GroupBy(c => c.Key, StringComparer.Ordinal)
            .Select(g => g.First())
            .ToList();

        foreach (var file in unnamed.GroupBy(c => c.Location!.FilePath, StringComparer.OrdinalIgnoreCase))
        {
            var items = file.OrderBy(c => c.Location!.Line).ToList();
            var names = string.Join("・", items.Take(3).Select(c => c.Name));
            findings.Add(new SmellFinding
            {
                Level = SmellLevel.Info,
                Category = SmellCategories.D3d12,
                Title = $"名前を付けていない D3D12 のリソース: {names}" + (items.Count > 3 ? $" など {items.Count} 個" : "") + $"（{Path.GetFileName(file.Key)}）",
                Reason = "デバッグレイヤー・PIX・「D3D」タブのメッセージには、リソースの名前が出る。名前が無いと「Unnamed ID3D12Resource Object」とだけ出て、どのバッファのことか分からない。"
                    + "作った直後に resource->SetName(L\"…\") を呼ぶ（リリースで要らなければ #ifdef _DEBUG で囲む）。",
                Location = items[0].Location,
                Key = "d3d|noname|" + file.Key,
                Evidence = items.Take(MaxEvidence).Select(c => new SmellEvidence
                {
                    Kind = c.Kind == "create" ? c.Callee : c.Callee + "()",
                    Text = $"{c.FunctionName}: {c.Text}",
                    Location = c.Location,
                }).ToList(),
            });
        }
    }
}
