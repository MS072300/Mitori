using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Mitori.Diagrams;
using Mitori.Infrastructure;
using Mitori.Protocol.Graphs;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using static Mitori.Localization.Text;

namespace Mitori.ToolWindows
{
    /// <summary>
    /// 図の追加分: シーケンス図・コミュニケーション図（「シーケンス」タブ）、構造図（「呼び出し」タブ）、
    /// フォルダの依存図（「#include」タブ）、N-S チャート（「フロー」タブ）。タイミング図は MitoriToolWindowControl.HistoryChart.cs。
    /// どれもボタンを押したときだけ作る。
    /// </summary>
    public partial class MitoriToolWindowControl
    {
        private readonly SequenceView sequenceView = new SequenceView();
        private readonly GraphCanvas communication = new GraphCanvas();
        private readonly NsChartView nsChart = new NsChartView();
        private SequenceDiagramRequest? lastSequenceRequest;

        private void InitializeMoreDiagrams()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            SequenceHost.Child = sequenceView;
            sequenceView.NavigateRequested += location => DocumentNavigator.Open(package, location);
            CommunicationHost.Content = communication;
            communication.NavigateRequested += location => DocumentNavigator.Open(package, location);
            NsHost.Content = nsChart;
            nsChart.NavigateRequested += location => DocumentNavigator.Open(package, location);

            // 凡例は文字ではなく、図と同じ形・色の見本で出す（Diagrams/DiagramLegends.cs）。
            SequenceLegendHost.Content = DiagramLegends.Sequence();
            NsLegendHost.Content = DiagramLegends.NsChart();
            TimingLegendHost.Content = DiagramLegends.Timing();
        }

        // ---- シーケンス図 ----

        private void SequenceButton_Click(object sender, RoutedEventArgs e) =>
            package.JoinableTaskFactory.RunAsync(ShowSequenceAsync).FileAndForget("Mitori/Sequence");

