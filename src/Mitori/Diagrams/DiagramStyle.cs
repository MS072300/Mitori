using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Mitori.Protocol.Graphs;
using Microsoft.VisualStudio.Shell;
using static Mitori.Localization.Text;

namespace Mitori.Diagrams
{
    /// <summary>
    /// 図の線の色と、凡例。線の種類ごとに色を分けて、白一色より見分けやすくする。
    /// </summary>
    /// <remarks>
    /// 色は、ダークテーマ（背景 #1E1E1E 前後）でもライトテーマ（背景 #FFFFFF）でも読める中間の明るさにしている。
    /// </remarks>
    internal static class DiagramStyle
    {
        public static readonly Brush Inheritance = Frozen(Color.FromRgb(0x4A, 0x90, 0xE2));   // 青
        public static readonly Brush Composition = Frozen(Color.FromRgb(0xE8, 0x91, 0x2D));   // 橙
        public static readonly Brush Aggregation = Frozen(Color.FromRgb(0x3F, 0xB3, 0x6B));   // 緑
        public static readonly Brush Association = Frozen(Color.FromRgb(0x2B, 0xA8, 0xB8));   // 水色
        public static readonly Brush Execution = Frozen(Color.FromRgb(0xFF, 0xC8, 0x1E));     // 黄（デバッガの実行位置。VS のエディタと同じ色合い）
        public static readonly Brush Virtual = Frozen(Color.FromRgb(0xA7, 0x83, 0xE0));       // 紫
        public static readonly Brush Other = Frozen(Color.FromRgb(0x9A, 0x9A, 0x9A));         // 灰

        private static readonly DoubleCollection Dashed = FrozenDashes(4, 3);

        public static Brush BrushOf(EdgeKind kind) => kind switch
        {
            EdgeKind.Inheritance => Inheritance,
            EdgeKind.Composition => Composition,
            EdgeKind.Aggregation => Aggregation,
            EdgeKind.Association => Association,
            EdgeKind.Call => Inheritance,
            EdgeKind.Flow => Inheritance,
            EdgeKind.Include => Aggregation,
            EdgeKind.Override => Virtual,
            _ => Other,
        };

        /// <summary>印の中を塗るか（値で持つ = 黒ひし形、呼び出しの矢印）。</summary>
        public static bool IsFilledMark(EdgeKind kind) => kind is EdgeKind.Composition or EdgeKind.Call or EdgeKind.Override or EdgeKind.Flow or EdgeKind.Include;

        /// <summary>
        /// 印を下側（線の行き先）に付けるか。呼び出しは「呼ぶ側 → 呼ばれる側」の矢印なので行き先に付ける。
        /// クラス図の継承・コンポジション・集約は、UML の書き方どおり上側（親クラス・持ち主）に付ける。
        /// 関連・依存は UML でも矢印なので、指している・使っている先（下）に付ける。
        /// </summary>
        public static bool PointsDown(EdgeKind kind) => kind is EdgeKind.Call or EdgeKind.Override or EdgeKind.Flow or EdgeKind.Include
            or EdgeKind.Association or EdgeKind.Dependency;

        /// <summary>印を、中を塗らない「く」の字の矢印（UML の関連・依存）にするか。</summary>
        public static bool IsOpenArrow(EdgeKind kind) => kind is EdgeKind.Association or EdgeKind.Dependency;

        /// <summary>点線にする線（仮想関数の行き先: 実際に呼ぶかは実行時に決まる。依存: 使うだけで持たない）。null なら実線。</summary>
        public static DoubleCollection? DashOf(EdgeKind kind) => kind is EdgeKind.Override or EdgeKind.Dependency ? Dashed : null;

