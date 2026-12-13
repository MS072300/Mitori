using System.Diagnostics;
using Mitori.Analyzer.Calls;
using Mitori.Analyzer.Diagrams;
using Mitori.Analyzer.Indexing;
using Mitori.Protocol.Performance;
using static Mitori.Localization.Text;

namespace Mitori.Analyzer.Performance;

/// <summary>
/// メインループから呼び出しをたどり、毎フレーム呼ばれる関数の中の重い処理を探す。
/// </summary>
/// <remarks>
/// <para>
/// たどり方: メインループの本体で呼んでいる関数から、呼び出しを順にたどる（仮想関数は、上書きしている派生クラスの関数へも行く）。
/// 途中の呼び出しがどれも条件（if など）の外なら「毎フレーム必ず」、1 つでも条件の中なら「条件しだい」。
/// 先に「毎フレーム必ず」の道だけでたどり、残りを「条件しだい」でたどる（同じ関数に両方の道があれば「毎フレーム必ず」）。
/// </para>
/// <para>
/// 「条件しだい」には、読み込み済みなら読まない（キャッシュ）・最初の 1 回だけ作る、などの正しい書き方も入るので、× にはしない。
/// </para>
/// </remarks>
internal static class FrameCostChecker
{
    private const int MaxFunctions = 20000;

    private static readonly string[] RootNames = { "Update", "Draw", "Render", "Tick", "PreDraw", "PostDraw" };

    private sealed record Reach(bool Always, bool InLoop, string? From, FrameCallSite? Site);

