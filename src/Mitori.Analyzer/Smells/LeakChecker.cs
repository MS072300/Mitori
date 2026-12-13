using System.Text.RegularExpressions;
using Mitori.Protocol.Smells;

namespace Mitori.Analyzer.Smells;

/// <summary>
/// 索引の全部の .cpp の材料（OwnershipFacts）を合わせて、new したものが delete されているかを判定する。
/// </summary>
/// <remarks>
/// <para>
/// 変数（キー）から、代入・コンテナ・範囲 for の行き先をたどり、たどれた変数のどれかが delete されていれば「消している」とみなす。
/// メンバ変数は、プロジェクトのどこで delete していてもよい（別のクラスから消していても数える）。
/// </para>
/// <para>
/// ローカル変数は、return した・unique_ptr などに渡した なら持ち主が移ったとみなして出さない。
/// 関数の引数に渡しただけなら、渡した先が持ち主になるか分からないので「! 注意」。
/// ただし Set〜・Draw〜 など、借りるだけと分かる名前の関数に渡しただけなら、持ち主は変わらないので「× 直す」のまま。
/// </para>
/// </remarks>
internal static class LeakChecker
{
    private const int MaxEvidence = 12;

    private static readonly Regex BorrowingName = new(
        @"^(Set|set|Attach|attach|Bind|bind|Use|use|Draw|draw|Render|render|Update|update|Initialize|Init|init|Apply|apply|Get|get|Is|Has|Check|Calc|Compute|Log|Print|Begin|End|Debug|ImGui|Show|Play|Load)",
        RegexOptions.Compiled);

