using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Mitori.Debugging;
using Mitori.Infrastructure;
using Mitori.Protocol;
using Mitori.Protocol.Graphs;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using static Mitori.Localization.Text;

namespace Mitori.ToolWindows
{
    /// <summary>
    /// デバッガで止まったときにすること。どれも止まったときだけ動き、実行中（ゲームが動いている間）は何もしない。
    /// </summary>
    public partial class MitoriToolWindowControl
    {
        // ---- フローチャート上の実行位置 ----

        /// <summary>今のフローチャートの関数で止まった行（古い順）。通った道（丸の数字）に使う。</summary>
        private readonly List<int> executionLines = new List<int>();

        /// <summary>executionLines がどの関数のものか（フローチャートの題名）。</summary>
        private string? executionFunction;

        /// <summary>最後に止まった場所。</summary>
        private SourceLocation? lastBreakLocation;

        private bool isDebuggeeRunning;

        // 止まった関数を描いている途中か。その間にまた止まったら、終わってから最後の場所でやり直す。
        private bool followInProgress;
        private SourceLocation? pendingFollow;

        // 描けなかった関数（本体の無いファイルなど）。ステップのたびに解析し直さないよう覚えておく。
        private string? lastFollowFailure;

        /// <summary>止まった通った道として覚える回数の上限。</summary>
        private const int MaxExecutionSteps = 200;

        private void InitializeDebugging()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            package.Debugger.BreakEntered += (_, e) => OnDebuggerBreak(e);
            package.Debugger.Resumed += (_, _) => OnDebuggerResumed();
            package.Debugger.DebuggingEnded += (_, _) => OnDebuggingEnded();

            ConditionList.ItemsSource = package.Conditions.Items;
            ConditionStatusText.Text = package.Conditions.Status;
            package.Conditions.StatusChanged += (_, _) => ShowConditionStatus();
            package.Conditions.ConditionBroken += OnConditionBroken;
            package.Conditions.Items.CollectionChanged += (_, _) => ShowConditionStatus();
        }

        private void OnDebuggerBreak(DebuggerBreakEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            isDebuggeeRunning = false;
            lastBreakLocation = e.Location;
            UpdateFlowExecution(e);
            ScheduleValueRead();
            UpdateComButtons();
            OnSnapshotBreak(e);
            OnMathBreak();
            OnBufferBreak();
            OnLeakBreak(e);
            OnD3dBreak();
            OnStateMachineBreak();
            OnObjectGraphBreak();
        }

        /// <summary>
        /// 止まったときの「今の値」（追跡の一覧・クラス図の詳細欄）を読む予約。
        /// 式は 1 つずつデバッガに聞く（1 つ数〜数十 ms、多いと 80 個）ので、止まるたびに全部読むとステップ実行が遅くなる。
        /// そこで、(1) VS が止まった画面を描き終えてから読む、(2) 続けてステップしたら最後に止まった所だけ読む、
        /// (3) 見えているタブの分だけ読み、ほかはタブを開いたときに読む。
        /// </summary>
        private void ScheduleValueRead()
        {
            trackingValuesStale = true;
            classValuesStale = true;
            var generation = ++valueReadGeneration;
            package.JoinableTaskFactory.RunAsync(async () =>
            {
                await Task.Delay(ValueReadDelayMilliseconds, package.DisposalToken);
                await package.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
                if (generation == valueReadGeneration)
                {
                    ReadVisibleValues();
                }
            }).FileAndForget("Mitori/ReadValues");
        }

        /// <summary>止まっていて、まだ読んでいない値のうち、見えているタブの分を読む。</summary>
        private void ReadVisibleValues()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (package.Debugger.LastBreak is null || !IsVisible || navGroups.Count == 0)
            {
                return;
            }

            if (trackingValuesStale && TrackingTab.IsSelected)
            {
                trackingValuesStale = false;
                UpdateTrackingValues();
            }

