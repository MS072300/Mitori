using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using EnvDTE80;
using Mitori.Analysis;
using Mitori.Diagrams;
using Mitori.Infrastructure;
using Mitori.Protocol.Classes;
using Mitori.Protocol.Graphs;
using Mitori.Protocol.Metrics;
using Mitori.Protocol;
using Mitori.Protocol.Symbols;
using Mitori.ValueHistory;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Threading;
using static Mitori.Localization.Text;

namespace Mitori.ToolWindows
{
    /// <summary>
    /// ツールウィンドウの見た目。処理は ActiveDocumentAnalyzer に任せ、ここは結果の表示だけを行う。
    /// </summary>
    public partial class MitoriToolWindowControl : UserControl
    {
        private readonly MitoriPackage package;
        private readonly ActiveDocumentAnalyzer analyzer;

        // 絞り込み前の追跡結果。絞り込みを変えたらここから作り直す。
        private List<ListRow> allReferences = new List<ListRow>();

        // 最後に追跡した対象。「変更箇所で値を記録」と「追跡中の対象を追加」で使う。
        private SymbolInfo? trackedTarget;
        private IReadOnlyList<SymbolReference> trackedReferences = Array.Empty<SymbolReference>();

        private readonly ListCollectionView historyView;
        private bool historyRefreshPending;

        private readonly GraphCanvas diagram = new GraphCanvas();

        // 最後に描いたクラス図の依頼。範囲を変えたら、カーソル位置ではなくこれで描き直す（同じクラスを中心にするため）。
        private ClassDiagramRequest? lastDiagramRequest;

        // 最後に描いたクラス図。まとめ方だけを変えたときに、解析し直さずに描き直すため。
        private ClassDiagramResult? lastDiagramResult;

        // クラス図の横の詳細欄。続けてクリックしたときは、最後に選んだクラスの結果だけを出す（古い結果で上書きしない）。
        private readonly ClassDetailsView classDetails = new ClassDetailsView();
        private int classDetailsVersion;

        private readonly GraphCanvas callGraph = new GraphCanvas();

        // 最後に描いた呼び出しグラフの依頼。段数などを変えたら、これで描き直す（同じ関数を中心にするため）。
        private CallGraphRequest? lastCallRequest;

        private readonly GraphCanvas flowchart = new GraphCanvas();

        // 最後に描いたフローチャートの依頼。一覧から別の関数を選んだときも、同じ解析の中身（未保存の変更を含む）を使う。
        private FlowchartRequest? lastFlowRequest;
        private List<FunctionMetrics> lastMetrics = new List<FunctionMetrics>();

        private readonly GraphCanvas includeGraph = new GraphCanvas();
        private IncludeGraphRequest? lastIncludeRequest;

        internal MitoriToolWindowControl(MitoriPackage package)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            this.package = package;
            analyzer = new ActiveDocumentAnalyzer(package);
            InitializeComponent();
            SummaryText.Text = L("変数や関数の名前にカーソルを置いて「カーソル位置を追跡」を押すか、エディタの右クリックメニューから「Mitori: カーソル位置を追跡」を選んでください。");

            // 履歴。「後」は後から埋まるので、絞り込みは行の値が変わるたびに付け直す（ライブフィルタ）。
            historyView = (ListCollectionView)CollectionViewSource.GetDefaultView(package.History.Rows);
            historyView.IsLiveFiltering = true;
            historyView.LiveFilteringProperties.Add(nameof(HistoryRow.ShowWhenChangedOnly));
            HistoryList.ItemsSource = historyView;
            ApplyHistoryFilter();
            package.History.Rows.CollectionChanged += (_, _) => OnHistoryRowsChanged();
            OnHistoryRowsChanged();

            WatchList.ItemsSource = package.Watches.Expressions;
            WatchStatusText.Text = package.Watches.Status;
            package.Watches.StatusChanged += (_, _) => WatchStatusText.Text = package.Watches.Status;
            package.Tracepoints.StatusChanged += (_, _) => ShowRecordingStatus();
            ShowRecordingStatus();

            DiagramHost.Content = diagram;
            diagram.NavigateRequested += location => DocumentNavigator.Open(package, location);
            diagram.NodeSelected += node => ShowClassDetails(node.Id);
            ClassDetailsHost.Content = classDetails;
            classDetails.NavigateRequested += location => DocumentNavigator.Open(package, location);
            classDetails.CenterRequested += key => RedrawClassDiagram(key);
            CallGraphHost.Content = callGraph;
            callGraph.NavigateRequested += location => DocumentNavigator.Open(package, location);
            FlowchartHost.Content = flowchart;
            flowchart.NavigateRequested += location => DocumentNavigator.Open(package, location);
            IncludeGraphHost.Content = includeGraph;
            includeGraph.NavigateRequested += location => DocumentNavigator.Open(package, location);
            StateMachineHost.Content = stateMachine;
            stateMachine.NavigateRequested += location => DocumentNavigator.Open(package, location);
            ObjectGraphHost.Content = objectGraph;
            objectGraph.NavigateRequested += location => DocumentNavigator.Open(package, location);

            IndexStatusText.Text = ProjectIndexer.Describe(package.Indexer.Status);
            package.Indexer.StatusChanged += (_, _) => IndexStatusText.Text = ProjectIndexer.Describe(package.Indexer.Status);

            // デバッガで止まったとき（実行位置・条件チェック・今の値）。MitoriToolWindowControl.Debugging.cs。
            InitializeDebugging();

            // シーケンス図・N-S チャート・タイミング図。MitoriToolWindowControl.Sequence.cs。
            InitializeMoreDiagrams();
            InitializeBuffer();

            // まとまりごとのタブの切り替え・ボタンのアイコン・ヒントの折り返し。MitoriToolWindowControl.Navigation.cs。
            // 「使い方」タブはタブのアイコンを使うので、その後に作る。MitoriToolWindowControl.Help.cs。
            InitializeNavigation();
            BuildHelp();

            // .NET 10 のランタイムが無ければ、一番上に帯を出す。MitoriToolWindowControl.Runtime.cs。
            CheckRuntime();
        }

