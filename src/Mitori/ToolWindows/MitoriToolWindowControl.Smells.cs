using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using EnvDTE;
using Mitori.Analysis;
using Mitori.Infrastructure;
using Mitori.Protocol;
using Mitori.Protocol.Smells;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using static Mitori.Localization.Text;

namespace Mitori.ToolWindows
{
    /// <summary>
    /// 「気になる所」タブ: 動くけれど、あまりよろしくない所（delete し忘れ・コードや .mtl が読むファイル・ファイル名・ゴミ）を並べる。
    /// ボタンを押したときだけ調べる。Mitori はコードもファイルも書き換えない（場所と理由を出すだけ）。
    /// </summary>
    public partial class MitoriToolWindowControl
    {
        private List<SmellRow> smellRows = new List<SmellRow>();
        private HashSet<string> hiddenSmells = new HashSet<string>(StringComparer.Ordinal);
        private string? hiddenSmellsFile;
        private int smellVersion;

        private void SmellCheckButton_Click(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var dte = package.Debugger.Dte;
            if (dte.Debugger.CurrentMode != dbgDebugMode.dbgDesignMode)
            {
                SmellStatusText.Text = L("デバッグ中は調べません（ゲームを重くしないため）。デバッグを終えてから押してください。");
                return;
            }

            SmellCheckButton.IsEnabled = false;
            SmellStatusText.Text = L("調べています…");
            LoadHiddenSmells(dte.Solution?.FullName ?? "");
            var version = ++smellVersion;
            package.JoinableTaskFactory.RunAsync(async () =>
            {
                try
                {
                    var projects = await CompileArgumentsProvider.CollectSmellProjectsAsync(dte, package.JoinableTaskFactory);

                    await TaskScheduler.Default;
                    var service = await package.Analyzer.GetServiceAsync(package.DisposalToken);
                    var result = await service.CheckSmellsAsync(new SmellRequest { Projects = projects }, package.DisposalToken);

                    await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                    if (version == smellVersion)
                    {
                        ShowSmellResult(result);
                    }
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                    SmellStatusText.Text = F($"調べられませんでした: {ex.Message}");
                    package.Output.WriteLine(F($"[気になる所] {ex}"));
                }
                finally
                {
                    await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                    SmellCheckButton.IsEnabled = true;
                }
            }).FileAndForget("Mitori/Smells");
        }

        private void SmellZipButton_Click(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var dte = package.Debugger.Dte;
            var solution = dte.Solution?.FullName ?? "";
            if (solution.Length == 0)
            {
                SmellStatusText.Text = L("ソリューションを開いてから押してください。");
                return;
            }

            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = L("提出用 zip の保存先"),
                Filter = "zip (*.zip)|*.zip",
                FileName = $"{Path.GetFileNameWithoutExtension(solution)}_{DateTime.Now:yyyyMMdd}.zip",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            };
            if (dialog.ShowDialog() != true)
            {
                return;
            }

