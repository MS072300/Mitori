using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using EnvDTE;
using Mitori.Debugging;
using Mitori.Infrastructure;
using Mitori.Protocol;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;

namespace Mitori.ToolWindows
{
    /// <summary>
    /// 「メモリリーク」タブ: デバッグを終えたときに出力ウィンドウに出る、CRT のメモリリークの一覧（_CrtDumpMemoryLeaks）を並べる。
    /// 「この番号で止めてデバッグを始める」で、次のデバッグの入口（main・WinMain）で _crtBreakAlloc に番号を入れ、
    /// その番号のメモリを確保した瞬間に止める（呼び出し履歴をたどると new した所が分かる）。
    /// </summary>
    /// <remarks>出力ウィンドウを読むのはデバッグを終えたときと、ボタンを押したときだけ。止める予約は、入口で 1 回だけ値を書いて続ける。</remarks>
    public partial class MitoriToolWindowControl
    {
        private static readonly string[] EntryFunctions = { "wWinMain", "WinMain", "main", "wmain" };
        private static readonly Regex EntryName = new Regex(@"(^|[^\w:])(w?WinMain|w?main)\b", RegexOptions.Compiled);

        private List<CrtLeak> leaks = new List<CrtLeak>();
        private readonly List<Breakpoint> leakEntryBreakpoints = new List<Breakpoint>();
        private long? leakPendingNumber;
        private long? leakArmedNumber;

        // ---- 読む ----

        private void ReadLeaksLater()
        {
            package.JoinableTaskFactory.RunAsync(async () =>
            {
                await Task.Delay(600, package.DisposalToken);
                await package.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
                ReadLeaks(automatic: true);
            }).FileAndForget("Mitori/Leaks");
        }

        private void LeakReadButton_Click(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            ReadLeaks(automatic: false);
        }

        private void ReadLeaks(bool automatic)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var text = ReadDebugPane();
            if (text is null)
            {
                return;
            }

            var parsed = CrtLeakParser.Parse(text, out var found);
            if (!found)
            {
                if (!automatic || leaks.Count == 0)
                {
                    LeakStatusText.Text = "出力ウィンドウに、メモリリークの一覧（Detected memory leaks!）はありませんでした。リークが無いか、検出を有効にしていません。\n"
                        + "有効にするには、main（WinMain）の最初に次の 1 行を書きます（Debug ビルドだけで動き、終了したときに一覧が出ます）:\n"
                        + "    _CrtSetDbgFlag(_CRTDBG_ALLOC_MEM_DF | _CRTDBG_LEAK_CHECK_DF);   // #include <crtdbg.h>\n"
                        + "確保したファイルと行も出すには、すべての .cpp の先頭（stdafx.h など）で #define _CRTDBG_MAP_ALLOC してから <crtdbg.h> を読みます（new には効かないことがあるので、番号で止めるほうが確か）。";
                }

                return;
            }

            leaks = parsed;
            ShowLeaks();
        }

        private void LeakFilter_Changed(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (LeakList is not null)
            {
                ShowLeaks();
            }
        }

