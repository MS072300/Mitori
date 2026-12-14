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
    /// <summary>タイミング図の 1 段（式 1 つ）。点は記録した順。Value が null の点は文字（enum・文字列など）。</summary>
    internal sealed class TimingLane
    {
        public TimingLane(string name)
        {
            Name = name;
        }

        public string Name { get; }
        public List<TimingPoint> Points { get; } = new List<TimingPoint>();

        /// <summary>全部の点が true / false。</summary>
        public bool IsBoolean => Points.Count > 0 && Points.All(p => p.Text is "true" or "false");

        /// <summary>全部の点が数（bool を除く）。</summary>
        public bool IsNumber => Points.Count > 0 && !IsBoolean && Points.All(p => p.Value is not null);
    }

    internal sealed class TimingPoint
    {
        public TimingPoint(int number, string text, double? value, object tag)
        {
            Number = number;
            Text = text;
            Value = value;
            Tag = tag;
        }

        /// <summary>履歴の行の番号（#）。横の位置になる。</summary>
        public int Number { get; }
        public string Text { get; }
        public double? Value { get; }
        public object Tag { get; }
    }

    /// <summary>
    /// タイミング図。横に記録の番号（時間の順）、縦に式ごとの段を並べ、値がいつ変わったかを同じ横軸でそろえて見る。
    /// 値は次に記録されるまで同じとみなす（監視リストは変わったときだけ記録するため）。
    /// bool = 高い・低いの線、数 = 段の中の階段状の線、それ以外（enum・文字列）= 値の名前を書いた帯（変わり目が × の形）。
    /// 点にマウスを乗せると値、クリックで履歴のその行を選ぶ。
    /// </summary>
    internal sealed class TimingChart : FrameworkElement
    {
        private const double Left = 150;
        private const double Right = 16;
        private const double Top = 8;
        private const double LaneHeight = 34;
        private const double AxisHeight = 22;

        private IReadOnlyList<TimingLane> lanes = Array.Empty<TimingLane>();
        private int first;
        private int last;
        private (int Lane, int Point) hovered = (-1, -1);

        public TimingChart()
        {
            ClipToBounds = true;
            Cursor = Cursors.Cross;
        }

        public event Action<TimingPoint>? PointClicked;

        public string Message { get; set; } = "";

        public IReadOnlyList<TimingLane> Lanes
        {
            get => lanes;
            set
            {
                lanes = value;
                var numbers = lanes.SelectMany(l => l.Points).Select(p => p.Number).ToList();
                first = numbers.Count == 0 ? 0 : numbers.Min();
                last = numbers.Count == 0 ? 0 : numbers.Max();
                hovered = (-1, -1);
                ToolTip = null;
                Height = Top + Math.Max(1, lanes.Count) * LaneHeight + AxisHeight;
                InvalidateVisual();
            }
        }

        private double PlotWidth => Math.Max(20, ActualWidth - Left - Right);

        /// <summary>番号 → 横の位置。最後の点の後ろにも少し幅を取り、最後の値が見えるようにする。</summary>
        private double X(double number) => Left + PlotWidth * (number - first) / Math.Max(1, last - first + 1);

        protected override void OnRender(DrawingContext dc)
        {
            var foreground = TextElement.GetForeground(this) ?? Brushes.Gray;
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));
            if (lanes.Count == 0)
            {
                dc.DrawText(Text(Message, foreground, 12), new Point(8, Top));
                return;
            }

            var grid = new Pen(foreground, 0.5) { DashStyle = DashStyles.Dot };
            grid.Freeze();
            var signal = new Pen(DiagramStyle.Inheritance, 1.6);
            signal.Freeze();
            var bandFill = new SolidColorBrush(Color.FromArgb(0x30, 0x4A, 0x90, 0xE2));
            bandFill.Freeze();

            for (var laneIndex = 0; laneIndex < lanes.Count; laneIndex++)
            {
                var lane = lanes[laneIndex];
                var top = Top + laneIndex * LaneHeight;
                var high = top + 6;
                var low = top + LaneHeight - 8;
                dc.DrawLine(grid, new Point(0, top + LaneHeight - 1), new Point(ActualWidth, top + LaneHeight - 1));

                var name = Text(Shorten(lane.Name, 22), foreground, 11);
                dc.DrawText(name, new Point(6, top + (LaneHeight - name.Height) / 2));

                if (lane.Points.Count == 0)
                {
                    continue;
                }

                var points = lane.Points;
                double EndOf(int i) => X(i + 1 < points.Count ? points[i + 1].Number : last + 1);

                if (lane.IsBoolean)
                {
                    var geometry = new StreamGeometry();
                    using (var context = geometry.Open())
                    {
                        double Y(TimingPoint p) => p.Text == "true" ? high : low;
                        context.BeginFigure(new Point(X(points[0].Number), Y(points[0])), false, false);
                        for (var i = 0; i < points.Count; i++)
                        {
                            context.LineTo(new Point(X(points[i].Number), Y(points[i])), true, false);
                            context.LineTo(new Point(EndOf(i), Y(points[i])), true, false);
                        }
                    }

                    geometry.Freeze();
                    dc.DrawGeometry(null, signal, geometry);
                }
                else if (lane.IsNumber)
                {
                    var min = points.Min(p => p.Value!.Value);
                    var max = points.Max(p => p.Value!.Value);
                    if (max - min < 1e-12)
                    {
                        min -= 1;
                        max += 1;
                    }

                    double Y(TimingPoint p) => low - (low - high) * (p.Value!.Value - min) / (max - min);
                    var geometry = new StreamGeometry();
                    using (var context = geometry.Open())
                    {
                        context.BeginFigure(new Point(X(points[0].Number), Y(points[0])), false, false);
                        for (var i = 0; i < points.Count; i++)
                        {
                            context.LineTo(new Point(X(points[i].Number), Y(points[i])), true, false);
                            context.LineTo(new Point(EndOf(i), Y(points[i])), true, false);
                        }
                    }

                    geometry.Freeze();
                    dc.DrawGeometry(null, signal, geometry);
                    var range = Text(F($"{Format(min)}〜{Format(max)}"), foreground, 9);
                    dc.PushOpacity(0.6);
                    dc.DrawText(range, new Point(Left - range.Width - 4, low - range.Height + 4));
                    dc.Pop();
                }
                else
                {
                    // 値の帯。変わり目は × の形（タイミング図の書き方）。同じ値が続くところは 1 本の帯。
                    for (var i = 0; i < points.Count; i++)
                    {
                        if (i > 0 && points[i].Text == points[i - 1].Text)
                        {
                            continue;
                        }

                        var end = i;
                        while (end + 1 < points.Count && points[end + 1].Text == points[i].Text)
                        {
                            end++;
                        }

                        var x1 = X(points[i].Number);
                        var x2 = EndOf(end);
                        var slant = Math.Min(4, (x2 - x1) / 3);
                        var middle = (high + low) / 2;
                        var band = new StreamGeometry();
                        using (var context = band.Open())
                        {
                            context.BeginFigure(new Point(x1, middle), true, true);
                            context.LineTo(new Point(x1 + slant, high), true, false);
                            context.LineTo(new Point(x2 - slant, high), true, false);
                            context.LineTo(new Point(x2, middle), true, false);
                            context.LineTo(new Point(x2 - slant, low), true, false);
                            context.LineTo(new Point(x1 + slant, low), true, false);
                        }

                        band.Freeze();
                        dc.DrawGeometry(bandFill, signal, band);
                        var label = Text(points[i].Text, foreground, 10);
                        if (label.Width < x2 - x1 - 2 * slant - 2)
                        {
                            dc.DrawText(label, new Point((x1 + x2 - label.Width) / 2, middle - label.Height / 2));
                        }
                    }
                }

                // 記録した点（変わり目）。
                foreach (var point in points)
                {
                    dc.DrawEllipse(DiagramStyle.Inheritance, null, new Point(X(point.Number), low + 4), 1.6, 1.6);
                }
            }

            // 横軸: 最初と最後の番号。
            var axisTop = Top + lanes.Count * LaneHeight + 4;
            var firstLabel = Text("#" + first, foreground, 11);
            var lastLabel = Text("#" + last, foreground, 11);
            dc.DrawText(firstLabel, new Point(Left, axisTop));
            if (last != first)
            {
                dc.DrawText(lastLabel, new Point(X(last) - lastLabel.Width / 2, axisTop));
            }

            if (hovered.Lane >= 0)
            {
                var point = lanes[hovered.Lane].Points[hovered.Point];
                var x = X(point.Number);
                dc.DrawLine(new Pen(DiagramStyle.Execution, 1.2), new Point(x, Top), new Point(x, axisTop));
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            var position = e.GetPosition(this);
            var laneIndex = (int)((position.Y - Top) / LaneHeight);
            var found = (-1, -1);
            if (laneIndex >= 0 && laneIndex < lanes.Count && position.X >= Left)
            {
                // その時点で効いている点（横の位置より前で、いちばん後ろの点）。
                var points = lanes[laneIndex].Points;
                for (var i = points.Count - 1; i >= 0; i--)
                {
                    if (X(points[i].Number) <= position.X + 2)
                    {
                        found = (laneIndex, i);
                        break;
                    }
                }
            }

            if (found != hovered)
            {
                hovered = found;
                ToolTip = found.Item1 < 0 ? null : Describe(lanes[found.Item1], found.Item2);
                InvalidateVisual();
            }
        }

        protected override void OnMouseLeave(MouseEventArgs e)
        {
            base.OnMouseLeave(e);
            hovered = (-1, -1);
            InvalidateVisual();
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonUp(e);
            if (hovered.Lane >= 0)
            {
                PointClicked?.Invoke(lanes[hovered.Lane].Points[hovered.Point]);
            }
        }

        private static string Describe(TimingLane lane, int index)
        {
            var point = lane.Points[index];
            var until = index + 1 < lane.Points.Count ? F($"#{lane.Points[index + 1].Number} の前まで") : L("最後まで");
            return F($"{lane.Name} = {point.Text}\n#{point.Number} から {until}\nクリックで履歴の行を選ぶ");
        }

        private static string Shorten(string text, int max) => text.Length <= max ? text : text.Substring(0, max - 1) + "…";

        private FormattedText Text(string text, Brush brush, double size) =>
            new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), size, brush,
                VisualTreeHelper.GetDpi(this).PixelsPerDip);

        private static string Format(double value) =>
            Math.Abs(value) >= 1e5 || (Math.Abs(value) < 1e-3 && value != 0) ? value.ToString("G3", CultureInfo.InvariantCulture) : value.ToString("0.##", CultureInfo.InvariantCulture);
    }
}
