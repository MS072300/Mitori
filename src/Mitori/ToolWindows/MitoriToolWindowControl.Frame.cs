using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Mitori.Infrastructure;
using Mitori.Protocol;
using Mitori.Protocol.Performance;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using static Mitori.Localization.Text;

namespace Mitori.ToolWindows
{
    /// <summary>
    /// 「毎フレーム」タブ: メインループから毎フレーム呼ばれる関数の中の、重い処理（GPU のリソースを作る・シェーダーのコンパイル・
    /// ファイルを読む・new・OutputDebugString など）を、索引から探して並べる。ボタンを押したときだけ調べる。
    /// </summary>
    public partial class MitoriToolWindowControl
    {
        private List<FrameRow> frameRows = new List<FrameRow>();
        private int frameVersion;

        private void FrameCheckButton_Click(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            FrameCheckButton.IsEnabled = false;
            FrameStatusText.Text = L("調べています…");
            var version = ++frameVersion;
            package.JoinableTaskFactory.RunAsync(async () =>
            {
                try
                {
                    await TaskScheduler.Default;
                    var service = await package.Analyzer.GetServiceAsync(package.DisposalToken);
                    var result = await service.CheckFrameCostAsync(new FrameCostRequest(), package.DisposalToken);

                    await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                    if (version == frameVersion)
                    {
                        ShowFrameResult(result);
                    }
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                    FrameStatusText.Text = F($"調べられませんでした: {ex.Message}");
                    package.Output.WriteLine(F($"[毎フレーム] {ex}"));
                }
                finally
                {
                    await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                    FrameCheckButton.IsEnabled = true;
                }
            }).FileAndForget("Mitori/FrameCost");
        }

        private void ShowFrameResult(FrameCostResult result)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            frameRows = result.Findings.Select(f => new FrameRow(f)).ToList();
            var problems = result.Findings.Count(f => f.State == FrameCostState.Problem);
            FrameTab.Header = problems > 0 ? F($"毎フレーム ×{problems}") : L("毎フレーム");
            FrameStatusText.Text = (result.Message ?? "") + $"{Gap}{result.ElapsedMilliseconds:F0} ms";
            FrameStatusText.ToolTip = (result.Scope ?? "") + "\n"
                + string.Join("\n", result.Roots.Select(r => F($"根: {r.Function}（{FileAndLine(r.Location)}）{r.Reason}")));
            ApplyFrameFilter();
        }

        private void FrameFilter_Changed(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            ApplyFrameFilter();
        }

        private void ApplyFrameFilter()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var showInfo = FrameShowInfoBox.IsChecked == true;
            var rows = frameRows.Where(r => showInfo || r.Finding.State != FrameCostState.Info).ToList();
            FrameList.ItemsSource = rows;
            if (rows.Count > 0)
            {
                FrameList.SelectedIndex = 0;
            }
            else
            {
                ShowFrameFinding(null);
            }
        }

        private void FrameList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            ShowFrameFinding(FrameList.SelectedItem as FrameRow);
        }

        private void ShowFrameFinding(FrameRow? row)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (row is null)
            {
                FrameDetailText.Text = "";
                FramePathList.ItemsSource = null;
                return;
            }

            FrameDetailText.Text = $"{row.Finding.Function}{Paren(FileAndLine(row.Finding.Location))}: {row.Finding.Text}\n{row.Finding.Explanation}";
            FramePathList.ItemsSource = row.Finding.Path.Select((s, i) => new FrameStepRow(s, i)).ToList();
        }

        private void FrameList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (FrameList.SelectedItem is FrameRow { Finding.Location: { } location })
            {
                DocumentNavigator.Open(package, location);
            }
        }

        private void FramePathList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (FramePathList.SelectedItem is FrameStepRow row)
            {
                if (row.Step.Location is { } location)
                {
                    DocumentNavigator.Open(package, location);
                }
                else if (FrameList.SelectedItem is FrameRow { Finding.Location: { } last })
                {
                    DocumentNavigator.Open(package, last);
                }
            }
        }

        private sealed class FrameRow
        {
            public FrameRow(FrameCostFinding finding)
            {
                Finding = finding;
            }

            public FrameCostFinding Finding { get; }

            public string StateName => Finding.State switch
            {
                FrameCostState.Problem => "Error",
                FrameCostState.Warning => "Note",
                _ => "Unknown",
            };

            public string StateText => Finding.State switch
            {
                FrameCostState.Problem => "×",
                FrameCostState.Warning => "!",
                _ => Bullet,
            };

            public string When => (Finding.EveryFrame ? L("毎フレーム") : L("条件しだい")) + (Finding.InLoop ? L("・ループ") : "");
            public string Kind => Finding.Kind;
            public string Call => Finding.Call;
            public string Function => Finding.Function;
            public string Place => FileAndLine(Finding.Location);
            public string Text => Finding.Text;

            public string Tip => F($"{Finding.Kind}: {Finding.Call}（{Finding.Function} {FileAndLine(Finding.Location)}）\n{(string.Join(" → ", Finding.Path.Select(s => s.Function)))}\nダブルクリックでその行へ");
        }

        private sealed class FrameStepRow
        {
            public FrameStepRow(FrameStep step, int index)
            {
                Step = step;
                Index = index;
            }

            public FrameStep Step { get; }
            public int Index { get; }
            public string Function => (Index == 0 ? "" : new string(' ', Math.Min(Index, 12) * 2) + "→ ") + Step.Function;
            public string Place => Step.Location is null ? L("（重い処理の行）") : FileAndLine(Step.Location);

            public string Note => Step.Location is null
                ? ""
                : string.Join(L("・"), new[] { Step.Conditional ? L("条件の中") : null, Step.InLoop ? L("ループの中") : null }.Where(s => s != null));

            public string StateName => Step.Conditional ? "Unknown" : "Match";
        }
    }
}