            var output = dialog.FileName;
            SmellZipButton.IsEnabled = false;
            SmellStatusText.Text = L("zip を作っています…");
            package.JoinableTaskFactory.RunAsync(async () =>
            {
                try
                {
                    var projects = await CompileArgumentsProvider.CollectSmellProjectsAsync(dte, package.JoinableTaskFactory);
                    await TaskScheduler.Default;
                    var service = await package.Analyzer.GetServiceAsync(package.DisposalToken);
                    var result = await service.CreateSubmissionZipAsync(
                        new SubmissionZipRequest { Projects = projects, SolutionFile = solution, OutputPath = output }, package.DisposalToken);

                    await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                    SmellStatusText.Text = result.Message ?? "";
                    package.Output.WriteLine(F($"[提出用 zip] {result.Message}（{result.Root}）"));
                    foreach (var line in result.Skipped)
                    {
                        package.Output.WriteLine(F($"[提出用 zip] 入れない: {line}"));
                    }

                    foreach (var line in result.Outside)
                    {
                        package.Output.WriteLine(F($"[提出用 zip] zip の外にある（.vcxproj が読む）: {line}"));
                    }

                    if (result.Succeeded)
                    {
                        System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + output + "\"");
                    }
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                    SmellStatusText.Text = F($"zip を作れませんでした: {ex.Message}");
                    package.Output.WriteLine(F($"[提出用 zip] {ex}"));
                }
                finally
                {
                    await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                    SmellZipButton.IsEnabled = true;
                }
            }).FileAndForget("Mitori/SubmissionZip");
        }

        private void ShowSmellResult(SmellResult result)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            smellRows = result.Findings.Select(f => new SmellRow(f)).ToList();
            SmellStatusText.Text = (result.Message ?? "") + $"{Gap}{result.ElapsedMilliseconds:F0} ms";
            SmellStatusText.ToolTip = result.Scope;
            foreach (var line in (result.Scope ?? "").Split('\n'))
            {
                package.Output.WriteLine(F($"[気になる所] {line}"));
            }

            ApplySmellFilter();
        }

        private void SmellFilter_Changed(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            // XAML で IsChecked="True" にしているので、InitializeComponent の途中（一覧がまだ作られていないとき）にも呼ばれる。
            if (SmellList is null || SmellTab is null)
            {
                return;
            }

            ApplySmellFilter();
        }

        private void ApplySmellFilter()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var categories = new HashSet<string>(StringComparer.Ordinal);
            if (SmellDeleteBox.IsChecked == true)
            {
                categories.Add(SmellCategories.Delete);
            }

            if (SmellDrawBox.IsChecked == true)
            {
                categories.Add(SmellCategories.Draw);
            }

            if (SmellMemoryBox.IsChecked == true)
            {
                categories.Add(SmellCategories.Memory);
            }

            if (SmellNetworkBox.IsChecked == true)
            {
                categories.Add(SmellCategories.Network);
            }

            if (SmellReferenceBox.IsChecked == true)
            {
                categories.Add(SmellCategories.Reference);
            }

            if (SmellNameBox.IsChecked == true)
            {
                categories.Add(SmellCategories.FileName);
            }

            if (SmellJunkBox.IsChecked == true)
            {
                categories.Add(SmellCategories.Junk);
            }

            if (SmellCodeBox.IsChecked == true)
            {
                categories.Add(SmellCategories.Code);
            }

            if (SmellD3dBox.IsChecked == true)
            {
                categories.Add(SmellCategories.D3d12);
            }

            if (SmellSubmitBox.IsChecked == true)
            {
                categories.Add(SmellCategories.Submit);
            }

            var showInfo = SmellInfoBox.IsChecked == true;
            var showHidden = SmellHiddenBox.IsChecked == true;
            foreach (var row in smellRows)
            {
                row.IsHidden = hiddenSmells.Contains(row.Finding.Key);
            }

            var rows = smellRows
                .Where(r => categories.Contains(r.Finding.Category))
                .Where(r => showInfo || r.Finding.Level != SmellLevel.Info)
                .Where(r => showHidden || !r.IsHidden)
                .ToList();

            var previous = (SmellList.SelectedItem as SmellRow)?.Finding.Key;
            SmellList.ItemsSource = rows;
            var problems = smellRows.Count(r => !r.IsHidden && r.Finding.Level == SmellLevel.Problem);
            SmellTab.Header = problems > 0 ? F($"気になる所 ×{problems}") : L("気になる所");

            var hidden = smellRows.Count(r => r.IsHidden);
            SmellHiddenBox.Content = hidden > 0 ? F($"出さないにした件も出す（{hidden}）") : L("出さないにした件も出す");

            var select = rows.FirstOrDefault(r => r.Finding.Key == previous) ?? rows.FirstOrDefault();
            SmellList.SelectedItem = select;
            if (select is null)
            {
                ShowSmellFinding(null);
            }
        }

        private void SmellList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            ShowSmellFinding(SmellList.SelectedItem as SmellRow);
        }

        private void ShowSmellFinding(SmellRow? row)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (row is null)
            {
                SmellDetailText.Text = "";
                SmellEvidenceList.ItemsSource = null;
                return;
            }

            var finding = row.Finding;
            SmellDetailText.Text = finding.Title + (finding.IsGuess ? L("（推定）") : "") + "\n" + finding.Reason;
            SmellEvidenceList.ItemsSource = finding.Evidence.Select(e => new SmellEvidenceRow(e)).ToList();
        }

        private void SmellList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (SmellList.SelectedItem is SmellRow row)
            {
                OpenSmellPlace(row.Finding.Location, row.Finding.Path);
            }
        }

        private void SmellEvidenceList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (SmellEvidenceList.SelectedItem is SmellEvidenceRow row)
            {
                OpenSmellPlace(row.Evidence.Location, row.Evidence.Path);
            }
        }

        /// <summary>コードの場所ならエディタで開く。ファイル・フォルダならエクスプローラーで選んだ状態で開く。</summary>
        private void OpenSmellPlace(SourceLocation? location, string? path)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (location is { } at && File.Exists(at.FilePath) && !IsBinaryLike(at.FilePath))
            {
                DocumentNavigator.Open(package, at);
                return;
            }

            if (path is { Length: > 0 } && (File.Exists(path) || Directory.Exists(path)))
            {
                try
                {
                    System.Diagnostics.Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception || ex is InvalidOperationException)
                {
                    package.Output.WriteLine(F($"[気になる所] エクスプローラーを開けませんでした: {ex.Message}"));
                }
            }
        }

        private static bool IsBinaryLike(string path) =>
            path.EndsWith(".blend", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".psd", StringComparison.OrdinalIgnoreCase);

        private void SmellHide_Click(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (SmellList.SelectedItem is SmellRow row)
            {
                if (!hiddenSmells.Remove(row.Finding.Key))
                {
                    hiddenSmells.Add(row.Finding.Key);
                }

                SaveHiddenSmells();
                ApplySmellFilter();
            }
        }

        private void SmellContextMenu_Opened(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var hidden = SmellList.SelectedItem is SmellRow row && hiddenSmells.Contains(row.Finding.Key);
            SmellHideMenuItem.Header = hidden ? L("出すように戻す") : L("この件は出さない");
            SmellHideMenuItem.IsEnabled = SmellList.SelectedItem is SmellRow;
        }

        // ---- 「この件は出さない」を覚える（ソリューションごとに %LOCALAPPDATA%\Mitori\Smells。プロジェクトのフォルダには書かない） ----

        private void LoadHiddenSmells(string solution)
        {
            var file = HiddenSmellsPath(solution);
            if (file == hiddenSmellsFile)
            {
                return;
            }

            hiddenSmellsFile = file;
            hiddenSmells = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                if (File.Exists(file))
                {
                    foreach (var line in File.ReadAllLines(file, Encoding.UTF8))
                    {
                        if (line.Length > 0)
                        {
                            hiddenSmells.Add(line);
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                package.Output.WriteLine(F($"[気になる所] 「出さない」の一覧を読めませんでした: {ex.Message}"));
            }
        }

        private void SaveHiddenSmells()
        {
            if (hiddenSmellsFile is null)
            {
                return;
            }

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(hiddenSmellsFile)!);
                File.WriteAllLines(hiddenSmellsFile, hiddenSmells.OrderBy(k => k, StringComparer.Ordinal), new UTF8Encoding(false));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                package.Output.WriteLine(F($"[気になる所] 「出さない」の一覧を保存できませんでした: {ex.Message}"));
            }
        }

        private static string HiddenSmellsPath(string solution)
        {
            var name = solution.Length > 0 ? Path.GetFileNameWithoutExtension(solution) : "no-solution";
            string hash;
            using (var sha = SHA256.Create())
            {
                hash = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(solution.ToLowerInvariant()))).Replace("-", "").Substring(0, 16);
            }

            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var path = Path.Combine(local, "Mitori", "Smells", $"{name}-{hash}.txt");

            // 前の名前（Kann）のときに覚えた「この件は出さない」を引き継ぐ。
            var legacy = Path.Combine(local, "Kann", "Smells", $"{name}-{hash}.txt");
            if (!File.Exists(path) && File.Exists(legacy))
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.Copy(legacy, path);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    return legacy;
                }
            }

            return path;
        }

        private sealed class SmellRow
        {
            public SmellRow(SmellFinding finding)
            {
                Finding = finding;
            }

            public SmellFinding Finding { get; }
            public bool IsHidden { get; set; }

            public string StateName => IsHidden ? "Unknown" : Finding.Level switch
            {
                SmellLevel.Problem => "Error",
                SmellLevel.Warning => "Note",
                _ => "Match",
            };

            public string StateText => Finding.Level switch
            {
                SmellLevel.Problem => "×",
                SmellLevel.Warning => "!",
                _ => L("参考"),
            };

            public string Category => SmellCategories.DisplayName(Finding.Category);
            public string Title => Finding.Title + (Finding.IsGuess ? L("（推定）") : "") + (IsHidden ? L("（出さない）") : "");

            public string Place => Finding.Location is { } at
                ? FileAndLine(at)
                : Finding.Path is { } path ? Path.GetFileName(path.TrimEnd('\\')) : "";

            public string Tip => F($"{Finding.Reason}\nダブルクリックでその場所へ（ファイル・フォルダはエクスプローラーで開く）。右クリックで「この件は出さない」");
        }

        private sealed class SmellEvidenceRow
        {
            public SmellEvidenceRow(SmellEvidence evidence)
            {
                Evidence = evidence;
            }

            public SmellEvidence Evidence { get; }
            public string Kind => Evidence.Kind;
            public string Place => Evidence.Location is { } at ? FileAndLine(at) : Evidence.Path is { } path ? Path.GetFileName(path.TrimEnd('\\')) : "";
            public string Text => Evidence.Text;

            public string StateName => Evidence.Kind == L("作る") ? "Note" : Evidence.Kind switch
            {
                "delete" => "Match",
                "new" => "Note",
                ".gitignore" => "Error",
                _ => "Unknown",
            };

            public string Tip => L("ダブルクリックでその場所へ");
        }
    }
}
