using System;
using System.Collections.ObjectModel;
using System.Linq;
using Mitori.Debugging;
using Microsoft.VisualStudio.Shell;
using static Mitori.Localization.Text;

namespace Mitori.ValueHistory
{
    /// <summary>
    /// 止まるたびの記録。監視リストの式を、ブレークポイントやステップで止まるたびに評価して履歴に足す。
    /// </summary>
    /// <remarks>
    /// 評価するのは止まったときだけなので、実行中（ゲームが動いている間）の負荷はゼロ。
    /// 監視リストが空なら、止まっても何もしない。
    /// </remarks>
    internal sealed class WatchRecorder : IDisposable
    {
        /// <summary>止まるたびに評価する式の上限。式 1 つの評価に数 ms〜数十 ms かかるため。</summary>
        public const int MaxExpressions = 10;

        private readonly DebuggerEventHub debugger;
        private readonly ValueHistoryLog history;
        private readonly TracepointRecorder tracepoints;

        public WatchRecorder(DebuggerEventHub debugger, ValueHistoryLog history, TracepointRecorder tracepoints)
        {
            this.debugger = debugger;
            this.history = history;
            this.tracepoints = tracepoints;
            debugger.BreakEntered += OnBreakEntered;
        }

        public event EventHandler? StatusChanged;

        public ObservableCollection<string> Expressions { get; } = new ObservableCollection<string>();

        /// <summary>最後に止まったときの評価結果の要約。</summary>
        public string Status { get; private set; } = L("止まるたびに監視リストの式を評価して、値が変わったら記録します。");

        /// <returns>追加できなければ、その理由。</returns>
        public string? Add(string expression)
        {
            expression = expression.Trim();
            if (expression.Length == 0)
            {
                return L("式が空です。");
            }

            if (Expressions.Contains(expression))
            {
                return F($"{expression} はもう監視しています。");
            }

            if (Expressions.Count >= MaxExpressions)
            {
                return F($"監視できる式は {MaxExpressions} 個までです（止まるたびの評価が遅くならないように）。");
            }

            Expressions.Add(expression);
            return null;
        }

        public void Dispose() => debugger.BreakEntered -= OnBreakEntered;

        private void OnBreakEntered(object sender, DebuggerBreakEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            // 止まるまでの間に通った変更箇所の記録を、先に取り込む（時系列の順番を正しくするため）。
            tracepoints.Flush();

            if (Expressions.Count == 0)
            {
                return;
            }

            var changed = 0;
            var unavailable = 0;
            foreach (var expression in Expressions.ToList())
            {
                // その場所で見えない変数（別の関数のローカル変数など）は記録しない。
                // 「評価できない」を記録すると、関数を出入りするたびに行が増えて見づらくなるため。
                var value = debugger.TryEvaluate(expression);
                if (value is null)
                {
                    unavailable++;
                    continue;
                }

                if (history.AddSnapshot(e.Reason, expression, value, e.Location, e.FunctionName))
                {
                    changed++;
                }
            }

            var where = e.Location is null ? L("(ソースなし)") : $"{System.IO.Path.GetFileName(e.Location.FilePath)}({e.Location.Line})";
            Status = F($"{where} で停止: {Expressions.Count} 式を評価、変化 {changed}{((unavailable > 0 ? F($"、この場所では見えない式 {unavailable}") : ""))}");
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}
