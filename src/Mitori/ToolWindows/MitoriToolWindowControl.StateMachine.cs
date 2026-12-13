using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using EnvDTE;
using Mitori.Diagrams;
using Mitori.Infrastructure;
using Mitori.Protocol;
using Mitori.Protocol.Graphs;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using static Mitori.Localization.Text;

namespace Mitori.ToolWindows
{
    /// <summary>
    /// 「状態遷移」タブ: 状態を表す enum（Behavior・State・Phase など）の状態遷移図。
    /// 解析は「状態遷移図」ボタン・enum の切り替えのときだけ。デバッガで止まったときは、状態の変数を 1 つ読んで今の状態を示すだけ。
    /// </summary>
    public partial class MitoriToolWindowControl
    {
        private readonly GraphCanvas stateMachine = new GraphCanvas();
        private StateMachineRequest? lastStateRequest;
        private StateMachineResult? lastStateResult;
        private readonly List<string> stateTrail = new List<string>();
        private bool fillingStateEnums;

        private const int MaxStateTrail = 30;

        // ---- 描く ----

        internal Task ShowStateMachineAsync() => RunAsync(StateMachineButton, L("状態遷移図を作成中…"), async () =>
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync();
            var options = new StateMachineRequest();
            var result = await analyzer.StateMachineAtCaretAsync(options, package.DisposalToken);
            await package.JoinableTaskFactory.SwitchToMainThreadAsync();
            lastStateRequest = result.Succeeded ? options : lastStateRequest;
            RenderStateMachine(result);
        });

        private void StateMachineButton_Click(object sender, RoutedEventArgs e) =>
            package.JoinableTaskFactory.RunAsync(ShowStateMachineAsync).FileAndForget("Mitori/StateMachine");

        private void StateEnumBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (fillingStateEnums || lastStateRequest is not { } previous || StateEnumBox.SelectedItem is not StateEnumItem item
                || item.Usr == lastStateResult?.EnumUsr)
            {
                return;
            }

