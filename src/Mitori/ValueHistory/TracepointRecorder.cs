using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows.Threading;
using EnvDTE;
using EnvDTE80;
using Mitori.Analysis;
using Mitori.Debugging;
using Mitori.Protocol;
using Mitori.Protocol.Symbols;
using Microsoft.VisualStudio.Shell;
using static Mitori.Localization.Text;

namespace Mitori.ValueHistory
{
    /// <summary>
    /// 変更箇所の記録。追跡で見つけた「値を変える行」にトレースポイントを置き、通るたびに値を記録する。
    /// </summary>
    /// <remarks>
    /// <para>
    /// トレースポイント = 止まらないブレークポイント。通ると、メッセージを出力ウィンドウの「デバッグ」に書いて、そのまま進む。
    /// VS 標準の仕組みなので、ゲーム側に何も埋め込まなくてよい。ここでは、そのメッセージを読み取って表にする。
    /// </para>
    /// <para>
    /// 重くしないための決まり:
    /// ・記録開始を押すまでトレースポイントは置かない（何もしていなければ負荷はゼロ）。
    /// ・置くのは変更箇所の行だけ。読み取りの行には置かない。
    /// ・1 秒に <see cref="MaxHitsPerSecond"/> 回より多く通る行（毎フレーム実行される処理など）は、その行だけ自動で止める。
    ///   トレースポイントは 1 回通るたびに、ゲームを一瞬止めて値を読むので、毎フレーム通ると目に見えて遅くなるため。
    /// ・記録は <see cref="ValueHistoryLog.MaxRows"/> 行まで。超えたら全部止める。
    /// ・出力ウィンドウの読み取りは 0.25 秒ごとに、増えた分だけ。
    /// </para>
    /// UI スレッドからだけ使う。
    /// </remarks>
    internal sealed class TracepointRecorder : IDisposable
    {
        /// <summary>Mitori が置いたブレークポイントの目印。後片付けで使う。</summary>
        public const string Tag = "Mitori";

        /// <summary>前の名前（Kann）のときの目印。残っていたら後片付けで消す。</summary>
        private const string LegacyTag = "Kann";

        /// <summary>これより多く通る行は、記録を止める。</summary>
        public const int MaxHitsPerSecond = 10;

        // メッセージの形: [[Mitori:3]]|~|0x0000002a5f8ff6e4 {10}|~|10|~|…（式ごとに アドレス|~|値 が続く）
        private const string Marker = "[[Mitori:";
        private const string Separator = "|~|";

        // 出力ウィンドウの「デバッグ」ペイン。
        private const string DebugPaneGuid = "{FC076020-078A-11D1-A7DF-00A0C9110051}";

        private static readonly Regex AddressPattern = new Regex("0x[0-9A-Fa-f]+", RegexOptions.Compiled);

        private readonly DTE2 dte;
        private readonly DebuggerEventHub debugger;
        private readonly ValueHistoryLog history;
        private readonly DispatcherTimer timer;
        private readonly Dictionary<int, Site> sites = new Dictionary<int, Site>();

        // 出力ウィンドウの、次に読む行（1 始まり）。
        private int nextLine = 1;

        public TracepointRecorder(DebuggerEventHub debugger, ValueHistoryLog history)
        {
            this.debugger = debugger;
            this.history = history;
            dte = debugger.Dte;
            timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
            timer.Tick += (_, _) =>
            {
                // DispatcherTimer は作ったスレッド（UI スレッド）で動く。
                ThreadHelper.ThrowIfNotOnUIThread();
                Poll();
            };
            debugger.DebuggingEnded += OnDebuggingEnded;
        }

        public event EventHandler? StatusChanged;

        public bool IsRecording => sites.Count > 0;

        public string Status { get; private set; } = "";

        /// <summary>
        /// 変更箇所にトレースポイントを置いて記録を始める。すでに記録中なら、それを止めてから始める。
        /// </summary>
        /// <returns>始められなければ、その理由。</returns>
        public string? Start(SymbolInfo target, IEnumerable<SymbolReference> references)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Stop(silent: true);

            var candidates = references
                .Where(r => ReferenceKindText.IsModification(r.Kind))
                .GroupBy(r => (Path: r.Location.FilePath, r.Location.Line))
                .ToList();

            if (candidates.Count == 0)
            {
                return L("この対象を変更している行が見つかりませんでした。");
            }

