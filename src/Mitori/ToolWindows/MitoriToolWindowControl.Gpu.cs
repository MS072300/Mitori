using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Mitori.Debugging;
using Mitori.Infrastructure;
using Mitori.Protocol.Gpu;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;

namespace Mitori.ToolWindows
{
    /// <summary>
    /// 「GPU」タブ: シェーダーの cbuffer・StructuredBuffer と、C++ の構造体の並びの比較。
    /// ボタンを押したときだけ調べる（シェーダーはテキストを読むだけ、C++ は索引を使うので、clang の解析はしない）。
    /// </summary>
    public partial class MitoriToolWindowControl
    {
        private List<GpuBufferRow> gpuRows = new List<GpuBufferRow>();
        private bool gpuUpdatingCandidates;
        private int gpuVersion;

        private void GpuCheckButton_Click(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var version = ++gpuVersion;
            GpuCheckButton.IsEnabled = false;
            GpuStatusText.Text = "シェーダーを読んでいます…";

            package.JoinableTaskFactory.RunAsync(async () =>
            {
                try
                {
                    await TaskScheduler.Default;
                    var service = await package.Analyzer.GetServiceAsync(package.DisposalToken);
                    var result = await service.GetGpuLayoutsAsync(new GpuLayoutRequest(), package.DisposalToken);

                    await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                    if (version == gpuVersion)
                    {
                        ShowGpuResult(result);
                    }
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                    GpuStatusText.Text = "比べられませんでした: " + ex.Message;
                    package.Output.WriteLine("[GPU] " + ex);
                }
                finally
                {
                    await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                    GpuCheckButton.IsEnabled = true;
                }
            }).FileAndForget("Mitori/GpuLayouts");
        }

        private void ShowGpuResult(GpuLayoutResult result)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!result.Succeeded)
            {
                GpuStatusText.Text = result.Message ?? "比べられませんでした。";
                return;
            }

            var previous = (GpuBufferList.SelectedItem as GpuBufferRow)?.Info.Id;
            gpuRows = result.Buffers.Select(b => new GpuBufferRow(b)).ToList();
            var problems = gpuRows.Count(r => r.Info.State == GpuMatchState.Mismatch);
            var matched = gpuRows.Count(r => r.Info.State is GpuMatchState.Match or GpuMatchState.Note);
            GpuStatusText.Text = $"ずれ {problems} / 一致 {matched} / 相手なし {gpuRows.Count(r => r.Info.State == GpuMatchState.NoCandidate)}"
                + $"（バッファ {gpuRows.Count}）　{result.ElapsedMilliseconds:F0} ms";
            GpuStatusText.ToolTip = result.Scope;
            GpuTab.Header = problems > 0 ? $"GPU ×{problems}" : "GPU";
            ApplyGpuFilter();

