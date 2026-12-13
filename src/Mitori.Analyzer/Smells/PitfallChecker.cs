using System.Globalization;
using System.Text.RegularExpressions;
using Mitori.Analyzer.Calls;
using Mitori.Analyzer.Diagrams;
using Mitori.Analyzer.Indexing;
using Mitori.Analyzer.Performance;
using Mitori.Protocol;
using Mitori.Protocol.Smells;
using static Mitori.Localization.Text;

namespace Mitori.Analyzer.Smells;

/// <summary>
/// 「エラーは出ないけど動きがおかしい」を、索引の材料（PitfallFacts）から探す。
/// 描画（定数バッファの上書き・バリア・GPU が使っている間の解放・デスクリプタ・何も描かれない・行列の向き）、
/// メモリ（memcpy・memset の大きさ・Map した先からのはみ出し）、通信（メインのスレッドで待つ・証明書・http://・閉じ忘れ・API キー）。
/// </summary>
/// <remarks>
/// 関数をまたいだ実行の順番は分からないので、1 つの関数の中の順番と、プロジェクト全体に「あるか・無いか」で判定する。
/// 確かに言えるものだけを ×、条件しだいのものを ! にする。
/// </remarks>
internal static partial class PitfallChecker
{
    private const int MaxEvidence = 12;

    public sealed record Result(List<SmellFinding> Findings, string Note);

    /// <summary>判定に使う材料をまとめたもの。</summary>
    private sealed class Input
    {
        public Input(ProjectIndex project, SmellRequest request)
        {
            Project = project;
            Request = request;
            var facts = project.PitfallFacts;
            Calls = facts.SelectMany(f => f.Calls).ToList();
            Assigns = facts.SelectMany(f => f.Assigns).ToList();
            Vars = facts.SelectMany(f => f.Vars).ToList();
            Literals = facts.SelectMany(f => f.Literals).ToList();
            ByFunction = Calls.Cast<PitEvent>().Concat(Assigns).Concat(Vars).Concat(Literals)
                .Where(e => e.Function.Length > 0)
                .GroupBy(e => e.Function, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.OrderBy(e => e.Order).ToList(), StringComparer.Ordinal);
        }

        public ProjectIndex Project { get; }
        public SmellRequest Request { get; }
        public List<PitCall> Calls { get; }
        public List<PitAssign> Assigns { get; }
        public List<PitVar> Vars { get; }
        public List<PitLiteral> Literals { get; }

        /// <summary>関数ごとの出来事（書いてある順）。</summary>
        public Dictionary<string, List<PitEvent>> ByFunction { get; }

        private FrameReach? reach;

        /// <summary>ゲームループから届く関数（はじめて使うときに作る）。</summary>
        public FrameReach Reach => reach ??= FrameReach.Build(Project, Calls);
    }

    public static Result Check(ProjectIndex project, SmellRequest request, CancellationToken cancellationToken)
    {
        var input = new Input(project, request);
        var findings = new List<SmellFinding>();
        if (input.Calls.Count + input.Assigns.Count + input.Literals.Count == 0)
        {
            return new Result(findings, L("描画・メモリ・通信: 索引に材料がまだ無い"));
        }

        var checks = new Action<Input, List<SmellFinding>>[]
        {
            CheckSharedConstantBuffer, CheckBarriers, CheckGpuLifetime, CheckDescriptors, CheckNothingDrawn, CheckMatrixLayout,
            CheckMemoryCopies, CheckMappedOverflow,
            CheckNetwork, CheckSecrets,
        };
        foreach (var check in checks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                check(input, findings);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                Console.Error.WriteLine(F($"描画・メモリ・通信の判定の一部を飛ばしました（{check.Method.Name}）: {e.Message}"));
            }
        }