        /// <summary>図の上に出す凡例。</summary>
        public static FrameworkElement CreateLegend(GraphKind kind)
        {
            var panel = new WrapPanel { Margin = new Thickness(2, 0, 2, 4) };
            string hint;
            if (kind == GraphKind.Flowchart)
            {
                panel.Children.Add(LegendItem(EdgeKind.Flow, L("処理の流れ（上へ戻る線はループ）")));
                panel.Children.Add(DiagramLegends.Shape("rounded", L("始まり・終わり・return")));
                panel.Children.Add(DiagramLegends.Shape("hexagon", L("分岐（if・ループ・switch・try）")));
                panel.Children.Add(DiagramLegends.Shape("box", L("文の並び")));
                panel.Children.Add(DiagramLegends.Shape("rounded", "throw", warning: true));
                hint = L("箱をダブルクリックでコードへ移動");
            }
            else if (kind == GraphKind.IncludeGraph)
            {
                panel.Children.Add(LegendItem(EdgeKind.Include, L("#include（矢印の先が読まれるファイル）")));
                panel.Children.Add(DiagramLegends.Shape("box", L("ファイル")));
                panel.Children.Add(DiagramLegends.Shape("ellipse", L("システムヘッダ（中はたどらない）")));
                panel.Children.Add(DiagramLegends.Shape("box", L("ぐるっと回る依存（フォルダの依存）"), warning: true));
                hint = L("線にマウスを乗せると #include の行、ダブルクリックでそこへ移動");
            }
            else if (kind == GraphKind.StateMachine)
            {
                panel.Children.Add(LegendItem(EdgeKind.Flow, L("遷移（矢印に付いているのは遷移する条件。×n は同じ遷移を書いている箇所の数）")));
                panel.Children.Add(LegendItem(EdgeKind.Dependency, L("候補（enum を返す関数の中に書いてある状態）")));
                panel.Children.Add(DiagramLegends.Shape("rounded", L("状態")));
                panel.Children.Add(DiagramLegends.Shape("box", L("外から遷移させる関数")));
                panel.Children.Add(DiagramLegends.Shape("hexagon", L("戻り値で次の状態を決める関数")));
                panel.Children.Add(DiagramLegends.Shape("rounded", L("気になる所"), warning: true));
                hint = L("線にマウスを乗せると条件と場所、ダブルクリックで遷移している行へ移動。状態をダブルクリックで enum の宣言へ");
            }
            else if (kind == GraphKind.ObjectGraph)
            {
                panel.Children.Add(LegendItem(EdgeKind.Composition, L("unique_ptr（持ち主と一緒に消える）")));
                panel.Children.Add(LegendItem(EdgeKind.Aggregation, L("shared_ptr・ComPtr（共有）")));
                panel.Children.Add(LegendItem(EdgeKind.Association, L("生ポインタ（指しているだけ）")));
                panel.Children.Add(LegendItem(EdgeKind.Dependency, "weak_ptr"));
                panel.Children.Add(DiagramLegends.Shape("box", L("気になる値（解放済み・初期化していないメモリなど）"), warning: true));
                hint = L("線のラベルはメンバ変数の名前。箱にマウスを乗せると、その箱のつながりだけを強調");
            }
            else if (kind == GraphKind.CallGraph)
            {
                panel.Children.Add(LegendItem(EdgeKind.Call, L("呼び出し（矢印の先が呼ばれる関数。×n は呼んでいる箇所の数）")));
                panel.Children.Add(LegendItem(EdgeKind.Override, L("仮想関数の行き先（基底の関数の呼び出しが、実行時に行きうる関数）")));
                hint = L("関数にマウスを乗せると、その関数のつながりだけを強調");
            }
            else
            {
                panel.Children.Add(LegendItem(EdgeKind.Inheritance, L("継承（三角の先が親クラス）")));
                panel.Children.Add(LegendItem(EdgeKind.Composition, L("コンポジション: 値・unique_ptr で持つ（一緒に消える。ひし形の側が持ち主）")));
                panel.Children.Add(LegendItem(EdgeKind.Aggregation, L("集約: shared_ptr・ComPtr で共有して持つ")));
                panel.Children.Add(LegendItem(EdgeKind.Association, L("関連: 生ポインタ・参照で指すだけ")));
                panel.Children.Add(LegendItem(EdgeKind.Dependency, L("依存: 引数・関数の中で使うだけ")));
                panel.Children.Add(LegendItem(EdgeKind.Nesting, L("入れ子: クラスの中で宣言した型（⊕ の側が外側）")));
                hint = L("クラスにマウスを乗せると、そのクラスのつながりだけを強調");
            }

            panel.Children.Add(new TextBlock
            {
                Text = hint,
                Opacity = 0.7,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
            });
            return panel;
        }

