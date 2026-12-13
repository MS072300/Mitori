using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Mitori.Protocol;
using Mitori.ValueHistory;
using Microsoft.VisualStudio.Shell;
using static Mitori.Localization.Text;

namespace Mitori.Debugging
{
    internal enum ConditionState
    {
        /// <summary>まだ止まっていない。</summary>
        NotChecked,

        /// <summary>成り立っている。</summary>
        Holds,

        /// <summary>破れている（式が false）。</summary>
        Broken,

        /// <summary>止まった場所では評価できない（別のクラスのメンバ変数など）。</summary>
        Unavailable,
    }

    /// <summary>条件チェックの 1 行。</summary>
    internal sealed class ConditionItem : INotifyPropertyChanged
    {
        private ConditionState state;
        private string lastChecked = "";
        private int brokenCount;
        private string brokenRange = "";

        public ConditionItem(string expression, bool hasCall)
        {
            Expression = expression;
            HasCall = hasCall;
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public string Expression { get; }

        /// <summary>関数呼び出しを含む（止まるたびにその関数が実行される）。</summary>
        public bool HasCall { get; }

        public ConditionState State
        {
            get => state;
            set
            {
                state = value;
                Changed(nameof(State));
                Changed(nameof(StateText));
            }
        }

        public string StateText => State switch
        {
            ConditionState.Holds => L("○ 成り立つ"),
            ConditionState.Broken => L("× 破れている"),
            ConditionState.Unavailable => L("－ ここでは見えない"),
            _ => L("まだ"),
        };

        /// <summary>最後に評価できた場所。</summary>
        public string LastChecked
        {
            get => lastChecked;
            set
            {
                lastChecked = value;
                Changed(nameof(LastChecked));
            }
        }

        /// <summary>成り立つ → 破れる に変わった回数。</summary>
        public int BrokenCount
        {
            get => brokenCount;
            set
            {
                brokenCount = value;
                Changed(nameof(BrokenCount));
            }
        }

        /// <summary>最後に破れたときの「成り立っていた場所 → 破れていた場所」。この間のどこかで破れた。</summary>
        public string BrokenRange
        {
            get => brokenRange;
            set
            {
                brokenRange = value;
                Changed(nameof(BrokenRange));
            }
        }

        /// <summary>最後に破れているのを見つけた場所（ダブルクリックで移動）。</summary>
        public SourceLocation? BrokenAt { get; set; }

        /// <summary>最後に成り立っているのを見た場所。</summary>
        public SourceLocation? LastHeldAt { get; set; }

        public string Tip =>
            Expression
            + (HasCall ? L("\n※関数呼び出しを含むので、止まるたびにその関数が実行されます（値を変える関数は書かないでください）") : "")
            + L("\nダブルクリックで、最後に破れているのを見つけた場所へ移動");

        private void Changed(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    /// <summary>
    /// 条件チェック。「hp &gt;= 0」のような条件を登録しておき、止まるたびに評価して、破れたら知らせる。
    /// </summary>
    /// <remarks>
    /// 評価するのは止まったときだけ（ウォッチウィンドウと同じ）なので、実行中の負荷はゼロ。条件が無ければ何もしない。
    /// 破れたら、直前に成り立っていた場所と、破れているのを見つけた場所を残す（その間の実行で破れた）。
    /// 変更箇所の記録（履歴タブ）と合わせると、どの行で破れたかまで絞り込める。
    /// </remarks>
    internal sealed class ConditionChecker : IDisposable
    {
        public const int MaxConditions = 10;

        // 代入（== != <= >= 以外の =）・++・-- を含む式は、評価するたびに値を書き換えてしまうので受け付けない。
        private static readonly Regex Assignment = new Regex(@"(?<![=!<>])=(?!=)|\+\+|--", RegexOptions.Compiled);

        private readonly DebuggerEventHub debugger;
        private readonly ValueHistoryLog history;

        public ConditionChecker(DebuggerEventHub debugger, ValueHistoryLog history)
        {
            this.debugger = debugger;
            this.history = history;
            debugger.BreakEntered += OnBreakEntered;
        }

        /// <summary>条件が、成り立つ（または未確認）から破れるに変わった。</summary>
        public event Action<ConditionItem, DebuggerBreakEventArgs>? ConditionBroken;

        public event EventHandler? StatusChanged;

        public ObservableCollection<ConditionItem> Items { get; } = new ObservableCollection<ConditionItem>();

        public string Status { get; private set; } = L("止まるたびに条件を評価して、破れたら知らせます（実行中は何もしません）。");

        public int BrokenNow => Items.Count(i => i.State == ConditionState.Broken);

        /// <returns>追加できなければ、その理由。</returns>
        public string? Add(string expression)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            expression = expression.Trim();
            if (expression.Length == 0)
            {
                return L("条件が空です。");
            }

            if (Assignment.IsMatch(expression))
            {
                return L("代入（=、+= など）・++・-- を含む条件は使えません（止まるたびに値が書き換わってしまうため）。比べるときは == を使ってください。");
            }

            if (Items.Any(i => i.Expression == expression))
            {
                return F($"{expression} はもう登録しています。");
            }

            if (Items.Count >= MaxConditions)
            {
                return F($"条件は {MaxConditions} 個までです（止まるたびの評価が遅くならないように）。");
            }

            var item = new ConditionItem(expression, expression.IndexOf('(') >= 0 && Regex.IsMatch(expression, @"\w\s*\("));
            Items.Add(item);

            // 止まっている間に足したなら、すぐ確かめる。
            if (debugger.IsInBreakMode)
            {
                Evaluate(item, debugger.LastBreak);
                StatusChanged?.Invoke(this, EventArgs.Empty);
            }

            return null;
        }

        public void ResetCounts()
        {
            foreach (var item in Items)
            {
                item.BrokenCount = 0;
                item.BrokenRange = "";
                item.BrokenAt = null;
            }
        }

        public void Dispose() => debugger.BreakEntered -= OnBreakEntered;

        private void OnBreakEntered(object sender, DebuggerBreakEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (Items.Count == 0)
            {
                return;
            }

            foreach (var item in Items.ToList())
            {
                Evaluate(item, e);
            }

            var where = Describe(e.Location);
            var broken = BrokenNow;
            var unavailable = Items.Count(i => i.State == ConditionState.Unavailable);
            Status = F($"{where} で停止: {Items.Count} 個を評価、{((broken > 0 ? F($"破れている {broken} 個") : L("すべて成り立つ")))}{((unavailable > 0 ? F($"（ここでは見えない {unavailable} 個）") : ""))}");
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }

        private void Evaluate(ConditionItem item, DebuggerBreakEventArgs? e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            // bool にしてから評価する（ポインタや数値の条件も true / false で返ってくる）。
            var value = debugger.TryEvaluate($"(bool)({item.Expression})");
            var location = e?.Location;
            var holds = value switch
            {
                "true" => true,
                "false" => false,
                _ => (bool?)null,
            };

            if (holds is null)
            {
                // 見えない場所では、前の結果を消さずに「見えない」とだけ出す（破れたままなら破れたまま数える）。
                if (item.State != ConditionState.Broken)
                {
                    item.State = ConditionState.Unavailable;
                }

                return;
            }

            item.LastChecked = Describe(location) + (e?.FunctionName is { } f ? $"（{ShortFunction(f)}）" : "");
            if (holds == true)
            {
                if (item.State == ConditionState.Broken)
                {
                    history.AddSnapshot(L("条件"), F($"条件: {item.Expression}"), L("成り立つ"), location, e?.FunctionName);
                }

                item.State = ConditionState.Holds;
                item.LastHeldAt = location;
                return;
            }

            if (item.State == ConditionState.Broken)
            {
                return;
            }

            // 成り立つ（または未確認）→ 破れる。直前に成り立っていた場所との間で破れた。
            item.State = ConditionState.Broken;
            item.BrokenCount++;
            item.BrokenAt = location;
            item.BrokenRange = item.LastHeldAt is { } held
                ? F($"{Describe(held)} では成り立っていた → {Describe(location)} で破れていた")
                : F($"{Describe(location)} で破れていた（それまで成り立っているのを見ていない）");
            history.AddSnapshot(L("条件"), F($"条件: {item.Expression}"), L("破れた"), location, e?.FunctionName);
            if (e is not null)
            {
                ConditionBroken?.Invoke(item, e);
            }
        }

        private static string Describe(SourceLocation? location) =>
            location is null ? L("(ソースなし)") : $"{Path.GetFileName(location.FilePath)}:{location.Line}";

        /// <summary>"DirectXGame.exe!GameScene::Update(float dt) 行 12" → "GameScene::Update"。</summary>
        internal static string ShortFunction(string function)
        {
            var name = function;
            var bang = name.IndexOf('!');
            if (bang >= 0)
            {
                name = name.Substring(bang + 1);
            }

            var paren = name.IndexOf('(');
            return paren > 0 ? name.Substring(0, paren) : name;
        }
    }
}