        return new Result(findings, F($"描画・メモリ・通信: 呼び出し {input.Calls.Count}・代入 {input.Assigns.Count}・文字列 {input.Literals.Count}"));
    }

    // ---- 指摘を作る ----

    private static SmellFinding Finding(SmellLevel level, string category, string title, string reason, PitEvent at, string key, IEnumerable<(string Kind, PitEvent Event)> evidence)
    {
        var finding = new SmellFinding
        {
            Level = level,
            Category = category,
            Title = title,
            Reason = reason,
            Location = at.Location,
            Key = "pit|" + key,
        };
        foreach (var (kind, item) in evidence.Take(MaxEvidence))
        {
            finding.Evidence.Add(new SmellEvidence { Kind = kind, Text = item.Text, Location = item.Location });
        }

        return finding;
    }

    private static string FileOf(PitEvent e) => Path.GetFileName(e.Location?.FilePath ?? "");

    private static string Where(PitEvent e) => e.FunctionName.Length > 0 ? $"（{e.FunctionName}）" : "";

    // ---- 文字の小道具 ----

    private static readonly Regex Spaces = new(@"\s+", RegexOptions.Compiled);

    /// <summary>比べるための式の形（空白・this->・.Get()・&amp;・末尾の _ を取る）。</summary>
    private static string Norm(string text)
    {
        var s = Spaces.Replace(text, "");
        s = s.Replace("this->", "", StringComparison.Ordinal).Replace(".Get()", "", StringComparison.Ordinal).Replace(".get()", "", StringComparison.Ordinal);
        s = s.TrimStart('&', '*', '(').TrimEnd(')');
        return s;
    }

    /// <summary>式のいちばん後ろの名前（"dxCommon_->srvHeap_" → "srvHeap"）。</summary>
    private static string LastName(string text)
    {
        var s = Norm(text);
        var cut = Math.Max(s.LastIndexOf("->", StringComparison.Ordinal) is var a and >= 0 ? a + 2 : 0, s.LastIndexOf('.') + 1);
        s = s[cut..];
        var bracket = s.IndexOf('[');
        if (bracket > 0)
        {
            s = s[..bracket];
        }

        return s.TrimEnd('_');
    }

    private static bool IsNullText(string text) => Spaces.Replace(text, "") is "nullptr" or "NULL" or "0" or "{}";

    private static long? Int(string? value) =>
        value is not null && long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;

    private static double? Number(string? value) =>
        value is not null && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : null;

    private static bool IsCommandList(PitCall call) => call.Parent.StartsWith("ID3D12GraphicsCommandList", StringComparison.Ordinal);

    /// <summary>GPU を待つ呼び出し（WaitForSingleObject・SetEventOnCompletion(…, nullptr)・自作の WaitForGPU など）。</summary>
    private static bool IsWait(PitCall call) =>
        call.Name is "WaitForSingleObject" or "WaitForSingleObjectEx" or "WaitForMultipleObjects"
        || call.Name == "SetEventOnCompletion" && call.Args.Count >= 2 && IsNullText(call.Args[1])
        || call.User && Regex.IsMatch(call.Name, "(?i)(wait|flush|sync)");

    // ---- ゲームループから届く関数 ----

    /// <summary>
    /// ゲームループ（毎フレーム回るループ）から呼ばれる関数。FrameCostChecker と同じたどり方で、
    /// スレッドに渡したラムダの中の呼び出しはたどらない（そこから先はメインのスレッドではない）。
    /// </summary>
    internal sealed class FrameReach
    {
        private const int MaxFunctions = 20000;
        private static readonly string[] RootNames = { "Update", "Draw", "Render", "Tick", "PreDraw", "PostDraw" };

        private readonly Dictionary<string, (bool Always, string? From)> reached = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> names = new(StringComparer.Ordinal);

        /// <summary>ゲームループを持つ関数（WinMain・Game::Run など）。</summary>
        public HashSet<string> LoopFunctions { get; } = new(StringComparer.Ordinal);

        /// <summary>スレッドに渡したラムダからしか呼ばれない関数（メインのスレッドでは動かない）。</summary>
        public HashSet<string> ThreadOnly { get; } = new(StringComparer.Ordinal);

        /// <summary>ゲームループが見つからず、名前（Update・Draw…）から始めた。</summary>
        public bool Guessed { get; private set; }

        public bool IsReached(string usr, out bool always)
        {
            if (reached.TryGetValue(usr, out var how))
            {
                always = how.Always;
                return true;
            }

            always = false;
            return false;
        }

        /// <summary>ゲームループからこの関数までの道すじ（"WinMain → GameScene::Update → Ranking::Fetch"）。</summary>
        public string PathTo(string usr)
        {
            var steps = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var current = usr; current is not null && seen.Add(current) && steps.Count < 8;)
            {
                steps.Add(names.GetValueOrDefault(current, "?"));
                current = reached.TryGetValue(current, out var how) ? how.From : null;
            }

            steps.Reverse();
            return string.Join(" → ", steps);
        }

        public static FrameReach Build(ProjectIndex project, List<PitCall> pitCalls)
        {
            var result = new FrameReach();
            var facts = project.FrameFacts;
            var functions = project.Calls.Functions;
            foreach (var (usr, model) in functions)
            {
                result.names[usr] = model.Name;
            }

            // スレッドに渡したラムダの中の呼び出し（呼ぶ関数 → 呼ばれる関数）はたどらない。
            var threadEdges = pitCalls.Where(c => c.InThread && c.User && c.Callee.Length > 0)
                .Select(c => (c.Function, c.Callee)).ToHashSet();
            // 呼ばれる所が全部スレッドの中（か、スレッドの中からしか呼ばれない関数の中）なら、その関数もスレッドの中。
            var callers = facts.SelectMany(f => f.Calls).GroupBy(c => c.Callee, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Select(c => c.Caller).ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
            foreach (var (caller, callee) in threadEdges)
            {
                result.ThreadOnly.Add(callee);
            }

            for (var changed = true; changed;)
            {
                changed = false;
                foreach (var usr in result.ThreadOnly.ToList())
                {
                    var from = callers.GetValueOrDefault(usr) ?? new HashSet<string>(StringComparer.Ordinal);
                    if (from.Any(caller => !threadEdges.Contains((caller, usr)) && !result.ThreadOnly.Contains(caller)))
                    {
                        result.ThreadOnly.Remove(usr);
                        changed = true;
                    }
                }

                foreach (var (callee, from) in callers)
                {
                    if (!result.ThreadOnly.Contains(callee) && from.Count > 0 && from.All(result.ThreadOnly.Contains))
                    {
                        result.ThreadOnly.Add(callee);
                        changed = true;
                    }
                }
            }

            var callsByCaller = facts.SelectMany(f => f.Calls)
                .Where(c => !threadEdges.Contains((c.Caller, c.Callee)))
                .GroupBy(c => c.Caller, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
            var loops = facts.SelectMany(f => f.Loops).GroupBy(l => l.Key, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
            foreach (var loop in loops)
            {
                result.LoopFunctions.Add(loop.Function);
                result.names.TryAdd(loop.Function, loop.FunctionName);
            }

            var dispatch = new VirtualDispatch(ClassIndex.FromExternal(project.Classes));
            var always = new Queue<string>();
            var sometimes = new Queue<(string Usr, bool Always, string From)>();

            void Enqueue(string usr, bool isAlways, string? from)
            {
                if (result.reached.ContainsKey(usr) || result.LoopFunctions.Contains(usr) || result.reached.Count >= MaxFunctions)
                {
                    return;
                }

                if (isAlways)
                {
                    result.reached[usr] = (true, from);
                    always.Enqueue(usr);
                }
                else
                {
                    sometimes.Enqueue((usr, false, from ?? ""));
                }
            }

            void Follow(string from, bool isAlways, IEnumerable<FrameCallSite> sites)
            {
                foreach (var site in sites)
                {
                    foreach (var target in dispatch.TargetsOf(site.Callee).Prepend(site.Callee).Distinct(StringComparer.Ordinal).Take(64))
                    {
                        Enqueue(target, isAlways && !site.Conditional, from);
                    }
                }
            }

            if (loops.Count > 0)
            {
                foreach (var loop in loops)
                {
                    Follow(loop.Function, true, callsByCaller.GetValueOrDefault(loop.Function, new List<FrameCallSite>()).Where(c => c.GameLoop == loop.Key));
                }
            }
            else
            {
                result.Guessed = true;
                foreach (var (usr, model) in functions)
                {
                    var name = model.Name[(model.Name.LastIndexOf("::", StringComparison.Ordinal) is var i and >= 0 ? i + 2 : 0)..];
                    if (model.ClassKey is not null && RootNames.Contains(name))
                    {
                        Enqueue(usr, true, null);
                    }
                }
            }

            while (always.Count > 0 || sometimes.Count > 0)
            {
                string usr;
                if (always.Count > 0)
                {
                    usr = always.Dequeue();
                }
                else
                {
                    var (candidate, _, from) = sometimes.Dequeue();
                    if (result.reached.ContainsKey(candidate) || result.reached.Count >= MaxFunctions)
                    {
                        continue;
                    }

                    result.reached[candidate] = (false, from.Length > 0 ? from : null);
                    usr = candidate;
                }

                if (callsByCaller.TryGetValue(usr, out var sites))
                {
                    Follow(usr, result.reached[usr].Always, sites);
                }
            }

            return result;
        }
    }
}