            var skipped = new List<string>();
            var occupied = FindLinesWithBreakpoints();
            var nextId = 1;
            foreach (var group in candidates)
            {
                if (occupied.Contains(LineKey(group.Key.Path, group.Key.Line)))
                {
                    // 同じ行に Add すると、既存のブレークポイントが返ってくることがある。
                    // それを書き換えたり、記録停止で消したりしないように、その行には置かない。
                    skipped.Add(F($"{System.IO.Path.GetFileName(group.Key.Path)}({group.Key.Line}): すでにブレークポイントがある行なので置きません（あなたのブレークポイントを書き換えないため）"));
                    continue;
                }

                var first = group.First();
                var expressions = group
                    .Select(r => string.IsNullOrWhiteSpace(r.AccessExpression) ? target.Name : r.AccessExpression!)
                    .Distinct()
                    .Where(IsSafeToEvaluate)
                    .ToList();

                var where = $"{System.IO.Path.GetFileName(group.Key.Path)}({group.Key.Line})";
                if (expressions.Count == 0)
                {
                    // 例: getPlayer().hp … 評価のたびに関数が呼ばれ、ゲームの動きが変わってしまう。
                    skipped.Add(F($"{where}: 式に関数呼び出しや ++ などがあり、評価すると動きが変わるため"));
                    continue;
                }

                var site = new Site(nextId++, first.Location, first.ContainerName, expressions);

                // どの段階で失敗したかを、理由に出す。
                var step = L("ブレークポイントの追加");
                try
                {
                    var created = dte.Debugger.Breakpoints.Add(File: group.Key.Path, Line: group.Key.Line);
                    foreach (Breakpoint breakpoint in created)
                    {
                        if (breakpoint is Breakpoint2 tracepoint)
                        {
                            // 先に一覧へ入れておく（設定の途中で失敗しても、catch で消せるように）。
                            site.Breakpoints.Add(tracepoint);
                            step = L("Tag の設定");
                            tracepoint.Tag = Tag;

                            // 順番が大事。「止まらない」は、出力するメッセージがあるときにしか設定できない
                            // （何も出さず止まりもしないブレークポイントは意味がないため。VS の画面でも同じ制限がある）。
                            step = L("Message の設定");
                            tracepoint.Message = site.CreateMessage();
                            step = L("BreakWhenHit の設定");
                            tracepoint.BreakWhenHit = false;
                        }
                    }

                    if (site.Breakpoints.Count == 0)
                    {
                        skipped.Add(F($"{where}: ブレークポイントを置けない行でした（VS が何も作らなかった）"));
                    }
                }
                catch (Exception e) when (e is COMException or NotImplementedException or ArgumentException)
                {
                    // 置けたのに設定の途中で失敗すると、止まる普通のブレークポイントが残ってしまうので消す。
                    foreach (var breakpoint in site.Breakpoints)
                    {
                        TryDelete(breakpoint);
                    }

                    site.Breakpoints.Clear();
                    skipped.Add(F($"{where}: トレースポイントを置けませんでした（{step}で失敗 / 0x{e.HResult:X8} / {e.Message}） ファイル={group.Key.Path} 行={group.Key.Line}"));
                }

                if (site.Breakpoints.Count > 0)
                {
                    sites.Add(site.Id, site);
                }
            }

            foreach (var reason in skipped)
            {
                history.AddNote(F($"記録しない行: {reason}"));
            }

            if (sites.Count == 0)
            {
                return L("トレースポイントを 1 つも置けませんでした。");
            }

            // 記録開始より前に出ていた行は読まない。
            nextLine = FindDebugPane() is { } pane ? pane.TextDocument.EndPoint.Line : 1;
            timer.Start();

            history.AddNote(
                F($"{target.Name} の変更箇所 {sites.Count} 行で記録を開始。「前」はその行を実行する前の値、「後」は次に同じ変数が記録されたときの値です。範囲はこのファイルと #include しているヘッダだけなので、ほかのファイルで変わった分も「後」に含まれます。"));
            SetStatus(F($"記録中: {target.Name} の変更箇所 {sites.Count} 行"));
            return null;
        }