        internal Task ShowSequenceAsync() => RunAsync(SequenceButton, L("シーケンス図を作成中…"), async () =>
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync();
            var options = ReadSequenceOptions();
            var result = await analyzer.SequenceDiagramAtCaretAsync(options, package.DisposalToken);
            await package.JoinableTaskFactory.SwitchToMainThreadAsync();
            lastSequenceRequest = options;
            RenderSequence(result);
        });

        private SequenceDiagramRequest ReadSequenceOptions() => new SequenceDiagramRequest
        {
            Depth = TagOf(SequenceDepthBox, 2),
            HideTrivial = (SequenceTrivialBox.SelectedItem as ComboBoxItem)?.Tag as string != "False",
            MaxMessages = TagOf(SequenceLimitBox, 150),
        };

        /// <summary>段数などを変えたら、同じ関数（同じ解析の依頼）で描き直す。</summary>
        private void SequenceOption_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (lastSequenceRequest is not { } previous || SequenceDepthBox is null || SequenceTrivialBox is null || SequenceLimitBox is null)
            {
                return;
            }

            package.JoinableTaskFactory.RunAsync(() => RunAsync(SequenceButton, L("シーケンス図を作成中…"), async () =>
            {
                await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                var options = ReadSequenceOptions();
                options.Parse = previous.Parse;
                options.Line = previous.Line;
                options.Column = previous.Column;

                await TaskScheduler.Default;
                var service = await package.Analyzer.GetServiceAsync(package.DisposalToken);
                var result = await service.GetSequenceDiagramAsync(options, package.DisposalToken);

                await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                lastSequenceRequest = options;
                RenderSequence(result);
            })).FileAndForget("Mitori/SequenceOption");
        }

        private void RenderSequence(SequenceDiagramResult result)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            SequenceTab.IsSelected = true;
            ShowAccuracy(result.ParseErrorCount);
            if (!result.Succeeded)
            {
                SummaryText.Text = result.Message ?? L("シーケンス図を作れませんでした。");
                return;
            }

            TargetText.Text = result.Title;
            SummaryText.Text = F($"オブジェクト {result.Lifelines.Count} 個 / 呼び出し {result.Messages.Count} 本{((result.HiddenTrivialCount > 0 ? F($"（細かい関数 {result.HiddenTrivialCount} 本は省略）") : ""))}　{result.ElapsedMilliseconds:F0} ms{((result.Scope is { } scope ? "　" + scope : ""))}{((result.Truncated ? F($"　※上限（{lastSequenceRequest?.MaxMessages ?? 150} 本）で打ち切りました。段数を減らすか上限を上げてください") : ""))}{((result.Message is { } message ? "\n" + message : ""))}");

            sequenceView.Show(result);
            SequenceEmptyText.Visibility = result.Messages.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (result.Messages.Count == 0)
            {
                SequenceEmptyText.Text = result.Message ?? L("呼び出しがありません。");
            }

            try
            {
                communication.Show(BuildCommunicationGraph(result));
                FitLater(communication);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                communication.Clear();
                package.Output.WriteLine(F($"コミュニケーション図の描画に失敗: {ex}"));
            }

            SequenceScroll.ScrollToHome();
            ShowSequenceView();
        }

        private void SequenceViewBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (SequenceScroll is null || CommunicationHost is null)
            {
                return;
            }

            ShowSequenceView();
        }

        private bool IsCommunicationShown => (SequenceViewBox.SelectedItem as ComboBoxItem)?.Tag as string == "communication";

        private void ShowSequenceView()
        {
            SequenceScroll.Visibility = IsCommunicationShown ? Visibility.Collapsed : Visibility.Visible;
            SequenceLegendHost.Visibility = SequenceScroll.Visibility;
            CommunicationHost.Visibility = IsCommunicationShown ? Visibility.Visible : Visibility.Collapsed;
            if (IsCommunicationShown && communication.CurrentGraph is not null)
            {
                FitLater(communication);
            }
        }

        /// <summary>
        /// コミュニケーション図: オブジェクト = 箱、同じ 2 つの間の呼び出しを 1 本の線にまとめ、番号付きで並べる。
        /// 自分のメンバ関数の呼び出しは線にせず、箱の中に書く。
        /// </summary>
        private static Graph BuildCommunicationGraph(SequenceDiagramResult result)
        {
            var graph = new Graph { Kind = GraphKind.CallGraph, Title = result.Subject.Length > 0 ? F($"{result.Subject} のコミュニケーション図") : result.Title };
            foreach (var lifeline in result.Lifelines)
            {
                var selfCalls = result.Messages.Where(m => m.From == lifeline.Id && m.To == lifeline.Id).ToList();
                var label = SequenceView.LifelineText(lifeline);
                if (selfCalls.Count > 0)
                {
                    label += "\n↺ " + string.Join(L("、"), selfCalls.Take(4).Select(m => $"{m.Number} {m.Name}()"))
                        + (selfCalls.Count > 4 ? F($" …ほか {selfCalls.Count - 4}") : "");
                }

                var node = new GraphNode { Id = lifeline.Id, Label = label, Shape = NodeShape.Box };
                node.Attributes["role"] = lifeline.Id == result.Lifelines[0].Id ? "root" : "callee";
                graph.Nodes.Add(node);
            }

            foreach (var group in result.Messages.Where(m => m.From != m.To).GroupBy(m => (m.From, m.To)))
            {
                var messages = group.ToList();
                graph.Edges.Add(new GraphEdge
                {
                    SourceId = group.Key.From,
                    TargetId = group.Key.To,
                    Kind = EdgeKind.Call,
                    Label = string.Join("\n", messages.Take(3).Select(m => $"{m.Number}: {(m.InLoop ? "↻" : "")}{m.Name}()"))
                        + (messages.Count > 3 ? F($"\n…ほか {messages.Count - 3}") : ""),
                    Description = string.Join("\n", messages.Select(m => $"{m.Number}: {m.FunctionName}()  {m.Text}")),
                    Location = messages[0].Location,
                });
            }

            return graph;
        }

        /// <summary>Mermaid の sequenceDiagram。活性区間は +・- と deactivate で表す。</summary>
        private static string BuildSequenceMermaid(SequenceDiagramResult result)
        {
            var ids = new Dictionary<string, string>(StringComparer.Ordinal);
            var text = new StringBuilder("sequenceDiagram\n");
            for (var i = 0; i < result.Lifelines.Count; i++)
            {
                ids[result.Lifelines[i].Id] = "P" + i;
                text.Append($"    participant P{i} as {Escape(SequenceView.LifelineText(result.Lifelines[i]))}\n");
            }

            // 呼ばれた側の区間が終わる番号ごとに、閉じる相手を積んでおく。
            var closing = new Dictionary<int, Stack<string>>();
            for (var i = 0; i < result.Messages.Count; i++)
            {
                var message = result.Messages[i];
                text.Append($"    {ids[message.From]}->>+{ids[message.To]}: {Escape(SequenceView.LabelOf(message))}\n");
                if (!closing.TryGetValue(message.EndIndex, out var stack))
                {
                    closing[message.EndIndex] = stack = new Stack<string>();
                }

                stack.Push(ids[message.To]);
                if (closing.TryGetValue(i, out var ends))
                {
                    while (ends.Count > 0)
                    {
                        text.Append($"    deactivate {ends.Pop()}\n");
                    }
                }
            }

            return text.ToString();
        }

        private static string Escape(string text) => text.Replace(";", ",").Replace("#", "＃").Replace("\n", " ");

        private void SequenceMermaidButton_Click(object sender, RoutedEventArgs e)
        {
            if (IsCommunicationShown)
            {
                SummaryText.Text = DiagramExporter.CopyMermaid(communication);
                return;
            }

            SummaryText.Text = sequenceView.Result is { Messages.Count: > 0 } result
                ? DiagramExporter.CopyText("```mermaid\n" + BuildSequenceMermaid(result) + "```\n", F($"Mermaid をコピーしました（矢印 {result.Messages.Count} 本）。Markdown に貼ると図になります。"))
                : L("書き出す図がありません。先に図を出してください。");
        }

        private void SequenceImageButton_Click(object sender, RoutedEventArgs e) =>
            SummaryText.Text = IsCommunicationShown ? DiagramExporter.CopyImage(communication) : DiagramExporter.CopyElementImage(sequenceView);

        private void SequenceSaveButton_Click(object sender, RoutedEventArgs e)
        {
            var message = IsCommunicationShown
                ? DiagramExporter.SaveAs(communication)
                : sequenceView.Result is { } result
                    ? DiagramExporter.SaveElement(sequenceView, result.Title, BuildSequenceMermaid(result))
                    : L("書き出す図がありません。先に図を出してください。");
            if (message is not null)
            {
                SummaryText.Text = message;
            }
        }

        private void SequenceZoomResetButton_Click(object sender, RoutedEventArgs e)
        {
            if (IsCommunicationShown)
            {
                communication.ShowActualSize();
            }
            else
            {
                SequenceHost.LayoutTransform = Transform.Identity;
            }
        }

        /// <summary>シーケンス図・N-S チャート: Ctrl + ホイールで拡大縮小（中身の LayoutTransform を変える）。</summary>
        private void ZoomableScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) == 0 || (sender as ScrollViewer)?.Content is not FrameworkElement content)
            {
                return;
            }

            var current = content.LayoutTransform is ScaleTransform scale ? scale.ScaleX : 1.0;
            var next = Math.Max(0.3, Math.Min(3.0, current * (e.Delta > 0 ? 1.15 : 1 / 1.15)));
            content.LayoutTransform = new ScaleTransform(next, next);
            e.Handled = true;
        }

        // ---- 構造図 ----

        private void StructureButton_Click(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var options = ReadCallOptions();
            var request = new StructureChartRequest
            {
                RootName = StructureRootBox.Text.Trim(),
                Depth = Math.Max(1, options.CalleeDepth),
                HideTrivial = options.HideTrivial,
                MaxNodes = Math.Max(60, options.MaxNodes),
            };

            package.JoinableTaskFactory.RunAsync(() => RunAsync(StructureButton, L("構造図を作成中…"), async () =>
            {
                await TaskScheduler.Default;
                var service = await package.Analyzer.GetServiceAsync(package.DisposalToken);
                var result = await service.GetStructureChartAsync(request, package.DisposalToken);

                await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                CallGraphTab.IsSelected = true;
                if (!result.Succeeded || result.Graph is not { } graph)
                {
                    SummaryText.Text = result.Message ?? L("構造図を作れませんでした。");
                    return;
                }

                TargetText.Text = graph.Title;
                SummaryText.Text = F($"関数 {graph.Nodes.Count} 個・{request.Depth} 段{((result.HiddenTrivialCount > 0 ? F($"（細かい関数の呼び出し {result.HiddenTrivialCount} か所は省略）") : ""))}　{result.ElapsedMilliseconds:F0} ms　線の数字 = 何番目に呼ぶか、↻ = ループの中、◇ = if などの中{((result.Truncated ? F($"\n※上限（{request.MaxNodes} 個）に達したので、残りは出していません。段数を減らすか上限を上げてください") : ""))}");
                try
                {
                    if (callGraph.Show(graph) is { } warning)
                    {
                        SummaryText.Text += "\n" + warning;
                    }

                    FitLater(callGraph);
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    callGraph.Clear();
                    SummaryText.Text = F($"構造図を描けませんでした: {ex.Message}");
                    package.Output.WriteLine(F($"構造図の描画に失敗: {ex}"));
                }
            })).FileAndForget("Mitori/Structure");
        }

        // ---- フォルダの依存 ----

        private void FolderGraphButton_Click(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var solution = package.Debugger.Dte.Solution?.FullName ?? "";
            if (solution.Length == 0)
            {
                SummaryText.Text = L("ソリューションを開いてから押してください。");
                return;
            }

            var request = new FolderGraphRequest
            {
                SolutionFile = solution,
                Depth = TagOf(FolderDepthBox, 1),
                ShowOutside = FolderOutsideBox.IsChecked == true,
            };

            package.JoinableTaskFactory.RunAsync(() => RunAsync(FolderGraphButton, L("フォルダの依存図を作成中…"), async () =>
            {
                await TaskScheduler.Default;
                var service = await package.Analyzer.GetServiceAsync(package.DisposalToken);
                var result = await service.GetFolderGraphAsync(request, package.DisposalToken);

                await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                IncludeGraphTab.IsSelected = true;
                if (!result.Succeeded || result.Graph is not { } graph)
                {
                    SummaryText.Text = result.Message ?? L("フォルダの依存図を作れませんでした。");
                    return;
                }

                TargetText.Text = graph.Title;
                SummaryText.Text = F($"{result.Message}　{result.ElapsedMilliseconds:F0} ms　線にマウスを乗せると、どのファイルの #include か出ます");
                foreach (var cycle in result.Cycles)
                {
                    package.Output.WriteLine(F($"[フォルダの依存] 互いに #include: {cycle}"));
                }

                try
                {
                    if (includeGraph.Show(graph) is { } warning)
                    {
                        SummaryText.Text += "\n" + warning;
                    }

                    FitLater(includeGraph);
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    includeGraph.Clear();
                    SummaryText.Text = F($"フォルダの依存図を描けませんでした: {ex.Message}");
                    package.Output.WriteLine(F($"フォルダの依存図の描画に失敗: {ex}"));
                }
            })).FileAndForget("Mitori/FolderGraph");
        }

        // ---- N-S チャート ----

        private bool IsNsChartSelected => (FlowViewBox?.SelectedItem as ComboBoxItem)?.Tag as string == "ns";

        /// <summary>フロータブの書き出しボタンで、N-S チャートを出しているか。</summary>
        private bool IsNsShown(object sender) => (sender as FrameworkElement)?.Tag as string == "Flowchart" && IsNsChartSelected;

        private void FlowViewBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (FlowchartHost is null || NsPanel is null)
            {
                return;
            }

            var ns = IsNsChartSelected;
            FlowchartHost.Visibility = ns ? Visibility.Collapsed : Visibility.Visible;
            NsPanel.Visibility = ns ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}
