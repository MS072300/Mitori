using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Mitori.Infrastructure;
using Mitori.Protocol.Graphs;
using Mitori.Protocol.Smells;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using static Mitori.Localization.Text;

namespace Mitori.ToolWindows
{
    /// <summary>
    /// 「一覧」タブ: キー操作・当たり判定の組み合わせ・ImGui の部品・調整値・シーンの切り替えを、索引から集めて並べる。
    /// ボタンを押したときだけ集める（ゲームの実行中は何もしない）。
    /// </summary>
    public partial class MitoriToolWindowControl
    {
        private ProjectListResult? lastLists;
        private int listVersion;

        /// <summary>種類ごとの列の見出し（まとまり・名前・詳しく・そのほか）。</summary>
        private static readonly Dictionary<string, string[]> ListHeaders = new Dictionary<string, string[]>
        {
            [ProjectListKinds.Input] = new[] { L("シーン・クラス"), L("キー・ボタン"), L("押し方"), L("呼んでいる関数") },
            [ProjectListKinds.Collision] = new[] { "", L("組み合わせ"), L("判定の関数"), L("判定している関数") },
            [ProjectListKinds.ImGui] = new[] { L("ウィンドウ"), L("ラベル"), L("部品"), L("変える変数") },
            [ProjectListKinds.Tuning] = new[] { L("クラス"), L("名前"), L("値"), L("種類") },
            [ProjectListKinds.Scene] = new[] { L("元のシーン"), L("切り替え先"), L("どうやって"), L("条件") },
        };

        private void ListBuildButton_Click(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            ListBuildButton.IsEnabled = false;
            ListStatusText.Text = L("集めています…");
            var version = ++listVersion;
            package.JoinableTaskFactory.RunAsync(async () =>
            {
                try
                {
                    await TaskScheduler.Default;
                    var service = await package.Analyzer.GetServiceAsync(package.DisposalToken);
                    var result = await service.GetProjectListsAsync(new ProjectListRequest(), package.DisposalToken);

                    await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                    if (version == listVersion)
                    {
                        lastLists = result;
                        ListStatusText.Text = (result.Message ?? "") + $"{Gap}{result.ElapsedMilliseconds:F0} ms";
                        ListSceneGraphButton.IsEnabled = result.SceneGraph is not null;
                        ApplyListFilter();
                    }
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                    ListStatusText.Text = F($"集められませんでした: {ex.Message}");
                    package.Output.WriteLine(F($"[一覧] {ex}"));
                }
                finally
                {
                    await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                    ListBuildButton.IsEnabled = true;
                }
            }).FileAndForget("Mitori/ProjectLists");
        }

        private void ListKindBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            ApplyListFilter();
        }

        private void ListFilter_Changed(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            ApplyListFilter();
        }

        private string SelectedListKind => (ListKindBox?.SelectedItem as ComboBoxItem)?.Tag as string ?? ProjectListKinds.Input;

        private void ApplyListFilter()
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            // InitializeComponent の途中（ComboBoxItem の IsSelected）でも呼ばれる。
            if (ProjectList is null || ListGroupColumn is null || ListNoteOnlyBox is null || ListFilterBox is null || ListDetailText is null)
            {
                return;
            }

            var kind = SelectedListKind;
            var headers = ListHeaders[kind];
            ListGroupColumn.Header = headers[0];
            ListGroupColumn.Width = headers[0].Length == 0 ? 0 : 140;
            ListNameColumn.Header = headers[1];
            ListDetailColumn.Header = headers[2];
            ListExtraColumn.Header = headers[3];

            if (lastLists is null)
            {
                ProjectList.ItemsSource = null;
                ListDetailText.Text = L("「一覧を作る」を押すと、ここに並びます。行を選ぶとコードの行とメモ、ダブルクリックでその行へ移動します。");
                return;
            }

            var filter = ListFilterBox.Text.Trim();
            var noteOnly = ListNoteOnlyBox.IsChecked == true;
            var rows = lastLists.Rows
                .Where(r => r.Kind == kind)
                .Where(r => !noteOnly || r.Note.Length > 0)
                .Where(r => filter.Length == 0 || new[] { r.Group, r.Name, r.Detail, r.Extra, r.Note, r.FunctionName }
                    .Any(s => s.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0))
                .Select(r => new ProjectListViewRow(r))
                .ToList();
            ProjectList.ItemsSource = rows;

            var warnings = lastLists.Rows.Count(r => r.IsWarning);
            ListTab.Header = warnings > 0 ? F($"一覧 !{warnings}") : L("一覧");
            ListDetailText.Text = rows.Count == 0
                ? kind == ProjectListKinds.Scene
                    ? L("シーンの切り替えが見つかりませんでした。enum（Scene::kTitle など）の値を変えて切り替えているなら、「状態遷移」タブでその enum を選ぶと図になります。")
                    : L("見つかりませんでした。")
                : "";
        }

        private void ProjectList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (ProjectList.SelectedItem is ProjectListViewRow row)
            {
                ListDetailText.Text = $"{row.Row.FunctionName}{Paren(row.Place)}: {row.Text}" + (row.Row.Note.Length > 0 ? "\n" + row.Row.Note : "");
            }
        }

        private void ProjectList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (ProjectList.SelectedItem is ProjectListViewRow { Row.Location: { } location })
            {
                DocumentNavigator.Open(package, location);
            }
        }

        /// <summary>シーンの切り替えを「状態遷移」タブの図に描く（状態遷移図と同じ描き方）。</summary>
        private void ListSceneGraphButton_Click(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (lastLists?.SceneGraph is not { } graph)
            {
                return;
            }

            RenderStateMachine(new StateMachineResult
            {
                Succeeded = true,
                Graph = graph,
                Message = L("シーンの切り替え"),
            });
            SummaryText.Text = F($"シーン {graph.Nodes.Count(n => n.Attributes.TryGetValue("role", out var role) && role == "state")} 個 / 切り替え {graph.Edges.Count} 本（「一覧」タブから。new XScene・ChangeScene の場所と、囲む if の条件）");
        }

        private sealed class ProjectListViewRow
        {
            public ProjectListViewRow(ProjectListRow row)
            {
                Row = row;
            }

            public ProjectListRow Row { get; }
            public string Mark => Row.IsWarning ? "!" : Row.Note.Length > 0 ? Bullet : "";
            public string StateName => Row.IsWarning ? "Note" : "";
            public string Tip => Row.Note.Length > 0 ? Row.Note : L("ダブルクリックでその行へ");
            public string Group => Row.Group;
            public string Name => Row.Name;
            public string Detail => Row.Detail;
            public string Extra => Row.Extra;
            public string Note => Row.Note;
            public string Place => Row.Location is { } at ? $"{System.IO.Path.GetFileName(at.FilePath)}:{at.Line}" : "";
            public string Text => Row.Text.Trim();
        }
    }
}
