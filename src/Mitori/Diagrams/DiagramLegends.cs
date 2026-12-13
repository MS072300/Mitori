using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Microsoft.VisualStudio.Shell;
using static Mitori.Localization.Text;

namespace Mitori.Diagrams
{
    /// <summary>
    /// 凡例の「見本」。文字で「六角形 = 分岐」と書く代わりに、図と同じ形・色の小さな絵を並べる。
    /// シーケンス図・N-S チャート・タイミング図の凡例と、グラフの凡例の箱の形に使う。
    /// </summary>
    internal static class DiagramLegends
    {
        private const double SampleWidth = 30;
        private const double SampleHeight = 16;

        /// <summary>箱の形の見本と説明。shape: rounded（角丸）/ box（四角）/ hexagon（六角形）/ ellipse（楕円）。warning なら橙の枠。</summary>
        public static FrameworkElement Shape(string shape, string text, bool warning = false)
        {
            FrameworkElement sample;
            if (shape == "hexagon")
            {
                var hexagon = new Polygon
                {
                    Points = new PointCollection
                    {
                        new Point(5, 0.5), new Point(SampleWidth - 5, 0.5), new Point(SampleWidth - 0.5, SampleHeight / 2),
                        new Point(SampleWidth - 5, SampleHeight - 0.5), new Point(5, SampleHeight - 0.5), new Point(0.5, SampleHeight / 2),
                    },
                    StrokeThickness = 1,
                };
                Stroke(hexagon, warning);
                sample = hexagon;
            }
            else
            {
                var border = new Border
                {
                    Width = SampleWidth,
                    Height = SampleHeight,
                    BorderThickness = new Thickness(warning ? 2 : 1),
                    CornerRadius = new CornerRadius(shape is "rounded" or "ellipse" ? SampleHeight / 2 : 2),
                };
                if (warning)
                {
                    border.BorderBrush = DiagramStyle.Composition;
                }
                else
                {
                    border.SetResourceReference(Border.BorderBrushProperty, VsBrushes.WindowTextKey);
                }

                if (shape == "ellipse")
                {
                    border.Opacity = 0.75;
                }

                sample = border;
            }

            return Item(sample, text);
        }

        /// <summary>シーケンス図の凡例: 矢印・条件付き・ループ・たどっていない・実行中の帯・自分を呼ぶ。</summary>
        public static FrameworkElement Sequence()
        {
            var panel = Panel();
            panel.Children.Add(Item(Arrow(null), L("呼び出し（番号 = 呼ぶ順）")));
            panel.Children.Add(Item(Arrow(DiagramStyle.Composition), L("[条件] if・switch の中")));
            panel.Children.Add(Item(Glyph("↻"), L("ループの中")));
            panel.Children.Add(Item(Glyph("▸"), L("中はたどっていない")));

            var bar = new Canvas { Width = SampleWidth, Height = SampleHeight };
            var line = new Line { X1 = 15, Y1 = 0, X2 = 15, Y2 = SampleHeight, StrokeDashArray = new DoubleCollection { 3, 2 }, StrokeThickness = 1 };
            line.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, VsBrushes.WindowTextKey);
            line.Opacity = 0.6;
            bar.Children.Add(line);
            var rect = new Rectangle { Width = 8, Height = SampleHeight - 2, Fill = new SolidColorBrush(Color.FromArgb(0x60, 0x4A, 0x90, 0xE2)), Stroke = DiagramStyle.Inheritance };
            Canvas.SetLeft(rect, 11);
            Canvas.SetTop(rect, 1);
            bar.Children.Add(rect);
            panel.Children.Add(Item(bar, L("実行している間")));