    public static FrameCostResult Run(ProjectIndex project, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var result = new FrameCostResult { Scope = project.DescribeScope() };
        try
        {
            var facts = project.FrameFacts;
            if (facts.Count == 0)
            {
                result.Message = L("索引に関数の中身がまだありません。索引ができるまで待ってから、もう一度押してください。");
                return result;
            }

            var callsByCaller = facts.SelectMany(f => f.Calls).GroupBy(c => c.Caller, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
            var opsByFunction = facts.SelectMany(f => f.Ops).GroupBy(o => o.Function, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
            var loops = facts.SelectMany(f => f.Loops).GroupBy(l => l.Key, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
            var loopFunctions = new HashSet<string>(loops.Select(l => l.Function), StringComparer.Ordinal);
            var functions = project.Calls.Functions;
            var dispatch = new VirtualDispatch(ClassIndex.FromExternal(project.Classes));
            var targetsMemo = new Dictionary<string, List<string>>(StringComparer.Ordinal);

            string NameOf(string usr) => functions.TryGetValue(usr, out var model) ? model.Name : usr;

            List<string> Targets(string usr)
            {
                if (!targetsMemo.TryGetValue(usr, out var list))
                {
                    list = new List<string> { usr };
                    var seen = new HashSet<string>(StringComparer.Ordinal) { usr };
                    for (var i = 0; i < list.Count && list.Count < 64; i++)
                    {
                        foreach (var target in dispatch.TargetsOf(list[i]))
                        {
                            if (seen.Add(target))
                            {
                                list.Add(target);
                            }
                        }
                    }

                    targetsMemo[usr] = list;
                }

                return list;
            }

            var reach = new Dictionary<string, Reach>(StringComparer.Ordinal);
            var always = new Queue<string>();
            var sometimes = new Queue<(string Usr, Reach Reach)>();

            void Enqueue(string usr, Reach how)
            {
                if (reach.ContainsKey(usr) || loopFunctions.Contains(usr) || reach.Count >= MaxFunctions)
                {
                    return;
                }

                if (how.Always)
                {
                    reach[usr] = how;
                    always.Enqueue(usr);
                }
                else
                {
                    sometimes.Enqueue((usr, how));
                }
            }

            void Follow(string from, Reach how, IEnumerable<FrameCallSite> sites)
            {
                foreach (var site in sites)
                {
                    var next = new Reach(how.Always && !site.Conditional, how.InLoop || site.InLoop, from, site);
                    foreach (var target in Targets(site.Callee))
                    {
                        Enqueue(target, next);
                    }
                }
            }

            var rootFindings = new List<(FrameOp Op, Reach How)>();
            if (loops.Count > 0)
            {
                foreach (var loop in loops)
                {
                    result.Roots.Add(new FrameRootInfo { Function = loop.FunctionName, Location = loop.Location, Reason = loop.Reason });
                    var start = new Reach(true, false, null, null);
                    Follow(loop.Function, start, callsByCaller.GetValueOrDefault(loop.Function, new List<FrameCallSite>()).Where(c => c.GameLoop == loop.Key));
                    foreach (var op in opsByFunction.GetValueOrDefault(loop.Function, new List<FrameOp>()).Where(o => o.GameLoop == loop.Key))
                    {
                        rootFindings.Add((op, start));
                    }
                }
            }
            else
            {
                result.GuessedRoots = true;
                foreach (var (usr, model) in functions)
                {
                    var name = model.Name[(model.Name.LastIndexOf("::", StringComparison.Ordinal) is var i and >= 0 ? i + 2 : 0)..];
                    if (model.ClassKey is not null && RootNames.Contains(name) && callsByCaller.ContainsKey(usr) | opsByFunction.ContainsKey(usr))
                    {
                        result.Roots.Add(new FrameRootInfo { Function = model.Name, Location = model.Location, Reason = F($"名前が {name}") });
                        Enqueue(usr, new Reach(true, false, null, null));
                    }
                }
            }

            while (always.Count > 0 || sometimes.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string usr;
                if (always.Count > 0)
                {
                    usr = always.Dequeue();
                }
                else
                {
                    var (candidate, how) = sometimes.Dequeue();
                    if (reach.ContainsKey(candidate) || reach.Count >= MaxFunctions)
                    {
                        continue;
                    }

                    reach[candidate] = how;
                    usr = candidate;
                }

                if (callsByCaller.TryGetValue(usr, out var sites))
                {
                    Follow(usr, reach[usr], sites);
                }
            }

            result.ReachedFunctions = reach.Count;
            result.EveryFrameFunctions = reach.Values.Count(r => r.Always);

            var findings = new List<FrameCostFinding>();
            var seenOps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (op, how) in rootFindings)
            {
                AddFinding(op, how, Path(op.Function, how));
            }

            foreach (var (usr, how) in reach)
            {
                foreach (var op in opsByFunction.GetValueOrDefault(usr, new List<FrameOp>()))
                {
                    AddFinding(op, how, Path(usr, how));
                }
            }

            void AddFinding(FrameOp op, Reach how, List<FrameStep> path)
            {
                var key = $"{op.Location?.FilePath}:{op.Location?.Line}:{op.Location?.Column}:{op.Kind}";
                if (!seenOps.Add(key))
                {
                    return;
                }

                var everyFrame = how.Always && !op.Conditional;
                var inLoop = how.InLoop || op.InLoop;
                var heavy = op.Kind is "gpu" or "shader" or "file" or "os";
                findings.Add(new FrameCostFinding
                {
                    State = heavy
                        ? everyFrame ? FrameCostState.Problem : FrameCostState.Warning
                        : everyFrame ? FrameCostState.Warning : FrameCostState.Info,
                    Kind = KindText(op.Kind),
                    Call = op.Name,
                    Function = NameOf(op.Function),
                    Text = op.Text,
                    Location = op.Location,
                    EveryFrame = everyFrame,
                    InLoop = inLoop,
                    Path = path,
                    Explanation = Explain(op.Kind, everyFrame, inLoop),
                });
            }

            List<FrameStep> Path(string usr, Reach how)
            {
                var steps = new List<FrameStep>();
                var current = how;
                var guard = 0;
                while (current.From is { } from && current.Site is { } site && guard++ < 64)
                {
                    steps.Add(new FrameStep { Function = NameOf(from), Location = site.Location, Conditional = site.Conditional, InLoop = site.InLoop });
                    if (!reach.TryGetValue(from, out var previous))
                    {
                        break;
                    }

                    current = previous;
                }

                steps.Reverse();
                steps.Add(new FrameStep { Function = NameOf(usr) });
                return steps;
            }

            result.Findings = findings
                .OrderByDescending(f => f.State)
                .ThenBy(f => KindOrder(f.Kind))
                .ThenBy(f => f.Location?.FilePath, StringComparer.OrdinalIgnoreCase)
                .ThenBy(f => f.Location?.Line ?? 0)
                .ToList();

            var problems = findings.Count(f => f.State == FrameCostState.Problem);
            var warnings = findings.Count(f => f.State == FrameCostState.Warning);
            var roots = result.GuessedRoots
                ? F($"メインループが見つからないので、名前が Update・Draw などのメンバ関数 {result.Roots.Count} 個から")
                : F($"メインループ（{(string.Join("、", result.Roots.Select(r => $"{r.Function} {System.IO.Path.GetFileName(r.Location?.FilePath)}:{r.Location?.Line}")))}）から");
            result.Message = F($"{roots}たどった関数 {result.ReachedFunctions} 個（毎フレーム必ず {result.EveryFrameFunctions} 個）。重い処理: × {problems}・! {warnings}");
            result.Succeeded = true;
            return result;
        }
        finally
        {
            result.ElapsedMilliseconds = stopwatch.Elapsed.TotalMilliseconds;
        }
    }

    private static string KindText(string kind) => kind switch
    {
        "gpu" => L("GPU のリソースを作る"),
        "shader" => L("シェーダーのコンパイル"),
        "file" => L("ファイルを読む"),
        "os" => L("OS のオブジェクトを作る"),
        "alloc" => L("メモリの確保"),
        "log" => L("デバッグ出力"),
        _ => kind,
    };

    /// <summary>種類の並び順。KindLabel で訳した後の文字と比べる。</summary>
    private static readonly string[] KindOrderLabels = { "シェーダーのコンパイル", "GPU のリソースを作る", "ファイルを読む", "OS のオブジェクトを作る", "メモリの確保" };

    private static int KindOrder(string text)
    {
        var index = Array.FindIndex(KindOrderLabels, label => L(label) == text);
        return index < 0 ? KindOrderLabels.Length : index;
    }

    private static string Explain(string kind, bool everyFrame, bool inLoop)
    {
        var what = kind switch
        {
            "gpu" => F($"GPU のリソース（バッファ・テクスチャ・ヒープ・PSO など）を作っています。作るのは重く（1 回で数 ms かかることもある）、作り直すたびに前のものを捨てるとメモリが増え続けたり、GPU が使っている最中に解放してエラーになったりします。初期化で 1 回作って使い回してください。"),
            "shader" => L("シェーダーをコンパイルしています。1 回で数十〜数百 ms かかり、フレームが止まります。初期化で 1 回だけにしてください。"),
            "file" => L("ファイルを読んでいます。ディスクを読むのは遅く、フレームが止まります。初期化で読んでおくか、読み込み済みなら読まない（キャッシュ）ようにしてください。"),
            "os" => L("OS のオブジェクト（イベント・スレッドなど）を作っています。CloseHandle しないとハンドルが増え続けます。初期化で 1 回作って使い回してください。"),
            "alloc" => F($"メモリを確保しています（new・make_unique など）。毎フレーム確保と解放を繰り返すと遅くなり、delete を忘れるとメモリが増え続けます。使い回せるなら、メンバに持っておく・reserve しておくなどで確保を減らせます。"),
            "log" => L("OutputDebugString を呼んでいます。デバッガをつないでいると 1 回ごとに重く、出力ウィンドウもあふれます（D3D12 のメッセージが埋もれる）。"),
            _ => "",
        };

        var when = everyFrame
            ? L("メインループから条件を通らずに来るので、毎フレーム必ず通ります。")
            : F($"途中に条件（if など）があるので、毎フレームではないかもしれません。最初の 1 回だけ・読み込み済みなら飛ばす、などになっていれば問題ありません。その条件が毎フレーム成り立っていないか確かめてください。");
        return what + when + (inLoop ? L("途中にループがあるので、1 フレームに何回も通ります。") : "");
    }
}