        private void ShowLeaks()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var rows = LeakGroupBox.IsChecked == true
                ? leaks.GroupBy(l => (l.File, l.Line, l.Bytes, l.Kind)).Select(g => new LeakRow(g.OrderBy(l => l.Number).ToList())).ToList()
                : leaks.Select(l => new LeakRow(new List<CrtLeak> { l })).ToList();
            rows = rows.OrderByDescending(r => r.Leaks.Count).ThenBy(r => r.First.Number).ToList();
            LeakList.ItemsSource = rows;
            var bytes = leaks.Sum(l => l.Bytes);
            var withPlace = leaks.Count(l => l.File is not null);
            LeakStatusText.Text = leaks.Count == 0
                ? "メモリリークはありませんでした。"
                : $"delete・free し忘れたメモリ {leaks.Count} 個（合計 {bytes:N0} バイト）。"
                  + (withPlace > 0 ? "確保した所が分かるものはダブルクリックで開きます。" : "確保した所は出ていません。")
                  + "1 件選んで「この番号で止めてデバッグを始める」を押すと、次のデバッグでその番号を確保した瞬間に止まります。";
            SetTabBadge(LeakTab, "メモリリーク", leaks.Count, 0);
            LeakBreakButton.IsEnabled = false;
            LeakDetailText.Text = "";
        }

        private void LeakList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (LeakList.SelectedItem is not LeakRow row)
            {
                LeakBreakButton.IsEnabled = false;
                return;
            }

            LeakBreakButton.IsEnabled = !package.Debugger.IsInBreakMode && package.Debugger.Dte.Debugger.CurrentMode == dbgDebugMode.dbgDesignMode;
            var text = new StringBuilder();
            text.AppendLine($"番号 {string.Join(", ", row.Leaks.Take(30).Select(l => l.Number))}{(row.Leaks.Count > 30 ? " …" : "")}");
            text.AppendLine($"大きさ {row.First.Bytes} バイト × {row.Leaks.Count} 個（{row.First.Kind} block）");
            if (row.First.File is not null)
            {
                text.AppendLine($"確保した所: {row.First.File}({row.First.Line})");
            }

            text.AppendLine($"先頭のバイト: {string.Join(" ", row.First.Data.Select(b => b.ToString("X2", CultureInfo.InvariantCulture)))}  <{row.First.DataText}>");
            if (row.Guess.Length > 0)
            {
                text.AppendLine("見当: " + row.Guess);
            }

            text.AppendLine();
            text.AppendLine("読み方:");
            text.AppendLine("・番号は、プログラムが始まってから何回目に確保したか。毎回同じ順に動くなら、次も同じ番号になる。");
            text.AppendLine("・同じ大きさのものがたくさんあるなら、ループや毎フレームの処理で new して delete していない。");
            text.AppendLine("・CD CD CD … は「確保しただけで何も書いていない」、全部 0 は「0 で初期化した」。");
            text.AppendLine("・小さな番号（数百まで）は、main より前（グローバル変数・static）で確保したもので、入口で止める方法では止められないことがある。");
            LeakDetailText.Text = text.ToString();
        }

        private void LeakList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (LeakList.SelectedItem is LeakRow { First.File: { } file } row && File.Exists(file))
            {
                DocumentNavigator.Open(package, new SourceLocation { FilePath = file, Line = Math.Max(1, row.First.Line), Column = 1 });
            }
        }

        // ---- この番号で止める ----

        private void LeakBreakButton_Click(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (LeakList.SelectedItem is not LeakRow row)
            {
                return;
            }

            RemoveLeakBreakpoints();
            var debugger = package.Debugger.Dte.Debugger;
            foreach (var name in EntryFunctions)
            {
                try
                {
                    foreach (Breakpoint breakpoint in debugger.Breakpoints.Add(Function: name))
                    {
                        leakEntryBreakpoints.Add(breakpoint);
                    }
                }
                catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException || ex is ArgumentException)
                {
                    // その名前の関数が無いプロジェクトもある（main だけ・WinMain だけ）。
                }
            }

            if (leakEntryBreakpoints.Count == 0)
            {
                LeakStatusText.Text = "入口（main・WinMain）にブレークポイントを置けませんでした。";
                return;
            }

            leakPendingNumber = row.First.Number;
            LeakCancelButton.Visibility = Visibility.Visible;
            LeakStatusText.Text = $"番号 {row.First.Number} で止める予約をしました。デバッグを始めます。入口で一度止まり、_crtBreakAlloc に番号を入れて自動で続けます。"
                + "その番号のメモリを確保した瞬間に「ブレークポイントがトリガーされました」で止まるので、呼び出し履歴（Ctrl+Alt+C）を上にたどってください。";
            try
            {
                debugger.Go(false);
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException)
            {
                LeakStatusText.Text += "\nデバッグを始められませんでした（F5 で始めてください）: " + ex.Message;
            }
        }

        private void LeakCancelButton_Click(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            RemoveLeakBreakpoints();
            leakPendingNumber = null;
            leakArmedNumber = null;
            LeakStatusText.Text = "止める予約を取り消しました。";
        }

        /// <summary>止まったとき: 入口なら番号を書いて続ける。予約した番号で止まったなら知らせる。</summary>
        private void OnLeakBreak(DebuggerBreakEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (leakPendingNumber is { } number && e.FunctionName is { } function && EntryName.IsMatch(function))
            {
                var written = WriteBreakAlloc(number);
                RemoveLeakBreakpoints();
                leakPendingNumber = null;
                if (written is null)
                {
                    LeakStatusText.Text = "_crtBreakAlloc に書けませんでした（Release ビルドか、CRT のデバッグ版を使っていない）。Debug ビルドで試してください。";
                    return;
                }

                leakArmedNumber = number;
                LeakStatusText.Text = $"入口で _crtBreakAlloc = {number} にしました（{written}）。続けて動かします。";
                package.Output.WriteLine($"[メモリリーク] {written} = {number}。この番号を確保した瞬間に止まります。");
                package.JoinableTaskFactory.RunAsync(async () =>
                {
                    await Task.Delay(100, package.DisposalToken);
                    await package.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
                    if (package.Debugger.IsInBreakMode)
                    {
                        package.Debugger.Dte.Debugger.Go(false);
                    }
                }).FileAndForget("Mitori/LeakContinue");
                return;
            }

            if (leakArmedNumber is { } armed && e.FunctionName is { } f && !EntryName.IsMatch(f))
            {
                leakArmedNumber = null;
                LeakStatusText.Text = $"止まりました（{f}）。CRT の関数（_heap_alloc_dbg・malloc_dbg など）で止まったなら、番号 {armed} を確保した瞬間です。"
                    + "呼び出し履歴（Ctrl+Alt+C）を上にたどると、new・malloc した自分のコードがあります。そこで確保したものを、どこで delete するはずだったかを考えてください。";
                LeakCancelButton.Visibility = Visibility.Collapsed;
            }
        }

        private void OnLeakDebuggingEnded()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (leakPendingNumber is not null)
            {
                RemoveLeakBreakpoints();
                leakPendingNumber = null;
                LeakStatusText.Text = "入口（main・WinMain）で止まれないままデバッグが終わりました。入口の関数の名前が違うなら、その関数の最初で止めて、ウォッチに _crtBreakAlloc = 番号 と入れてください。";
            }

            leakArmedNumber = null;
            LeakCancelButton.Visibility = Visibility.Collapsed;
            ReadLeaksLater();
        }

        /// <summary>_crtBreakAlloc に番号を書く。書けた式を返す。</summary>
        private string? WriteBreakAlloc(long number)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var debugger = package.Debugger.Dte.Debugger;
            foreach (var target in new[] { "{,,ucrtbased.dll}_crtBreakAlloc", "_crtBreakAlloc" })
            {
                try
                {
                    var result = debugger.GetExpression($"{target} = {number}", false, 2000);
                    if (result.IsValidValue && BufferReader.ParseInteger(result.Value) == number)
                    {
                        return target;
                    }
                }
                catch (System.Runtime.InteropServices.COMException)
                {
                }
            }

            try
            {
                var call = debugger.GetExpression($"_CrtSetBreakAlloc({number})", false, 2000);
                if (call.IsValidValue)
                {
                    return "_CrtSetBreakAlloc";
                }
            }
            catch (System.Runtime.InteropServices.COMException)
            {
            }

            return null;
        }

        private void RemoveLeakBreakpoints()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            foreach (var breakpoint in leakEntryBreakpoints)
            {
                try
                {
                    breakpoint.Delete();
                }
                catch (System.Runtime.InteropServices.COMException)
                {
                }
            }

            leakEntryBreakpoints.Clear();
            LeakCancelButton.Visibility = leakArmedNumber is null ? Visibility.Collapsed : Visibility.Visible;
        }

        private sealed class LeakRow
        {
            public LeakRow(List<CrtLeak> leaks)
            {
                Leaks = leaks;
                Guess = CrtLeakParser.Guess(leaks[0]);
            }

            public List<CrtLeak> Leaks { get; }
            public CrtLeak First => Leaks[0];
            public string NumberText => Leaks.Count == 1 ? First.Number.ToString(CultureInfo.InvariantCulture) : $"{First.Number} ほか";
            public string SizeText => $"{First.Bytes:N0} B";
            public string CountText => Leaks.Count.ToString(CultureInfo.InvariantCulture);
            public string Place => First.File is null ? "（分からない）" : $"{Path.GetFileName(First.File)}:{First.Line}";
            public string Guess { get; }
            public string DataText => $"<{First.DataText}>";
            public string StateName => "Error";
            public string Tip => First.File ?? "番号で止めると、確保した所が分かる";
        }
    }
}