            if (classValuesStale && ClassDiagramTab.IsSelected)
            {
                classValuesStale = false;
                UpdateClassValues();
            }
        }

        private void OnDebuggerResumed()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            isDebuggeeRunning = true;
            valueReadGeneration++;
            ShowFlowExecution();
            UpdateTrackingValues();
            UpdateClassValues();
            UpdateComButtons();
            OnSnapshotResumed();
            OnMathResumed();
            OnBufferResumed();
            OnStateMachineResumed();
            OnObjectGraphResumed();
        }

        private void OnDebuggingEnded()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            isDebuggeeRunning = false;
            UpdateTrackingValues();
            UpdateClassValues();
            UpdateComButtons();
            OnSnapshotDebuggingEnded();
            OnMathResumed();
            OnBufferResumed();
            OnLeakDebuggingEnded();
            OnStateMachineDebuggingEnded();
            OnObjectGraphResumed();
            ReadLiveObjectReportLater();
            ReadD3dLater();
            lastBreakLocation = null;
            executionLines.Clear();
            executionFunction = null;
            lastFollowFailure = null;
            ShowFlowExecution();
        }

        private void UpdateFlowExecution(DebuggerBreakEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (e.Location is not { } location)
            {
                ShowFlowExecution();
                return;
            }

            // 今のフローチャートの中で止まったなら、描き直さずに印だけ動かす。
            if (flowchart.CurrentGraph is { } graph && NodeAtLine(graph, location.FilePath, location.Line) is not null)
            {
                AddExecutionLine(graph.Title, location.Line);
                ShowFlowExecution();
                return;
            }

            // 別の関数で止まった: 「フロー」タブを見ているときだけ、その関数を描く（見ていないなら解析もしない）。
            var failureKey = location.FilePath + "|" + e.FunctionName;
            if (FlowFollowBox.IsChecked == true && FlowchartTab.IsSelected && IsVisible && failureKey != lastFollowFailure)
            {
                FollowExecution(location, failureKey);
            }

            ShowFlowExecution();
        }

        private void FollowExecution(SourceLocation location, string failureKey)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (followInProgress)
            {
                pendingFollow = location;
                return;
            }

            followInProgress = true;
            package.JoinableTaskFactory.RunAsync(async () =>
            {
                try
                {
                    await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                    ExecutionText.Text = L("止まった関数のフローチャートを作成中…");
                    var options = ReadFlowOptions();
                    var (result, metrics) = await analyzer.FlowchartAtLocationAsync(options, location, package.DisposalToken);

                    await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                    if (!result.Succeeded || result.Graph is null)
                    {
                        lastFollowFailure = failureKey;
                        ExecutionText.Text = F($"止まった関数は描けません: {((result.Message ?? ""))}");
                        return;
                    }

                    // 描いている間に実行が進んでいたら、最後に止まった場所の印にする。
                    lastFollowFailure = null;
                    lastFlowRequest = options;
                    executionFunction = result.Graph.Title;
                    executionLines.Clear();
                    if (lastBreakLocation is { } latest && !isDebuggeeRunning)
                    {
                        executionLines.Add(latest.Line);
                    }

                    RenderMetrics(metrics);
                    RenderFlowchart(result);
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                    lastFollowFailure = failureKey;
                    ExecutionText.Text = F($"止まった関数は描けません: {ex.Message}");
                }
                finally
                {
                    await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                    followInProgress = false;
                    if (pendingFollow is { } next)
                    {
                        pendingFollow = null;
                        if (flowchart.CurrentGraph is not { } graph || NodeAtLine(graph, next.FilePath, next.Line) is null)
                        {
                            FollowExecution(next, next.FilePath + "|");
                        }
                    }
                }
            }).FileAndForget("Mitori/FollowExecution");
        }

        private void AddExecutionLine(string function, int line)
        {
            if (executionFunction != function)
            {
                executionFunction = function;
                executionLines.Clear();
            }

            // 同じ行で続けて止まった（同じ箱の中のステップなど）ときは、道を伸ばさない。
            if (executionLines.Count == 0 || executionLines[executionLines.Count - 1] != line)
            {
                executionLines.Add(line);
                if (executionLines.Count > MaxExecutionSteps)
                {
                    executionLines.RemoveAt(0);
                }
            }
        }

        /// <summary>今のフローチャートに、止まった場所の印を描き直す。</summary>
        private void ShowFlowExecution()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var graph = flowchart.CurrentGraph;
            if (graph is null || executionFunction != graph.Title || executionLines.Count == 0)
            {
                flowchart.ClearExecution();
                nsChart.ShowExecution(null);
                if (!followInProgress)
                {
                    ExecutionText.Text = isDebuggeeRunning || lastBreakLocation is null ? "" : L("この図の関数の外で止まっています");
                }

                return;
            }

            // 行 → 箱。同じ箱が続いたら 1 つにまとめる（まとめた四角の中を 1 行ずつ進んだときなど）。
            var trail = new List<string>();
            foreach (var line in executionLines)
            {
                if (NodeAtLine(graph, null, line) is { } node && (trail.Count == 0 || trail[trail.Count - 1] != node.Id))
                {
                    trail.Add(node.Id);
                }
            }

            var stoppedHere = !isDebuggeeRunning
                && lastBreakLocation is { } at
                && NodeAtLine(graph, at.FilePath, at.Line) is not null;
            flowchart.ShowExecution(trail, running: !stoppedHere);
            nsChart.ShowExecution(stoppedHere ? lastBreakLocation!.Line : (int?)null);
            ExecutionText.Text = stoppedHere
                ? F($"▶ {lastBreakLocation!.Line} 行目で停止（この関数で {trail.Count} 箱目）")
                : isDebuggeeRunning
                    ? L("実行中（印は最後に止まった場所）")
                    : L("この図の関数の外で止まっています（印は最後にこの関数で止まった場所）");
        }

        /// <summary>
        /// 止まった行に当たる箱。関数の範囲の外なら null。
        /// 箱の場所は文の始めの行なので、「その行より前で始まる箱のうち、いちばん後ろのもの」にする
        /// （まとめた四角の 2 行目以降や、複数行にまたがる文でも合う）。同じ行に箱が 2 つあれば先のもの（if と、その中の return など）。
        /// </summary>
        private static GraphNode? NodeAtLine(Graph graph, string? filePath, int line)
        {
            var start = graph.Nodes.FirstOrDefault(n => n.Attributes.TryGetValue("role", out var role) && role == "start");
            if (start?.Location is not { } startLocation
                || !start.Attributes.TryGetValue("lastLine", out var last) || !int.TryParse(last, out var lastLine)
                || line < startLocation.Line || line > lastLine
                || (filePath is not null && !SamePath(filePath, startLocation.FilePath)))
            {
                return null;
            }

            GraphNode? best = null;
            foreach (var node in graph.Nodes)
            {
                if (node.Location is { } at && at.Line <= line && SamePath(at.FilePath, startLocation.FilePath)
                    && (best is null || at.Line > best.Location!.Line))
                {
                    best = node;
                }
            }

            return best;
        }

        // ---- 値の取得（追跡の行と、クラスの詳細欄のメンバ変数） ----

        /// <summary>「今の値」を評価する行の上限（止まるたびの評価が遅くならないように）。</summary>
        private const int MaxValueEvaluations = 40;

        /// <summary>止まってから値を読み始めるまで。続けてステップしたときに途中の停止を読まないため。</summary>
        private const int ValueReadDelayMilliseconds = 60;

        private int valueReadGeneration;
        private bool trackingValuesStale;
        private bool classValuesStale;

        /// <summary>
        /// 追跡している変数の今の値と、止まっている関数の中の行の「今の値」。
        /// 止まっていない・ほかの関数の行は空にする（その行を実行したときの値ではないので）。
        /// </summary>
        private void UpdateTrackingValues()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var stop = package.Debugger.LastBreak;
            // 値を持つもの（変数・メンバ変数・引数）だけ。関数や型を評価してもアドレスなどが出るだけなので。
            if (stop is null || trackedTarget is not { Kind: Protocol.Symbols.SymbolKind.Variable or Protocol.Symbols.SymbolKind.Field or Protocol.Symbols.SymbolKind.Parameter })
            {
                TrackingValueText.Text = "";
                foreach (var row in allReferences)
                {
                    row.CurrentValue = "";
                }

                return;
            }

            var function = NormalizeFunction(stop.FunctionName);
            var targetValue = package.Debugger.TryEvaluate(trackedTarget.Name)
                ?? package.Debugger.TryEvaluate(trackedTarget.QualifiedName);
            TrackingValueText.Text = targetValue is null
                ? F($"今の値: {ConditionChecker.ShortFunction(stop.FunctionName ?? "")} からは見えません")
                : F($"今の値: {trackedTarget.Name} = {Shorten(targetValue)}");

            var evaluated = 0;
            var cache = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var row in allReferences)
            {
                if (function is null || NormalizeFunction(row.Container) != function
                    || row.AccessExpression is not { } expression || !IsSafeToRead(expression))
                {
                    row.CurrentValue = "";
                    continue;
                }

                if (!cache.TryGetValue(expression, out var value))
                {
                    value = evaluated++ < MaxValueEvaluations ? package.Debugger.TryEvaluate(expression) : null;
                    cache[expression] = value;
                }

                row.CurrentValue = value is null ? "" : Shorten(value);
            }
        }

        /// <summary>詳細欄のクラスのメンバ関数で止まっていれば、メンバ変数の今の値を出す。</summary>
        private void UpdateClassValues()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var stop = package.Debugger.LastBreak;
            var function = NormalizeFunction(stop?.FunctionName);
            if (stop is null || function is null || classDetails.ShownClass is not { } shown
                || !function.StartsWith(NormalizeFunction(shown) + "::", StringComparison.Ordinal))
            {
                classDetails.SetFieldValues(null, null);
                return;
            }

            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (name, isStatic) in classDetails.FieldNames.Take(MaxValueEvaluations))
            {
                if (package.Debugger.TryEvaluate(isStatic ? $"{shown}::{name}" : $"this->{name}") is { } value)
                {
                    values[name] = Shorten(value);
                }
            }

            classDetails.SetFieldValues(values, ConditionChecker.ShortFunction(stop.FunctionName ?? ""));
        }

        /// <summary>
        /// 関数名をそろえる。デバッガは "DirectXGame.exe!GameScene::Update(float) 行 12"、解析は "GameScene::Update"、
        /// テンプレートは "Pool&lt;Enemy&gt;::Get" と "Pool::Get" のように違うので、モジュール名・引数・テンプレート引数を外す。
        /// </summary>
        private static string? NormalizeFunction(string? function)
        {
            if (string.IsNullOrEmpty(function))
            {
                return null;
            }

            var name = ConditionChecker.ShortFunction(function!);
            var builder = new System.Text.StringBuilder(name.Length);
            var depth = 0;
            foreach (var c in name)
            {
                if (c == '<')
                {
                    depth++;
                }
                else if (c == '>' && depth > 0)
                {
                    depth--;
                }
                else if (depth == 0)
                {
                    builder.Append(c);
                }
            }

            return builder.ToString().Trim();
        }

        /// <summary>評価しても動きを変えない式か（関数呼び出し・代入・++/-- を含まない）。</summary>
        private static bool IsSafeToRead(string expression) =>
            expression.IndexOf('(') < 0
            && expression.IndexOf("++", StringComparison.Ordinal) < 0
            && expression.IndexOf("--", StringComparison.Ordinal) < 0
            && System.Text.RegularExpressions.Regex.IsMatch(expression, @"^[^=]*$|[=!<>]=");

        private static string Shorten(string value) => value.Length <= 80 ? value : value.Substring(0, 79) + "…";

        // ---- 条件チェック ----

        private void AddConditionButton_Click(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            AddCondition();
        }

        private void ConditionBox_KeyDown(object sender, KeyEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (e.Key == Key.Enter)
            {
                AddCondition();
                e.Handled = true;
            }
        }

        private void AddCondition()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var error = package.Conditions.Add(ConditionBox.Text);
            if (error is null)
            {
                ConditionBox.Clear();
                ShowConditionStatus();
            }
            else
            {
                ConditionStatusText.Text = error;
            }
        }

        private void RemoveConditionButton_Click(object sender, RoutedEventArgs e)
        {
            if (ConditionList.SelectedItem is ConditionItem item)
            {
                package.Conditions.Items.Remove(item);
            }
        }

        private void ResetConditionsButton_Click(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            package.Conditions.ResetCounts();
            ShowConditionStatus();
        }

        private void ConditionList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (ConditionList.SelectedItem is ConditionItem { BrokenAt: { } location })
            {
                DocumentNavigator.Open(package, location);
            }
        }

        private void ShowConditionStatus()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            ConditionStatusText.Text = package.Conditions.Status;
            var broken = package.Conditions.BrokenNow;
            ConditionTab.Header = broken > 0 ? F($"条件 ×{broken}") : L("条件");
        }

        /// <summary>条件が破れた: タブの見出し・VS の状態バー・出力ウィンドウで知らせる（タブは勝手に切り替えない）。</summary>
        private void OnConditionBroken(ConditionItem item, DebuggerBreakEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var message = F($"Mitori: 条件 {item.Expression} が破れています（{item.BrokenRange}）");
            package.Output.WriteLine(F($"[条件] {message}"));
            try
            {
                package.Debugger.Dte.StatusBar.Text = message;
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                // 状態バーに出せなくても、タブの見出しと出力ウィンドウで分かる。
            }

            ShowConditionStatus();
        }

        private static bool SamePath(string a, string b)
        {
            try
            {
                return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
            }
            catch (ArgumentException)
            {
                return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
            }
        }
    }
}
