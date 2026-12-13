using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using static Mitori.Localization.Text;

namespace Mitori.Diagrams
{
    /// <summary>グラフの点 1 つ。Number は履歴の行の番号（#）、Tag は元の行。</summary>
    internal sealed class ChartPoint
    {
        public ChartPoint(int number, double value, string text, object tag)
        {
            Number = number;
            Value = value;
            Text = text;
            Tag = tag;
        }

        public int Number { get; }
        public double Value { get; }
        public string Text { get; }
        public object Tag { get; }
    }

    /// <summary>
    /// 値の履歴の数値を折れ線にする。横は記録した順（等間隔）、縦は値。
    /// 点にマウスを乗せると値と番号、クリックでその行を選ぶ（PointClicked）。
    /// </summary>
    internal sealed class HistoryChart : FrameworkElement
    {
        private const double Left = 64;
        private const double Right = 12;
        private const double Top = 10;
        private const double Bottom = 22;

        private IReadOnlyList<ChartPoint> points = Array.Empty<ChartPoint>();
        private int hovered = -1;

        public HistoryChart()
        {
            ClipToBounds = true;
            Cursor = Cursors.Cross;
        }

        public event Action<ChartPoint>? PointClicked;

        public string Message { get; set; } = "";

        public IReadOnlyList<ChartPoint> Points
        {
            get => points;
            set
            {
                points = value;
                hovered = -1;
                ToolTip = null;
                InvalidateVisual();
            }
        }

        protected override void OnRender(DrawingContext dc)
        {
            var width = ActualWidth;
            var height = ActualHeight;
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, width, height));
            var foreground = TextElement.GetForeground(this) ?? Brushes.Gray;
            var grid = new Pen(foreground, 0.5) { DashStyle = DashStyles.Dot };
            grid.Freeze();

            if (points.Count == 0)
            {
                dc.DrawText(Text(Message, foreground, 12), new Point(Left, Top));
                return;
            }

            var min = points.Min(p => p.Value);
            var max = points.Max(p => p.Value);
            if (max - min < 1e-12)
            {
                min -= 1;
                max += 1;
            }

            var plotWidth = Math.Max(10, width - Left - Right);
            var plotHeight = Math.Max(10, height - Top - Bottom);
            double X(int i) => points.Count == 1 ? Left + plotWidth / 2 : Left + plotWidth * i / (points.Count - 1);
            double Y(double v) => Top + plotHeight * (1 - (v - min) / (max - min));

            // 目盛り: 最大・最小・（範囲に入っていれば）0。
            foreach (var value in new[] { max, min }.Concat(min < 0 && max > 0 ? new[] { 0.0 } : Array.Empty<double>()))
            {
                var y = Y(value);
                dc.DrawLine(grid, new Point(Left, y), new Point(Left + plotWidth, y));
                var label = Text(Format(value), foreground, 11);
                dc.DrawText(label, new Point(Left - 6 - label.Width, y - label.Height / 2));
            }

            // 横: 最初と最後の番号。
            var first = Text("#" + points[0].Number, foreground, 11);
            var last = Text("#" + points[points.Count - 1].Number, foreground, 11);
            dc.DrawText(first, new Point(Left, Top + plotHeight + 4));
            if (points.Count > 1)
            {
                dc.DrawText(last, new Point(Left + plotWidth - last.Width, Top + plotHeight + 4));
            }

            var line = new Pen(DiagramStyle.Inheritance, 1.6);
            line.Freeze();
            var geometry = new StreamGeometry();
            using (var context = geometry.Open())
            {
                context.BeginFigure(new Point(X(0), Y(points[0].Value)), false, false);
                for (var i = 1; i < points.Count; i++)
                {
                    context.LineTo(new Point(X(i), Y(points[i].Value)), true, false);
                }
            }

            geometry.Freeze();
            dc.DrawGeometry(null, line, geometry);

            // 点が多いときは、変わり目が見えるよう点は小さく。
            var radius = points.Count > 200 ? 1.5 : 3;
            for (var i = 0; i < points.Count; i++)
            {
                dc.DrawEllipse(DiagramStyle.Inheritance, null, new Point(X(i), Y(points[i].Value)), radius, radius);
            }

            if (hovered >= 0 && hovered < points.Count)
            {
                var p = new Point(X(hovered), Y(points[hovered].Value));
                dc.DrawLine(grid, new Point(p.X, Top), new Point(p.X, Top + plotHeight));
                dc.DrawEllipse(DiagramStyle.Execution, new Pen(foreground, 1), p, 5, 5);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (points.Count == 0)
            {
                return;
            }

            var x = e.GetPosition(this).X;
            var plotWidth = Math.Max(10, ActualWidth - Left - Right);
            var index = points.Count == 1 ? 0 : (int)Math.Round((x - Left) / plotWidth * (points.Count - 1));
            index = Math.Max(0, Math.Min(points.Count - 1, index));
            if (index != hovered)
            {
                hovered = index;
                var point = points[index];
                ToolTip = F($"#{point.Number}  {point.Text}\nクリックで履歴の行を選ぶ");
                InvalidateVisual();
            }
        }

        protected override void OnMouseLeave(MouseEventArgs e)
        {
            base.OnMouseLeave(e);
            hovered = -1;
            InvalidateVisual();
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonUp(e);
            if (hovered >= 0 && hovered < points.Count)
            {
                PointClicked?.Invoke(points[hovered]);
            }
        }

        private FormattedText Text(string text, Brush brush, double size) =>
            new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), size, brush,
                VisualTreeHelper.GetDpi(this).PixelsPerDip);

        private static string Format(double value) =>
            Math.Abs(value) >= 1e5 || (Math.Abs(value) < 1e-3 && value != 0) ? value.ToString("G4", CultureInfo.InvariantCulture) : value.ToString("0.###", CultureInfo.InvariantCulture);
    }
}