        /// <summary>記録を止めて、置いたトレースポイントを消す。</summary>
        public void Stop()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Stop(silent: false);
        }

        /// <summary>出力ウィンドウに出たのに、まだ取り込んでいない記録を取り込む。止まったときに、時系列の順番をそろえるため。</summary>
        public void Flush()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (IsRecording)
            {
                Poll();
            }
        }

        /// <summary>
        /// 前回 VS が落ちたなどで残ってしまった Mitori のトレースポイントを消す。ブレークポイントはソリューションに保存されるため。
        /// </summary>
        public void CleanupLeftovers()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var leftovers = new List<Breakpoint>();
            foreach (Breakpoint breakpoint in dte.Debugger.Breakpoints)
            {
                if (breakpoint.Tag == Tag || breakpoint.Tag == LegacyTag)
                {
                    leftovers.Add(breakpoint);
                }
            }

            // 列挙しながら消すと一覧がずれるので、集めてから消す。
            foreach (var breakpoint in leftovers)
            {
                TryDelete(breakpoint);
            }
        }

        public void Dispose()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            debugger.DebuggingEnded -= OnDebuggingEnded;
            Stop(silent: true);
        }

        private void Stop(bool silent)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!IsRecording)
            {
                return;
            }

            Poll();
            timer.Stop();
            foreach (var breakpoint in sites.Values.SelectMany(s => s.Breakpoints))
            {
                TryDelete(breakpoint);
            }

            sites.Clear();
            history.CloseSiteChain(L("（記録終了）"));

            if (!silent)
            {
                history.AddNote(L("変更箇所の記録を止めて、トレースポイントを消しました。"));
            }

            SetStatus("");
        }

        private void OnDebuggingEnded(object sender, EventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            // デバッグを終えても記録は続ける（次の実行でもそのまま記録する）。終わる前に出ていた分だけ取り込む。
            if (IsRecording)
            {
                Poll();
                history.CloseSiteChain(L("（デバッグ終了）"));
            }
        }

        private void Poll()
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            var pane = FindDebugPane();
            if (pane is null)
            {
                return;
            }

            var document = pane.TextDocument;
            var lastLine = document.EndPoint.Line;

            // デバッグを始め直すと「デバッグ」ペインは空になる。
            if (lastLine < nextLine)
            {
                nextLine = 1;
            }

            // 最後の行はまだ書きかけかもしれないので、改行で終わった行だけ読む。
            if (lastLine == nextLine)
            {
                return;
            }

            var start = document.CreateEditPoint();
            start.MoveToLineAndOffset(nextLine, 1);
            var end = document.CreateEditPoint();
            end.MoveToLineAndOffset(lastLine, 1);
            var text = start.GetText(end);
            nextLine = lastLine;

            var hitsBySite = new Dictionary<int, int>();
            foreach (var line in text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (TryParse(line, out var site, out var values) && !site.IsThrottled)
                {
                    hitsBySite[site.Id] = hitsBySite.TryGetValue(site.Id, out var n) ? n + 1 : 1;
                    Record(site, values);
                }

                if (history.IsFull)
                {
                    Stop(silent: true);
                    SetStatus(L("記録が上限に達したので止めました。"));
                    return;
                }
            }

            var now = DateTime.UtcNow;
            foreach (var pair in hitsBySite)
            {
                var site = sites[pair.Key];
                if (site.CountHits(now, pair.Value) > MaxHitsPerSecond)
                {
                    Throttle(site);
                }
            }
        }

        private void Record(Site site, IReadOnlyList<string> values)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            // values は 式ごとに [アドレス, 値] の順。
            for (var i = 0; i < site.Expressions.Count && i * 2 + 1 < values.Count; i++)
            {
                var address = AddressPattern.Match(values[i * 2]) is { Success: true } m ? m.Value : null;
                history.AddSiteRecord(site.Expressions[i], address, values[i * 2 + 1].Trim(), site.Location, site.Function);
            }
        }

        private void Throttle(Site site)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            site.IsThrottled = true;
            foreach (var breakpoint in site.Breakpoints)
            {
                try
                {
                    breakpoint.Enabled = false;
                }
                catch (COMException)
                {
                }
            }

            // この行を通った分が記録されなくなるので、「後」の値は分からなくなる。
            history.CloseSiteChain(L("（不明: 記録を止めた行あり）"));
            history.AddNote(
                F($"{System.IO.Path.GetFileName(site.Location.FilePath)}({site.Location.Line}) は 1 秒に {MaxHitsPerSecond} 回より多く通るため、この行の記録を止めました（毎フレーム実行される処理の可能性）。値を見たいときは、ここに普通のブレークポイントを置いて監視リストを使ってください。"),
                site.Location);
            SetStatus(F($"記録中: {sites.Values.Count(s => !s.IsThrottled)} 行（{sites.Values.Count(s => s.IsThrottled)} 行は通る回数が多いので停止）"));
        }

        private bool TryParse(string line, out Site site, out IReadOnlyList<string> values)
        {
            site = null!;
            values = Array.Empty<string>();

            var start = line.IndexOf(Marker, StringComparison.Ordinal);
            if (start < 0)
            {
                return false;
            }

            var idStart = start + Marker.Length;
            var idEnd = line.IndexOf("]]", idStart, StringComparison.Ordinal);
            if (idEnd < 0 || !int.TryParse(line.Substring(idStart, idEnd - idStart), out var id) || !sites.TryGetValue(id, out site!))
            {
                return false;
            }

            var parts = line.Substring(idEnd + 2).Split(new[] { Separator }, StringSplitOptions.None);

            // 先頭は区切りの前の空文字列なので飛ばす。
            values = parts.Skip(1).ToList();
            return true;
        }

        /// <summary>今ブレークポイントがある行（ファイルと行の組）。</summary>
        private HashSet<string> FindLinesWithBreakpoints()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var lines = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Breakpoint breakpoint in dte.Debugger.Breakpoints)
            {
                try
                {
                    if (!string.IsNullOrEmpty(breakpoint.File))
                    {
                        lines.Add(LineKey(breakpoint.File, breakpoint.FileLine));
                    }
                }
                catch (Exception e) when (e is COMException or ArgumentException or NotSupportedException)
                {
                    // 関数名やアドレスで置いたブレークポイントは、ファイルを持たないことがある。
                }
            }

            return lines;
        }

        private static string LineKey(string path, int line) => $"{System.IO.Path.GetFullPath(path)}|{line}";

        private OutputWindowPane? FindDebugPane()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            foreach (OutputWindowPane pane in dte.ToolWindows.OutputWindow.OutputWindowPanes)
            {
                if (string.Equals(pane.Guid, DebugPaneGuid, StringComparison.OrdinalIgnoreCase))
                {
                    return pane;
                }
            }

            return null;
        }

        private void SetStatus(string status)
        {
            Status = status;
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }

        private static void TryDelete(Breakpoint breakpoint)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                breakpoint.Delete();
            }
            catch (COMException)
            {
                // ユーザーが先に消していた場合など。
            }
        }

        /// <summary>
        /// トレースポイントで評価しても、ゲームの動きを変えない式か。
        /// 関数呼び出し・++/--・代入があると、記録するたびにそれが実行されてしまう。
        /// </summary>
        private static bool IsSafeToEvaluate(string expression) =>
            expression.IndexOf('(') < 0
            && expression.IndexOf("++", StringComparison.Ordinal) < 0
            && expression.IndexOf("--", StringComparison.Ordinal) < 0
            && expression.IndexOf('=') < 0;

        /// <summary>トレースポイントを置いた 1 行。</summary>
        private sealed class Site
        {
            private DateTime windowStart;
            private int hitsInWindow;

            public Site(int id, SourceLocation location, string? function, List<string> expressions)
            {
                Id = id;
                Location = location;
                Function = function;
                Expressions = expressions;
            }

            public int Id { get; }
            public SourceLocation Location { get; }
            public string? Function { get; }
            public List<string> Expressions { get; }
            public List<Breakpoint2> Breakpoints { get; } = new List<Breakpoint2>();
            public bool IsThrottled { get; set; }

            /// <summary>{&amp;(式)} でアドレス、{式} で値を出す。アドレスで「どの実体の値か」を区別する。</summary>
            public string CreateMessage() =>
                $"{Marker}{Id}]]" + string.Concat(Expressions.Select(e => $"{Separator}{{&({e})}}{Separator}{{{e}}}"));

            /// <summary>直近 1 秒に通った回数。</summary>
            public int CountHits(DateTime now, int hits)
            {
                if (now - windowStart > TimeSpan.FromSeconds(1))
                {
                    windowStart = now;
                    hitsInWindow = 0;
                }

                hitsInWindow += hits;
                return hitsInWindow;
            }
        }
    }
}
