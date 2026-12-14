using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Shapes;
using Mitori.Debugging;
using Mitori.Diagrams;
using Microsoft.VisualStudio.Shell;
using static Mitori.Localization.Text;

namespace Mitori.ToolWindows
{
    /// <summary>
    /// 「バッファ」タブ: 止まっているとき、頂点・インデックス・StructuredBuffer などの中身を読み、表と線の絵で見せる。
    /// NaN・全部 0・長さが 1 でない法線・0〜1 の外の UV・範囲の外のインデックス・面積 0 の三角形に印を付ける。
    /// </summary>
    /// <remarks>読むのは「読む」を押したときだけ。中身は ReadProcessMemory でまとめて読む（ゲームは止まったまま・書き換えない）。</remarks>
    public partial class MitoriToolWindowControl
    {
        private WireframeView bufferView = null!;
        private List<BufferRow> bufferRows = new List<BufferRow>();

        private void InitializeBuffer()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            bufferView = new WireframeView();
            bufferView.Clear(L("「読む」を押すと、ここに頂点を線で描きます。"));
            bufferView.VertexClicked += index =>
            {
                var row = bufferRows.FirstOrDefault(r => r.Index == index);
                if (row is not null && BufferList.Items.Contains(row))
                {
                    BufferList.SelectedItem = row;
                    BufferList.ScrollIntoView(row);
                }
            };
            BufferWireframeHost.Child = bufferView;
            BufferLegendHost.Content = BufferLegend();
        }

