using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using EnvDTE;
using EnvDTE90a;
using Mitori.Debugging;
using Mitori.Infrastructure;
using Mitori.Protocol;
using Mitori.Protocol.Gpu;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using static Mitori.Localization.Text;

namespace Mitori.ToolWindows
{
    /// <summary>
    /// 「D3D」タブ: 出力ウィンドウ（デバッグ）に出た D3D12・DXGI のデバッグレイヤーのメッセージを集め、日本語の説明を付け、コードの行に結び付ける。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 読むのは、デバッガで止まったとき・デバッグを終えたとき・「今読む」を押したときだけ（出力ウィンドウの、前回の続きの行だけ）。ゲームには何もしない。
    /// </para>
    /// <para>
    /// コードの行: ID3D12InfoQueue::SetBreakOnSeverity でエラーのたびに止まるようにしてあれば、止まったときの呼び出し履歴から、
    /// D3D12 の関数を呼んだ自分のコードの行が分かる（いちばん確か）。ほかに、メッセージに書いてあるオブジェクトの名前（SetName）を付けた行と、
    /// メッセージの関数（CreateGraphicsPipelineState など）を呼んでいる行を、ソリューションのフォルダから探して候補にする。
    /// </para>
    /// </remarks>
    public partial class MitoriToolWindowControl
    {
        private static readonly string[] ExternalFolders = { "\\externals\\", "\\external\\", "\\thirdparty\\", "\\third_party\\", "\\vendor\\", "\\imgui\\", "\\directxtex\\" };

        private readonly Dictionary<string, D3dEntry> d3dEntries = new Dictionary<string, D3dEntry>(StringComparer.Ordinal);
        private int d3dNextLine = 1;
        private string? d3dFirstLine;
        private SourceLocation? pendingPipelineSelect;

        private void OnD3dBreak()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (D3dEnabledBox.IsChecked != true)
            {
                return;
            }

            var added = ReadD3dPane();
            if (added.Count == 0)
            {
                return;
            }

            // SetBreakOnSeverity で止まったなら、最後のメッセージが止まった理由。呼び出し履歴から自分のコードの行を探す。
            var last = added[added.Count - 1];
            if (FindD3dCallSite() is { } site)
            {
                if (!last.Sites.Any(s => SameLine(s.Location, site.Location)))
                {
                    last.Sites.Insert(0, site);
                }

                var text = F($"Mitori: D3D12 {last.Message.Severity}: {last.Explanation.Summary}（{FileAndLine(site.Location)}）→ Mitori の「D3D」タブ");
                package.Debugger.Dte.StatusBar.Text = text;
                package.Output.WriteLine($"[D3D] {last.Message.Raw}");
                package.Output.WriteLine(F($"[D3D] → {site.Location.FilePath}({site.Location.Line},1): 呼び出し元 {site.Text}"));
            }

            ShowD3dEntries();
        }

        /// <summary>デバッグを終えたら、最後まで読む（出きるのを少し待つ）。</summary>
        private void ReadD3dLater()
        {
            package.JoinableTaskFactory.RunAsync(async () =>
            {
                await Task.Delay(500, package.DisposalToken);
                await package.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
                if (D3dEnabledBox.IsChecked == true && ReadD3dPane().Count > 0)
                {
                    ShowD3dEntries();
                }
            }).FileAndForget("Mitori/D3dMessages");
        }

        private void D3dReadButton_Click(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            ReadD3dPane();
            ShowD3dEntries();
        }

        private void D3dClearButton_Click(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            d3dEntries.Clear();
            ShowD3dEntries();
        }

        private void D3dFilter_Changed(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            // XAML で IsChecked="True" にしているので、InitializeComponent の途中（一覧がまだ作られていないとき）にも呼ばれる。
            if (D3dList is null || D3dTab is null)
            {
                return;
            }

            ShowD3dEntries();
        }