            package.JoinableTaskFactory.RunAsync(() => RunAsync(StateMachineButton, L("状態遷移図を作成中…"), async () =>
            {
                var options = new StateMachineRequest
                {
                    Parse = previous.Parse,
                    Line = previous.Line,
                    Column = previous.Column,
                    EnumUsr = item.Usr,
                    ShowEvents = previous.ShowEvents,
                };

                await TaskScheduler.Default;
                var service = await package.Analyzer.GetServiceAsync(package.DisposalToken);
                var result = await service.GetStateMachineAsync(options, package.DisposalToken);

                await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                lastStateRequest = options;
                RenderStateMachine(result);
            })).FileAndForget("Mitori/StateMachineEnum");
        }

        private void RenderStateMachine(StateMachineResult result)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            StateMachineTab.IsSelected = true;
            ShowAccuracy(result.ParseErrorCount);
            stateTrail.Clear();
            StateCurrentText.Text = "";

            fillingStateEnums = true;
            StateEnumBox.ItemsSource = result.Candidates
                .Select(c => new StateEnumItem(c.Usr, F($"{c.Name}（遷移 {c.Transitions}・switch {c.Switches}）")))
                .ToList();
            StateEnumBox.SelectedItem = (StateEnumBox.ItemsSource as List<StateEnumItem>)?.FirstOrDefault(i => i.Usr == result.EnumUsr);
            fillingStateEnums = false;

            StateFindingList.ItemsSource = result.Findings.Select(f => new StateFindingRow(f)).ToList();
            if (!result.Succeeded || result.Graph is not { } graph)
            {
                lastStateResult = null;
                stateMachine.Clear();
                SummaryText.Text = result.Message ?? L("状態遷移図を作れませんでした。");
                return;
            }

            lastStateResult = result;
            TargetText.Text = graph.Title;
            var states = graph.Nodes.Count(n => n.Id.StartsWith("state:", StringComparison.Ordinal));
            var problems = result.Findings.Count(f => f.Level != StateMachineLevel.Info);
            SummaryText.Text = F($"状態 {states} 個 / 遷移 {graph.Edges.Count(e => e.Kind == EdgeKind.Flow)} 本{((problems > 0 ? F($" / 気になる所 {problems} 件") : ""))}　{result.ElapsedMilliseconds:F0} ms");
            UpdateStateHeader();

            try
            {
                if (stateMachine.Show(graph) is { } warning)
                {
                    SummaryText.Text += "\n" + warning;
                }
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                stateMachine.Clear();
                SummaryText.Text = F($"状態遷移図を描けませんでした: {ex.Message}");
                package.Output.WriteLine(F($"状態遷移図の描画に失敗: {ex}"));
                return;
            }

            FitLater(stateMachine);

            // 止まっている最中に描いたなら、すぐ今の状態を示す。
            if (package.Debugger.LastBreak is not null && !isDebuggeeRunning)
            {
                OnStateMachineBreak();
            }
        }

        private void UpdateStateHeader()
        {
            var problems = lastStateResult?.Findings.Count(f => f.Level != StateMachineLevel.Info) ?? 0;
            StateMachineTab.Header = problems > 0 ? F($"状態遷移 !{problems}") : L("状態遷移");
        }

        private void FitStateMachineButton_Click(object sender, RoutedEventArgs e) => stateMachine.FitToView();

        private void ResetStateMachineZoomButton_Click(object sender, RoutedEventArgs e) => stateMachine.ShowActualSize();

        private void StateFindingList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (StateFindingList.SelectedItem is StateFindingRow { Finding.NodeId: { } id })
            {
                stateMachine.ScrollToNode(id, onlyIfHidden: false);
            }
        }

        private void StateFindingList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (StateFindingList.SelectedItem is StateFindingRow { Finding.Location: { } location })
            {
                DocumentNavigator.Open(package, location);
            }
        }

        // ---- デバッガ ----

        /// <summary>止まったとき: 状態の変数を読み、今の状態の箱を黄色で囲む。読むのは式 1〜数個だけ。</summary>
        private void OnStateMachineBreak()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (StateFollowBox.IsChecked != true || lastStateResult is not { Graph: { } graph } result || result.Variables.Count == 0)
            {
                return;
            }

            var labels = graph.Nodes.Where(n => n.Id.StartsWith("state:", StringComparison.Ordinal)).ToDictionary(n => n.Label, n => n.Id, StringComparer.Ordinal);
            var dte = package.Debugger.Dte;
            foreach (var variable in result.Variables.OrderBy(v => v.IsAuxiliary ? 1 : 0))
            {
                if (variable.IsAuxiliary)
                {
                    continue;
                }

                foreach (var text in ExpressionsFor(variable))
                {
                    string value;
                    try
                    {
                        var expression = dte.Debugger.GetExpression(text, UseAutoExpandRules: false, Timeout: 300);
                        if (!expression.IsValidValue)
                        {
                            continue;
                        }

                        value = expression.Value;
                    }
                    catch (System.Runtime.InteropServices.COMException)
                    {
                        continue;
                    }

                    // "kRush (3)"・"Behavior::kRush (3)" の中から、図にある状態の名前を探す。
                    var match = Regex.Matches(value, @"[A-Za-z_]\w*").Cast<Match>().Select(m => m.Value).FirstOrDefault(labels.ContainsKey);
                    if (match is null)
                    {
                        StateCurrentText.Text = F($"今の状態: {value}（{text}。図に無い値）");
                        return;
                    }

                    var id = labels[match];
                    if (stateTrail.Count == 0 || stateTrail[stateTrail.Count - 1] != id)
                    {
                        stateTrail.Add(id);
                        if (stateTrail.Count > MaxStateTrail)
                        {
                            stateTrail.RemoveAt(0);
                        }
                    }

                    StateCurrentText.Text = F($"今の状態: {match}（{text}）");
                    stateMachine.ShowExecution(stateTrail, running: false);
                    return;
                }
            }

            StateCurrentText.Text = L("今の状態: 読めません（止まった関数から状態の変数が見えません）");
        }

        private static IEnumerable<string> ExpressionsFor(StateVariable variable)
        {
            yield return "this->" + variable.Name;
            yield return variable.Name;
            if (variable.ClassName is { } className)
            {
                yield return className + "::" + variable.Name;
            }
        }

        private void OnStateMachineResumed()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (stateTrail.Count > 0)
            {
                stateMachine.ShowExecution(stateTrail, running: true);
            }
        }

        private void OnStateMachineDebuggingEnded()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            stateTrail.Clear();
            stateMachine.ClearExecution();
            StateCurrentText.Text = "";
        }

        // ---- 一覧の行 ----

        private sealed class StateEnumItem
        {
            public StateEnumItem(string usr, string text)
            {
                Usr = usr;
                Text = text;
            }

            public string Usr { get; }
            public string Text { get; }
        }

        private sealed class StateFindingRow
        {
            public StateFindingRow(StateMachineFinding finding)
            {
                Finding = finding;
            }

            public StateMachineFinding Finding { get; }

            public string StateName => Finding.Level switch
            {
                StateMachineLevel.Problem => "Error",
                StateMachineLevel.Warning => "Note",
                _ => "",
            };

            public string StateText => Finding.Level switch
            {
                StateMachineLevel.Problem => "×",
                StateMachineLevel.Warning => "!",
                _ => L("・"),
            };

            public string Place => FileAndLine(Finding.Location);
            public string Message => Finding.Message;
            public string Tip => Finding.Message + (Finding.Location is null ? "" : L("\n（ダブルクリックでコードへ移動）"));
        }
    }
}
