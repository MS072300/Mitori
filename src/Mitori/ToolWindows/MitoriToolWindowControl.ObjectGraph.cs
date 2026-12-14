using System;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Mitori.Debugging;
using Mitori.Diagrams;
using Microsoft.VisualStudio.Shell;
using static Mitori.Localization.Text;

namespace Mitori.ToolWindows
{
    /// <summary>
    /// 「オブジェクト図」タブ: デバッガで止まっている所の this・ローカル変数から、ポインタをたどって実際のオブジェクトを描く。
    /// 読むのは「今の値で描く」を押したときと、このタブを開いていて止まったときだけ（動かしている間・ほかのタブでは何もしない）。
    /// </summary>
    public partial class MitoriToolWindowControl
    {
        private readonly GraphCanvas objectGraph = new GraphCanvas();

        private void ObjectGraphReadButton_Click(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            ReadObjectGraph();
        }

        private void ObjectRootBox_KeyDown(object sender, KeyEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (e.Key == Key.Enter && package.Debugger.LastBreak is not null && !isDebuggeeRunning)
            {
                ReadObjectGraph();
                e.Handled = true;
            }
        }

        private void OnObjectGraphBreak()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            ObjectGraphReadButton.IsEnabled = true;
            if (ObjectFollowBox.IsChecked == true && ObjectGraphTab.IsSelected)
            {
                ReadObjectGraph();
            }
            else if (objectGraph.CurrentGraph is not null)
            {
                ObjectStatusText.Text = L("止まりました。「今の値で描く」で読み直せます（図は前に止まったときの値です）。");
            }
        }

        private void OnObjectGraphResumed()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            ObjectGraphReadButton.IsEnabled = false;
            if (objectGraph.CurrentGraph is not null)
            {
                ObjectStatusText.Text = L("実行中です（図は前に止まったときの値です）。");
            }
        }

        private void ReadObjectGraph()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var dte = package.Debugger.Dte;
            if (dte is null || package.Debugger.LastBreak is null || isDebuggeeRunning)
            {
                ObjectStatusText.Text = L("デバッガで止まっているときに描けます。");
                return;
            }

            var options = new ObjectGraphReader.Options
            {
                Depth = TagOf(ObjectDepthBox, 3),
                MaxObjects = TagOf(ObjectLimitBox, 40),
                Root = ObjectRootBox.Text,
            };

            var stopwatch = Stopwatch.StartNew();
            ObjectGraphReport report;
            try
            {
                report = ObjectGraphReader.Read(dte, options);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                ObjectStatusText.Text = F($"読めませんでした: {ex.Message}");
                package.Output.WriteLine(F($"オブジェクト図の読み取りに失敗: {ex}"));
                return;
            }

            ObjectFindingList.ItemsSource = report.Findings.Select(f => new ObjectFindingRow(f)).ToList();
            var problems = report.Findings.Count(f => f.Level != ObjectFindingLevel.Info);
            ObjectGraphTab.Header = problems > 0 ? F($"オブジェクト図 !{problems}") : L("オブジェクト図");

            if (report.Graph.Nodes.Count == 0)
            {
                objectGraph.Clear();
                ObjectStatusText.Text = report.Message ?? L("たどれるオブジェクトがありません（this もポインタのローカル変数もない関数です。起点に式を書けます）。");
                return;
            }

            ObjectStatusText.Text = F($"オブジェクト {report.Objects} 個 / 線 {report.Graph.Edges.Count} 本{((problems > 0 ? F($" / 気になる所 {problems} 件") : ""))}　{stopwatch.ElapsedMilliseconds} ms（デバッガとのやり取り {report.Calls} 回）{((report.Truncated ? L("　※上限に達したので、先は省きました（上限・深さを上げる、起点を絞る）") : ""))}{((report.Message is { } message ? "\n" + message : ""))}");

            try
            {
                if (objectGraph.Show(report.Graph) is { } warning)
                {
                    ObjectStatusText.Text += "\n" + warning;
                }
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                objectGraph.Clear();
                ObjectStatusText.Text = F($"オブジェクト図を描けませんでした: {ex.Message}");
                package.Output.WriteLine(F($"オブジェクト図の描画に失敗: {ex}"));
                return;
            }

            FitLater(objectGraph);
        }

        private void FitObjectGraphButton_Click(object sender, RoutedEventArgs e) => objectGraph.FitToView();

        private void ResetObjectGraphZoomButton_Click(object sender, RoutedEventArgs e) => objectGraph.ShowActualSize();

        private void ObjectFindingList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (ObjectFindingList.SelectedItem is ObjectFindingRow { Finding.NodeId: { } id })
            {
                objectGraph.ScrollToNode(id, onlyIfHidden: false);
            }
        }

        private sealed class ObjectFindingRow
        {
            public ObjectFindingRow(ObjectFinding finding)
            {
                Finding = finding;
            }

            public ObjectFinding Finding { get; }

            public string StateName => Finding.Level switch
            {
                ObjectFindingLevel.Problem => "Error",
                ObjectFindingLevel.Warning => "Note",
                _ => "",
            };

            public string StateText => Finding.Level switch
            {
                ObjectFindingLevel.Problem => "×",
                ObjectFindingLevel.Warning => "!",
                _ => Bullet,
            };

            public string Message => Finding.Message;
            public string Tip => Finding.Message;
        }
    }
}
