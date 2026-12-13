using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using EnvDTE;
using Mitori.Debugging;
using Mitori.Infrastructure;
using Mitori.Protocol;
using Mitori.Protocol.Com;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using static Mitori.Localization.Text;

namespace Mitori.ToolWindows
{
    /// <summary>
    /// 「COM」タブ: COM オブジェクト（ID3D12Device など）の寿命。
    /// ・持ち方: メンバ変数ごとに、ComPtr で持つ・生ポインタで持つ（Release が要る）・借りている を判定する（索引から）。
    /// ・今の参照カウント: 止まっているとき、ボタンを押したときだけ AddRef / Release を呼んで数を読む。
    /// ・解放漏れ: デバッグを終えたとき、出力ウィンドウ（デバッグ）の D3D12 / DXGI の「Live …」の報告を並べる。
    /// </summary>
    public partial class MitoriToolWindowControl
    {
        private const string DebugPaneGuid = "{FC076020-078A-11D1-A7DF-00A0C9110051}";

        private List<ComHolderRow> comRows = new List<ComHolderRow>();
        private int comVersion;
        private int comLeakCount;
        private int comWarningCount;

        private void ComCheckButton_Click(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var version = ++comVersion;
            ComCheckButton.IsEnabled = false;
            ComStatusText.Text = L("調べています…");

            package.JoinableTaskFactory.RunAsync(async () =>
            {
                try
                {
                    await TaskScheduler.Default;
                    var service = await package.Analyzer.GetServiceAsync(package.DisposalToken);
                    var result = await service.GetComHoldersAsync(new ComHoldersRequest(), package.DisposalToken);

                    await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                    if (version != comVersion)
                    {
                        return;
                    }

                    if (!result.Succeeded)
                    {
                        ComStatusText.Text = result.Message ?? L("調べられませんでした。");
                        return;
                    }

                    comRows = result.Holders.Select(h => new ComHolderRow(h)).ToList();
                    ComHolderList.ItemsSource = comRows;
                    comWarningCount = comRows.Count(r => r.Holder.State == ComHolderState.Warning);
                    ComStatusText.Text =
                        F($"COM を持つメンバ {comRows.Count}（直したほうがよい {comWarningCount} / 気をつける {comRows.Count(r => r.Holder.State == ComHolderState.Note)}）　{result.ElapsedMilliseconds:F0} ms");
                    ComStatusText.ToolTip = result.Scope;
                    UpdateComHeader();
                    UpdateComButtons();
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                    ComStatusText.Text = F($"調べられませんでした: {ex.Message}");
                    package.Output.WriteLine("[COM] " + ex);
                }
                finally
                {
                    await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                    ComCheckButton.IsEnabled = true;
                }
            }).FileAndForget("Mitori/ComHolders");
        }

        private void UpdateComHeader()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var count = comWarningCount + comLeakCount;
            ComTab.Header = count > 0 ? $"COM ×{count}" : "COM";
        }