        private static UIElement BufferLegend()
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal };

            void Item(UIElement mark, string text)
            {
                panel.Children.Add(mark);
                panel.Children.Add(new TextBlock { Text = text, Margin = new Thickness(4, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center, Opacity = 0.85 });
            }

            Item(new Line { X1 = 0, Y1 = 6, X2 = 18, Y2 = 6, Stroke = Brushes.Red, StrokeThickness = 2, VerticalAlignment = VerticalAlignment.Center }, L("おかしい三角形"));
            Item(new Ellipse { Width = 6, Height = 6, Fill = Brushes.Orange, VerticalAlignment = VerticalAlignment.Center }, L("印のある頂点"));
            Item(new Ellipse { Width = 12, Height = 12, Stroke = Brushes.DeepSkyBlue, StrokeThickness = 2, VerticalAlignment = VerticalAlignment.Center }, L("選んだ頂点"));
            return panel;
        }

        private void OnBufferBreak()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            BufferReadButton.IsEnabled = true;
            BufferFindButton.IsEnabled = true;
        }

        private void OnBufferResumed()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            BufferReadButton.IsEnabled = false;
            BufferFindButton.IsEnabled = false;
        }

        private void BufferFindButton_Click(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (package.Debugger.LastBreak is null)
            {
                return;
            }

            try
            {
                var candidates = BufferReader.FindCandidates(package.Debugger.Dte);
                BufferExpressionBox.ItemsSource = candidates;
                BufferIndexBox.ItemsSource = candidates.Where(c => c.IndexOf("ind", StringComparison.OrdinalIgnoreCase) >= 0).Concat(candidates).Distinct().ToList();
                BufferStatusText.Text = candidates.Count == 0
                    ? L("止まっている所に、ポインタ・vector・配列が見つかりませんでした。読む式を直接入れてください（例: vertexData・modelData.vertices）。")
                    : F($"候補 {candidates.Count} 個を、上の欄（▼）に入れました。選んで「読む」を押してください。");
                if (candidates.Count > 0)
                {
                    BufferExpressionBox.IsDropDownOpen = true;
                }
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException || ex is InvalidOperationException)
            {
                BufferStatusText.Text = F($"候補を探せませんでした: {ex.Message}");
            }
        }

        private void BufferReadButton_Click(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (package.Debugger.LastBreak is null)
            {
                return;
            }

            var expression = BufferExpressionBox.Text.Trim();
            if (expression.Length == 0)
            {
                BufferStatusText.Text = L("読む式を入れてください（例: vertexData・modelData.vertices）。分からなければ「候補を探す」。");
                return;
            }

            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var data = BufferReader.Read(package.Debugger.Dte, expression, ParseCount(BufferCountBox.Text));
                uint[]? indices = null;
                var indexNote = "";
                var indexExpression = BufferIndexBox.Text.Trim();
                if (indexExpression.Length > 0)
                {
                    var indexData = BufferReader.Read(package.Debugger.Dte, indexExpression, ParseCount(BufferIndexCountBox.Text));
                    if (indexData.Columns.Count != 1 || indexData.Columns[0].IsFloat)
                    {
                        indexNote = F($"インデックス（{indexExpression}）は整数が 1 つずつ並んだものではないので使っていない。");
                    }
                    else
                    {
                        indices = indexData.Values.Select(v => v[0] < 0 ? uint.MaxValue : (uint)v[0]).ToArray();
                        indexNote = F($"インデックス {indices.Length} 個（{indexData.ElementType}）{((indexData.Notes.Count > 0 ? F($"・{(string.Join(L("・"), indexData.Notes))}") : ""))}。");
                    }
                }

                var report = BufferInspector.Inspect(data, indices);
                ShowBuffer(data, report);
                Remember(BufferExpressionBox, expression);
                if (indexExpression.Length > 0)
                {
                    Remember(BufferIndexBox, indexExpression);
                }

                var problems = report.Rows.Count(r => r.Level == 3);
                var warnings = report.Rows.Count(r => r.Level == 2);
                var counts = report.Counts.Count == 0 ? L("印の付く値はありません") : string.Join(L("、"), report.Counts.Select(c => $"{c.Key} {c.Value}"));
                var lines = new List<string>
                {
                    F($"{data.ElementType} × {data.Values.Length} 個（1 つ {data.ElementSize} バイト・0x{data.Address:X}）  × {problems}・! {warnings}（{counts}）"),
                };
                lines.AddRange(report.IndexNotes);
                if (indexNote.Length > 0)
                {
                    lines.Add(indexNote);
                }

                lines.AddRange(data.Notes);
                lines.Add(F($"デバッガに {data.DebuggerCalls} 回聞き、中身はまとめて読んだ（{stopwatch.ElapsedMilliseconds} ms）。"));
                BufferStatusText.Text = string.Join("\n", lines);
                SetTabBadge(BufferTab, L("バッファ"), problems, warnings);
            }
            catch (BufferReadException ex)
            {
                BufferStatusText.Text = ex.Message;
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException || ex is InvalidOperationException || ex is ArgumentException)
            {
                BufferStatusText.Text = F($"{expression} を読めませんでした: {ex.Message}");
            }
        }

        private static int? ParseCount(string text) =>
            int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var count) && count > 0 ? count : null;

        private static void Remember(ComboBox box, string text)
        {
            var items = (box.ItemsSource as IEnumerable<string> ?? Enumerable.Empty<string>()).ToList();
            if (!items.Contains(text))
            {
                items.Insert(0, text);
                box.ItemsSource = items;
            }

            box.Text = text;
        }

        /// <summary>見出しを「名前 ×n」「名前 !n」にする（タブの印になる）。</summary>
        private static void SetTabBadge(TabItem tab, string name, int problems, int warnings) =>
            tab.Header = problems > 0 ? $"{name} ×{problems}" : warnings > 0 ? $"{name} !{warnings}" : name;

        private void ShowBuffer(BufferData data, BufferReport report)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            BufferGrid.Columns.Clear();
            BufferGrid.Columns.Add(new GridViewColumn { Header = "#", Width = 50, DisplayMemberBinding = new Binding(nameof(BufferRow.Index)) });
            BufferGrid.Columns.Add(new GridViewColumn { Header = "", Width = 26, DisplayMemberBinding = new Binding(nameof(BufferRow.StateText)) });
            for (var c = 0; c < data.Columns.Count; c++)
            {
                BufferGrid.Columns.Add(new GridViewColumn
                {
                    Header = data.Columns[c].Name,
                    Width = data.Columns[c].Name.Length > 10 ? 110 : 72,
                    DisplayMemberBinding = new Binding($"{nameof(BufferRow.Cells)}[{c}]"),
                });
            }

            BufferGrid.Columns.Add(new GridViewColumn { Header = L("印の理由"), Width = 260, DisplayMemberBinding = new Binding(nameof(BufferRow.Note)) });

            bufferRows = new List<BufferRow>(data.Values.Length);
            var marked = new HashSet<int>();
            for (var r = 0; r < data.Values.Length; r++)
            {
                var rowReport = report.Rows[r];
                if (rowReport.Level >= 2)
                {
                    marked.Add(r);
                }

                bufferRows.Add(new BufferRow(r, data.Values[r].Select((v, c) => FormatBufferValue(v, data.Columns[c])).ToArray(), rowReport));
            }

            ApplyBufferFilter();
            bufferView.SetMesh(data.Values, report.Position, report.Triangles, report.BadTriangles, marked);
            if (report.Position is null)
            {
                bufferView.Clear(L("位置（position・pos、または先頭の 3 つの小数）が見つからないので、絵は描けません。表だけ見てください。"));
            }
        }

        private static string FormatBufferValue(double value, BufferColumn column)
        {
            if (double.IsNaN(value))
            {
                return "NaN";
            }

            if (double.IsInfinity(value))
            {
                return value > 0 ? "+∞" : "-∞";
            }

            if (!column.IsFloat)
            {
                return value.ToString("0", CultureInfo.InvariantCulture);
            }

            return Math.Abs(value) >= 1e5 || (Math.Abs(value) < 1e-4 && value != 0)
                ? value.ToString("G4", CultureInfo.InvariantCulture)
                : value.ToString("0.####", CultureInfo.InvariantCulture);
        }

        private void BufferFilter_Changed(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (BufferList is not null)
            {
                ApplyBufferFilter();
            }
        }

        private void ApplyBufferFilter()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            BufferList.ItemsSource = BufferProblemsOnlyBox.IsChecked == true ? bufferRows.Where(r => r.Level >= 1).ToList() : bufferRows;
        }

        private void BufferList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (BufferList.SelectedItem is BufferRow row && bufferView is not null)
            {
                bufferView.Select(row.Index);
            }
        }

        private void BufferViewBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (bufferView is not null)
            {
                bufferView.View(BufferViewBox.SelectedIndex);
            }
        }

        private sealed class BufferRow
        {
            public BufferRow(int index, string[] cells, BufferRowReport report)
            {
                Index = index;
                Cells = cells;
                Level = report.Level;
                Note = string.Join(L("・"), report.Notes);
            }

            public int Index { get; }
            public string[] Cells { get; }
            public int Level { get; }
            public string Note { get; }
            public string Tip => Note;

            public string StateName => Level switch
            {
                3 => "Error",
                2 => "Note",
                _ => "Match",
            };

            public string StateText => Level switch
            {
                3 => "×",
                2 => "!",
                1 => Bullet,
                _ => "",
            };
        }
    }
}