        /// <summary>出力ウィンドウ（デバッグ）の、前回の続きを読む。新しく出たメッセージの項目（同じものは 1 つ）を返す。</summary>
        private List<D3dEntry> ReadD3dPane()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var added = new List<D3dEntry>();
            try
            {
                OutputWindowPane? pane = null;
                foreach (OutputWindowPane candidate in package.Debugger.Dte.ToolWindows.OutputWindow.OutputWindowPanes)
                {
                    if (string.Equals(candidate.Guid, DebugPaneGuid, StringComparison.OrdinalIgnoreCase))
                    {
                        pane = candidate;
                        break;
                    }
                }

                if (pane is null)
                {
                    return added;
                }

                var document = pane.TextDocument;
                var lastLine = document.EndPoint.Line;
                var first = document.StartPoint.CreateEditPoint().GetLines(1, Math.Min(2, lastLine + 1));

                // デバッグを始め直すと「デバッグ」ペインは空から書き直される。前の実行のメッセージは消す。
                if (lastLine < d3dNextLine || !string.Equals(first, d3dFirstLine, StringComparison.Ordinal))
                {
                    if (d3dFirstLine is not null)
                    {
                        d3dEntries.Clear();
                    }

                    d3dNextLine = 1;
                    d3dFirstLine = first;
                }

                // 最後の行はまだ書きかけかもしれないので、改行で終わった行だけ読む。多すぎるときは後ろの 20000 行だけ。
                if (lastLine <= d3dNextLine)
                {
                    return added;
                }

                d3dNextLine = Math.Max(d3dNextLine, lastLine - 20000);
                var start = document.CreateEditPoint();
                start.MoveToLineAndOffset(d3dNextLine, 1);
                var end = document.CreateEditPoint();
                end.MoveToLineAndOffset(lastLine, 1);
                var text = start.GetText(end);
                d3dNextLine = lastLine;

                foreach (var message in D3dMessageParser.Parse(text))
                {
                    if (!d3dEntries.TryGetValue(message.Key, out var entry))
                    {
                        entry = new D3dEntry(message, D3dMessageParser.Explain(message), d3dEntries.Count);
                        d3dEntries[message.Key] = entry;
                    }

                    entry.Count++;
                    added.Remove(entry);
                    added.Add(entry);
                }
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException || ex is ArgumentException)
            {
                package.Output.WriteLine(F($"[D3D] 出力ウィンドウを読めませんでした: {ex.Message}"));
            }