            // 前に選んでいたもの → 開いているシェーダーのバッファ → いちばん上。
            var active = package.Debugger.Dte.ActiveDocument?.FullName;
            var select = gpuRows.FirstOrDefault(r => r.Info.Id == previous)
                ?? gpuRows.FirstOrDefault(r => active is not null && string.Equals(r.Info.Location?.FilePath, active, StringComparison.OrdinalIgnoreCase))
                ?? (GpuBufferList.Items.Count > 0 ? GpuBufferList.Items[0] as GpuBufferRow : null);
            GpuBufferList.SelectedItem = select;
            if (select is not null)
            {
                GpuBufferList.ScrollIntoView(select);
            }
            else
            {
                ShowGpuBuffer(null);
            }
        }

        private void GpuFilter_Changed(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            ApplyGpuFilter();
        }

        private void ApplyGpuFilter()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var onlyProblems = GpuProblemsOnlyBox.IsChecked == true;
            GpuBufferList.ItemsSource = gpuRows
                .Where(r => !onlyProblems || r.Info.State is GpuMatchState.Mismatch or GpuMatchState.Unreadable)
                .ToList();
        }

        private void GpuBufferList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            ShowGpuBuffer(GpuBufferList.SelectedItem as GpuBufferRow);
        }

        private void ShowGpuBuffer(GpuBufferRow? row)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            gpuUpdatingCandidates = true;
            try
            {
                if (row is null)
                {
                    GpuRowList.ItemsSource = null;
                    GpuCandidateBox.ItemsSource = null;
                    GpuCandidateBox.IsEnabled = false;
                    GpuCppButton.IsEnabled = false;
                    GpuReadValuesButton.IsEnabled = false;
                    GpuDetailText.Text = "";
                    return;
                }

                var info = row.Info;
                var candidates = info.Candidates.Select(c => new GpuCandidateItem(c)).ToList();
                GpuCandidateBox.ItemsSource = candidates;
                GpuCandidateBox.SelectedItem = candidates.FirstOrDefault(c => c.Candidate.Key == info.CppKey);
                GpuCandidateBox.IsEnabled = candidates.Count > 0;
                GpuCppButton.IsEnabled = info.CppLocation is not null;
                GpuReadValuesButton.IsEnabled = info.CppName is { Length: > 0 };
                GpuInstanceBox.ItemsSource = null;
                GpuInstanceBox.Text = "";

                GpuDetailText.Text = info.State switch
                {
                    GpuMatchState.NoCandidate => info.Summary + "　下は HLSL での並び（C++ 側はこれに合わせる）。",
                    GpuMatchState.Unreadable => info.Summary,
                    _ => $"{info.Title}（{info.Kind}、{(info.Kind.Contains("StructuredBuffer") ? "詰めて並べる" : "16 バイトの区切りで並べる")}）"
                        + $" ↔ {info.CppName}　{info.MatchReason}",
                };
                if (info.CppName is { Length: > 0 })
                {
                    GpuDetailText.Text += "\nデバッガで止めて「止まっている所の値を読む」を押すと、右の 2 列（C++ の値・GPU が読む値）が埋まります。";
                }
                GpuRowList.ItemsSource = info.Rows.Select(r => new GpuDetailRow(r)).ToList();
            }
            finally
            {
                gpuUpdatingCandidates = false;
            }
        }

        /// <summary>比べる構造体を選び直した。そのバッファだけ比べ直す。</summary>
        private void GpuCandidateBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (gpuUpdatingCandidates
                || GpuBufferList.SelectedItem is not GpuBufferRow row
                || GpuCandidateBox.SelectedItem is not GpuCandidateItem item
                || item.Candidate.Key == row.Info.CppKey)
            {
                return;
            }

            var version = ++gpuVersion;
            GpuDetailText.Text = $"{item.Candidate.Name} と比べています…";
            package.JoinableTaskFactory.RunAsync(async () =>
            {
                try
                {
                    await TaskScheduler.Default;
                    var service = await package.Analyzer.GetServiceAsync(package.DisposalToken);
                    var result = await service.GetGpuLayoutsAsync(
                        new GpuLayoutRequest { BufferId = row.Info.Id, CppKey = item.Candidate.Key }, package.DisposalToken);

                    await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                    if (version != gpuVersion || result.Buffers.FirstOrDefault() is not { } updated)
                    {
                        return;
                    }

                    updated.DuplicateCount = row.Info.DuplicateCount;
                    var replacement = new GpuBufferRow(updated);
                    var index = gpuRows.IndexOf(row);
                    if (index >= 0)
                    {
                        gpuRows[index] = replacement;
                    }

                    ApplyGpuFilter();
                    GpuBufferList.SelectedItem = replacement;
                    GpuTab.Header = gpuRows.Count(r => r.Info.State == GpuMatchState.Mismatch) is var n and > 0 ? $"GPU ×{n}" : "GPU";
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                    GpuDetailText.Text = "比べられませんでした: " + ex.Message;
                }
            }).FileAndForget("Mitori/GpuLayoutCandidate");
        }

        /// <summary>止まっている所で、C++ の構造体の変数を探して、メンバの値と GPU が読む値を並べる。</summary>
        private void GpuReadValuesButton_Click(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (GpuBufferList.SelectedItem is not GpuBufferRow { Info.CppName: { Length: > 0 } cppName } row)
            {
                return;
            }

            var dte = package.Debugger.Dte;
            if (dte.Debugger.CurrentMode != EnvDTE.dbgDebugMode.dbgBreakMode)
            {
                GpuDetailText.Text = "デバッガで止まっているときに押してください（ブレークポイントで止めて、この構造体の変数が見える関数で）。";
                return;
            }

            var instance = GpuInstanceBox.Text.Trim();
            if (instance.Length == 0)
            {
                var found = ConstantBufferReader.FindInstances(dte, cppName);
                GpuInstanceBox.ItemsSource = found;
                if (found.Count == 0)
                {
                    GpuDetailText.Text = $"止まっている関数のローカル変数・*this のメンバ（2 段まで）に、{cppName} の変数が見つかりませんでした。"
                        + "右の欄に式（*materialData_・object.transform など）を書いてから、もう一度押してください。";
                    return;
                }

                instance = found[0];
                GpuInstanceBox.Text = instance;
            }

            var values = ConstantBufferReader.Read(dte, instance, row.Info.Rows, row.Info.CppSize);
            GpuRowList.ItemsSource = row.Info.Rows.Select(r => new GpuDetailRow(r, values.TryGetValue(r, out var v) ? v : null)).ToList();
            var differs = values.Values.Count(v => v.Differs);
            GpuDetailText.Text = $"{instance} を読みました。"
                + (differs > 0
                    ? $"C++ の値と GPU が読む値が違う行が {differs} 個あります（赤い行）。C++ 側の並び・詰め物を HLSL に合わせてください。"
                    : "C++ の値と GPU が読む値は合っています。")
                + "　※GPU が読む値は、送る前の C++ のメモリを HLSL の位置で読んだもの（実際に GPU に届いた値ではない）";
        }

        private void GpuBufferList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (GpuBufferList.SelectedItem is GpuBufferRow { Info.Location: { } location })
            {
                DocumentNavigator.Open(package, location);
            }
        }

        private void GpuRowList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (GpuRowList.SelectedItem is GpuDetailRow { Row.HlslLocation: { } location })
            {
                DocumentNavigator.Open(package, location);
            }
        }

        private void GpuCppButton_Click(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (GpuBufferList.SelectedItem is GpuBufferRow { Info.CppLocation: { } location })
            {
                DocumentNavigator.Open(package, location);
            }
        }

        // ---- 一覧の行 ----

        private sealed class GpuBufferRow
        {
            public GpuBufferRow(GpuBufferInfo info)
            {
                Info = info;
            }

            public GpuBufferInfo Info { get; }

            public string State => Info.State.ToString();

            public string StateText => Info.State switch
            {
                GpuMatchState.Mismatch => $"× ずれ {Info.ProblemCount}",
                GpuMatchState.Note => "! 注意",
                GpuMatchState.Match => "○ 一致",
                GpuMatchState.NoCandidate => "－ 相手なし",
                _ => "? 読めない",
            };

            public string Title => Info.Title;

            public string Place =>
                $"{Path.GetFileName(Info.Location?.FilePath)}:{Info.Location?.Line}" + (Info.DuplicateCount > 0 ? $"（ほか {Info.DuplicateCount}）" : "");

            public string CppName => Info.CppName ?? "";

            public string Summary => Info.Summary;

            public string Tip =>
                $"{Info.Location?.FilePath}:{Info.Location?.Line}" + (Info.DuplicateCount > 0 ? $"\n同じ中身のバッファがほかに {Info.DuplicateCount} か所（コピーしたシェーダーなど）" : "")
                + $"\nHLSL {Info.HlslSize} バイト" + (Info.CppSize is { } size ? $" / C++ sizeof {size} バイト" : "")
                + "\nダブルクリックでシェーダーへ移動";
        }

        private sealed class GpuDetailRow
        {
            public GpuDetailRow(GpuLayoutRow row, ConstantBufferValue? value = null)
            {
                Row = row;
                Value = value;
            }

            public GpuLayoutRow Row { get; }
            public ConstantBufferValue? Value { get; }
            public string CppValue => Value?.Cpp ?? "";
            public string GpuValue => Value?.Gpu ?? "";

            public string State => Row.State.ToString();

            public bool IsProblem => Value?.Differs == true || Row.State is GpuRowState.Shifted or GpuRowState.TypeMismatch or GpuRowState.Missing
                || (Row.State == GpuRowState.Size && Row.Note.StartsWith("C++ の方が小さい", StringComparison.Ordinal))
                || (Row.State == GpuRowState.Size && Row.Note.StartsWith("StructuredBuffer", StringComparison.Ordinal));

            public string StateText => Row.State switch
            {
                GpuRowState.Match => "○",
                GpuRowState.Note => "!",
                GpuRowState.Shifted => "× ずれ",
                GpuRowState.TypeMismatch => "× 型",
                GpuRowState.Missing => "× 無い",
                GpuRowState.Padding => "詰め物",
                GpuRowState.Unused => "! 読まれない",
                _ => IsProblem ? "× 大きさ" : "大きさ",
            };

            public string OffsetText => Row.State == GpuRowState.Size ? "" : Row.Offset.ToString();

            public string Register => Row.Register;
            public string Hlsl => Row.Hlsl;
            public string Cpp => Row.Cpp;
            public string Note => Row.Note;
        }

        private sealed class GpuCandidateItem
        {
            public GpuCandidateItem(GpuCandidate candidate)
            {
                Candidate = candidate;
            }

            public GpuCandidate Candidate { get; }

            public override string ToString() =>
                $"{Candidate.Name}（{Candidate.Size} バイト" + (Candidate.Score > 0 ? $"、似ている度 {Candidate.Score:F2}）" : "）");
        }
    }
}
