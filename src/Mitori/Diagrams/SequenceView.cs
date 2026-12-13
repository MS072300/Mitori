using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Mitori.Protocol;
using Mitori.Protocol.Graphs;
using static Mitori.Localization.Text;

namespace Mitori.Diagrams
{
    /// <summary>
    /// シーケンス図を描く。横にオブジェクト（縦の点線）、縦に呼ぶ順の矢印。
    /// 呼ばれている間はその縦線の上に細い帯（活性区間）を描き、中の呼び出しは帯から出す。
    /// 矢印にマウスを乗せると呼んでいる行、ダブルクリックでその行へ移動する。
    /// </summary>
    internal sealed class SequenceView : FrameworkElement
    {
        private const double Edge = 16;
        private const double HeaderTop = 8;
        private const double HeaderHeight = 40;
        private const double RowHeight = 26;
        private const double BarWidth = 8;
        private const double BarStep = 5;
        private const double SelfWidth = 28;
        private const int MaxLabel = 48;

        private SequenceDiagramResult? result;
        private readonly Dictionary<string, int> column = new Dictionary<string, int>(StringComparer.Ordinal);
        private double[] centers = Array.Empty<double>();
        private double[] headerWidths = Array.Empty<double>();
        private int[] fromLevel = Array.Empty<int>();
        private int[] toLevel = Array.Empty<int>();
        private readonly List<(int Lifeline, int Start, int End, int Level)> bars = new List<(int, int, int, int)>();
        private int hovered = -1;
        private Size extent;

        public SequenceView()
        {
            ClipToBounds = true;
        }

        public event Action<SourceLocation>? NavigateRequested;

        public SequenceDiagramResult? Result => result;

        public void Show(SequenceDiagramResult diagram)
        {
            result = diagram;
            hovered = -1;
            ToolTip = null;
            Layout();
            InvalidateMeasure();
            InvalidateVisual();
        }

        public void Clear()
        {
            result = null;
            extent = new Size(0, 0);
            InvalidateMeasure();
            InvalidateVisual();
        }

        /// <summary>矢印の文字（"1.2 ↻ Update()"）。</summary>
        public static string LabelOf(SequenceMessage message)
        {
            var label = message.Number + " " + (message.InLoop ? "↻ " : "") + (message.Conditional ? L("[条件] ") : "") + message.Name + "()";
            return label.Length > MaxLabel ? label.Substring(0, MaxLabel - 1) + "…" : label;
        }

        public static string LifelineText(SequenceLifeline lifeline) =>
            lifeline.Name.Length > 0 ? lifeline.Name + " : " + lifeline.TypeName : lifeline.TypeName;

        protected override Size MeasureOverride(Size availableSize) => extent;

        private void Layout()
        {
            column.Clear();
            bars.Clear();
            if (result is null)
            {
                extent = new Size(0, 0);
                return;
            }

            var lifelines = result.Lifelines;
            var messages = result.Messages;
            for (var i = 0; i < lifelines.Count; i++)
            {
                column[lifelines[i].Id] = i;
            }

            // 縦線の間隔: 見出しの箱が並び、隣どうしの矢印の文字が収まるように広げる。
            headerWidths = lifelines.Select(l => Math.Max(Measure(l.Name.Length > 0 ? l.Name : l.TypeName, 12, true).Width, Measure(": " + l.TypeName, 11, false).Width) + 24).ToArray();
            var gaps = new double[Math.Max(0, lifelines.Count - 1)];
            for (var i = 0; i < gaps.Length; i++)
            {
                gaps[i] = headerWidths[i] / 2 + headerWidths[i + 1] / 2 + 24;
            }

            foreach (var message in messages)
            {
                var from = column[message.From];
                var to = column[message.To];
                var width = Measure(LabelOf(message), 11, false).Width + 24;
                if (from == to)
                {
                    if (from < gaps.Length)
                    {
                        gaps[from] = Math.Max(gaps[from], width + SelfWidth + 16);
                    }

                    continue;
                }

                var low = Math.Min(from, to);
                var high = Math.Max(from, to);
                var span = 0.0;
                for (var i = low; i < high; i++)
                {
                    span += gaps[i];
                }

                if (span < width)
                {
                    var extra = (width - span) / (high - low);
                    for (var i = low; i < high; i++)
                    {
                        gaps[i] += extra;
                    }
                }
            }

            centers = new double[lifelines.Count];
            var x = Edge + (headerWidths.Length > 0 ? headerWidths[0] / 2 : 0);
            for (var i = 0; i < lifelines.Count; i++)
            {
                centers[i] = x;
                if (i < gaps.Length)
                {
                    x += gaps[i];
                }
            }

            // 活性区間: 最初の縦線は最初から最後まで。呼ばれた側は、その矢印から中の最後の矢印まで。
            // 同じ縦線で重なるときは右へずらす（自分のメンバ関数を呼んだとき）。
            fromLevel = new int[messages.Count];
            toLevel = new int[messages.Count];
            if (messages.Count > 0)
            {
                bars.Add((0, 0, messages.Count - 1, 0));
            }

            for (var i = 0; i < messages.Count; i++)
            {
                var message = messages[i];
                var from = column[message.From];
                var to = column[message.To];
                fromLevel[i] = bars.Where(b => b.Lifeline == from && b.Start <= i && b.End >= i && !(b.Start == i)).Select(b => b.Level).DefaultIfEmpty(0).Max();
                var level = bars.Where(b => b.Lifeline == to && b.Start < i && b.End >= i).Select(b => b.Level + 1).DefaultIfEmpty(0).Max();
                toLevel[i] = level;
                bars.Add((to, i, Math.Max(i, message.EndIndex), level));
            }

            var right = centers.Length == 0 ? 0 : centers[centers.Length - 1] + headerWidths[headerWidths.Length - 1] / 2;
            foreach (var message in messages.Where(m => m.From == m.To))
            {
                right = Math.Max(right, centers[column[message.From]] + SelfWidth + Measure(LabelOf(message), 11, false).Width + 30);
            }

            extent = new Size(right + Edge, RowY(messages.Count) + Edge);
        }

