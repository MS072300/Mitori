using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Mitori.Debugging;
using Mitori.Infrastructure;
using Mitori.Protocol.Numbers;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using static Mitori.Localization.Text;

namespace Mitori.ToolWindows
{
    /// <summary>
    /// 「行列」タブ: 止まったときに、ローカル変数・*this のメンバ・指定した式の行列とベクトルを読み、
    /// 移動・回転・拡大に分けて見せ、NaN・全部 0・転置の取り違え・正規化忘れ・度とラジアンの取り違えなどに印を付ける。
    /// </summary>
    /// <remarks>止まったとき（オンにしているときか「今読む」を押したとき）だけ読む。動いているゲームには何もしない。</remarks>
    public partial class MitoriToolWindowControl
    {
        private readonly List<string> mathExpressions = new List<string>();
        private List<MathRow> mathRows = new List<MathRow>();

        private void OnMathBreak()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            MathReadButton.IsEnabled = true;
            if (MathEnabledBox.IsChecked == true)
            {
                ReadMath();
            }
        }

        private void OnMathResumed()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            MathReadButton.IsEnabled = false;
        }

        private void MathEnabledBox_Changed(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (MathEnabledBox.IsChecked == true && package.Debugger.LastBreak is not null)
            {
                ReadMath();
            }
        }

        private void MathReadButton_Click(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (package.Debugger.LastBreak is not null)
            {
                ReadMath();
            }
        }

        private void MathAddButton_Click(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            AddMathExpression();
        }

        private void MathExpressionBox_KeyDown(object sender, KeyEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (e.Key == Key.Enter)
            {
                AddMathExpression();
                e.Handled = true;
            }
        }

        private void AddMathExpression()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var text = MathExpressionBox.Text.Trim();
            if (text.Length == 0)
            {
                return;
            }

            if (!mathExpressions.Contains(text))
            {
                mathExpressions.Add(text);
            }

            MathExpressionBox.Clear();
            UpdateMathExpressionText();
            if (package.Debugger.LastBreak is not null)
            {
                ReadMath();
            }
        }

        private void MathClearButton_Click(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            mathExpressions.Clear();
            UpdateMathExpressionText();
        }

        private void UpdateMathExpressionText()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            MathExpressionsText.Text = mathExpressions.Count == 0 ? "" : F($"読む式: {(string.Join("、", mathExpressions))}");
        }

        private void ReadMath()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            var candidates = MathReader.Read(package.Debugger.Dte, mathExpressions, out var truncated, out var calls);
            var reports = candidates.Select(c => MatrixInspector.Inspect(c.Name, c.Type, c.Values)).ToList();
            MatrixInspector.CrossCheck(reports);

            var previous = (MathList.SelectedItem as MathRow)?.Report.Name;
            mathRows = reports
                .Select((r, i) => (Report: r, Index: i))
                .OrderByDescending(x => x.Report.State)
                .ThenBy(x => x.Index)
                .Select(x => new MathRow(x.Report))
                .ToList();
            ApplyMathFilter();
            if (mathRows.FirstOrDefault(r => r.Report.Name == previous) is { } again)
            {
                MathList.SelectedItem = again;
            }
            else if (MathList.Items.Count > 0)
            {
                MathList.SelectedIndex = 0;
            }

            var problems = reports.Count(r => r.State == MathState.Problem);
            var notes = reports.Count(r => r.State == MathState.Note);
            var matrices = reports.Count(r => r.Values.Length is 16 or 9);
            var where = package.Debugger.LastBreak is { } stop ? ConditionChecker.ShortFunction(stop.FunctionName ?? "") : "";
            var text = reports.Count == 0
                ? F($"{where}: 行列・ベクトルが見つかりませんでした（ローカル変数・this のメンバのうち、型の名前に Matrix・Vector・XMFLOAT などを含むものを探します。見たい式は上の欄に入れてください）。")
                : F($"{where}: 行列 {matrices}・ベクトル {reports.Count - matrices}（問題 {problems}・注意 {notes}）");
            if (truncated)
            {
                text += F($"（多いので {MathReader.MaxCandidates} 個・デバッガとのやり取り 3000 回までで切りました）");
            }

            MathStatusText.Text = F($"{text}　読むのに {stopwatch.ElapsedMilliseconds} ms（やり取り {calls} 回）");
            MathTab.Header = problems > 0 ? F($"行列 ×{problems}") : L("行列");
        }

        private void MathFilter_Changed(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            ApplyMathFilter();
        }

        private void ApplyMathFilter()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var onlyProblems = MathProblemsOnlyBox.IsChecked == true;
            MathList.ItemsSource = mathRows.Where(r => !onlyProblems || r.Report.State != MathState.Ok).ToList();
            if (MathList.Items.Count == 0)
            {
                MathDetailText.Text = "";
            }
        }

        private void MathList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (MathList.SelectedItem is not MathRow row)
            {
                MathDetailText.Text = "";
                MathNanButton.IsEnabled = false;
                return;
            }

            var report = row.Report;
            MathNanButton.IsEnabled = report.Values.Any(v => double.IsNaN(v) || double.IsInfinity(v)) || report.State == MathState.Problem;
            var text = new StringBuilder();
            text.AppendLine($"{report.Name}{Gap}{report.Type}{Gap}{report.Kind}" + (report.Form is 'R' or 'C' ? Gap + MatrixInspector.FormText(report.Form) : ""));
            text.AppendLine();
            text.Append(MatrixInspector.Grid(report));
            text.AppendLine();
            text.AppendLine(report.Summary);
            foreach (var finding in report.Findings)
            {
                var mark = finding.State switch
                {
                    MathState.Problem => "× ",
                    MathState.Note => "! ",
                    _ => Bullet,
                };
                text.AppendLine(mark + finding.Text);
            }

            if (report.Values.Length == 16)
            {
                text.AppendLine();
                text.AppendLine(L("回転の角度は X → Y → Z の順に回した（行ベクトル形式で Rx·Ry·Rz）として求めています。"));
            }

            MathDetailText.Text = text.ToString();
        }

        /// <summary>選んだ行列・ベクトルに値を入れている所と、NaN を作りうる計算を探す（索引から。ゲームは止まったまま）。</summary>
        private void MathNanButton_Click(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (MathList.SelectedItem is not MathRow row || package.Debugger.LastBreak is not { Location: { } location } stop)
            {
                MathNanStatusText.Text = L("止まっているときに、行列・ベクトルを選んでから押してください。");
                return;
            }

            var request = new NanSourceRequest
            {
                Location = location,
                FunctionName = ConditionChecker.ShortFunction(stop.FunctionName ?? ""),
                Expression = row.Report.Name,
            };
            MathNanButton.IsEnabled = false;
            MathNanStatusText.Text = L("探しています…");
            package.JoinableTaskFactory.RunAsync(async () =>
            {
                try
                {
                    await TaskScheduler.Default;
                    var service = await package.Analyzer.GetServiceAsync(package.DisposalToken);
                    var result = await service.FindNanSourcesAsync(request, package.DisposalToken);

                    await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                    MathNanStatusText.Text = result.Message ?? "";
                    MathNanList.ItemsSource = result.Rows.Select(r => new MathNanRow(r)).ToList();
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                    MathNanStatusText.Text = F($"探せませんでした: {ex.Message}");
                    package.Output.WriteLine(F($"[NaN の出どころ] {ex}"));
                }
                finally
                {
                    await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                    MathNanButton.IsEnabled = true;
                }
            }).FileAndForget("Mitori/NanSources");
        }

        private void MathNanList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (MathNanList.SelectedItem is MathNanRow { Row.Location: { } location })
            {
                DocumentNavigator.Open(package, location);
            }
        }

        private sealed class MathNanRow
        {
            public MathNanRow(NanSourceRow row)
            {
                Row = row;
            }

            public NanSourceRow Row { get; }
            public string StateName => Row.Risk.Length > 0 ? "Error" : "Match";
            public string StateText => Row.Risk.Length > 0 ? "!" : "";
            public string Kind => Row.Kind switch
            {
                "write" => L("値を入れる所"),
                "trace" => L("使う値の計算"),
                _ => L("呼ぶ関数の中"),
            };

            public string Function => Row.FunctionName;
            public string Place => Row.Location is { } at ? $"{System.IO.Path.GetFileName(at.FilePath)}:{at.Line}" : "";
            public string Text => Row.Text;
            public string Risk => Row.Risk;
            public string Tip => Row.Risk.Length > 0 ? Row.Risk : L("ダブルクリックでその行へ");
        }

        private sealed class MathRow
        {
            public MathRow(MathReport report)
            {
                Report = report;
            }

            public MathReport Report { get; }

            public string StateName => Report.State switch
            {
                MathState.Problem => "Error",
                MathState.Note => "Note",
                _ => "Match",
            };

            public string StateText => Report.State switch
            {
                MathState.Problem => "×",
                MathState.Note => "!",
                _ => "○",
            };

            public string Name => Report.Name;
            public string Kind => Report.Kind;
            public string Summary => Report.Summary;

            public string Tip
            {
                get
                {
                    var notes = Report.Findings.Where(f => f.State != MathState.Ok).Select(f => f.Text).ToList();
                    return $"{Report.Name} : {Report.Type}\n{Report.Summary}" + (notes.Count > 0 ? "\n" + string.Join("\n", notes) : "");
                }
            }
        }
    }
}
