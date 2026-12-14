using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Mitori.Infrastructure;
using Mitori.Protocol;
using Mitori.Protocol.Gpu;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using static Mitori.Localization.Text;

namespace Mitori.ToolWindows
{
    /// <summary>
    /// 「パイプライン」タブ: CreateGraphicsPipelineState ごとに、ルートシグネチャ・入力レイアウト・レンダーターゲットとシェーダーを突き合わせる。
    /// ボタンを押したときだけ調べる（C++ は索引に控えた設定、シェーダーはテキストを読むだけ）。
    /// </summary>
    public partial class MitoriToolWindowControl
    {
        private List<PipelineListRow> pipelineRows = new List<PipelineListRow>();
        private int pipelineVersion;

        private void PipelineCheckButton_Click(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var version = ++pipelineVersion;
            PipelineCheckButton.IsEnabled = false;
            PipelineStatusText.Text = L("パイプラインとシェーダーを読んでいます…");

            package.JoinableTaskFactory.RunAsync(async () =>
            {
                try
                {
                    await TaskScheduler.Default;
                    var service = await package.Analyzer.GetServiceAsync(package.DisposalToken);
                    var result = await service.CheckPipelinesAsync(new PipelineCheckRequest(), package.DisposalToken);

                    await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                    if (version == pipelineVersion)
                    {
                        ShowPipelineResult(result);
                    }
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                    PipelineStatusText.Text = F($"調べられませんでした: {ex.Message}");
                    package.Output.WriteLine(F($"[パイプライン] {ex}"));
                }
                finally
                {
                    await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                    PipelineCheckButton.IsEnabled = true;
                }
            }).FileAndForget("Mitori/Pipelines");
        }

        private void ShowPipelineResult(PipelineCheckResult result)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var previous = (PipelineList.SelectedItem as PipelineListRow)?.Key;
            pipelineRows = result.Pipelines.Select(p => new PipelineListRow(p)).ToList();
            PipelineList.ItemsSource = pipelineRows;

            var broken = pipelineRows.Count(r => r.Info.State == GpuMatchState.Mismatch);
            PipelineTab.Header = broken > 0 ? F($"パイプライン ×{broken}") : L("パイプライン");
            if (!result.Succeeded || pipelineRows.Count == 0)
            {
                PipelineStatusText.Text = result.Message ?? L("調べられませんでした。");
                ShowPipeline(null);
                return;
            }

            PipelineStatusText.Text = F($"合わない {broken} / 注意 {pipelineRows.Count(r => r.Info.State == GpuMatchState.Note)} / 合っている {pipelineRows.Count(r => r.Info.State == GpuMatchState.Match)}（パイプライン {pipelineRows.Count}・シェーダー {result.ShaderFileCount} ファイル）　{result.ElapsedMilliseconds:F0} ms");
            PipelineStatusText.ToolTip = result.Scope;

            var select = pipelineRows.FirstOrDefault(r => r.Key == previous) ?? pipelineRows[0];
            PipelineList.SelectedItem = select;
            PipelineList.ScrollIntoView(select);
            if (pendingPipelineSelect is not null)
            {
                SelectPendingPipeline();
            }
        }

        private void PipelineList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            ShowPipeline(PipelineList.SelectedItem as PipelineListRow);
        }

        private void PipelineFilter_Changed(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            ShowPipeline(PipelineList.SelectedItem as PipelineListRow);
        }

        private void ShowPipeline(PipelineListRow? row)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (row is null)
            {
                PipelineRowList.ItemsSource = null;
                PipelineDetailText.Text = "";
                UpdatePipelineButtons();
                return;
            }

            var info = row.Info;
            PipelineDetailText.Text = $"{info.Function}{Paren(FileAndLine(info.Location))}{Gap}{info.ShaderText}"
                + (info.RootSignatureText.Length > 0 ? F($"　ルートシグネチャ: {info.RootSignatureText}") : "");
            var onlyProblems = PipelineProblemsOnlyBox.IsChecked == true;
            PipelineRowList.ItemsSource = info.Rows
                .Where(r => !onlyProblems || r.State != PipelineRowState.Match)
                .Select(r => new PipelineDetailRow(r))
                .ToList();
            UpdatePipelineButtons();
        }

        private void PipelineRowList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            UpdatePipelineButtons();
        }

        private void UpdatePipelineButtons()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var row = (PipelineRowList.SelectedItem as PipelineDetailRow)?.Row;
            PipelineCppButton.IsEnabled = row?.CppLocation is not null;
            PipelineShaderButton.IsEnabled = row?.ShaderLocation is not null;
        }

        /// <summary>上の一覧: CreateGraphicsPipelineState を呼んでいる行へ。</summary>
        private void PipelineList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (PipelineList.SelectedItem is PipelineListRow { Info.Location: { } location })
            {
                DocumentNavigator.Open(package, location);
            }
        }

        /// <summary>下の一覧: C++ 側（無ければシェーダー側）へ。</summary>
        private void PipelineRowList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (PipelineRowList.SelectedItem is PipelineDetailRow { Row: var row } && (row.CppLocation ?? row.ShaderLocation) is { } location)
            {
                DocumentNavigator.Open(package, location);
            }
        }

        private void PipelineCppButton_Click(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (PipelineRowList.SelectedItem is PipelineDetailRow { Row.CppLocation: { } location })
            {
                DocumentNavigator.Open(package, location);
            }
        }

        private void PipelineShaderButton_Click(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (PipelineRowList.SelectedItem is PipelineDetailRow { Row.ShaderLocation: { } location })
            {
                DocumentNavigator.Open(package, location);
            }
        }

        private static string FileAndLine(SourceLocation? location) =>
            location is null ? "" : $"{Path.GetFileName(location.FilePath)}:{location.Line}";

        private sealed class PipelineListRow
        {
            public PipelineListRow(PipelineInfo info)
            {
                Info = info;
            }

            public PipelineInfo Info { get; }
            public string Key => $"{Info.Location?.FilePath}|{Info.Location?.Line}";
            public string StateName => Info.State.ToString();

            public string StateText => Info.State switch
            {
                GpuMatchState.Mismatch => $"× {Info.ErrorCount}" + (Info.WarningCount > 0 ? $"  ! {Info.WarningCount}" : ""),
                GpuMatchState.Note => $"! {Info.WarningCount}",
                GpuMatchState.Unreadable => L("? 読めない"),
                _ => L("○ 合っている"),
            };

            public string Function => Info.Function;
            public string Shaders => Info.ShaderText;
            public string RootSignature => Info.RootSignatureText;
            public string Summary => Info.Summary;
            public string Tip => F($"{Info.Function}（{FileAndLine(Info.Location)}）\n{Info.ShaderText}\n{Info.Summary}\nダブルクリックで CreateGraphicsPipelineState の行へ");
        }

        private sealed class PipelineDetailRow
        {
            public PipelineDetailRow(PipelineRow row)
            {
                Row = row;
            }

            public PipelineRow Row { get; }
            public string StateName => Row.State.ToString();

            public string StateText => Row.State switch
            {
                PipelineRowState.Error => "×",
                PipelineRowState.Note => "!",
                PipelineRowState.Unknown => "?",
                _ => "○",
            };

            public string Section => Row.Section;
            public string Cpp => Row.Cpp;
            public string Shader => Row.Shader;
            public string Message => Row.Message;

            public string Tip => F($"{Row.Message}\nC++: {Row.Cpp}（{FileAndLine(Row.CppLocation)}）\nシェーダー: {Row.Shader}（{FileAndLine(Row.ShaderLocation)}）");
        }
    }
}