            var self = new Canvas { Width = SampleWidth, Height = SampleHeight };
            var loop = new Polyline { Points = new PointCollection { new Point(4, 3), new Point(20, 3), new Point(20, 12), new Point(8, 12) }, StrokeThickness = 1.2 };
            loop.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, VsBrushes.WindowTextKey);
            self.Children.Add(loop);
            var head = new Polygon { Points = new PointCollection { new Point(4, 12), new Point(10, 9), new Point(10, 15) } };
            head.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, VsBrushes.WindowTextKey);
            self.Children.Add(head);
            panel.Children.Add(Item(self, L("自分の関数を呼ぶ")));
            return panel;
        }

        /// <summary>N-S チャートの凡例: if・ループ・switch・抜ける・止まっている所。</summary>
        public static FrameworkElement NsChart()
        {
            var panel = Panel();

            var branch = Box();
            branch.Children.Add(Line(0, 0, 15, 10));
            branch.Children.Add(Line(15, 10, 30, 0));
            branch.Children.Add(Line(0, 10, 30, 10));
            branch.Children.Add(Line(15, 10, 15, 18));
            panel.Children.Add(Item(branch, L("if（左 = はい、右 = いいえ）")));

            var loop = Box();
            loop.Children.Add(Line(0, 6, 30, 6));
            loop.Children.Add(Line(6, 6, 6, 18));
            panel.Children.Add(Item(loop, L("ループ（帯の右を繰り返す）")));

            var cases = Box();
            cases.Children.Add(Line(0, 0, 30, 9));
            cases.Children.Add(Line(0, 9, 30, 9));
            cases.Children.Add(Line(10, 9, 10, 18));
            cases.Children.Add(Line(20, 9, 20, 18));
            panel.Children.Add(Item(cases, L("switch（case ごとの列）")));

            panel.Children.Add(Item(new TextBlock { Text = "⏎", Foreground = DiagramStyle.Composition, FontWeight = FontWeights.Bold, Width = SampleWidth, TextAlignment = TextAlignment.Center }, L("return・break など（ここで抜ける）")));
            panel.Children.Add(Item(new Border { Width = SampleWidth, Height = SampleHeight, Background = new SolidColorBrush(Color.FromArgb(0x55, 0xFF, 0xC8, 0x1E)), BorderBrush = Brushes.Gray, BorderThickness = new Thickness(1) }, L("デバッガで止まっている所")));
            return panel;
        }

        /// <summary>タイミング図の凡例: bool・数・それ以外の値。</summary>
        public static FrameworkElement Timing()
        {
            var panel = Panel();

            var signal = new Canvas { Width = SampleWidth, Height = SampleHeight };
            signal.Children.Add(new Polyline { Points = new PointCollection { new Point(0, 13), new Point(10, 13), new Point(10, 3), new Point(21, 3), new Point(21, 13), new Point(30, 13) }, Stroke = DiagramStyle.Inheritance, StrokeThickness = 1.6 });
            panel.Children.Add(Item(signal, L("bool（上 = true）")));

            var number = new Canvas { Width = SampleWidth, Height = SampleHeight };
            number.Children.Add(new Polyline { Points = new PointCollection { new Point(0, 4), new Point(9, 4), new Point(9, 9), new Point(20, 9), new Point(20, 14), new Point(30, 14) }, Stroke = DiagramStyle.Inheritance, StrokeThickness = 1.6 });
            panel.Children.Add(Item(number, L("数（段の中の高さ）")));

            var band = new Canvas { Width = SampleWidth, Height = SampleHeight };
            band.Children.Add(new Polygon
            {
                Points = new PointCollection { new Point(3, 8), new Point(7, 2), new Point(26, 2), new Point(30, 8), new Point(26, 14), new Point(7, 14) },
                Stroke = DiagramStyle.Inheritance,
                Fill = new SolidColorBrush(Color.FromArgb(0x30, 0x4A, 0x90, 0xE2)),
                StrokeThickness = 1,
            });
            panel.Children.Add(Item(band, L("enum・文字列（帯の中が値）")));
            return panel;
        }

        private static WrapPanel Panel() => new WrapPanel { Margin = new Thickness(2, 0, 2, 2) };

        private static FrameworkElement Item(FrameworkElement sample, string text)
        {
            sample.VerticalAlignment = VerticalAlignment.Center;
            var item = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 1, 14, 1) };
            item.Children.Add(sample);
            item.Children.Add(new TextBlock { Text = text, Margin = new Thickness(4, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
            return item;
        }

        private static void Stroke(Shape shape, bool warning)
        {
            if (warning)
            {
                shape.Stroke = DiagramStyle.Composition;
                shape.StrokeThickness = 2;
            }
            else
            {
                shape.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, VsBrushes.WindowTextKey);
            }
        }

        private static Canvas Arrow(Brush? brush)
        {
            var canvas = new Canvas { Width = SampleWidth, Height = SampleHeight };
            var line = new Line { X1 = 0, Y1 = 8, X2 = 24, Y2 = 8, StrokeThickness = 1.2 };
            var head = new Polygon { Points = new PointCollection { new Point(30, 8), new Point(23, 4), new Point(23, 12) } };
            if (brush is null)
            {
                line.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, VsBrushes.WindowTextKey);
                head.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, VsBrushes.WindowTextKey);
            }
            else
            {
                line.Stroke = brush;
                head.Fill = brush;
            }

            canvas.Children.Add(line);
            canvas.Children.Add(head);
            return canvas;
        }

        private static TextBlock Glyph(string text) => new TextBlock { Text = text, FontSize = 15, FontWeight = FontWeights.Bold, Width = SampleWidth, TextAlignment = TextAlignment.Center };

        /// <summary>N-S チャートの見本の外枠（30 × 18）。</summary>
        private static Canvas Box()
        {
            var canvas = new Canvas { Width = SampleWidth, Height = 18 };
            var frame = new Rectangle { Width = SampleWidth, Height = 18, StrokeThickness = 1 };
            frame.Stroke = Brushes.Gray;
            canvas.Children.Add(frame);
            return canvas;
        }

        private static Line Line(double x1, double y1, double x2, double y2) =>
            new Line { X1 = x1, Y1 = y1, X2 = x2, Y2 = y2, Stroke = Brushes.Gray, StrokeThickness = 1 };
    }
}