    public static List<SmellFinding> Check(IReadOnlyList<OwnershipFacts> all, CancellationToken cancellationToken)
    {
        var factories = all.SelectMany(f => f.Factories).ToHashSet(StringComparer.Ordinal);
        var definedCreates = all.SelectMany(f => f.DefinedCreates).ToHashSet(StringComparer.Ordinal);
        var vias = all.SelectMany(f => f.FactoryVias).ToList();
        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var via in vias)
            {
                if (factories.Contains(via.Callee) && factories.Add(via.Function))
                {
                    changed = true;
                }
            }
        }

        var releases = all.SelectMany(f => f.Releases).GroupBy(r => r.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var flows = all.SelectMany(f => f.Flows).GroupBy(f => f.From, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        // 持ち主を作る所だけ残す（関数の戻り値は、持ち主を渡す関数のときだけ）。
        var allocs = new List<(OwnAlloc Alloc, bool Guess)>();
        foreach (var alloc in all.SelectMany(f => f.Allocs))
        {
            if (alloc.Kind == "new")
            {
                allocs.Add((alloc, false));
            }
            else if (alloc.CalleeUsr is { } callee && factories.Contains(callee))
            {
                allocs.Add((alloc, false));
            }
            else if (alloc.LooksLikeFactory && alloc.CalleeUsr is { } library && !definedCreates.Contains(library))
            {
                allocs.Add((alloc, true));
            }
        }

        var findings = new List<SmellFinding>();

        // 変数ごとにまとめる（同じメンバ変数を何か所かで new していても 1 件）。
        foreach (var group in allocs.Where(a => a.Alloc.Key.Length > 0 && a.Alloc.Target != "param").GroupBy(a => a.Alloc.Key, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var items = group.ToList();
            var first = items[0].Alloc;
            var guess = items.All(i => i.Guess);
            var reach = Reach(group.Key, first.Target == "local", flows, releases);

            // new[] と delete の食い違い（そのまま同じ変数を消しているもの）。
            if (releases.TryGetValue(group.Key, out var direct))
            {
                var arrayNew = items.Where(i => i.Alloc.Kind == "new" && i.Alloc.IsArray).Select(i => i.Alloc).ToList();
                var plainNew = items.Where(i => i.Alloc.Kind == "new" && !i.Alloc.IsArray).Select(i => i.Alloc).ToList();
                var plainDelete = direct.Where(r => r.Kind == "delete" && !r.IsArray).ToList();
                var arrayDelete = direct.Where(r => r.Kind == "delete" && r.IsArray).ToList();
                if (arrayNew.Count > 0 && plainDelete.Count > 0)
                {
                    findings.Add(Mismatch(first, arrayNew, plainDelete, "new[] で作ったものを delete（[] なし）で消している",
                        "new[] で作った配列は delete[] で消す。delete だと、要素のデストラクタが 1 つしか呼ばれず、メモリの解放も正しく行われない（未定義の動作）。"));
                }

                if (plainNew.Count > 0 && arrayDelete.Count > 0)
                {
                    findings.Add(Mismatch(first, plainNew, arrayDelete, "new で作ったものを delete[] で消している",
                        "new で作った 1 つのオブジェクトは delete で消す。delete[] は new[] の配列用（未定義の動作）。"));
                }
            }

            if (reach.Released.Count > 0 || reach.Moved.Count > 0)
            {
                continue;
            }

            var finding = new SmellFinding
            {
                Category = SmellCategories.Delete,
                Location = first.Location,
                Key = "delete|" + group.Key,
                IsGuess = guess,
            };

            var what = first.Kind == "new" ? " new したもの" : $" {first.CalleeName}() で作ったもの";
            switch (first.Target)
            {
                case "member":
                    finding.Level = guess ? SmellLevel.Warning : SmellLevel.Problem;
                    finding.Title = $"メンバ変数 {first.Name} の{what}を delete している所が無い";
                    finding.Reason = "プロジェクトのどこにも delete " + first.Name + " が見つからない。クラスが消えても中身は残り、リークになる。"
                        + "デストラクタ（か Finalize）で delete するか、std::unique_ptr にすると自動で消える。";
                    break;

                case "global":
                    finding.Level = guess ? SmellLevel.Warning : SmellLevel.Problem;
                    finding.Title = $"{first.Name} の{what}を delete している所が無い";
                    finding.Reason = "プロジェクトのどこにも delete " + first.Name + " が見つからない。終了するまで残り、リークになる（終了時のリーク報告にも出る）。";
                    break;

                case "container":
                    finding.Level = guess ? SmellLevel.Warning : SmellLevel.Problem;
                    finding.Title = $"{first.Name} に{what}を入れているが、中身を delete している所が無い";
                    finding.Reason = "コンテナを clear() したり、コンテナが消えたりしても、中の生ポインタが指す先は消えない。"
                        + $"for (auto* p : {first.Name}) {{ delete p; }} のように回して消すか、std::vector<std::unique_ptr<…>> にする。";
                    break;

                default:
                {
                    var passed = reach.Arguments.Where(a => !BorrowingName.IsMatch(a.CalleeName ?? "")).ToList();
                    finding.Level = guess || passed.Count > 0 ? SmellLevel.Warning : SmellLevel.Problem;
                    finding.Title = $"{first.Name} の{what}を delete している所が無い（{first.FunctionName}）";
                    finding.Reason = passed.Count > 0
                        ? $"関数の中で delete も return もしていない。{string.Join("・", passed.Select(p => p.CalleeName + "()").Distinct())} に渡しているので、"
                          + "渡した先で delete しているなら問題ない（していなければリーク）。"
                        : "関数の中で delete も return もしていない。関数を抜けると、この変数が指していた先を消せなくなり、リークになる。"
                          + "最後に delete するか、std::unique_ptr（std::make_unique）にすると自動で消える。";
                    break;
                }
            }

            if (guess)
            {
                finding.Reason += $"（{first.CalleeName} はライブラリの関数で中身が見えない。static で名前が Create で始まり、自分のクラスのポインタを返すので、new したものを渡す関数と推定した）";
            }

            foreach (var (alloc, _) in items.Take(MaxEvidence))
            {
                finding.Evidence.Add(new SmellEvidence { Kind = alloc.Kind == "new" ? "new" : "作る", Text = $"{alloc.FunctionName}: {alloc.Text}", Location = alloc.Location });
            }

            foreach (var flow in reach.Steps.Take(MaxEvidence))
            {
                finding.Evidence.Add(new SmellEvidence { Kind = FlowName(flow), Text = $"{flow.FunctionName}: {flow.Text}", Location = flow.Location });
            }

            findings.Add(finding);
        }

        // 受け取らずに関数へ渡した new・受け取っていない new。
        foreach (var (alloc, guess) in allocs.Where(a => a.Alloc.Target is "arg" or "none"))
        {
            var finding = new SmellFinding
            {
                Category = SmellCategories.Delete,
                Location = alloc.Location,
                Key = $"delete|{alloc.Function}|{alloc.Text}",
                IsGuess = guess,
            };

            if (alloc.Target == "arg")
            {
                finding.Level = SmellLevel.Warning;
                finding.Title = $"new したものをそのまま {alloc.CalleeName}() に渡している（{alloc.FunctionName}）";
                finding.Reason = $"受け取った変数が無いので、ここでは delete できない。{alloc.CalleeName}() の中（か、渡した先のクラス）で delete しているなら問題ない。"
                    + "持ち主を渡すなら std::unique_ptr で渡すと、誰が消すかがはっきりする。";
            }
            else
            {
                finding.Level = SmellLevel.Problem;
                finding.Title = $"new したものを受け取っていない（{alloc.FunctionName}）";
                finding.Reason = "new した結果をどの変数にも入れていないので、二度と delete できない。";
            }

            finding.Evidence.Add(new SmellEvidence { Kind = "new", Text = $"{alloc.FunctionName}: {alloc.Text}", Location = alloc.Location });
            findings.Add(finding);
        }

        return findings;
    }

    private static SmellFinding Mismatch(OwnAlloc first, List<OwnAlloc> allocs, List<OwnRelease> releases, string title, string reason)
    {
        var finding = new SmellFinding
        {
            Level = SmellLevel.Problem,
            Category = SmellCategories.Delete,
            Title = $"{first.Name}: {title}",
            Reason = reason,
            Location = releases[0].Location,
            Key = "delete[]|" + first.Key + "|" + title,
        };

        foreach (var alloc in allocs.Take(MaxEvidence))
        {
            finding.Evidence.Add(new SmellEvidence { Kind = "new", Text = $"{alloc.FunctionName}: {alloc.Text}", Location = alloc.Location });
        }

        foreach (var release in releases.Take(MaxEvidence))
        {
            finding.Evidence.Add(new SmellEvidence { Kind = "delete", Text = $"{release.FunctionName}: {release.Text}", Location = release.Location });
        }

        return finding;
    }

    private sealed class Reachability
    {
        public List<OwnRelease> Released { get; } = new();
        public List<OwnFlow> Moved { get; } = new();
        public List<OwnFlow> Arguments { get; } = new();
        public List<OwnFlow> Steps { get; } = new();
    }

    /// <summary>変数から行き先をたどり、delete・持ち主の移動・引数に渡した所を集める。</summary>
    private static Reachability Reach(string key, bool isLocal, Dictionary<string, List<OwnFlow>> flows, Dictionary<string, List<OwnRelease>> releases)
    {
        var result = new Reachability();
        var seen = new HashSet<string>(StringComparer.Ordinal) { key };
        var pending = new Queue<string>();
        pending.Enqueue(key);
        while (pending.Count > 0)
        {
            var current = pending.Dequeue();
            if (releases.TryGetValue(current, out var released))
            {
                result.Released.AddRange(released);
            }

            if (!flows.TryGetValue(current, out var outgoing))
            {
                continue;
            }

            var currentIsLocal = current.StartsWith("L:", StringComparison.Ordinal) || current.StartsWith("P:", StringComparison.Ordinal);
            foreach (var flow in outgoing)
            {
                switch (flow.Kind)
                {
                    case "return" when currentIsLocal && isLocal:
                    case "smart":
                        result.Moved.Add(flow);
                        result.Steps.Add(flow);
                        break;

                    case "arg":
                        result.Arguments.Add(flow);
                        result.Steps.Add(flow);
                        break;

                    case "assign":
                    case "container":
                    case "alias":
                        if (flow.To is { } to && seen.Add(to))
                        {
                            pending.Enqueue(to);
                            result.Steps.Add(flow);
                        }

                        break;
                }
            }
        }

        return result;
    }

    private static string FlowName(OwnFlow flow) => flow.Kind switch
    {
        "assign" => "代入",
        "container" => "コンテナへ",
        "alias" => "中身を回す",
        "return" => "return",
        "smart" => "スマートポインタへ",
        "arg" => "渡す",
        _ => flow.Kind,
    };
}