        private void ComHolderList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            ComEvidenceList.ItemsSource = (ComHolderList.SelectedItem as ComHolderRow)?.Holder.Evidence.Select(x => new ComEvidenceRow(x)).ToList();
        }

        private void ComHolderList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (ComHolderList.SelectedItem is ComHolderRow { Holder.Location: { } location })
            {
                DocumentNavigator.Open(package, location);
            }
        }

        private void ComEvidenceList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (ComEvidenceList.SelectedItem is ComEvidenceRow row)
            {
                DocumentNavigator.Open(package, row.Evidence.Location);
            }
        }

        // ---- 今の参照カウント ----

        /// <summary>止まっているときだけ押せる。止まり方が変わるたびに呼ぶ。</summary>
        private void UpdateComButtons()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var stop = package.Debugger.LastBreak;
            ComRefCountButton.IsEnabled = stop is not null && comRows.Count > 0;
            if (stop is null)
            {
                foreach (var row in comRows)
                {
                    row.RefCount = "";
                }
            }
        }

        private void ComRefCountButton_Click(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (package.Debugger.LastBreak is not { } stop || NormalizeFunction(stop.FunctionName) is not { } function)
            {
                return;
            }

            // 止まっている関数のクラス（"GameScene::Update" → "GameScene"）。static メンバは、どこで止まっていても読める。
            var separator = function.LastIndexOf("::", StringComparison.Ordinal);
            var currentClass = separator > 0 ? function.Substring(0, separator) : null;
            var read = 0;
            foreach (var row in comRows)
            {
                var holder = row.Holder;
                var ownClass = currentClass is not null && SameClass(holder.ClassName, currentClass);
                if (holder.IsMany || (!holder.IsStatic && !ownClass))
                {
                    row.RefCount = "";
                    continue;
                }

                var owner = holder.IsStatic ? holder.ClassName + "::" + holder.Member : "this->" + holder.Member;
                var pointer = holder.IsComPtr ? owner + ".ptr_" : owner;
                row.RefCount = ReadRefCount(pointer);
                read++;
            }

            ComStatusText.Text = read == 0
                ? F($"{currentClass ?? function} のメンバには COM を持つものがありません（参照カウントは、止まっている関数のクラスのメンバと static メンバだけ読めます）。")
                : F($"{ConditionChecker.ShortFunction(stop.FunctionName ?? "")} で止まっているときの参照カウント（{read} 個）。");
        }

        /// <summary>AddRef() で +1、Release() で -1。Release() が返す数が今の参照カウント。</summary>
        private string ReadRefCount(string pointer)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var value = package.Debugger.TryEvaluate("(void*)" + pointer);
            if (value is null)
            {
                return L("読めない");
            }

            if (Regex.IsMatch(value, @"^0x0+$") || value == "0" || value.Contains("nullptr"))
            {
                return "nullptr";
            }

            if (package.Debugger.TryEvaluate($"({pointer})->AddRef()") is null)
            {
                return L("呼べない");
            }

            // AddRef できたのに Release に失敗すると 1 つ多いままになるので、もう 1 回試す。
            var released = package.Debugger.TryEvaluate($"({pointer})->Release()") ?? package.Debugger.TryEvaluate($"({pointer})->Release()");
            return released is null ? L("読めない（1 多いまま）") : Regex.Match(released, @"\d+").Value;
        }

        private static bool SameClass(string qualified, string current) =>
            qualified == current || qualified.EndsWith("::" + current, StringComparison.Ordinal) || current.EndsWith("::" + qualified, StringComparison.Ordinal);

        // ---- 解放漏れ（デバッグを終えたとき） ----

        private static readonly Regex LiveObject = new Regex(
            @"(?<api>D3D12|D3D11|DXGI)\s+WARNING:\s+Live\s+(?<type>\w+)\s+at\s+0x(?<address>[0-9A-Fa-f]+)(?:,\s*Name:\s*(?<name>[^,\r\n]*))?,\s*Refcount:\s*(?<ref>\d+)(?:,\s*IntRef:\s*(?<int>\d+))?",
            RegexOptions.Compiled);

        /// <summary>デバッグを終えたら、出力ウィンドウ（デバッグ）を読む。報告が出きるのを少し待つ。</summary>
        private void ReadLiveObjectReportLater()
        {
            package.JoinableTaskFactory.RunAsync(async () =>
            {
                await Task.Delay(500, package.DisposalToken);
                await package.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
                var text = ReadDebugPane();
                if (text is null || text.IndexOf("Live ", StringComparison.Ordinal) < 0)
                {
                    return;
                }

                var solution = package.Debugger.Dte.Solution?.FullName;
                await TaskScheduler.Default;
                var leaks = ParseLiveObjects(text);
                var sites = FindNameSites(leaks.Select(l => l.Name).Where(n => n.Length > 0).Distinct().ToList(), solution);
                foreach (var leak in leaks)
                {
                    if (sites.TryGetValue(leak.Name, out var site))
                    {
                        leak.Site = site;
                    }
                }

                await package.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
                ShowLiveObjects(leaks);
            }).FileAndForget("Mitori/LiveObjects");
        }

        private string? ReadDebugPane()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                foreach (OutputWindowPane pane in package.Debugger.Dte.ToolWindows.OutputWindow.OutputWindowPanes)
                {
                    if (string.Equals(pane.Guid, DebugPaneGuid, StringComparison.OrdinalIgnoreCase))
                    {
                        var document = pane.TextDocument;
                        return document.StartPoint.CreateEditPoint().GetText(document.EndPoint);
                    }
                }
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException || ex is ArgumentException)
            {
                package.Output.WriteLine(F($"[COM] 出力ウィンドウを読めませんでした: {ex.Message}"));
            }

            return null;
        }

        /// <summary>
        /// 最後の報告（ReportLiveObjects を続けて何回か呼んでいれば、その全部）を読む。同じオブジェクトは 1 つにする。
        /// 前の実行の報告と混ざらないよう、最後の「Live」の行から 3000 行より前の報告は読まない。
        /// </summary>
        private static List<LiveObjectRow> ParseLiveObjects(string text)
        {
            var lines = text.Split('\n');
            var last = Array.FindLastIndex(lines, l => l.Contains(" WARNING: Live "));
            var rows = new Dictionary<string, LiveObjectRow>(StringComparer.Ordinal);
            for (var i = Math.Max(0, last - 3000); i <= last && last >= 0; i++)
            {
                if (LiveObject.Match(lines[i]) is { Success: true } m)
                {
                    var key = m.Groups["type"].Value + "@" + m.Groups["address"].Value;
                    if (!rows.ContainsKey(key))
                    {
                        rows[key] = new LiveObjectRow(
                            m.Groups["api"].Value,
                            m.Groups["type"].Value,
                            m.Groups["name"].Success ? m.Groups["name"].Value.Trim() : "",
                            int.Parse(m.Groups["ref"].Value),
                            m.Groups["int"].Success ? int.Parse(m.Groups["int"].Value) : (int?)null);
                    }
                }
            }

            return rows.Values
                .OrderByDescending(r => r.RefCount > 0)
                .ThenBy(r => r.Type, StringComparer.Ordinal)
                .ToList();
        }

        /// <summary>名前（SetName(L"…") に渡した文字列）を書いた所を、ソリューションの下の .cpp / .h から探す。</summary>
        private static Dictionary<string, SourceLocation> FindNameSites(List<string> names, string? solution)
        {
            var sites = new Dictionary<string, SourceLocation>(StringComparer.Ordinal);
            if (names.Count == 0 || string.IsNullOrEmpty(solution) || Path.GetDirectoryName(solution) is not { } root)
            {
                return sites;
            }

            var skipped = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".vs", ".git", "x64", "x86", "bin", "obj", "Debug", "Release", "Generated", "packages", "node_modules" };
            var pending = new Stack<string>();
            pending.Push(root);
            var files = 0;
            while (pending.Count > 0 && files < 5000 && sites.Count < names.Count)
            {
                var directory = pending.Pop();
                try
                {
                    foreach (var child in Directory.GetDirectories(directory))
                    {
                        if (!skipped.Contains(Path.GetFileName(child)))
                        {
                            pending.Push(child);
                        }
                    }

                    foreach (var file in Directory.GetFiles(directory))
                    {
                        var extension = Path.GetExtension(file).ToLowerInvariant();
                        if (extension != ".cpp" && extension != ".h" && extension != ".hpp" && extension != ".cc")
                        {
                            continue;
                        }

                        files++;
                        var lines = File.ReadAllLines(file);
                        for (var i = 0; i < lines.Length; i++)
                        {
                            if (lines[i].IndexOf('"') < 0)
                            {
                                continue;
                            }

                            foreach (var name in names)
                            {
                                if (!sites.ContainsKey(name) && lines[i].Contains("\"" + name + "\""))
                                {
                                    sites[name] = new SourceLocation { FilePath = file, Line = i + 1, Column = 1 };
                                }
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

        private void ShowLiveObjects(List<LiveObjectRow> leaks)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            ComLeakList.ItemsSource = leaks;
            comLeakCount = leaks.Count(l => l.RefCount > 0 && !l.IsDevice);
            var held = leaks.Count(l => l.RefCount > 0);
            ComLeakText.Text = leaks.Count == 0
                ? L("解放漏れ: 最後のデバッグの報告には、生きているオブジェクトがありませんでした。")
                : F($"解放漏れ（最後のデバッグの ReportLiveObjects の時点で生きていたもの）: {leaks.Count} 個、うちアプリが持っていたもの {held} 個。デバイス自身は、報告に使うためにまだ持っているので出る。Refcount 0 で IntRef だけのものは、ほかのオブジェクトが中で使っているだけ。名前が空のものは、作ったときに SetName(L\"…\") で名前を付けると、どれか分かる。");
            UpdateComHeader();
            if (comLeakCount > 0)
            {
                package.Output.WriteLine(F($"[COM] 解放されていない COM オブジェクトが {comLeakCount} 個あります（Mitori の「COM」タブ）。"));
            }
        }

        private void ComLeakList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (ComLeakList.SelectedItem is LiveObjectRow { Site: { } site })
            {
                DocumentNavigator.Open(package, site);
            }
        }

        // ---- 一覧の行 ----

        private sealed class ComHolderRow : INotifyPropertyChanged
        {
            private string refCount = "";

            public ComHolderRow(ComHolder holder)
            {
                Holder = holder;
            }

            public event PropertyChangedEventHandler? PropertyChanged;

            public ComHolder Holder { get; }

            public string State => Holder.State.ToString();

            public string StateText => Holder.State switch
            {
                ComHolderState.Warning => L("× 直す"),
                ComHolderState.Note => L("! 注意"),
                _ => "○",
            };

            public string ClassName => Holder.ClassName;
            public string Member => (Holder.IsStatic ? "static " : "") + Holder.Member;
            public string Interface => Holder.Interface;
            public string HoldText => Holder.HoldText;
            public string Note => Holder.Note;

            public string Tip => F($"{Holder.TypeText} {Holder.Member}\n{Holder.Note}\nダブルクリックで宣言へ。下の一覧は、作る・Release・借りる所");

            public string RefCount
            {
                get => refCount;
                set
                {
                    if (refCount != value)
                    {
                        refCount = value;
                        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RefCount)));
                    }
                }
            }
        }

        private sealed class ComEvidenceRow
        {
            public ComEvidenceRow(ComEvidence evidence)
            {
                Evidence = evidence;
            }

            public ComEvidence Evidence { get; }
            public string Kind => Evidence.Kind;
            public string LineText => Evidence.LineText;
            public string Function => Evidence.Function ?? "";
            public string Place => $"{Path.GetFileName(Evidence.Location.FilePath)}:{Evidence.Location.Line}";
        }

        private sealed class LiveObjectRow
        {
            public LiveObjectRow(string api, string type, string name, int refCount, int? intRef)
            {
                Api = api;
                Type = type;
                Name = name;
                RefCount = refCount;
                IntRef = intRef;
            }

            public string Api { get; }
            public string Type { get; }
            public string Name { get; }
            public int RefCount { get; }
            public int? IntRef { get; }
            public SourceLocation? Site { get; set; }

            // Producer は DXGI の報告の、デバイス・ファクトリ全体の行。
            public bool IsDevice => Type == "Producer" || Type.EndsWith("Device", StringComparison.Ordinal) || Type.EndsWith("Factory", StringComparison.Ordinal);

            public string State => RefCount == 0 ? "Faint" : IsDevice ? "Note" : "Warning";

            public string StateText => RefCount == 0 ? L("内部だけ") : IsDevice ? L("! デバイス") : L("× 漏れ");

            public string Place => Site is { } site ? $"{Path.GetFileName(site.FilePath)}:{site.Line}" : "";

            public string Note => RefCount == 0
                ? L("アプリは持っていない（ほかのオブジェクトが中で使っている）。")
                : IsDevice
                    ? L("報告の時点でまだ持っている（報告のあとで解放するなら問題ない）。")
                    : Name.Length == 0
                        ? L("解放されていない。SetName で名前を付けると、どれか分かる。")
                        : L("解放されていない（持ち主の ComPtr が残っているか、生ポインタで Release していない）。");

            public string Tip => $"{Api}: {Type}  Refcount {RefCount}" + (IntRef is { } i ? $" / IntRef {i}" : "") + (Site is not null ? L("\nダブルクリックで名前を付けた所へ") : "");
        }
    }
}