        private void RebuildIndexButton_Click(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            package.Indexer.Rebuild();
            IndexStatusText.Text = L("索引: .cpp の一覧と設定を集めています…");
        }

        // ---- クラス図 ----

        /// <summary>右クリックメニューのコマンドからも呼ばれる。</summary>
        internal Task ShowClassDiagramAsync() => RunAsync(ClassDiagramButton, L("クラス図を作成中…"), async () =>
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync();
            var options = ReadDiagramOptions();
            var result = await analyzer.ClassDiagramAtCaretAsync(options, package.DisposalToken);
            await package.JoinableTaskFactory.SwitchToMainThreadAsync();
            lastDiagramRequest = result.Succeeded ? options : lastDiagramRequest;
            RenderClassDiagram(result);
        });

        private void ClassDiagramButton_Click(object sender, RoutedEventArgs e) =>
            package.JoinableTaskFactory.RunAsync(ShowClassDiagramAsync).FileAndForget("Mitori/ClassDiagram");

        private void DiagramOption_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            RedrawClassDiagram(lastDiagramRequest?.ClassKey);
        }

        /// <summary>
        /// 前回と同じファイル・同じ位置で、今の範囲指定でクラス図を描き直す。
        /// classKey を指定すると、そのクラスを中心にする（詳細欄のクラス名から）。以降の範囲の変更でも、そのクラスを中心にしたままにする。
        /// </summary>
        private void RedrawClassDiagram(string? classKey)
        {
            // InitializeComponent の途中にも呼ばれる。まだ図を描いていなければ何もしない。
            if (lastDiagramRequest is not { } previous)
            {
                return;
            }

            package.JoinableTaskFactory.RunAsync(() => RunAsync(ClassDiagramButton, L("クラス図を作成中…"), async () =>
            {
                await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                var options = ReadDiagramOptions();
                options.Parse = previous.Parse;
                options.Line = previous.Line;
                options.Column = previous.Column;
                options.ClassKey = classKey;

                await TaskScheduler.Default;
                var service = await package.Analyzer.GetServiceAsync(package.DisposalToken);
                var result = await service.GetClassDiagramAsync(options, package.DisposalToken);

                await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                lastDiagramRequest = options;
                RenderClassDiagram(result);
            })).FileAndForget("Mitori/ClassDiagramOption");
        }

        private ClassDiagramRequest ReadDiagramOptions()
        {
            return new ClassDiagramRequest
            {
                DerivedDepth = TagOf(DerivedDepthBox, 2),
                MemberDepth = TagOf(MemberDepthBox, 1),
                MaxMembersPerSection = TagOf(MemberLimitBox, 12),
                Dependencies = (DependencyBox.SelectedItem as ComboBoxItem)?.Tag as string switch
                {
                    "Center" => DependencyLines.Center,
                    "All" => DependencyLines.All,
                    _ => DependencyLines.None,
                },
                Style = (DiagramStyleBox.SelectedItem as ComboBoxItem)?.Tag as string == "Code"
                    ? ClassDiagramStyle.Code
                    : ClassDiagramStyle.Simple,
            };
        }

        /// <summary>まとめ方だけを変えたときは、解析し直さずに描き直す。</summary>
        private void DiagramGrouping_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (lastDiagramResult is { } result)
            {
                RenderClassDiagram(result);
            }
        }

        private DiagramGrouping ReadGrouping() => (DiagramGroupingBox.SelectedItem as ComboBoxItem)?.Tag as string switch
        {
            "Namespace" => DiagramGrouping.Namespace,
            "None" => DiagramGrouping.None,
            _ => DiagramGrouping.Folder,
        };

        private void RenderClassDiagram(ClassDiagramResult result)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            ClassDiagramTab.IsSelected = true;
            ShowAccuracy(result.ParseErrorCount);

            if (!result.Succeeded || result.Graph is not { } graph)
            {
                SummaryText.Text = result.Message ?? L("クラス図を作れませんでした。");
                return;
            }

            lastDiagramResult = result;
            TargetText.Text = graph.Title;
            // どれを中心にしたかを先頭に出す（変数の上にカーソルがあると、その型が中心になるため）。
            var center = graph.Nodes.FirstOrDefault(n => n.Attributes.TryGetValue("role", out var role) && role == "root");
            SummaryText.Text = F($"{((center is null ? ""
                    : F($"中心: {center.Label}{((center.Attributes.TryGetValue("outer", out var outer) ? F($"（{outer} の中で宣言された型）") : ""))}　")))}クラス {graph.Nodes.Count} 個　{result.ElapsedMilliseconds:F0} ms{((result.Scope is { } scope ? "　" + scope : ""))}{((result.Truncated ? L("　※上限（40 個）に達したので、中心から遠いクラスは出していません。範囲を狭めてください") : ""))}");

            try
            {
                var grouping = ReadGrouping();
                var groups = grouping == DiagramGrouping.None || !(Package.GetGlobalService(typeof(SDTE)) is DTE2 dte)
                    ? null
                    : DiagramGroups.Resolve(dte, graph, grouping);

                if (diagram.Show(graph, groups) is { } warning)
                {
                    SummaryText.Text += "\n" + warning;
                    package.Output.WriteLine(F($"クラス図: {warning}"));
                }
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                // 描画に失敗しても VS を巻き込まないよう、ここで止めて画面と出力ウィンドウに出す。
                diagram.Clear();
                SummaryText.Text = F($"クラス図を描けませんでした: {ex.Message}");
                package.Output.WriteLine(F($"クラス図の描画に失敗: {ex}"));
                return;
            }

            FitLater(diagram);

            // 詳細欄: 選んでいたクラスがまだ図にあればそれを、無ければ中心のクラスを出す。
            var shown = diagram.SelectedId
                ?? graph.Nodes.FirstOrDefault(n => n.Attributes.TryGetValue("role", out var role) && role == "root")?.Id;
            if (shown is not null)
            {
                ShowClassDetails(shown);
            }
        }

        /// <summary>詳細欄に、クラス図で選んだクラスの詳細を出す。解析サーバーに聞くので少し待つことがある。</summary>
        private void ShowClassDetails(string classKey)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (lastDiagramRequest is not { } request)
            {
                return;
            }

            var version = ++classDetailsVersion;
            var name = diagram.CurrentGraph?.Nodes.FirstOrDefault(n => n.Id == classKey)?.Label ?? "";
            var centerKey = diagram.CurrentGraph?.Nodes.FirstOrDefault(n => n.Attributes.TryGetValue("role", out var role) && role == "root")?.Id;
            classDetails.ShowMessage(F($"{name} の詳細を調べています…"));

            package.JoinableTaskFactory.RunAsync(async () =>
            {
                try
                {
                    await TaskScheduler.Default;
                    var service = await package.Analyzer.GetServiceAsync(package.DisposalToken);
                    var result = await service.GetClassDetailsAsync(
                        new ClassDetailsRequest { Parse = request.Parse, ClassKey = classKey },
                        package.DisposalToken);

                    await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                    if (version == classDetailsVersion)
                    {
                        classDetails.Show(result, isCenter: classKey == centerKey);
                        UpdateClassValues();
                    }
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                    if (version == classDetailsVersion)
                    {
                        classDetails.ShowMessage(F($"詳細を取得できませんでした: {ex.Message}"));
                    }

                    package.Output.WriteLine(F($"クラスの詳細の取得に失敗: {ex}"));
                }
            }).FileAndForget("Mitori/ClassDetails");
        }

        /// <summary>タブを切り替えた直後は、表示領域の大きさがまだ決まっていない。決まってから全体が見えるように合わせる。</summary>
        /// <param name="after">全体を表示したあとにすること（実行位置の箱へのスクロールなど）。</param>
        private void FitLater(GraphCanvas canvas, Action? after = null)
        {
            package.JoinableTaskFactory.RunAsync(VsTaskRunContext.UIThreadBackgroundPriority, async () =>
            {
                await package.JoinableTaskFactory.SwitchToMainThreadAsync(alwaysYield: true);
                canvas.FitToView();
                after?.Invoke();
            }).FileAndForget("Mitori/DiagramFit");
        }

        private void FitDiagramButton_Click(object sender, RoutedEventArgs e) => diagram.FitToView();

        private void ResetZoomButton_Click(object sender, RoutedEventArgs e) => diagram.ShowActualSize();

        // ---- 呼び出しグラフ ----

        /// <summary>右クリックメニューのコマンドからも呼ばれる。</summary>
        internal Task ShowCallGraphAsync() => RunAsync(CallGraphButton, L("呼び出しグラフを作成中…"), async () =>
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync();
            var options = ReadCallOptions();
            var result = await analyzer.CallGraphAtCaretAsync(options, package.DisposalToken);
            await package.JoinableTaskFactory.SwitchToMainThreadAsync();
            lastCallRequest = result.Succeeded ? options : lastCallRequest;
            RenderCallGraph(result);
        });

        private void CallGraphButton_Click(object sender, RoutedEventArgs e) =>
            package.JoinableTaskFactory.RunAsync(ShowCallGraphAsync).FileAndForget("Mitori/CallGraph");

        private void CallOption_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // InitializeComponent の途中にも呼ばれる。まだ図を描いていなければ何もしない。
            if (lastCallRequest is not { } previous)
            {
                return;
            }

            package.JoinableTaskFactory.RunAsync(() => RunAsync(CallGraphButton, L("呼び出しグラフを作成中…"), async () =>
            {
                await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                var options = ReadCallOptions();
                options.Parse = previous.Parse;
                options.Line = previous.Line;
                options.Column = previous.Column;

                await TaskScheduler.Default;
                var service = await package.Analyzer.GetServiceAsync(package.DisposalToken);
                var result = await service.GetCallGraphAsync(options, package.DisposalToken);

                await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                lastCallRequest = options;
                RenderCallGraph(result);
            })).FileAndForget("Mitori/CallGraphOption");
        }

        private CallGraphRequest ReadCallOptions() => new CallGraphRequest
        {
            CallerDepth = TagOf(CallerDepthBox, 2),
            CalleeDepth = TagOf(CalleeDepthBox, 2),
            MaxNodes = TagOf(CallLimitBox, 40),
            FollowVirtual = (FollowVirtualBox.SelectedItem as ComboBoxItem)?.Tag as string != "False",
            HideTrivial = (HideTrivialBox.SelectedItem as ComboBoxItem)?.Tag as string != "False",
        };

        private static int TagOf(ComboBox box, int fallback) =>
            (box.SelectedItem as ComboBoxItem)?.Tag is string tag && int.TryParse(tag, out var value) ? value : fallback;

        private void RenderCallGraph(CallGraphResult result)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            CallGraphTab.IsSelected = true;
            ShowAccuracy(result.ParseErrorCount);

            if (!result.Succeeded || result.Graph is not { } graph)
            {
                SummaryText.Text = result.Message ?? L("呼び出しグラフを作れませんでした。");
                return;
            }

            TargetText.Text = graph.Title;
            var callers = graph.Nodes.Count(n => n.Attributes.TryGetValue("role", out var role) && role == "caller");
            var callees = graph.Nodes.Count(n => n.Attributes.TryGetValue("role", out var role) && role == "callee");
            SummaryText.Text = F($"呼ぶ側 {callers} 個 / 呼ばれる側 {callees} 個{((result.HiddenTrivialCount > 0 ? F($"（細かい関数 {result.HiddenTrivialCount} 個は省略）") : ""))}　{result.ElapsedMilliseconds:F0} ms{((result.Scope is { } scope ? "　" + scope : ""))}{((result.Truncated ? F($"　※上限（{lastCallRequest?.MaxNodes ?? 40} 個）に達したので、中心から遠い関数は出していません。段数を減らすか上限を上げてください") : ""))}");

            try
            {
                if (callGraph.Show(graph) is { } warning)
                {
                    SummaryText.Text += "\n" + warning;
                }
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                // 描画に失敗しても VS を巻き込まないよう、ここで止めて画面と出力ウィンドウに出す。
                callGraph.Clear();
                SummaryText.Text = F($"呼び出しグラフを描けませんでした: {ex.Message}");
                package.Output.WriteLine(F($"呼び出しグラフの描画に失敗: {ex}"));
                return;
            }

            FitLater(callGraph);
        }

        private void FitCallGraphButton_Click(object sender, RoutedEventArgs e) => callGraph.FitToView();

        // ---- 変更の図 ----

        private void ChangeGraphButton_Click(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var solution = package.Debugger.Dte.Solution?.FullName ?? "";
            if (solution.Length == 0)
            {
                SummaryText.Text = L("ソリューションを開いてから押してください。");
                return;
            }

            var options = ReadCallOptions();
            var request = new ChangeGraphRequest
            {
                SolutionFile = solution,
                Base = (ChangeBaseBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "HEAD",
                Depth = Math.Min(2, Math.Max(options.CallerDepth, options.CalleeDepth)),
            };

            package.JoinableTaskFactory.RunAsync(() => RunAsync(ChangeGraphButton, L("変更の図を作成中…"), async () =>
            {
                await TaskScheduler.Default;
                var service = await package.Analyzer.GetServiceAsync(package.DisposalToken);
                var result = await service.GetChangeGraphAsync(request, package.DisposalToken);

                await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                CallGraphTab.IsSelected = true;
                package.Output.WriteLine(F($"[変更の図] {result.Message}"));
                foreach (var line in result.ChangedFunctions)
                {
                    package.Output.WriteLine(F($"[変更の図] 変えた関数: {line}"));
                }

                foreach (var line in result.OutsideFunctions)
                {
                    package.Output.WriteLine(F($"[変更の図] 関数の外の変更: {line}"));
                }

                if (result.Graph is not { } graph)
                {
                    callGraph.Clear();
                    SummaryText.Text = result.Message ?? L("変更の図を作れませんでした。");
                    return;
                }

                TargetText.Text = graph.Title;
                SummaryText.Text = F($"{((result.Message ?? ""))}　{result.ElapsedMilliseconds:F0} ms　橙 = 変えた関数・緑 = 新しい関数（一覧は出力ウィンドウ）");
                try
                {
                    if (callGraph.Show(graph) is { } warning)
                    {
                        SummaryText.Text += "\n" + warning;
                    }
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    callGraph.Clear();
                    SummaryText.Text = F($"変更の図を描けませんでした: {ex.Message}");
                    package.Output.WriteLine(F($"変更の図の描画に失敗: {ex}"));
                    return;
                }

                FitLater(callGraph);
            })).FileAndForget("Mitori/ChangeGraph");
        }

        private void ResetCallGraphZoomButton_Click(object sender, RoutedEventArgs e) => callGraph.ShowActualSize();

        // ---- フローチャートと複雑度 ----

        /// <summary>右クリックメニューのコマンドからも呼ばれる。</summary>
        internal Task ShowFlowchartAsync() => RunAsync(FlowchartButton, L("フローチャートを作成中…"), async () =>
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync();
            var options = ReadFlowOptions();
            var (result, metrics) = await analyzer.FlowchartAtCaretAsync(options, package.DisposalToken);
            await package.JoinableTaskFactory.SwitchToMainThreadAsync();
            lastFlowRequest = options;
            RenderMetrics(metrics);
            RenderFlowchart(result);
        });

        private void FlowchartButton_Click(object sender, RoutedEventArgs e) =>
            package.JoinableTaskFactory.RunAsync(ShowFlowchartAsync).FileAndForget("Mitori/Flowchart");

        private void FlowOption_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (lastFlowRequest is { } previous)
            {
                RedrawFlowchart(previous.Line, previous.Column);
            }
        }

        /// <summary>一覧の関数をダブルクリック: 同じファイルの、その関数のフローチャートを描く。</summary>
        private void MetricsList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (MetricsList.SelectedItem is MetricRow { Location: { } location })
            {
                RedrawFlowchart(location.Line, location.Column);
            }
        }

        /// <summary>前回と同じファイル（同じ解析の中身）で、指定の位置の関数を描き直す。</summary>
        private void RedrawFlowchart(int line, int column)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (lastFlowRequest is not { } previous)
            {
                return;
            }

            package.JoinableTaskFactory.RunAsync(() => RunAsync(FlowchartButton, L("フローチャートを作成中…"), async () =>
            {
                await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                var options = ReadFlowOptions();
                options.Parse = previous.Parse;
                options.Line = line;
                options.Column = column;

                await TaskScheduler.Default;
                var service = await package.Analyzer.GetServiceAsync(package.DisposalToken);
                var result = await service.GetFlowchartAsync(options, package.DisposalToken);

                await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                lastFlowRequest = options;
                RenderFlowchart(result);
            })).FileAndForget("Mitori/FlowchartOption");
        }

        private FlowchartRequest ReadFlowOptions() => new FlowchartRequest
        {
            MergeStatements = (FlowMergeBox.SelectedItem as ComboBoxItem)?.Tag as string != "False",
        };

        private void RenderMetrics(FunctionMetricsResult result)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            lastMetrics = result.Succeeded ? result.Functions : new List<FunctionMetrics>();
            if (!result.Succeeded)
            {
                MetricsSummaryText.Text = result.Message ?? L("複雑さを調べられませんでした。");
                MetricsList.ItemsSource = null;
                return;
            }

            var complex = result.Functions.Count(f => MetricRow.LevelOf(f.Complexity) >= 2);
            MetricsSummaryText.Text = F($"このファイルの関数 {result.Functions.Count} 個（複雑度の高い順）{((complex > 0 ? F($"　複雑度 21 以上が {complex} 個") : ""))}　{result.ElapsedMilliseconds:F0} ms");
            ShowMetricRows(null);
        }

        /// <summary>一覧を複雑度の高い順に並べ、描いている関数の行を太字にする。</summary>
        private void ShowMetricRows(string? currentSignature)
        {
            var rows = lastMetrics
                .OrderByDescending(f => f.Complexity)
                .ThenBy(f => f.Location?.Line ?? 0)
                .Select(f => MetricRow.From(f, f.Signature == currentSignature))
                .ToList();
            MetricsList.ItemsSource = rows;
            if (rows.FirstOrDefault(r => r.IsCurrent) is { } current)
            {
                MetricsList.SelectedItem = current;
                MetricsList.ScrollIntoView(current);
            }
        }

        private void RenderFlowchart(FlowchartResult result)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            FlowchartTab.IsSelected = true;
            ShowAccuracy(result.ParseErrorCount);
            ShowMetricRows(result.Metrics?.Signature);

            if (!result.Succeeded || result.Graph is not { } graph)
            {
                SummaryText.Text = result.Message ?? L("フローチャートを作れませんでした。");
                return;
            }

            TargetText.Text = graph.Title;
            SummaryText.Text = F($"{((result.Metrics is { } m
                    ? F($"複雑度 {m.Complexity}（{MetricRow.Describe(m.Complexity)}）　入れ子 {m.MaxNesting} 段　{m.Lines} 行　")
                    : ""))}箱 {graph.Nodes.Count} 個　{result.ElapsedMilliseconds:F0} ms");

            try
            {
                if (flowchart.Show(graph) is { } warning)
                {
                    SummaryText.Text += "\n" + warning;
                }
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                flowchart.Clear();
                SummaryText.Text = F($"フローチャートを描けませんでした: {ex.Message}");
                package.Output.WriteLine(F($"フローチャートの描画に失敗: {ex}"));
                return;
            }

            nsChart.Show(graph.Subject.Length > 0 ? F($"{graph.Subject} の N-S チャート") : graph.Title, result.NsChart);
            ShowFlowExecution();
            FitLater(flowchart, ShowFlowExecution);
        }

        private void FitFlowchartButton_Click(object sender, RoutedEventArgs e) => flowchart.FitToView();

        private void ResetFlowchartZoomButton_Click(object sender, RoutedEventArgs e) => flowchart.ShowActualSize();

        // ---- #include グラフ ----

        /// <summary>右クリックメニューのコマンドからも呼ばれる。</summary>
        internal Task ShowIncludeGraphAsync() => RunAsync(IncludeGraphButton, L("#include グラフを作成中…"), async () =>
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync();
            var options = ReadIncludeOptions();
            var result = await analyzer.IncludeGraphAsync(options, package.DisposalToken);
            await package.JoinableTaskFactory.SwitchToMainThreadAsync();
            lastIncludeRequest = result.Succeeded ? options : lastIncludeRequest;
            RenderIncludeGraph(result);
        });

        private void IncludeGraphButton_Click(object sender, RoutedEventArgs e) =>
            package.JoinableTaskFactory.RunAsync(ShowIncludeGraphAsync).FileAndForget("Mitori/IncludeGraph");

        private void IncludeOption_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // InitializeComponent の途中にも呼ばれる。まだ図を描いていなければ何もしない。
            if (lastIncludeRequest is not { } previous)
            {
                return;
            }

            package.JoinableTaskFactory.RunAsync(() => RunAsync(IncludeGraphButton, L("#include グラフを作成中…"), async () =>
            {
                await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                var options = ReadIncludeOptions();
                options.Parse = previous.Parse;

                await TaskScheduler.Default;
                var service = await package.Analyzer.GetServiceAsync(package.DisposalToken);
                var result = await service.GetIncludeGraphAsync(options, package.DisposalToken);

                await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                lastIncludeRequest = options;
                RenderIncludeGraph(result);
            })).FileAndForget("Mitori/IncludeGraphOption");
        }

        private IncludeGraphRequest ReadIncludeOptions() => new IncludeGraphRequest
        {
            DownDepth = TagOf(IncludeDownBox, 1),
            UpDepth = TagOf(IncludeUpBox, 2),
            MaxNodes = TagOf(IncludeLimitBox, 80),
            ShowSystemHeaders = (IncludeSystemBox.SelectedItem as ComboBoxItem)?.Tag as string != "False",
        };

        private void RenderIncludeGraph(IncludeGraphResult result)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            IncludeGraphTab.IsSelected = true;
            ShowAccuracy(result.ParseErrorCount);

            if (!result.Succeeded || result.Graph is not { } graph)
            {
                SummaryText.Text = result.Message ?? L("#include グラフを作れませんでした。");
                return;
            }

            TargetText.Text = graph.Title;
            var up = graph.Nodes.Count(n => n.Attributes.TryGetValue("role", out var role) && role == "up");
            var down = graph.Nodes.Count(n => n.Attributes.TryGetValue("role", out var role) && role == "down");
            SummaryText.Text = F($"このファイルをコンパイルすると {result.TotalFiles} 個のファイルを読む（システムヘッダ以外 {result.UserFiles} 個）　図: 読む元 {up} 個 / 読む先 {down} 個　{result.ElapsedMilliseconds:F0} ms{((result.Scope is { } scope ? "　" + scope : ""))}{((result.Truncated ? F($"　※上限（{lastIncludeRequest?.MaxNodes ?? 80} 個）に達したので、遠いファイルは出していません") : ""))}");

            try
            {
                if (includeGraph.Show(graph) is { } warning)
                {
                    SummaryText.Text += "\n" + warning;
                }
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                includeGraph.Clear();
                SummaryText.Text = F($"#include グラフを描けませんでした: {ex.Message}");
                package.Output.WriteLine(F($"#include グラフの描画に失敗: {ex}"));
                return;
            }

            FitLater(includeGraph);
        }

        private void FitIncludeGraphButton_Click(object sender, RoutedEventArgs e) => includeGraph.FitToView();

        private void ResetIncludeGraphZoomButton_Click(object sender, RoutedEventArgs e) => includeGraph.ShowActualSize();

        // ---- 図の書き出し（どの図も共通。ボタンの Tag でどの図かを決める） ----

        private GraphCanvas CanvasOf(object sender) => (sender as FrameworkElement)?.Tag as string switch
        {
            "CallGraph" => callGraph,
            "Flowchart" => flowchart,
            "IncludeGraph" => includeGraph,
            "StateMachine" => stateMachine,
            "ObjectGraph" => objectGraph,
            _ => diagram,
        };

        private void CopyMermaidButton_Click(object sender, RoutedEventArgs e) =>
            SummaryText.Text = IsNsShown(sender)
                ? L("N-S チャートは Mermaid にできません（Mermaid に N-S チャートの書き方が無いため）。「画像をコピー」か「保存…」を使ってください。")
                : DiagramExporter.CopyMermaid(CanvasOf(sender));

        private void CopyImageButton_Click(object sender, RoutedEventArgs e) =>
            SummaryText.Text = IsNsShown(sender)
                ? DiagramExporter.CopyElementImage(nsChart.Content as FrameworkElement)
                : DiagramExporter.CopyImage(CanvasOf(sender));

        private void SaveDiagramButton_Click(object sender, RoutedEventArgs e)
        {
            if (IsNsShown(sender))
            {
                if (DiagramExporter.SaveElement(nsChart.Content as FrameworkElement, nsChart.Title, null) is { } saved)
                {
                    SummaryText.Text = saved;
                }

                return;
            }

            if (DiagramExporter.SaveAs(CanvasOf(sender)) is { } message)
            {
                SummaryText.Text = message;
            }
        }

        // ---- 仮想関数・配置 ----

        /// <summary>右クリックメニューのコマンドからも呼ばれる。</summary>
        internal Task InspectClassAsync() => RunAsync(InspectButton, L("クラスを調べています…"), async () =>
        {
            var result = await analyzer.InspectClassAtCaretAsync(package.DisposalToken);
            await package.JoinableTaskFactory.SwitchToMainThreadAsync();
            RenderInspection(result);
        });

        private void InspectButton_Click(object sender, RoutedEventArgs e) =>
            package.JoinableTaskFactory.RunAsync(InspectClassAsync).FileAndForget("Mitori/InspectClass");

        private void RenderInspection(ClassInspectionResult result)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            InspectTab.IsSelected = true;
            ShowAccuracy(result.ParseErrorCount);

            if (!result.Succeeded)
            {
                SummaryText.Text = result.Message ?? L("クラスを調べられませんでした。");
                return;
            }

            TargetText.Text = F($"{result.ClassName}（クラス）");
            SummaryText.Text = F($"仮想関数 {result.VirtualFunctions.Count} 個{((result.Layout is { } l ? F($"　sizeof {l.Size} バイト") : ""))}{((result.Warnings.Count > 0 ? F($"　注意 {result.Warnings.Count} 件") : ""))}　{result.ElapsedMilliseconds:F0} ms{((result.Scope is { } scope ? "　" + scope : ""))}");

            // 注意
            WarningList.ItemsSource = result.Warnings;
            WarningList.Visibility = result.Warnings.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

            // 仮想関数。関数の行の下に、上書きしている派生クラスの行を続ける。
            var virtualRows = new List<VirtualRow>();
            VirtualRow? focus = null;
            foreach (var function in result.VirtualFunctions)
            {
                var row = VirtualRow.From(function);
                virtualRows.Add(row);
                if (function.Slot == result.FocusSlot)
                {
                    focus = row;
                }

                virtualRows.AddRange(function.Overriders.Select(o => VirtualRow.Overrider(o, function.Name)));
            }

            VirtualList.ItemsSource = virtualRows;
            VirtualSummaryText.Text = VirtualSummary(result);
            if (focus is not null)
            {
                VirtualList.SelectedItem = focus;
                VirtualList.ScrollIntoView(focus);
            }

            // メモリ配置
            if (result.Layout is not { } layout)
            {
                LayoutSummaryText.Text = result.LayoutUnavailableReason ?? L("配置を出せませんでした。");
                LayoutStripHost.Content = null;
                LayoutList.ItemsSource = null;
                return;
            }

            var layoutRows = layout.Entries.Select(e => new LayoutRow(e)).ToList();
            LayoutList.ItemsSource = layoutRows;
            LayoutSummaryText.Text = LayoutSummary(layout);
            LayoutStripHost.Content = LayoutStrip.Create(layout.Entries, layout.Size, entry =>
            {
                var row = layoutRows.FirstOrDefault(r => ReferenceEquals(r.Entry, entry));
                if (row is not null)
                {
                    LayoutList.SelectedItem = row;
                    LayoutList.ScrollIntoView(row);
                }
            });
        }

        private static string VirtualSummary(ClassInspectionResult result)
        {
            var functions = result.VirtualFunctions;
            if (functions.Count == 0)
            {
                return L("仮想関数はありません（このクラスにも、基底クラスにも）。");
            }

            var own = functions.Count(f => f.State is VirtualFunctionState.Introduced or VirtualFunctionState.Overridden);
            var inherited = functions.Count(f => f.State == VirtualFunctionState.Inherited);
            var pure = functions.Count(f => f.IsPure);
            return F($"このクラスで書いている {own} / 受け継いだまま {inherited}{((pure > 0 ? F($" / 純粋仮想のまま {pure}（このクラスは抽象クラスで、new できません）") : ""))}。太字 = このクラスで書いている関数、橙 = 直したほうがよいかもしれない行。マウスを乗せると宣言が出ます。");
        }

        private static string LayoutSummary(MemoryLayoutInfo layout)
        {
            var percent = layout.Size == 0 ? 0 : layout.PaddingBytes * 100.0 / layout.Size;
            var target = layout.PointerSize == 4 ? "x86" : "x64";
            var text = F($"sizeof {layout.Size} バイト / alignof {layout.Alignment} / 隙間 {layout.PaddingBytes} バイト（{percent:F0}%）　※ {target} の MSVC でビルドしたときの配置");
            if (layout.ReorderedSize is { } reordered)
            {
                text += F($"\nメンバ変数を大きい型から順に並べると {reordered} バイトになります（{layout.Size - reordered} バイト減る）。配列でたくさん持つクラスや、GPU に送る構造体なら効きます。");
            }

            return text;
        }

        private void InspectList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var location = (sender as ListView)?.SelectedItem switch
            {
                VirtualRow row => row.Location,
                LayoutRow row => row.Location,
                _ => null,
            };

            if (location is not null)
            {
                DocumentNavigator.Open(package, location);
            }
        }

        private void WarningList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (WarningList.SelectedItem is ClassWarning { Location: { } location })
            {
                DocumentNavigator.Open(package, location);
            }
        }

        /// <summary>右クリックメニューのコマンドからも呼ばれる。</summary>
        internal Task TrackAsync() => RunAsync(TrackButton, L("追跡中…"), async () =>
        {
            var outcome = await analyzer.TrackAtCaretAsync(package.DisposalToken);
            await package.JoinableTaskFactory.SwitchToMainThreadAsync();
            ShowTracking(outcome);
        });

        private void TrackButton_Click(object sender, RoutedEventArgs e) =>
            package.JoinableTaskFactory.RunAsync(TrackAsync).FileAndForget("Mitori/Track");

        private void AnalyzeButton_Click(object sender, RoutedEventArgs e) =>
            package.JoinableTaskFactory.RunAsync(() => RunAsync(AnalyzeButton, L("解析中…"), async () =>
            {
                var outcome = await analyzer.AnalyzeAsync(package.DisposalToken);
                await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                ShowAnalysis(outcome);
            })).FileAndForget("Mitori/Analyze");

        private void InfoButton_Click(object sender, RoutedEventArgs e) =>
            package.JoinableTaskFactory.RunAsync(() => RunAsync(InfoButton, L("接続中…"), async () =>
            {
                await TaskScheduler.Default;
                var service = await package.Analyzer.GetServiceAsync(package.DisposalToken);
                var info = await service.GetInfoAsync(package.DisposalToken);

                await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                SummaryText.Text =
                    $"{info.ClangVersion}\nresource-dir: {info.ResourceDirectory ?? L("(見つかりません)")}\npid: {info.ProcessId}";
            })).FileAndForget("Mitori/Info");

        /// <summary>ボタンを押せなくして処理を走らせ、失敗したら画面と出力ウィンドウに出す。</summary>
        private async Task RunAsync(Button button, string busyMessage, Func<Task> work)
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync();
            button.IsEnabled = false;
            SummaryText.Text = busyMessage;

            try
            {
                await work();
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                SummaryText.Text = F($"失敗しました: {ex.Message}");
                package.Output.WriteLine(F($"失敗しました: {ex}"));
            }
            finally
            {
                await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                button.IsEnabled = true;
            }
        }

        private void ShowTracking(TrackingOutcome outcome)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            TrackingTab.IsSelected = true;

            var result = outcome.Result;
            trackedTarget = result.Succeeded ? result.Target : null;
            trackedReferences = result.Succeeded ? result.References : Array.Empty<SymbolReference>();
            var isValue = trackedTarget is { Kind: SymbolKind.Variable or SymbolKind.Field or SymbolKind.Parameter };
            RecordSitesButton.IsEnabled = isValue && trackedReferences.Any(r => ReferenceKindText.IsModification(r.Kind));
            AddTargetWatchButton.IsEnabled = isValue;

            if (!result.Succeeded || result.Target is null)
            {
                TargetText.Text = "";
                SummaryText.Text = result.Message ?? L("見つかりませんでした。");
                ShowAccuracy(result.ParseErrorCount);
                allReferences = new List<ListRow>();
                ApplyFilter();
                return;
            }

            var target = result.Target;
            TargetText.Text = target.QualifiedName + Paren(SymbolKindText(target.Kind));

            var references = result.References;
            var modifications = references.Count(r => ReferenceKindText.IsModification(r.Kind));
            var reads = references.Count(r => r.Kind == ReferenceKind.Read);
            var calls = references.Count(r => r.Kind == ReferenceKind.Call);
            SummaryText.Text =
                F($"参照 {references.Count} 件（変更 {modifications} / 読み取り {reads} / 呼び出し {calls}）　{result.Scope ?? L("範囲: このファイルと、#include しているヘッダ")}　{result.ElapsedMilliseconds:F0} ms");
            ShowAccuracy(result.ParseErrorCount);

            allReferences = references
                .Select(r => new ListRow(
                    ReferenceKindText.Get(r.Kind),
                    r.LineText ?? "",
                    r.Location,
                    container: r.ContainerName,
                    referenceKind: r.Kind,
                    accessExpression: r.AccessExpression))
                .ToList();
            ApplyFilter();
            UpdateTrackingValues();
        }

        private void ShowAnalysis(AnalysisOutcome outcome)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            DeclarationsTab.IsSelected = true;
            TargetText.Text = $"{outcome.Snapshot.FilePath} | {outcome.Snapshot.ConfigurationLabel}";

            var result = outcome.Result;
            if (!result.Succeeded)
            {
                SummaryText.Text = result.FailureMessage ?? L("解析に失敗しました。");
                AccuracyText.Text = "";
                DeclarationList.ItemsSource = null;
                return;
            }

            SummaryText.Text = F($"宣言 {result.Declarations.Count} 件 / {result.ElapsedMilliseconds:F0} ms");
            ShowAccuracy(result.Diagnostics.Count(d => d.Severity >= DiagnosticSeverity.Error));

            DeclarationList.ItemsSource = result.Declarations
                .Select(s => new ListRow(SymbolKindText(s.Kind), s.QualifiedName + (s.IsDefinition ? "" : L("（宣言のみ）")), s.Location))
                .ToList();
        }

        private void ShowAccuracy(int errorCount)
        {
            AccuracyText.Text = errorCount == 0
                ? L("読み取り: 正常")
                : F($"読み取り: 解析エラー {errorCount} 件。コードを正しく読めていない可能性があり、結果が欠けることがあります（詳細は出力ウィンドウの「Mitori」で「ファイルを解析」）");
        }

        private void FilterBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // InitializeComponent の途中（一覧ができる前）にも呼ばれる。
            if (ReferenceList is not null)
            {
                ApplyFilter();
            }
        }

        private void ApplyFilter()
        {
            var filter = (FilterBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "All";
            ReferenceList.ItemsSource = allReferences.Where(row => Matches(row.ReferenceKind, filter)).ToList();
        }

        private static bool Matches(ReferenceKind? kind, string filter) => filter switch
        {
            "Modification" => kind is { } k && ReferenceKindText.IsModification(k),
            "Read" => kind == ReferenceKind.Read,
            "Call" => kind == ReferenceKind.Call,
            "Declaration" => kind == ReferenceKind.Definition || kind == ReferenceKind.Declaration,
            _ => true,
        };

        private void List_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (sender is ListView { SelectedItem: ListRow { Location: { } location } })
            {
                DocumentNavigator.Open(package, location);
            }
        }

        // ---- 履歴 ----

        private void RecordSitesButton_Click(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (trackedTarget is null)
            {
                return;
            }

            HistoryTab.IsSelected = true;
            var error = package.Tracepoints.Start(trackedTarget, trackedReferences);
            if (error is not null)
            {
                package.History.AddNote(error);
            }
        }

        private void StopRecordingButton_Click(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            package.Tracepoints.Stop();
        }

        private void ShowRecordingStatus()
        {
            var recording = package.Tracepoints.IsRecording;
            StopRecordingButton.IsEnabled = recording;
            RecordingStatusText.Text = recording
                ? F($"変更箇所の記録: {package.Tracepoints.Status}")
                : F($"変更箇所の記録: していません（「追跡」タブの「変更箇所で値を記録」で開始）{((string.IsNullOrEmpty(package.Tracepoints.Status) ? "" : "　" + package.Tracepoints.Status))}");
        }

        private void AddWatchButton_Click(object sender, RoutedEventArgs e) => AddWatch(WatchBox.Text, clearBox: true);

        private void WatchBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                AddWatch(WatchBox.Text, clearBox: true);
                e.Handled = true;
            }
        }

        private void AddTargetWatchButton_Click(object sender, RoutedEventArgs e)
        {
            if (trackedTarget is not null)
            {
                AddWatch(trackedTarget.Name, clearBox: false);
            }
        }

        private void AddWatch(string expression, bool clearBox)
        {
            var error = package.Watches.Add(expression);
            WatchStatusText.Text = error ?? package.Watches.Status;
            if (error is null && clearBox)
            {
                WatchBox.Clear();
            }
        }

        private void RemoveWatchButton_Click(object sender, RoutedEventArgs e)
        {
            if (WatchList.SelectedItem is string expression)
            {
                package.Watches.Expressions.Remove(expression);
            }
        }

        private void ClearHistoryButton_Click(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            package.History.Clear();
        }

        private void HistoryFilterBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // InitializeComponent の途中（historyView ができる前）にも呼ばれる。
            if (historyView is not null)
            {
                ApplyHistoryFilter();
            }
        }

        private void ApplyHistoryFilter()
        {
            var changedOnly = (HistoryFilterBox.SelectedItem as ComboBoxItem)?.Tag as string != "All";
            historyView.Filter = changedOnly ? row => ((HistoryRow)row).ShowWhenChangedOnly : null;
        }

        private void OnHistoryRowsChanged()
        {
            // まとめて何十行も届いたとき、1 行ごとに表示を更新すると重いので、落ち着いてから 1 回だけ更新する。
            if (historyRefreshPending)
            {
                return;
            }

            historyRefreshPending = true;
            package.JoinableTaskFactory.RunAsync(VsTaskRunContext.UIThreadBackgroundPriority, async () =>
            {
                // 今の処理（行の追加）が終わるまで待つ。
                await package.JoinableTaskFactory.SwitchToMainThreadAsync(alwaysYield: true);
                historyRefreshPending = false;
                var rows = package.History.Rows;
                HistoryCountText.Text = F($"{rows.Count} 件{((package.History.IsFull ? L("（上限）") : ""))}");

                // 新しい行が見えるように、いちばん下まで送る。
                if (rows.Count > 0)
                {
                    HistoryList.ScrollIntoView(rows[rows.Count - 1]);
                }

                UpdateHistoryChart();
            }).FileAndForget("Mitori/HistoryRefresh");
        }

        private void HistoryList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (HistoryList.SelectedItem is HistoryRow { Location: { } location })
            {
                DocumentNavigator.Open(package, location);
            }
        }

        private static string SymbolKindText(SymbolKind kind) => kind switch
        {
            SymbolKind.Namespace => L("名前空間"),
            SymbolKind.Class => L("クラス"),
            SymbolKind.Struct => L("構造体"),
            SymbolKind.Union => L("共用体"),
            SymbolKind.Enum => L("列挙型"),
            SymbolKind.EnumConstant => L("列挙子"),
            SymbolKind.Function => L("関数"),
            SymbolKind.Method => L("メンバ関数"),
            SymbolKind.Constructor => L("コンストラクタ"),
            SymbolKind.Destructor => L("デストラクタ"),
            SymbolKind.Field => L("メンバ変数"),
            SymbolKind.Variable => L("変数"),
            SymbolKind.Parameter => L("引数"),
            SymbolKind.Typedef => "typedef",
            SymbolKind.TypeAlias => L("using 別名"),
            SymbolKind.ClassTemplate => L("クラステンプレート"),
            SymbolKind.FunctionTemplate => L("関数テンプレート"),
            SymbolKind.Macro => L("マクロ"),
            _ => kind.ToString(),
        };

        /// <summary>一覧の 1 行。追跡と宣言で共通。</summary>
        private sealed class ListRow : System.ComponentModel.INotifyPropertyChanged
        {
            private string currentValue = "";

            public ListRow(string kind, string text, SourceLocation? location, string? container = null, ReferenceKind? referenceKind = null, string? accessExpression = null)
            {
                Kind = kind;
                Text = text;
                Location = location;
                Container = container ?? "";
                ReferenceKind = referenceKind;
                AccessExpression = accessExpression;
            }

            public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

            /// <summary>その場所で値を読む式（p.hp など）。止まったときに「今の値」を評価するのに使う。</summary>
            public string? AccessExpression { get; }

            /// <summary>デバッガで止まっている関数の中の行だけ、止まったときの値。</summary>
            public string CurrentValue
            {
                get => currentValue;
                set
                {
                    if (currentValue != value)
                    {
                        currentValue = value;
                        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(CurrentValue)));
                    }
                }
            }

            public string Kind { get; }
            public string Text { get; }
            public SourceLocation? Location { get; }
            public string Container { get; }
            public ReferenceKind? ReferenceKind { get; }
            public bool IsModification => ReferenceKind is { } k && ReferenceKindText.IsModification(k);
            public string FileName => Location is null ? "" : Path.GetFileName(Location.FilePath);
            public string Line => Location is null ? "" : Location.Line.ToString();
        }
    }
}