        private static double RowY(int index) => HeaderTop + HeaderHeight + 28 + index * RowHeight;

        private double BarX(int lifeline, int level) => centers[lifeline] - BarWidth / 2 + level * BarStep;

        protected override void OnRender(DrawingContext dc)
        {
            var foreground = TextElement.GetForeground(this) ?? Brushes.Gray;
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, Math.Max(ActualWidth, extent.Width), Math.Max(ActualHeight, extent.Height)));
            if (result is null)
            {
                return;
            }

            var lifelines = result.Lifelines;
            var messages = result.Messages;
            var bottom = RowY(messages.Count) - 6;
            var dashed = new Pen(foreground, 1) { DashStyle = DashStyles.Dash };
            dashed.Freeze();
            var solid = new Pen(foreground, 1.2);
            solid.Freeze();
            var conditional = new Pen(DiagramStyle.Composition, 1.2);
            conditional.Freeze();
            var barFill = new SolidColorBrush(Color.FromArgb(0x60, 0x4A, 0x90, 0xE2));
            barFill.Freeze();
            var barPen = new Pen(DiagramStyle.Inheritance, 1);
            barPen.Freeze();

            // 見出しと縦の点線。
            for (var i = 0; i < lifelines.Count; i++)
            {
                var lifeline = lifelines[i];
                var box = new Rect(centers[i] - headerWidths[i] / 2, HeaderTop, headerWidths[i], HeaderHeight);
                dc.DrawRoundedRectangle(i == 0 ? barFill : null, solid, box, 3, 3);
                var name = Text(lifeline.Name.Length > 0 ? lifeline.Name : lifeline.TypeName, foreground, 12, true);
                var type = Text(lifeline.Name.Length > 0 ? ": " + lifeline.TypeName : lifeline.TypeName == L("（関数）") ? L("グローバル関数") : L("static・クラス"), foreground, 11, false);
                dc.DrawText(name, new Point(centers[i] - name.Width / 2, box.Top + 4));
                dc.PushOpacity(0.75);
                dc.DrawText(type, new Point(centers[i] - type.Width / 2, box.Top + 4 + name.Height));
                dc.Pop();
                dc.DrawLine(dashed, new Point(centers[i], box.Bottom), new Point(centers[i], bottom));
            }

            // 活性区間（呼ばれている間の帯）。
            foreach (var (lifeline, start, end, level) in bars)
            {
                var top = start == 0 && level == 0 && lifeline == 0 ? RowY(0) - 14 : RowY(start);
                var rect = new Rect(BarX(lifeline, level), top, BarWidth, RowY(end) + 10 - top);
                dc.DrawRectangle(barFill, barPen, rect);
            }

