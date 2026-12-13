using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Mitori.Protocol;
using Mitori.Protocol.Graphs;
using static Mitori.Localization.Text;

namespace Mitori.Diagrams
{
    /// <summary>
    /// N-S チャート（構造化チャート）を、WPF の箱の入れ子で組み立てる。
    /// 処理 = 四角、if = 上に逆三角（左 はい・右 いいえ）、ループ = 左の縦の帯に中身、後判定ループ = 帯の下に条件、
    /// switch = 斜めの線と case ごとの列、出口（return・break など）= 橙の文字。
    /// 箱にマウスを乗せると元の文、ダブルクリックでその行へ移動する。
    /// </summary>
    internal sealed class NsChartView : ContentControl
    {
        private const double Band = 22;
        private const double MinColumn = 90;
        private const double CharWidth = 7.2;

        private Brush line = Brushes.Gray;
        private readonly List<(NsBlock Block, Border Element)> elements = new List<(NsBlock, Border)>();
        private Border? highlighted;

        public NsChartView()
        {
            Padding = new Thickness(12);
        }

        public event Action<SourceLocation>? NavigateRequested;

        public string Title { get; private set; } = "";

        public bool HasChart => Content is not null;

        public void Show(string title, IReadOnlyList<NsBlock> blocks)
        {
            Title = title;
            line = TextElement.GetForeground(this) ?? Brushes.Gray;
            elements.Clear();
            highlighted = null;

            var width = Math.Max(360, Math.Min(2400, WidthOf(blocks)));
            var root = new StackPanel { Width = width, HorizontalAlignment = HorizontalAlignment.Left };
            root.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) });
            var frame = new Border { BorderBrush = line, BorderThickness = new Thickness(1, 1, 1, 0) };
            frame.Child = Sequence(blocks, nested: false);
            root.Children.Add(frame);
            Content = root;
        }

        public void Clear()
        {
            Content = null;
            elements.Clear();
            highlighted = null;
        }

        /// <summary>デバッガで止まった行を含む、いちばん内側の箱に黄色の枠を付ける。null なら外す。</summary>
        public void ShowExecution(int? line)
        {
            if (highlighted is not null)
            {
                highlighted.Background = Brushes.Transparent;
                highlighted = null;
            }

            if (line is not { } at)
            {
                return;
            }

            var target = elements
                .Where(e => e.Block.FirstLine <= at && at <= e.Block.LastLine)
                .OrderBy(e => e.Block.LastLine - e.Block.FirstLine)
                .Select(e => e.Element)
                .FirstOrDefault();
            if (target is not null)
            {
                target.Background = new SolidColorBrush(Color.FromArgb(0x55, 0xFF, 0xC8, 0x1E));
                highlighted = target;
                target.BringIntoView();
            }
        }

        // ---- 幅の見積もり（列の比を決めるため） ----

        private static double WidthOf(IReadOnlyList<NsBlock> blocks) => blocks.Count == 0 ? MinColumn : blocks.Max(WidthOf);

        private static double WidthOf(NsBlock block)
        {
            switch (block.Kind)
            {
                case "if":
                case "switch":
                    var columns = block.Branches.Sum(b => WidthOf(b.Blocks));
                    return Math.Max(columns, TextWidth(block.Text) + 40);
                case "loop":
                case "doloop":
                    return Math.Max(Band + WidthOf(block.Body), TextWidth(block.Text) + 16);
                case "try":
                    return Math.Max(Band + WidthOf(block.Body), block.Branches.Select(b => Band + WidthOf(b.Blocks)).DefaultIfEmpty(0).Max());
                default:
                    return Math.Max(MinColumn, Math.Min(520, block.Text.Split('\n').Max(l => TextWidth(l)) + 16));
            }
        }

        private static double TextWidth(string text) => text.Sum(c => c > 0xFF ? CharWidth * 1.8 : CharWidth);

        // ---- 箱 ----

        /// <summary>
        /// 箱を縦に並べる。nested（列・ループの中）なら、最後の箱の下線を消す（外側の箱の下線と重なって太く見えるため）。
        /// </summary>
        private UIElement Sequence(IReadOnlyList<NsBlock> blocks, bool nested = true)
        {
            var panel = new StackPanel();
            if (blocks.Count == 0)
            {
                // 何もしない枝（else が無い if など）。N-S チャートでは空の箱にする。
                panel.Children.Add(new Border
                {
                    BorderBrush = line,
                    BorderThickness = new Thickness(0, 0, 0, nested ? 0 : 1),
                    MinHeight = 24,
                    Child = new TextBlock { Text = L("（なし）"), Opacity = 0.4, Margin = new Thickness(6, 3, 6, 3), HorizontalAlignment = HorizontalAlignment.Center },
                });
                return panel;
            }

            foreach (var block in blocks)
            {
                panel.Children.Add(Block(block));
            }

            if (nested && panel.Children[panel.Children.Count - 1] is Border last)
            {
                last.BorderThickness = new Thickness(0);
            }

            return panel;
        }

        private Border Block(NsBlock block)
        {
            var border = new Border { BorderBrush = line, BorderThickness = new Thickness(0, 0, 0, 1), Background = Brushes.Transparent };
            border.Child = block.Kind switch
            {
                "if" => If(block),
                "switch" => Switch(block),
                "loop" => Loop(block, testFirst: true),
                "doloop" => Loop(block, testFirst: false),
                "try" => Try(block),
                _ => Statement(block),
            };

            var tip = block.FullText.Length > 0 ? block.FullText : block.Text;
            if (block.Location is { } at)
            {
                tip += F($"\n{System.IO.Path.GetFileName(at.FilePath)}:{at.Line}　ダブルクリックでこの行へ");
            }

            border.ToolTip = tip;
            border.MouseLeftButtonDown += (sender, e) =>
            {
                // 入れ子の箱では内側の箱が先に受け取る。Handled にして外側の箱へは届かせない。
                if (e.ClickCount == 2 && block.Location is { } location)
                {
                    NavigateRequested?.Invoke(location);
                    e.Handled = true;
                }
            };
            elements.Add((block, border));
            return border;
        }

        private UIElement Statement(NsBlock block)
        {
            var exit = block.Kind == "exit";
            var text = new TextBlock
            {
                Text = (exit ? "⏎ " : "") + block.Text,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(6, 4, 6, 4),
                FontFamily = new FontFamily("Consolas, MS Gothic"),
            };
            if (exit)
            {
                text.Foreground = DiagramStyle.Composition;
            }

            return text;
        }

        private UIElement If(NsBlock block)
        {
            var grid = new Grid();
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var yes = WidthOf(block.Branches.ElementAtOrDefault(0)?.Blocks ?? new List<NsBlock>());
            var no = WidthOf(block.Branches.ElementAtOrDefault(1)?.Blocks ?? new List<NsBlock>());
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(yes, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(no, GridUnitType.Star) });

            // 上: 逆三角（左上 → 分かれ目 → 右上）と条件、左下に「はい」、右下に「いいえ」。
            var split = yes / (yes + no);
            var header = new Grid { MinHeight = 46 };
            header.Children.Add(new Diagonal(line, new Point(0, 0), new Point(split, 1), new Point(1, 0)));
            header.Children.Add(new TextBlock
            {
                Text = block.Text,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(24, 3, 24, 18),
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
                FontFamily = new FontFamily("Consolas, MS Gothic"),
            });
            header.Children.Add(new TextBlock { Text = block.Branches.ElementAtOrDefault(0)?.Label ?? L("はい"), VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(6, 0, 0, 2), Opacity = 0.8 });
            header.Children.Add(new TextBlock { Text = block.Branches.ElementAtOrDefault(1)?.Label ?? L("いいえ"), VerticalAlignment = VerticalAlignment.Bottom, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 6, 2), Opacity = 0.8 });
            var headerBorder = new Border { BorderBrush = line, BorderThickness = new Thickness(0, 0, 0, 1), Child = header };
            Grid.SetColumnSpan(headerBorder, 2);
            grid.Children.Add(headerBorder);

            for (var i = 0; i < 2; i++)
            {
                var branch = block.Branches.ElementAtOrDefault(i)?.Blocks ?? new List<NsBlock>();
                var cell = new Border { BorderBrush = line, BorderThickness = new Thickness(0, 0, i == 0 ? 1 : 0, 0), Child = Sequence(branch) };
                Grid.SetRow(cell, 1);
                Grid.SetColumn(cell, i);
                grid.Children.Add(cell);
            }

            // 最後の箱の下線は外側の箱の下線と重なるので、列の中身の最後の線は見た目上 1 本になる。
            return grid;
        }

        private UIElement Switch(NsBlock block)
        {
            var grid = new Grid();
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var count = Math.Max(1, block.Branches.Count);
            foreach (var branch in block.Branches)
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(WidthOf(branch.Blocks), GridUnitType.Star) });
            }

            if (block.Branches.Count == 0)
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition());
            }

            var header = new Grid { MinHeight = 40 };
            header.Children.Add(new Diagonal(line, new Point(0, 0), new Point(1, 1)));
            header.Children.Add(new TextBlock
            {
                Text = block.Text,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(6, 3, 8, 14),
                FontFamily = new FontFamily("Consolas, MS Gothic"),
            });
            var headerBorder = new Border { BorderBrush = line, BorderThickness = new Thickness(0, 0, 0, 1), Child = header };
            Grid.SetColumnSpan(headerBorder, count);
            grid.Children.Add(headerBorder);

            for (var i = 0; i < block.Branches.Count; i++)
            {
                var last = i == block.Branches.Count - 1;
                var label = new Border
                {
                    BorderBrush = line,
                    BorderThickness = new Thickness(0, 0, last ? 0 : 1, 1),
                    Child = new TextBlock { Text = block.Branches[i].Label, Margin = new Thickness(4, 2, 4, 2), TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Center, FontFamily = new FontFamily("Consolas, MS Gothic") },
                };
                Grid.SetRow(label, 1);
                Grid.SetColumn(label, i);
                grid.Children.Add(label);

                var cell = new Border { BorderBrush = line, BorderThickness = new Thickness(0, 0, last ? 0 : 1, 0), Child = Sequence(block.Branches[i].Blocks) };
                Grid.SetRow(cell, 2);
                Grid.SetColumn(cell, i);
                grid.Children.Add(cell);
            }

            return grid;
        }

        /// <summary>ループ。前判定は上に条件、後判定（do-while）は下に条件。左の帯は「ここをくり返す」の印。</summary>
        private UIElement Loop(NsBlock block, bool testFirst)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Band) });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var header = new TextBlock
            {
                Text = "↻ " + block.Text,
                Margin = new Thickness(6, 4, 6, 4),
                TextWrapping = TextWrapping.Wrap,
                FontFamily = new FontFamily("Consolas, MS Gothic"),
            };
            Grid.SetColumnSpan(header, 2);
            Grid.SetRow(header, testFirst ? 0 : 1);
            grid.Children.Add(header);

            var body = new Border
            {
                BorderBrush = line,
                BorderThickness = testFirst ? new Thickness(1, 1, 0, 0) : new Thickness(1, 0, 0, 1),
                Child = Sequence(block.Body),
            };
            Grid.SetColumn(body, 1);
            Grid.SetRow(body, testFirst ? 1 : 0);
            grid.Children.Add(body);
            return grid;
        }

        /// <summary>try と catch。どちらもループと同じ形（帯 + 中身）を縦に並べる。</summary>
        private UIElement Try(NsBlock block)
        {
            var panel = new StackPanel();
            panel.Children.Add(Banded("try", block.Body, lastLine: block.Branches.Count > 0));
            for (var i = 0; i < block.Branches.Count; i++)
            {
                panel.Children.Add(Banded(block.Branches[i].Label, block.Branches[i].Blocks, lastLine: i < block.Branches.Count - 1));
            }

            return panel;
        }

        /// <summary>
        /// 枠いっぱいに引く折れ線（if の逆三角・switch の斜線）。点は 0〜1 の割合。
        /// 自分の大きさを求めない（Path の Stretch だと図形の元の大きさで見出しが縦に伸びるため）。
        /// </summary>
        private sealed class Diagonal : FrameworkElement
        {
            private readonly Pen pen;
            private readonly Point[] points;

            public Diagonal(Brush brush, params Point[] points)
            {
                pen = new Pen(brush, 1);
                pen.Freeze();
                this.points = points;
                IsHitTestVisible = false;
            }

            protected override Size MeasureOverride(Size availableSize) => new Size(0, 0);

            protected override void OnRender(DrawingContext dc)
            {
                for (var i = 1; i < points.Length; i++)
                {
                    dc.DrawLine(pen,
                        new Point(points[i - 1].X * ActualWidth, points[i - 1].Y * ActualHeight),
                        new Point(points[i].X * ActualWidth, points[i].Y * ActualHeight));
                }
            }
        }

        private UIElement Banded(string label, IReadOnlyList<NsBlock> blocks, bool lastLine)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Band) });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var header = new TextBlock { Text = label, Margin = new Thickness(6, 4, 6, 4), FontFamily = new FontFamily("Consolas, MS Gothic") };
            Grid.SetColumnSpan(header, 2);
            grid.Children.Add(header);
            var body = new Border { BorderBrush = line, BorderThickness = new Thickness(1, 1, 0, 0), Child = Sequence(blocks) };
            Grid.SetRow(body, 1);
            Grid.SetColumn(body, 1);
            grid.Children.Add(body);
            return lastLine ? new Border { BorderBrush = line, BorderThickness = new Thickness(0, 0, 0, 1), Child = grid } : grid;
        }
    }
}