            return added;
        }

        /// <summary>
        /// 今の停止が D3D12・DXGI の中（SetBreakOnSeverity で止まった）なら、呼び出し履歴を下へたどり、ソリューションの中の最初の行を返す。
        /// </summary>
        private D3dSite? FindD3dCallSite()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                var thread = package.Debugger.Dte.Debugger.CurrentThread;
                if (thread is null)
                {
                    return null;
                }

                var root = Path.GetDirectoryName(package.Debugger.Dte.Solution?.FullName ?? "") ?? "";
                var insideD3d = false;
                var index = 0;
                foreach (EnvDTE.StackFrame frame in thread.StackFrames)
                {
                    if (++index > 40)
                    {
                        break;
                    }

                    var module = frame.Module ?? "";
                    if (index <= 8 && (module.IndexOf("d3d12", StringComparison.OrdinalIgnoreCase) >= 0 || module.IndexOf("dxgi", StringComparison.OrdinalIgnoreCase) >= 0))
                    {
                        insideD3d = true;
                        continue;
                    }

                    if (!insideD3d)
                    {
                        if (index > 8)
                        {
                            return null;
                        }

                        continue;
                    }

                    if (frame is StackFrame2 { FileName: { Length: > 0 } file } frame2
                        && root.Length > 0 && file.StartsWith(root, StringComparison.OrdinalIgnoreCase) && !IsExternalFile(file))
                    {
                        return new D3dSite(CallerSiteKind, new SourceLocation { FilePath = file, Line = (int)frame2.LineNumber, Column = 1 }, frame.FunctionName);
                    }
                }
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException || ex is InvalidCastException)
            {
                package.Output.WriteLine(F($"[D3D] 呼び出し履歴を読めませんでした: {ex.Message}"));
            }

            return null;
        }

        private void ShowD3dEntries()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var showWarnings = D3dWarningsBox.IsChecked == true;
            var previous = (D3dList.SelectedItem as D3dEntry)?.Message.Key;
            var rows = d3dEntries.Values
                .Where(e => showWarnings || e.Message.Severity != "WARNING")
                .OrderBy(e => e.Message.Severity == "WARNING" ? 1 : 0)
                .ThenBy(e => e.Order)
                .ToList();
            D3dList.ItemsSource = rows;

            var errors = d3dEntries.Values.Count(e => e.Message.Severity != "WARNING");
            var warnings = d3dEntries.Values.Count - errors;
            D3dTab.Header = errors > 0 ? $"D3D ×{errors}" : "D3D";
            D3dStatusText.Text = d3dEntries.Count == 0
                ? L("D3D12・DXGI のエラー・警告はまだ出ていません（デバッグレイヤーをオンにしてデバッグすると、止まったとき・終えたときに出力ウィンドウから読みます）。")
                : F($"エラー {errors}・警告 {warnings}（同じものは 1 つにまとめて回数を数える）。止まった所の呼び出し元が分かったものは「場所」に出ます。");

            var select = rows.FirstOrDefault(r => r.Message.Key == previous) ?? rows.FirstOrDefault();
            D3dList.SelectedItem = select;
            if (select is null)
            {
                ShowD3dEntry(null);
            }
        }

        private void D3dList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            ShowD3dEntry(D3dList.SelectedItem as D3dEntry);
        }

        private void ShowD3dEntry(D3dEntry? entry)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            D3dPipelineButton.IsEnabled = entry?.Explanation.Pipeline == true;
            if (entry is null)
            {
                D3dDetailText.Text = "";
                D3dSiteList.ItemsSource = null;
                return;
            }

            var message = entry.Message;
            D3dDetailText.Text = F($"{D3dMessageParser.SeverityMark(message.Severity)} {entry.Explanation.Summary}（{entry.Count} 回）\n{entry.Explanation.Detail}\n\n{message.Raw}");
            D3dSiteList.ItemsSource = entry.Sites.ToList();
            if (!entry.SearchedCandidates)
            {
                entry.SearchedCandidates = true;
                SearchD3dCandidates(entry);
            }
        }

        /// <summary>名前を付けた行・関数を呼んでいる行を、ソリューションのフォルダから探して候補に足す（裏で）。</summary>
        private void SearchD3dCandidates(D3dEntry entry)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var solution = package.Debugger.Dte.Solution?.FullName;
            var names = D3dMessageParser.ObjectNames(entry.Message);
            var methods = entry.Explanation.Search.Length > 0
                ? entry.Explanation.Search
                : entry.Message.Method.Length > 0 ? new[] { entry.Message.Method } : Array.Empty<string>();
            package.JoinableTaskFactory.RunAsync(async () =>
            {
                await TaskScheduler.Default;
                var found = new List<D3dSite>();
                foreach (var pair in FindNameSites(names, solution))
                {
                    found.Add(new D3dSite(F($"名前 '{pair.Key}' を付けた所"), pair.Value, LineText(pair.Value)));
                }

                found.AddRange(FindCallSites(methods, solution));

                await package.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
                foreach (var site in found)
                {
                    if (!entry.Sites.Any(s => SameLine(s.Location, site.Location)))
                    {
                        entry.Sites.Add(site);
                    }
                }

                if (D3dList.SelectedItem == entry)
                {
                    D3dSiteList.ItemsSource = entry.Sites.ToList();
                }
            }).FileAndForget("Mitori/D3dCandidates");
        }

        /// <summary>"Method(" を書いている行（->Method( か .Method( か Method( ）。外部のライブラリのフォルダは除く。40 行まで。</summary>
        private static List<D3dSite> FindCallSites(IReadOnlyList<string> methods, string? solution)
        {
            var sites = new List<D3dSite>();
            if (methods.Count == 0 || string.IsNullOrEmpty(solution) || Path.GetDirectoryName(solution) is not { } root)
            {
                return sites;
            }

            var skipped = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".vs", ".git", "x64", "x86", "bin", "obj", "Debug", "Release", "Generated", "packages", "node_modules" };
            var pending = new Stack<string>();
            pending.Push(root);
            var files = 0;
            while (pending.Count > 0 && files < 5000 && sites.Count < 40)
            {
                var directory = pending.Pop();
                try
                {
                    foreach (var child in Directory.GetDirectories(directory))
                    {
                        if (!skipped.Contains(Path.GetFileName(child)) && !IsExternalFile(child + "\\"))
                        {
                            pending.Push(child);
                        }
                    }

                    foreach (var file in Directory.GetFiles(directory))
                    {
                        var extension = Path.GetExtension(file).ToLowerInvariant();
                        if (extension != ".cpp" && extension != ".h" && extension != ".hpp" && extension != ".cc" || IsExternalFile(file))
                        {
                            continue;
                        }

                        files++;
                        var lines = File.ReadAllLines(file);
                        for (var i = 0; i < lines.Length && sites.Count < 40; i++)
                        {
                            foreach (var method in methods)
                            {
                                var at = lines[i].IndexOf(method + "(", StringComparison.Ordinal);
                                if (at < 0 || at > 0 && (char.IsLetterOrDigit(lines[i][at - 1]) || lines[i][at - 1] == '_'))
                                {
                                    continue;
                                }

                                var trimmed = lines[i].TrimStart();
                                if (trimmed.StartsWith("//", StringComparison.Ordinal))
                                {
                                    continue;
                                }

                                sites.Add(new D3dSite(F($"{method} を呼んでいる所"), new SourceLocation { FilePath = file, Line = i + 1, Column = 1 }, trimmed.Trim()));
                                break;
                            }
                        }
                    }
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                }
            }

            return sites;
        }

        private static bool IsExternalFile(string path) =>
            ExternalFolders.Any(f => path.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0)
            || Path.GetFileName(path).StartsWith("imgui", StringComparison.OrdinalIgnoreCase)
            || Path.GetFileName(path).StartsWith("d3dx12", StringComparison.OrdinalIgnoreCase);

        private static string LineText(SourceLocation location)
        {
            try
            {
                var lines = File.ReadLines(location.FilePath).Skip(location.Line - 1).Take(1).ToList();
                return lines.Count == 0 ? "" : lines[0].Trim();
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                return "";
            }
        }

        private static bool SameLine(SourceLocation a, SourceLocation b) =>
            a.Line == b.Line && string.Equals(a.FilePath, b.FilePath, StringComparison.OrdinalIgnoreCase);

        private void D3dList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (D3dList.SelectedItem is D3dEntry { Sites: { Count: > 0 } sites })
            {
                DocumentNavigator.Open(package, sites[0].Location);
            }
        }

        private void D3dSiteList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (D3dSiteList.SelectedItem is D3dSite site)
            {
                DocumentNavigator.Open(package, site.Location);
            }
        }

        /// <summary>パイプラインタブへ移り、止まった所に近い PSO（無ければ問題のある最初の PSO）を選ぶ。まだ調べていなければ調べる。</summary>
        private void D3dPipelineButton_Click(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var entry = D3dList.SelectedItem as D3dEntry;
            pendingPipelineSelect = entry?.Sites.FirstOrDefault(s => s.Kind == CallerSiteKind)?.Location;
            PipelineTab.IsSelected = true;
            if (pipelineRows.Count == 0)
            {
                PipelineCheckButton_Click(sender, e);
                return;
            }

            SelectPendingPipeline();
        }

        /// <summary>D3D タブから頼まれた PSO を選ぶ（ShowPipelineResult のあとにも呼ぶ）。</summary>
        private void SelectPendingPipeline()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var target = pendingPipelineSelect;
            pendingPipelineSelect = null;
            var row = (target is null
                    ? null
                    : pipelineRows.FirstOrDefault(r => r.Info.Location is { } at
                        && string.Equals(at.FilePath, target.FilePath, StringComparison.OrdinalIgnoreCase) && Math.Abs(at.Line - target.Line) <= 5))
                ?? pipelineRows.FirstOrDefault(r => r.Info.State == GpuMatchState.Mismatch);
            if (row is not null)
            {
                PipelineList.SelectedItem = row;
                PipelineList.ScrollIntoView(row);
            }
        }

        /// <summary>候補の場所のうち、止まった所の呼び出し元（いちばん確か）の種類名。</summary>
        private static string CallerSiteKind => L("止まった所の呼び出し元");

        private sealed class D3dEntry
        {
            public D3dEntry(D3dMessage message, D3dExplanation explanation, int order)
            {
                Message = message;
                Explanation = explanation;
                Order = order;
            }

            public D3dMessage Message { get; }
            public D3dExplanation Explanation { get; }
            public int Order { get; }
            public int Count { get; set; }
            public List<D3dSite> Sites { get; } = new List<D3dSite>();
            public bool SearchedCandidates { get; set; }

            public string StateName => Message.Severity == "WARNING" ? "Note" : "Error";
            public string StateText => D3dMessageParser.SeverityMark(Message.Severity) + " " + Message.Severity;
            public string CountText => Count.ToString();
            public string Function => Message.Function.Length > 0 ? Message.Function : Message.Api;
            public string Summary => Explanation.Summary;
            public string Place => Sites.FirstOrDefault(s => s.Kind == CallerSiteKind) is { } site ? FileAndLine(site.Location) : "";
            public string Body => Message.Body.Length > 200 ? Message.Body.Substring(0, 200) + "…" : Message.Body;
            public string Tip => F($"{Explanation.Summary}\n{Message.Raw}\nダブルクリックで、止まった所の呼び出し元（無ければ最初の候補）へ");
        }

        private sealed class D3dSite
        {
            public D3dSite(string kind, SourceLocation location, string text)
            {
                Kind = kind;
                Location = location;
                Text = text;
            }

            public string Kind { get; }
            public SourceLocation Location { get; }
            public string Text { get; }
            public string Place => FileAndLine(Location);
            public string StateName => Kind == CallerSiteKind ? "Error" : "Match";
            public string Tip => $"{Location.FilePath}({Location.Line})\n{Text}";
        }
    }
}