        private static FrameworkElement LegendItem(EdgeKind kind, string text)
        {
            var brush = BrushOf(kind);
            var sample = new Canvas { Width = 34, Height = 14, VerticalAlignment = VerticalAlignment.Center };

            if (IsOpenArrow(kind))
            {
                // 線と、右端の「く」の字の矢印。
                sample.Children.Add(new Line { X1 = 0, Y1 = 7, X2 = 33, Y2 = 7, Stroke = brush, StrokeThickness = 2, StrokeDashArray = DashOf(kind) });
                sample.Children.Add(new Polyline
                {
                    Points = new PointCollection { new Point(26, 2), new Point(33, 7), new Point(26, 12) },
                    Stroke = brush,
                    StrokeThickness = 1.5,
                    StrokeLineJoin = PenLineJoin.Round,
                });
                return LegendRow(sample, text, brush);
            }

            Polygon mark;
            if (PointsDown(kind))
            {
                // 線と、右端の矢印。
                sample.Children.Add(new Line { X1 = 0, Y1 = 7, X2 = 26, Y2 = 7, Stroke = brush, StrokeThickness = 2, StrokeDashArray = DashOf(kind) });
                mark = new Polygon { Points = new PointCollection { new Point(34, 7), new Point(24, 2), new Point(24, 12) } };
            }
            else
            {
                // 線と、左端の印。
                sample.Children.Add(new Line { X1 = 10, Y1 = 7, X2 = 34, Y2 = 7, Stroke = brush, StrokeThickness = 2 });
                if (kind == EdgeKind.Nesting)
                {
                    sample.Children.Add(new Ellipse { Width = 12, Height = 12, Stroke = brush, StrokeThickness = 1.5 });
                    sample.Children.Add(new Line { X1 = 6, Y1 = 1, X2 = 6, Y2 = 13, Stroke = brush, StrokeThickness = 1.5 });
                    sample.Children.Add(new Line { X1 = 0, Y1 = 7, X2 = 12, Y2 = 7, Stroke = brush, StrokeThickness = 1.5 });
                    return LegendRow(sample, text, brush);
                }

                mark = kind == EdgeKind.Inheritance
                    ? new Polygon { Points = new PointCollection { new Point(0, 7), new Point(10, 2), new Point(10, 12) } }
                    : new Polygon { Points = new PointCollection { new Point(0, 7), new Point(6, 3), new Point(12, 7), new Point(6, 11) } };
            }

            mark.Stroke = brush;
            mark.StrokeThickness = 1.5;
            if (IsFilledMark(kind))
            {
                mark.Fill = brush;
            }
            else
            {
                mark.SetResourceReference(Shape.FillProperty, VsBrushes.ToolWindowBackgroundKey);
            }

            sample.Children.Add(mark);
            return LegendRow(sample, text, brush);
        }

        private static FrameworkElement LegendRow(Canvas sample, string text, Brush brush)
        {
            var item = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 14, 0) };
            item.Children.Add(sample);
            item.Children.Add(new TextBlock { Text = text, Foreground = brush, Margin = new Thickness(4, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
            return item;
        }

        private static Brush Frozen(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        private static DoubleCollection FrozenDashes(params double[] values)
        {
            var dashes = new DoubleCollection(values);
            dashes.Freeze();
            return dashes;
        }
    }
}