            if (hovered >= 0 && hovered < messages.Count)
            {
                var highlight = new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xC8, 0x1E));
                dc.DrawRectangle(highlight, null, new Rect(0, RowY(hovered) - RowHeight + 8, extent.Width, RowHeight));
            }

            for (var i = 0; i < messages.Count; i++)
            {
                var message = messages[i];
                var from = column[message.From];
                var to = column[message.To];
                var y = RowY(i);
                var pen = message.Conditional ? conditional : solid;
                var label = Text(LabelOf(message) + (message.NotExpanded.Length > 0 ? " ▸" : ""), message.Conditional ? DiagramStyle.Composition : foreground, 11, false);

                if (from == to)
                {
                    // 自分のメンバ関数: 帯の右から出て、少し下の帯へ戻る。
                    var startX = BarX(from, fromLevel[i]) + BarWidth;
                    var endX = BarX(to, toLevel[i]) + BarWidth;
                    var loopTop = y - 8;
                    var figure = new StreamGeometry();
                    using (var context = figure.Open())
                    {
                        context.BeginFigure(new Point(startX, loopTop), false, false);
                        context.LineTo(new Point(startX + SelfWidth, loopTop), true, false);
                        context.LineTo(new Point(startX + SelfWidth, y + 2), true, false);
                        context.LineTo(new Point(endX, y + 2), true, false);
                    }

                    figure.Freeze();
                    dc.DrawGeometry(null, pen, figure);
                    DrawArrowHead(dc, pen.Brush, new Point(endX, y + 2), -1);
                    dc.DrawText(label, new Point(startX + SelfWidth + 4, loopTop - label.Height / 2 + 2));
                    continue;
                }

                var right = to > from;
                var x1 = right ? BarX(from, fromLevel[i]) + BarWidth : BarX(from, fromLevel[i]);
                var x2 = right ? BarX(to, toLevel[i]) : BarX(to, toLevel[i]) + BarWidth;
                dc.DrawLine(pen, new Point(x1, y), new Point(x2, y));
                DrawArrowHead(dc, pen.Brush, new Point(x2, y), right ? 1 : -1);
                var middle = (x1 + x2) / 2;
                dc.DrawText(label, new Point(middle - label.Width / 2, y - label.Height - 1));
            }
        }

        private static void DrawArrowHead(DrawingContext dc, Brush brush, Point tip, int direction)
        {
            var geometry = new StreamGeometry();
            using (var context = geometry.Open())
            {
                context.BeginFigure(tip, true, true);
                context.LineTo(new Point(tip.X - direction * 8, tip.Y - 4), true, false);
                context.LineTo(new Point(tip.X - direction * 8, tip.Y + 4), true, false);
            }

            geometry.Freeze();
            dc.DrawGeometry(brush, null, geometry);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (result is null)
            {
                return;
            }

            var y = e.GetPosition(this).Y;
            var index = (int)Math.Round((y - RowY(0) + 4) / RowHeight);
            if (index < 0 || index >= result.Messages.Count || y < HeaderTop + HeaderHeight)
            {
                index = -1;
            }

            if (index != hovered)
            {
                hovered = index;
                ToolTip = index < 0 ? null : Describe(result.Messages[index]);
                Cursor = index < 0 ? null : Cursors.Hand;
                InvalidateVisual();
            }
        }

        protected override void OnMouseLeave(MouseEventArgs e)
        {
            base.OnMouseLeave(e);
            hovered = -1;
            InvalidateVisual();
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonDown(e);
            if (e.ClickCount == 2 && result is not null && hovered >= 0 && result.Messages[hovered].Location is { } location)
            {
                NavigateRequested?.Invoke(location);
                e.Handled = true;
            }
        }

        private string Describe(SequenceMessage message)
        {
            var names = result!.Lifelines.ToDictionary(l => l.Id, LifelineText);
            var lines = new List<string>
            {
                $"{message.Number}  {names[message.From]} → {names[message.To]}",
                message.FunctionName + "()",
                message.Text,
            };
            if (message.InLoop)
            {
                lines.Add(L("↻ ループの中（何回も呼ぶ）"));
            }

            if (message.Conditional)
            {
                lines.Add(L("[条件] if・switch などの中（毎回は呼ばないかもしれない）"));
            }

            if (message.NotExpanded.Length > 0)
            {
                lines.Add(F($"▸ 中はたどっていない: {message.NotExpanded}"));
            }

            if (message.Location is { } at)
            {
                lines.Add(F($"{System.IO.Path.GetFileName(at.FilePath)}:{at.Line}　ダブルクリックでこの行へ"));
            }

            return string.Join("\n", lines);
        }

        private FormattedText Text(string text, Brush brush, double size, bool bold) =>
            new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, bold ? FontWeights.SemiBold : FontWeights.Normal, FontStretches.Normal),
                size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);

        private Size Measure(string text, double size, bool bold)
        {
            var formatted = Text(text, Brushes.Black, size, bold);
            return new Size(formatted.Width, formatted.Height);
        }
    }
}
