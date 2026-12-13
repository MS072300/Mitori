using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Mitori.Protocol.Classes;
using static Mitori.Localization.Text;

namespace Mitori.Diagrams
{
    /// <summary>
    /// メモリ配置を、先頭から末尾までの 1 本の帯で描く。幅はバイト数に比例する。
    /// どこに隙間（パディング）があり、全体の何割を占めるかを、表より先に目で掴めるようにする。
    /// </summary>
    internal static class LayoutStrip
    {
        private static readonly Brush[] FieldBrushes =
        {
            Frozen(Color.FromArgb(0xB0, 0x4A, 0x90, 0xE2)),   // 青
            Frozen(Color.FromArgb(0xB0, 0x2E, 0xA6, 0xA6)),   // 青緑
        };

        private static readonly Brush HiddenBrush = Frozen(Color.FromArgb(0xB0, 0x9A, 0x6F, 0xD6));   // 紫
        private static readonly Brush PaddingBrush = CreateHatch(Color.FromArgb(0xD0, 0xE8, 0x91, 0x2D));  // 橙の斜線
        private static readonly Brush TextBrush = Frozen(Colors.White);

        /// <param name="onClick">帯の 1 区画をクリックしたとき（その行を一覧で選ぶのに使う）。</param>
        public static FrameworkElement Create(IReadOnlyList<LayoutEntry> entries, long size, Action<LayoutEntry> onClick)
        {
            var grid = new Grid { Height = 24, Margin = new Thickness(0, 4, 0, 4), SnapsToDevicePixels = true };
            if (size <= 0)
            {
                return grid;
            }

            var fieldIndex = 0;
            foreach (var (entry, start, length) in Segments(entries))
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(length, GridUnitType.Star) });

                Brush background;
                if (entry.Kind == LayoutEntryKind.Padding)
                {
                    background = PaddingBrush;
                }
                else if (entry.Kind is LayoutEntryKind.VfPtr or LayoutEntryKind.VbPtr)
                {
                    background = HiddenBrush;
                }
                else
                {
                    // 隣どうしのメンバを見分けられるよう、2 色を交互に使う。
                    background = FieldBrushes[fieldIndex++ % FieldBrushes.Length];
                }

                var cell = new Border
                {
                    Background = background,
                    BorderThickness = new Thickness(0, 0, 1, 0),
                    Cursor = Cursors.Hand,
                    ToolTip = F($"{start}〜{start + length - 1} バイト目: {entry.Name}（{entry.TypeName}、{length} バイト）"),
                    Child = new TextBlock
                    {
                        Text = entry.Kind == LayoutEntryKind.Padding ? "" : entry.Name,
                        Foreground = TextBrush,
                        FontSize = 10,
                        Margin = new Thickness(3, 0, 2, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                    },
                };
                cell.SetResourceReference(Border.BorderBrushProperty, Microsoft.VisualStudio.Shell.VsBrushes.ToolWindowBackgroundKey);
                cell.MouseLeftButtonUp += (_, _) => onClick(entry);
                Grid.SetColumn(cell, grid.ColumnDefinitions.Count - 1);
                grid.Children.Add(cell);
            }

            return grid;
        }

        /// <summary>
        /// 帯の区画。中身を持つ行（基底クラス・名前のない union）は描かず、その中身を描く。
        /// union の中のように同じ場所に重なっているものは、最初の 1 つだけ描く。
        /// </summary>
        private static IEnumerable<(LayoutEntry Entry, long Start, long Length)> Segments(IReadOnlyList<LayoutEntry> entries)
        {
            long end = 0;
            foreach (var entry in entries.Where(e => !e.IsContainer && e.Size > 0).OrderBy(e => e.Offset))
            {
                var start = Math.Max(entry.Offset, end);
                var stop = entry.Offset + entry.Size;
                if (stop <= start)
                {
                    continue;
                }

                yield return (entry, start, stop - start);
                end = stop;
            }
        }

        private static Brush CreateHatch(Color color)
        {
            // 斜線の模様。「何も入っていない場所」だと一目で分かるようにする。
            var drawing = new GeometryDrawing(
                null,
                new Pen(new SolidColorBrush(color), 2),
                new LineGeometry(new Point(0, 8), new Point(8, 0)));
            var brush = new DrawingBrush(drawing)
            {
                TileMode = TileMode.Tile,
                Viewport = new Rect(0, 0, 8, 8),
                ViewportUnits = BrushMappingMode.Absolute,
                Viewbox = new Rect(0, 0, 8, 8),
                ViewboxUnits = BrushMappingMode.Absolute,
            };
            brush.Freeze();
            return brush;
        }

        private static Brush Frozen(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }
    }
}
