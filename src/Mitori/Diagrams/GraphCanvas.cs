using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Mitori.Protocol;
using Mitori.Protocol.Graphs;
using Microsoft.VisualStudio.Shell;
using MsCurves = Microsoft.Msagl.Core.Geometry.Curves;
using MsGeometry = Microsoft.Msagl.Core.Geometry;
using MsLayout = Microsoft.Msagl.Core.Layout;
using static Mitori.Localization.Text;

namespace Mitori.Diagrams
{
    /// <summary>
    /// Graph（Mitori.Protocol の図のデータ）を描く。配置の計算は MSAGL、描画は WPF。
    /// </summary>
    /// <remarks>
    /// 流れ: ノードの見た目を WPF で作る → 大きさを測る → MSAGL に大きさとつながりを渡して配置させる → その位置に置き、線を引く。
    /// 線は、同じクラスから下へ伸びる同じ種類の線を「木の形」にまとめる（UML でよく使う、幹から枝分かれする描き方）。
    /// 操作: Ctrl + ホイールで拡大縮小、空いているところをドラッグで移動、ダブルクリックでコードへ移動、
    /// クラスにマウスを乗せると、そのクラスのつながりだけを強調。
    /// クラス図と呼び出しグラフで共通。違いは印の付け方（DiagramStyle.PointsDown）と、ノードの中身（区切りの有無）だけ。
    /// </remarks>
    internal sealed class GraphCanvas : UserControl
    {
        private const double PageMargin = 20;

        /// <summary>メンバの行の最大文字数。超えた分は「…」にする。</summary>
        private const int MaxLineLength = 60;

        /// <summary>画面上の線の太さ（ピクセル）。拡大率に関係なく、この太さに見えるようにする。</summary>
        private const double LineThickness = 2.0;

        /// <summary>枠の見出しの高さ。MSAGL に、枠の上側をこの分だけ空けてもらう。</summary>
        private const double FrameTitleHeight = 26;

        private readonly ScrollViewer scroll;
        private readonly Canvas canvas;
        private readonly ScaleTransform scale = new ScaleTransform(1, 1);

        // 凡例は図の種類（クラス図・呼び出しグラフ）で変わるので、描くたびに差し替える。
        private readonly ContentControl legendHost = new ContentControl();

        // 強調表示のために、描いたものを覚えておく。
        private readonly Dictionary<string, FrameworkElement> nodeVisuals = new Dictionary<string, FrameworkElement>();
        private readonly List<EdgeVisual> edgeVisuals = new List<EdgeVisual>();
        private readonly List<MarkVisual> markVisuals = new List<MarkVisual>();
        private string? hoveredId;

        // マウスを乗せている線（そのときは、その線と両端のノードだけを目立たせる）。
        private EdgeVisual? hoveredEdge;

        // クリックで選んだノードと、その周りに描く点線の枠。
        private string? selectedId;
        private Rectangle? selectionFrame;

        private Point? dragStart;
        private Point dragStartOffset;

        public GraphCanvas()
        {
            canvas = new Canvas { LayoutTransform = scale, Background = Brushes.Transparent };

            // ClearType は縮小すると文字に色のにじみが出るので、白黒の描き方にする。
            TextOptions.SetTextRenderingMode(canvas, TextRenderingMode.Grayscale);
            TextOptions.SetTextFormattingMode(canvas, TextFormattingMode.Ideal);

            scroll = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = canvas,
            };

            DockPanel.SetDock(legendHost, Dock.Top);
            var root = new DockPanel();

            // 下地は VS のテーマの色にそろえる。線や文字はテーマの文字色で描くので、下地もテーマに合わせないと、
            // ダークテーマで「白い下地に白い線」になって見えなくなる（タブの中身は WPF 標準の白い下地のため）。
            root.SetResourceReference(Panel.BackgroundProperty, VsBrushes.ToolWindowBackgroundKey);
            root.SetResourceReference(TextElement.ForegroundProperty, VsBrushes.WindowTextKey);
            root.Children.Add(legendHost);
            root.Children.Add(scroll);
            Content = root;

            scroll.PreviewMouseWheel += OnMouseWheel;
            canvas.MouseLeftButtonDown += OnDragStart;
            canvas.MouseMove += OnDragMove;
            canvas.MouseLeftButtonUp += (_, _) => EndDrag();
            canvas.LostMouseCapture += (_, _) => dragStart = null;
        }

        /// <summary>ノードやメンバの行がダブルクリックされた。</summary>
        public event Action<SourceLocation>? NavigateRequested;

        /// <summary>ノードがクリックで選ばれた（詳細欄に出すため）。</summary>
        public event Action<GraphNode>? NodeSelected;

        /// <summary>いま描いている図。書き出し（Mermaid）に使う。</summary>
        public Graph? CurrentGraph { get; private set; }

        /// <summary>選んでいるノードの ID。描き直したあとも同じ ID のノードがあれば選んだままにする。</summary>
        public string? SelectedId => selectedId;

        public double Zoom
        {
            get => scale.ScaleX;
            set
            {
                // NaN を拡大率に入れると、WPF の配置計算が例外で止まる（VS ごと巻き込む）ので受け付けない。
                if (!IsFinite(value) || value <= 0)
                {
                    return;
                }

                var zoom = Math.Max(0.1, Math.Min(3.0, value));
                scale.ScaleX = zoom;
                scale.ScaleY = zoom;
                ApplyHighlight();
            }
        }

        public void Clear()
        {
            CurrentGraph = null;
            canvas.Children.Clear();
            nodeVisuals.Clear();
            edgeVisuals.Clear();
            markVisuals.Clear();
            executionVisuals.Clear();
            hoveredId = null;
            hoveredEdge = null;
            selectionFrame = null;
            canvas.Width = double.NaN;
            canvas.Height = double.NaN;
        }

        /// <summary>全体が見える大きさにする（100% より大きくはしない）。</summary>
        public void FitToView()
        {
            // まだ図を描いていないと canvas.Width は NaN。NaN <= 0 は false なので、IsFinite で弾く。
            if (!IsFinite(canvas.Width) || !IsFinite(canvas.Height) || canvas.Width <= 0 || canvas.Height <= 0
                || scroll.ViewportWidth <= 0 || scroll.ViewportHeight <= 0)
            {
                return;
            }

            Zoom = Math.Min(1.0, Math.Min(scroll.ViewportWidth / canvas.Width, scroll.ViewportHeight / canvas.Height));

            // 図が大きすぎて最小の倍率でも入りきらないときは、中心のノードが見えるようにする。
            if (canvas.Width * Zoom > scroll.ViewportWidth + 1 || canvas.Height * Zoom > scroll.ViewportHeight + 1)
            {
                ScrollToCenterNode();
            }
        }

        /// <summary>100% にして、中心のノード（クラス図の中心のクラス、フローチャートの始まりなど）を画面の真ん中に持ってくる。</summary>
        public void ShowActualSize()
        {
            Zoom = 1.0;
            ScrollToCenterNode();
        }

        /// <summary>中心のノード（役割が root か start）が画面の真ん中に来るようにスクロールする。</summary>
        public void ScrollToCenterNode()
        {
            var center = CurrentGraph?.Nodes.FirstOrDefault(n => n.Attributes.TryGetValue("role", out var role) && role is "root" or "start");
            if (center is not null)
            {
                ScrollToNode(center.Id, onlyIfHidden: false);
            }
        }

        /// <summary>そのノードが画面の真ん中に来るようにスクロールする。onlyIfHidden なら、全部見えているときは動かさない。</summary>
        public void ScrollToNode(string id, bool onlyIfHidden)
        {
            if (!nodeVisuals.TryGetValue(id, out var visual))
            {
                return;
            }

            // LayoutTransform で拡大しているので、スクロールの範囲は拡大後の大きさ。倍率を変えた直後は配置を済ませてから測る。
            scroll.UpdateLayout();
            var left = Canvas.GetLeft(visual) * Zoom;
            var top = Canvas.GetTop(visual) * Zoom;
            var width = visual.DesiredSize.Width * Zoom;
            var height = visual.DesiredSize.Height * Zoom;
            if (!IsFinite(left) || !IsFinite(top))
            {
                return;
            }

            if (onlyIfHidden
                && left >= scroll.HorizontalOffset && left + width <= scroll.HorizontalOffset + scroll.ViewportWidth
                && top >= scroll.VerticalOffset && top + height <= scroll.VerticalOffset + scroll.ViewportHeight)
            {
                return;
            }

            var x = left + width / 2;
            var y = top + Math.Min(height, scroll.ViewportHeight) / 2;
            scroll.ScrollToHorizontalOffset(Math.Max(0, x - scroll.ViewportWidth / 2));
            scroll.ScrollToVerticalOffset(Math.Max(0, y - scroll.ViewportHeight / 2));
        }

        // ---- デバッガの実行位置（フローチャート） ----

        // 実行位置の印として描いたもの。描き直すたびに消す。
        private readonly List<UIElement> executionVisuals = new List<UIElement>();

        /// <summary>
        /// デバッガで止まっている箱（黄色の枠と ▶）と、それまでに止まった箱の順番（丸の中の数字）を描く。
        /// running なら、実行を再開して今は止まっていないので、前に止まった場所として薄く描く。
        /// </summary>
        /// <param name="trail">止まった箱を古い順に。最後が今の箱。</param>
        public void ShowExecution(IReadOnlyList<string> trail, bool running)
        {
            ClearExecution();
            if (trail.Count == 0)
            {
                return;
            }

            // 通った箱: 何回目の停止で止まったかを、箱の左上に小さく出す（多いときは最後の 3 回）。
            var steps = trail
                .Select((id, index) => (id, step: index + 1))
                .GroupBy(p => p.id)
                .ToList();
            var current = trail[trail.Count - 1];
            foreach (var group in steps)
            {
                if (!nodeVisuals.TryGetValue(group.Key, out var visual))
                {
                    continue;
                }

                var numbers = group.Select(p => p.step).ToList();
                var text = (numbers.Count > 3 ? "…" : "") + string.Join(",", numbers.Skip(Math.Max(0, numbers.Count - 3)));
                var badge = new Border
                {
                    Background = DiagramStyle.Execution,
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(5, 0, 5, 1),
                    IsHitTestVisible = false,
                    Opacity = running ? 0.5 : 0.95,
                    Child = new TextBlock { Text = text, FontSize = 10, FontWeight = FontWeights.Bold, Foreground = Brushes.Black },
                    ToolTip = null,
                };
                Canvas.SetLeft(badge, Canvas.GetLeft(visual) - 10);
                Canvas.SetTop(badge, Canvas.GetTop(visual) - 9);
                AddExecutionVisual(badge);
            }

            // 今止まっている箱: VS のエディタの「次に実行する行」と同じ黄色で囲み、左に ▶ を付ける。
            if (nodeVisuals.TryGetValue(current, out var target))
            {
                var left = Canvas.GetLeft(target);
                var top = Canvas.GetTop(target);
                var frame = new Rectangle
                {
                    Width = target.DesiredSize.Width + 10,
                    Height = target.DesiredSize.Height + 10,
                    RadiusX = 6,
                    RadiusY = 6,
                    Stroke = DiagramStyle.Execution,
                    StrokeThickness = 3,
                    StrokeDashArray = running ? new DoubleCollection { 3, 2 } : null,
                    IsHitTestVisible = false,
                    Opacity = running ? 0.6 : 1,
                };
                Canvas.SetLeft(frame, left - 5);
                Canvas.SetTop(frame, top - 5);
                AddExecutionVisual(frame);

                var middle = top + target.DesiredSize.Height / 2;
                var arrow = new Polygon
                {
                    Points = new PointCollection { new Point(left - 24, middle - 8), new Point(left - 10, middle), new Point(left - 24, middle + 8) },
                    Fill = DiagramStyle.Execution,
                    IsHitTestVisible = false,
                    Opacity = running ? 0.6 : 1,
                };
                AddExecutionVisual(arrow);
                ScrollToNode(current, onlyIfHidden: true);
            }
        }

        public void ClearExecution()
        {
            foreach (var visual in executionVisuals)
            {
                canvas.Children.Remove(visual);
            }

            executionVisuals.Clear();
        }

        private void AddExecutionVisual(UIElement visual)
        {
            Panel.SetZIndex(visual, 1000);
            canvas.Children.Add(visual);
            executionVisuals.Add(visual);
        }

        /// <param name="groups">ノード ID → 枠の名前（null なら枠に入れない）。null なら枠を作らない。</param>
        /// <returns>枠を作れなかったとき、その理由。</returns>
        public string? Show(Graph graph, IReadOnlyDictionary<string, string?>? groups = null)
        {
            Clear();
            legendHost.Content = DiagramStyle.CreateLegend(graph.Kind);
            if (graph.Nodes.Count == 0)
            {
                return null;
            }

            CurrentGraph = graph;

            // 1. ノードの見た目を作って、大きさを測る。
            var sizes = new Dictionary<string, Size>();
            foreach (var node in graph.Nodes)
            {
                var visual = CreateNodeVisual(node, graph.Kind);
                visual.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                nodeVisuals[node.Id] = visual;

                // 大きさ 0 の四角を渡すと、配置の計算が NaN を返すことがある。
                sizes[node.Id] = new Size(Math.Max(20, visual.DesiredSize.Width), Math.Max(20, visual.DesiredSize.Height));
            }

            // 2. 配置を計算する。枠ありで失敗したら、枠なしでやり直す（枠が無くても図としては読める）。
            string? warning = null;
            LayoutResult layout;
            var hasFrames = groups is not null && groups.Values.Any(g => g is not null);
            try
            {
                layout = CalculateLayout(graph, sizes, hasFrames ? groups : null);
            }
            catch (Exception e) when (hasFrames && !(e is OutOfMemoryException))
            {
                warning = F($"枠でまとめた配置に失敗したので、枠なしで描きました（{e.GetType().Name}: {e.Message}）");
                layout = CalculateLayout(graph, sizes, null);
            }

            // 3. 配置した位置に置く。MSAGL は y が上向き、WPF は下向きなので反転する。
            //    全体の範囲は、geometry.BoundingBox が更新されていないことがあるので、自分で求める。
            var bounds = ComputeBounds(layout);
            Point ToWpf(MsGeometry.Point p) => new Point(p.X - bounds.Left + PageMargin, bounds.Top - p.Y + PageMargin);

            var rects = new Dictionary<string, Rect>();
            foreach (var pair in layout.Nodes)
            {
                var box = pair.Value.BoundingBox;
                rects[pair.Key] = new Rect(ToWpf(new MsGeometry.Point(box.Left, box.Top)), ToWpf(new MsGeometry.Point(box.Right, box.Bottom)));
            }

            // 奥から順に: 枠 → 線 → クラス。
            foreach (var (name, cluster) in layout.Frames)
            {
                DrawFrame(name, cluster.BoundingBox, ToWpf);
            }

            DrawEdges(layout, rects, ToWpf);

            foreach (var node in graph.Nodes)
            {
                var visual = nodeVisuals[node.Id];
                Canvas.SetLeft(visual, rects[node.Id].Left);
                Canvas.SetTop(visual, rects[node.Id].Top);
                canvas.Children.Add(visual);

                var id = node.Id;
                var selected = node;
                visual.MouseEnter += (_, _) => SetHovered(id);
                visual.MouseLeave += (_, _) => SetHovered(null);

                // 1 回のクリックで選ぶ（ダブルクリックでのコードへの移動は、中の見出しやメンバの行が先に受け取る）。
                visual.MouseLeftButtonDown += (_, e) =>
                {
                    if (e.ClickCount == 1)
                    {
                        Select(id);
                        NodeSelected?.Invoke(selected);
                    }
                };
            }

            canvas.Width = bounds.Width + PageMargin * 2;
            canvas.Height = bounds.Height + PageMargin * 2;

            // 描き直す前に選んでいたノードが、新しい図にもあれば選んだままにする。
            if (selectedId is { } previous && nodeVisuals.ContainsKey(previous))
            {
                Select(previous);
            }
            else
            {
                selectedId = null;
            }

            ApplyHighlight();
            return warning;
        }

        /// <summary>
        /// 図全体を画像にする（画面の拡大率やスクロール位置に関係なく、全体を等倍 × resolution で）。図が無ければ null。
        /// 下地は画面と同じ VS のテーマの色にする（線や文字の色がテーマに合わせてあるため）。
        /// </summary>
        public BitmapSource? RenderImage(double resolution = 2.0)
        {
            if (CurrentGraph is null || !IsFinite(canvas.Width) || !IsFinite(canvas.Height) || canvas.Width <= 0 || canvas.Height <= 0)
            {
                return null;
            }

            var width = canvas.Width;
            var height = canvas.Height;

            // 大きな図で何 GB も使わないよう、画素数を 4000 万（約 160 MB）までに抑える。
            var factor = Math.Max(0.25, Math.Min(resolution, Math.Sqrt(40_000_000 / (width * height))));

            // 線の太さは拡大率で変えているので、等倍に戻してから描く。マウスを乗せた強調も外す。
            var savedZoom = Zoom;
            var savedHover = hoveredId;
            var savedEdge = hoveredEdge;
            var savedOffset = new Point(scroll.HorizontalOffset, scroll.VerticalOffset);
            try
            {
                hoveredId = null;
                hoveredEdge = null;
                if (selectionFrame is not null)
                {
                    selectionFrame.Visibility = Visibility.Hidden;
                }

                Zoom = 1.0;
                canvas.UpdateLayout();

                var bounds = new Rect(0, 0, width, height);
                var visual = new DrawingVisual();
                using (var context = visual.RenderOpen())
                {
                    var background = TryFindResource(VsBrushes.ToolWindowBackgroundKey) as Brush ?? Brushes.White;
                    context.DrawRectangle(background, null, bounds);
                    context.DrawRectangle(
                        new VisualBrush(canvas)
                        {
                            ViewboxUnits = BrushMappingMode.Absolute,
                            Viewbox = bounds,
                            ViewportUnits = BrushMappingMode.Absolute,
                            Viewport = bounds,
                        },
                        null,
                        bounds);
                }

                var bitmap = new RenderTargetBitmap(
                    (int)Math.Ceiling(width * factor), (int)Math.Ceiling(height * factor), 96 * factor, 96 * factor, PixelFormats.Pbgra32);
                bitmap.Render(visual);
                bitmap.Freeze();
                return bitmap;
            }
            finally
            {
                hoveredId = savedHover;
                hoveredEdge = savedEdge;
                if (selectionFrame is not null)
                {
                    selectionFrame.Visibility = Visibility.Visible;
                }

                Zoom = savedZoom;
                scroll.ScrollToHorizontalOffset(savedOffset.X);
                scroll.ScrollToVerticalOffset(savedOffset.Y);
            }
        }

        // ---- 配置 ----

        /// <summary>配置の計算結果。</summary>
        private sealed class LayoutResult
        {
            public MsLayout.GeometryGraph Geometry { get; } = new MsLayout.GeometryGraph();
            public Dictionary<string, MsLayout.Node> Nodes { get; } = new Dictionary<string, MsLayout.Node>();
            public List<LayoutEdge> Edges { get; } = new List<LayoutEdge>();
            public List<(string Name, MsLayout.Cluster Cluster)> Frames { get; } = new List<(string, MsLayout.Cluster)>();
        }

        /// <summary>線 1 本。Upper は上に置いた側（継承なら親クラス、持っている関係なら持ち主）。</summary>
        private sealed class LayoutEdge
        {
            public LayoutEdge(GraphEdge edge, string upperId, string lowerId, MsLayout.Edge layout)
            {
                Edge = edge;
                UpperId = upperId;
                LowerId = lowerId;
                Layout = layout;
            }

            public GraphEdge Edge { get; }
            public string UpperId { get; }
            public string LowerId { get; }
            public MsLayout.Edge Layout { get; }
        }

        private static LayoutResult CalculateLayout(Graph graph, Dictionary<string, Size> sizes, IReadOnlyDictionary<string, string?>? groups)
        {
            var result = new LayoutResult();
            var geometry = result.Geometry;

            foreach (var node in graph.Nodes)
            {
                var size = sizes[node.Id];
                var layoutNode = new MsLayout.Node(MsCurves.CurveFactory.CreateRectangle(size.Width, size.Height, new MsGeometry.Point()), node.Id);
                geometry.Nodes.Add(layoutNode);
                result.Nodes[node.Id] = layoutNode;
            }

            // 枠（MSAGL ではクラスタ）。同じ枠のクラスは、まとまって置かれる。
            if (groups is not null)
            {
                var clusters = new Dictionary<string, MsLayout.Cluster>();
                foreach (var node in graph.Nodes)
                {
                    var layoutNode = result.Nodes[node.Id];
                    if (!groups.TryGetValue(node.Id, out var name) || name is null)
                    {
                        geometry.RootCluster.AddChild(layoutNode);
                        continue;
                    }

                    if (!clusters.TryGetValue(name, out var cluster))
                    {
                        // 見出しの分だけ、枠の上側と幅を空けておく。
                        var titleWidth = MeasureFrameTitle(name);
                        cluster = new MsLayout.Cluster
                        {
                            UserData = name,
                            RectangularBoundary = new MsGeometry.RectangularClusterBoundary
                            {
                                LeftMargin = 12,
                                RightMargin = 12,
                                TopMargin = FrameTitleHeight + 6,
                                BottomMargin = 12,
                                MinWidth = titleWidth + 24,
                                MinHeight = FrameTitleHeight + 30,
                            },
                            BoundaryCurve = MsCurves.CurveFactory.CreateRectangle(titleWidth + 24, FrameTitleHeight + 30, new MsGeometry.Point()),
                        };
                        geometry.RootCluster.AddChild(cluster);
                        clusters[name] = cluster;
                        result.Frames.Add((name, cluster));
                    }

                    cluster.AddChild(layoutNode);
                }
            }

            // つながり。上に置きたい側を MSAGL の「始点」にする（MSAGL は始点を上の段に置く）。
            // 継承は親クラスを上、持っている関係は持ち主を上にする。
            foreach (var edge in graph.Edges)
            {
                if (edge.SourceId == edge.TargetId
                    || !result.Nodes.ContainsKey(edge.SourceId)
                    || !result.Nodes.ContainsKey(edge.TargetId))
                {
                    continue;
                }

                var upperId = edge.Kind == EdgeKind.Inheritance ? edge.TargetId : edge.SourceId;
                var lowerId = edge.Kind == EdgeKind.Inheritance ? edge.SourceId : edge.TargetId;
                var layoutEdge = new MsLayout.Edge(result.Nodes[upperId], result.Nodes[lowerId]);

                // 印（三角・ひし形・矢印）を付ける端の分だけ、線を短くしてもらう（木の形にできないときの曲線で使う）。
                // クラス図の印は上側（親クラス・持ち主）、呼び出しの矢印は下側（呼ばれる関数）に付ける。
                if (DiagramStyle.PointsDown(edge.Kind))
                {
                    layoutEdge.EdgeGeometry.TargetArrowhead = new MsLayout.Arrowhead { Length = MarkLength(edge.Kind) };
                }
                else
                {
                    layoutEdge.EdgeGeometry.SourceArrowhead = new MsLayout.Arrowhead { Length = MarkLength(edge.Kind) };
                }
                // 状態遷移図: 線の名前（遷移の条件）は長いので、配置の計算で場所を取ってもらう（箱や線に重ならないように）。
                if (graph.Kind == GraphKind.StateMachine && !string.IsNullOrEmpty(edge.Label))
                {
                    var size = MeasureLabel(edge.Label!);
                    layoutEdge.Label = new MsLayout.Label(size.Width, size.Height, layoutEdge);
                }

                geometry.Edges.Add(layoutEdge);
                result.Edges.Add(new LayoutEdge(edge, upperId, lowerId, layoutEdge));
            }

            var settings = new Microsoft.Msagl.Layout.Layered.SugiyamaLayoutSettings
            {
                NodeSeparation = 30,
                LayerSeparation = 70,
                ClusterMargin = 20,
            };

            // 枠があるときは、枠をよけて線を引ける引き方にする。
            if (result.Frames.Count > 0)
            {
                settings.EdgeRoutingSettings.EdgeRoutingMode = Microsoft.Msagl.Core.Routing.EdgeRoutingMode.Spline;
            }

            Microsoft.Msagl.Miscellaneous.LayoutHelpers.CalculateLayout(geometry, settings, null);
            return result;
        }

        /// <summary>ノード・線・枠をすべて含む範囲。数でない値が出たら、描かずに例外にする（呼び出し側で画面に出す）。</summary>
        private static MsGeometry.Rectangle ComputeBounds(LayoutResult layout)
        {
            double left = double.MaxValue, right = double.MinValue, bottom = double.MaxValue, top = double.MinValue;
            void Include(MsGeometry.Rectangle box)
            {
                left = Math.Min(left, box.Left);
                right = Math.Max(right, box.Right);
                bottom = Math.Min(bottom, box.Bottom);
                top = Math.Max(top, box.Top);
            }

            foreach (var node in layout.Nodes.Values)
            {
                Include(node.BoundingBox);
            }

            foreach (var (_, cluster) in layout.Frames)
            {
                Include(cluster.BoundingBox);
            }

            foreach (var edge in layout.Edges)
            {
                if (edge.Layout.Curve is not null)
                {
                    Include(edge.Layout.Curve.BoundingBox);
                }

                if (edge.Layout.Label is { } label && IsFinite(label.Center.X) && IsFinite(label.Center.Y))
                {
                    Include(label.BoundingBox);
                }
            }

            if (!IsFinite(left) || !IsFinite(right) || !IsFinite(bottom) || !IsFinite(top) || right < left || top < bottom)
            {
                throw new InvalidOperationException(L("図の配置の計算に失敗しました（位置が数になりませんでした）。"));
            }

            return new MsGeometry.Rectangle(left, bottom, right, top);
        }

        private static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

        private static double MarkLength(EdgeKind kind) => kind switch
        {
            EdgeKind.Inheritance => 12,
            EdgeKind.Nesting => 12,
            EdgeKind.Composition or EdgeKind.Aggregation => 16,
            _ => 10,
        };

        /// <summary>木の幹が、上のノードの下辺からどれだけ下で始まるか（印を上側に付ける線だけ、印の分を空ける）。</summary>
        private static double TrunkStart(EdgeKind kind) => DiagramStyle.PointsDown(kind) ? 0 : MarkLength(kind);

        // ---- 枠 ----

        private static double MeasureFrameTitle(string name)
        {
            var title = CreateFrameTitle(name);
            title.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return title.DesiredSize.Width;
        }

        private static TextBlock CreateFrameTitle(string name) => new TextBlock
        {
            Text = name,
            FontWeight = FontWeights.Bold,
            FontSize = 13,
            Padding = new Thickness(8, 4, 8, 4),
        };

        /// <summary>枠と、左上の見出し。</summary>
        private void DrawFrame(string name, MsGeometry.Rectangle box, Func<MsGeometry.Point, Point> toWpf)
        {
            var topLeft = toWpf(new MsGeometry.Point(box.Left, box.Top));

            // 枠の中を、文字色をうっすら重ねて塗る。ダークなら少し明るく、ライトなら少し暗くなるので、どちらのテーマでも範囲が分かる。
            var tint = new Rectangle
            {
                Width = box.Width,
                Height = box.Height,
                RadiusX = 4,
                RadiusY = 4,
                Opacity = 0.06,
                IsHitTestVisible = false,
            };
            tint.SetResourceReference(Shape.FillProperty, VsBrushes.WindowTextKey);
            Canvas.SetLeft(tint, topLeft.X);
            Canvas.SetTop(tint, topLeft.Y);
            canvas.Children.Add(tint);

            var frame = new Border
            {
                Width = box.Width,
                Height = box.Height,
                BorderThickness = new Thickness(1.5),
                CornerRadius = new CornerRadius(4),
                IsHitTestVisible = false,
                Opacity = 0.6,
            };
            frame.SetResourceReference(Border.BorderBrushProperty, VsBrushes.WindowTextKey);
            Canvas.SetLeft(frame, topLeft.X);
            Canvas.SetTop(frame, topLeft.Y);
            canvas.Children.Add(frame);

            var title = CreateFrameTitle(name);
            title.IsHitTestVisible = false;
            title.SetResourceReference(TextBlock.ForegroundProperty, VsBrushes.WindowTextKey);
            Canvas.SetLeft(title, topLeft.X);
            Canvas.SetTop(title, topLeft.Y);
            canvas.Children.Add(title);
        }

        // ---- 線 ----

        /// <summary>線 1 本分の描いたもの。強調表示で太さと濃さを変える。</summary>
        private sealed class EdgeVisual
        {
            public EdgeVisual(LayoutEdge edge)
            {
                UpperId = edge.UpperId;
                LowerId = edge.LowerId;
                Edge = edge.Edge;
            }

            public string UpperId { get; }
            public string LowerId { get; }
            public GraphEdge Edge { get; }
            public List<Shape> Lines { get; } = new List<Shape>();
            public List<UIElement> Labels { get; } = new List<UIElement>();

            /// <summary>マウスを乗せやすくするための、見えない太い線。太さは拡大率に合わせて変える。</summary>
            public List<Shape> HitAreas { get; } = new List<Shape>();
        }

        /// <summary>三角・ひし形。木の形にまとめた線では、1 つの印を何本もの線で共有する。</summary>
        private sealed class MarkVisual
        {
            public MarkVisual(Shape mark, string upperId, IEnumerable<string> lowerIds)
            {
                Mark = mark;
                UpperId = upperId;
                LowerIds = new HashSet<string>(lowerIds);
            }

            public Shape Mark { get; }
            public string UpperId { get; }
            public HashSet<string> LowerIds { get; }
        }

        /// <summary>同じクラスから下へ伸びる、同じ種類の線のまとまり。木の形（幹 → 横の枝 → 各クラス）で描く。</summary>
        private sealed class EdgeTree
        {
            public EdgeTree(string upperId, EdgeKind kind, List<LayoutEdge> edges)
            {
                UpperId = upperId;
                Kind = kind;
                Edges = edges;
            }

            public string UpperId { get; }
            public EdgeKind Kind { get; }
            public List<LayoutEdge> Edges { get; }

            /// <summary>幹の x（上のクラスの下辺のどこから出すか）。</summary>
            public double TrunkX { get; set; }

            /// <summary>印の下端（幹の始まり）の y。</summary>
            public double MarkBottom { get; set; }

            /// <summary>横の枝の y。</summary>
            public double BranchY { get; set; }

            /// <summary>線ごとの、下のクラスに入る x。</summary>
            public Dictionary<LayoutEdge, double> LegX { get; } = new Dictionary<LayoutEdge, double>();

            public double MinX => Math.Min(TrunkX, LegX.Values.DefaultIfEmpty(TrunkX).Min());
            public double MaxX => Math.Max(TrunkX, LegX.Values.DefaultIfEmpty(TrunkX).Max());
        }

        private void DrawEdges(LayoutResult layout, Dictionary<string, Rect> rects, Func<MsGeometry.Point, Point> toWpf)
        {
            // 1. 上のクラスと線の種類ごとにまとめる。下のクラスが全部、上のクラスより下にあれば木の形にできる。
            var trees = new List<EdgeTree>();
            var curves = new List<LayoutEdge>();

            // 状態遷移図は、行ったり来たりの線が多く、木の形にまとめると条件がどの線のものか分からなくなるので、全部 1 本ずつの曲線にする。
            if (CurrentGraph?.Kind == GraphKind.StateMachine)
            {
                curves.AddRange(layout.Edges);
            }

            foreach (var group in layout.Edges.GroupBy(e => (e.UpperId, e.Edge.Kind)).Where(_ => CurrentGraph?.Kind != GraphKind.StateMachine))
            {
                var upper = rects[group.Key.UpperId];
                var markBottom = upper.Bottom + TrunkStart(group.Key.Kind);
                var edges = group.ToList();
                if (edges.All(e => rects[e.LowerId].Top >= markBottom + 16 + (DiagramStyle.PointsDown(group.Key.Kind) ? MarkLength(group.Key.Kind) : 0)))
                {
                    trees.Add(new EdgeTree(group.Key.UpperId, group.Key.Kind, edges) { MarkBottom = markBottom });
                }
                else
                {
                    curves.AddRange(edges);
                }
            }

            // 2. 幹の位置。1 つのクラスから複数の種類の木が出るときは、下辺に等間隔に並べる。
            foreach (var group in trees.GroupBy(t => t.UpperId))
            {
                var upper = rects[group.Key];
                var list = group.OrderBy(t => t.Kind).ToList();
                for (var i = 0; i < list.Count; i++)
                {
                    list[i].TrunkX = upper.Left + upper.Width * (i + 1) / (list.Count + 1);
                }
            }

            // 3. 下のクラスに入る位置。1 つのクラスに複数の線が入るときは、上辺に等間隔に並べて重ならないようにする。
            var incoming = trees.SelectMany(t => t.Edges.Select(e => (Tree: t, Edge: e)))
                .GroupBy(p => p.Edge.LowerId);
            foreach (var group in incoming)
            {
                var lower = rects[group.Key];
                var list = group.OrderBy(p => p.Tree.TrunkX).ToList();
                for (var i = 0; i < list.Count; i++)
                {
                    list[i].Tree.LegX[list[i].Edge] = list.Count == 1 ? lower.Left + lower.Width / 2 : lower.Left + lower.Width * (i + 1) / (list.Count + 1);
                }
            }

            // 4. 横の枝の高さ。同じ高さに並ぶ木どうしで横の枝が重なるなら、段をずらす。
            var placed = new List<EdgeTree>();
            foreach (var tree in trees.OrderBy(t => t.MarkBottom).ThenBy(t => t.MinX))
            {
                var level = 0;
                while (placed.Any(p => p.BranchY == tree.MarkBottom + 12 + level * 9
                                       && p.MinX - 8 < tree.MaxX && tree.MinX < p.MaxX + 8))
                {
                    level++;
                }

                // 矢印を下に付ける線は、矢印の分だけ手前で枝を終える。
                var lowestTop = tree.Edges.Min(e => rects[e.LowerId].Top) - (DiagramStyle.PointsDown(tree.Kind) ? MarkLength(tree.Kind) : 0);
                var branchY = tree.MarkBottom + 12 + level * 9;
                tree.BranchY = branchY < lowestTop - 8 ? branchY : (tree.MarkBottom + lowestTop) / 2;
                placed.Add(tree);
            }

            // 5. 描く。
            foreach (var tree in trees)
            {
                DrawTree(tree, rects);
            }

            foreach (var edge in curves)
            {
                DrawCurve(edge, toWpf);
            }
        }

        private void DrawTree(EdgeTree tree, Dictionary<string, Rect> rects)
        {
            var brush = DiagramStyle.BrushOf(tree.Kind);
            var upper = rects[tree.UpperId];
            var pointsDown = DiagramStyle.PointsDown(tree.Kind);
            var arrowLength = pointsDown ? MarkLength(tree.Kind) : 0;

            // 線は 1 本ずつ別の Path にする（強調表示で、そのクラスにつながる線だけを目立たせるため）。
            // 幹の部分は重なって描かれるが、同じ色なので見た目は 1 本になる。
            foreach (var edge in tree.Edges)
            {
                var visual = new EdgeVisual(edge);
                var legX = tree.LegX[edge];
                var lowerTop = rects[edge.LowerId].Top;

                var figure = new PathFigure { StartPoint = new Point(tree.TrunkX, tree.MarkBottom), IsFilled = false };
                figure.Segments.Add(new LineSegment(new Point(tree.TrunkX, tree.BranchY), true));
                figure.Segments.Add(new LineSegment(new Point(legX, tree.BranchY), true));
                figure.Segments.Add(new LineSegment(new Point(legX, lowerTop - arrowLength), true));
                var geometry = new PathGeometry();
                geometry.Figures.Add(figure);

                var line = new Path { Data = geometry, Stroke = brush, StrokeLineJoin = PenLineJoin.Round, StrokeDashArray = DiagramStyle.DashOf(tree.Kind) };
                canvas.Children.Add(line);
                visual.Lines.Add(line);

                // 呼び出しの矢印は、線ごとに下のノードの上辺に付ける。
                if (pointsDown)
                {
                    var arrow = CreateMark(tree.Kind, new Point(legX, lowerTop), new Point(legX, lowerTop - arrowLength));
                    canvas.Children.Add(arrow);
                    markVisuals.Add(new MarkVisual(arrow, edge.UpperId, new[] { edge.LowerId }));
                }

                // 線の名前（メンバ変数の名前や private 継承、呼び出しの回数）は、下のノードに入る直前に置く。どの枝の名前か分かるように。
                if (!string.IsNullOrEmpty(edge.Edge.Label))
                {
                    visual.Labels.Add(AddLabel(edge.Edge.Label!, brush, new Point(legX + 6, lowerTop - arrowLength - 18)));
                }

                // マウスで拾う範囲。幹と横の枝はほかの線と重なるので、線が 1 本だけの木のときだけ含める。
                // 2 本以上なら、その線だけの部分（下のノードへ降りる縦の線）で拾う。
                AddHitArea(visual, tree.Edges.Count == 1
                    ? geometry
                    : new LineGeometry(new Point(legX, tree.BranchY), new Point(legX, lowerTop)));
                edgeVisuals.Add(visual);
            }

            // クラス図の印は木に 1 つだけ、上のクラスの下辺に付ける。
            if (!pointsDown)
            {
                var mark = CreateMark(tree.Kind, new Point(tree.TrunkX, upper.Bottom), new Point(tree.TrunkX, tree.MarkBottom));
                canvas.Children.Add(mark);
                markVisuals.Add(new MarkVisual(mark, tree.UpperId, tree.Edges.Select(e => e.LowerId)));
            }
        }

        /// <summary>木の形にできない線（下のクラスが上のクラスより上や横にある）は、MSAGL の引いた曲線で描く。</summary>
        private void DrawCurve(LayoutEdge edge, Func<MsGeometry.Point, Point> toWpf)
        {
            var curve = edge.Layout.Curve;
            if (curve is null)
            {
                return;
            }

            var brush = DiagramStyle.BrushOf(edge.Edge.Kind);
            var visual = new EdgeVisual(edge);
            var geometry = ToGeometry(curve, toWpf);
            var line = new Path { Data = geometry, Stroke = brush, StrokeDashArray = DiagramStyle.DashOf(edge.Edge.Kind) };
            canvas.Children.Add(line);
            visual.Lines.Add(line);

            // 印は、クラス図なら線の始まり（上のクラス）、呼び出しなら線の終わり（呼ばれる関数）に付ける。
            var pointsDown = DiagramStyle.PointsDown(edge.Edge.Kind);
            var arrowhead = pointsDown ? edge.Layout.EdgeGeometry.TargetArrowhead : edge.Layout.EdgeGeometry.SourceArrowhead;
            if (arrowhead is not null)
            {
                var mark = CreateMark(edge.Edge.Kind, toWpf(arrowhead.TipPosition), toWpf(pointsDown ? curve.End : curve.Start));
                canvas.Children.Add(mark);
                markVisuals.Add(new MarkVisual(mark, edge.UpperId, new[] { edge.LowerId }));
            }

            if (!string.IsNullOrEmpty(edge.Edge.Label))
            {
                if (edge.Layout.Label is { } placed && IsFinite(placed.Center.X) && IsFinite(placed.Center.Y))
                {
                    // 配置の計算で取ってもらった場所に置く。
                    var center = toWpf(placed.Center);
                    visual.Labels.Add(AddLabel(edge.Edge.Label!, brush, new Point(center.X - placed.Width / 2, center.Y - placed.Height / 2)));
                }
                else
                {
                    var middle = toWpf(curve[(curve.ParStart + curve.ParEnd) / 2]);
                    visual.Labels.Add(AddLabel(edge.Edge.Label!, brush, new Point(middle.X + 4, middle.Y - 8)));
                }
            }

            AddHitArea(visual, geometry);
            edgeVisuals.Add(visual);
        }

        /// <summary>線の名前の大きさ（AddLabel と同じ文字）。</summary>
        private static Size MeasureLabel(string text)
        {
            var label = new TextBlock { Text = text, FontSize = 11, Padding = new Thickness(2, 0, 2, 0) };
            label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return new Size(Math.Max(4, label.DesiredSize.Width), Math.Max(4, label.DesiredSize.Height));
        }

        private TextBlock AddLabel(string text, Brush brush, Point position)
        {
            var label = new TextBlock { Text = text, FontSize = 11, Foreground = brush, Padding = new Thickness(2, 0, 2, 0) };
            label.SetResourceReference(TextBlock.BackgroundProperty, VsBrushes.ToolWindowBackgroundKey);
            Canvas.SetLeft(label, position.X);
            Canvas.SetTop(label, position.Y);
            canvas.Children.Add(label);
            return label;
        }

        /// <summary>
        /// 線にマウスを乗せると説明を出し、ダブルクリックでその場所（メンバ変数の宣言、呼んでいる行など）へ移動できるようにする。
        /// 見えている線は細くて狙いにくいので、同じ形の透明な太い線を重ねて、それで拾う。線の名前（ラベル）も同じように拾う。
        /// </summary>
        private void AddHitArea(EdgeVisual visual, Geometry geometry)
        {
            var hit = new Path { Data = geometry, Stroke = Brushes.Transparent, StrokeThickness = 10 };
            canvas.Children.Add(hit);
            visual.HitAreas.Add(hit);

            var tip = visual.Edge.Description;
            if (visual.Edge.Location is not null)
            {
                tip = F($"{((tip is null ? "" : tip + "\n"))}（ダブルクリックでコードへ移動）");
            }

            foreach (var element in visual.Labels.OfType<FrameworkElement>().Append(hit))
            {
                if (tip is not null)
                {
                    element.ToolTip = tip;
                    ToolTipService.SetShowDuration(element, 60_000);
                    ToolTipService.SetInitialShowDelay(element, 250);
                }

                element.MouseEnter += (_, _) => SetHoveredEdge(visual);
                element.MouseLeave += (_, _) => SetHoveredEdge(null);
                AttachNavigation(element, visual.Edge.Location);
            }
        }

        /// <summary>
        /// 継承 = 白抜きの三角、コンポジション = 塗りつぶしのひし形、集約 = 白抜きのひし形、関連・依存 = 「く」の字の矢印。
        /// tip が上のクラスに接する先端、end が線につながる側。
        /// </summary>
        private static Shape CreateMark(EdgeKind kind, Point tip, Point end)
        {
            var direction = end - tip;
            if (direction.Length < 0.001)
            {
                direction = new Vector(0, 1);
            }

            direction.Normalize();
            var side = new Vector(-direction.Y, direction.X);

            var points = kind switch
            {
                EdgeKind.Inheritance => new[] { tip, end + side * 7, end - side * 7 },
                EdgeKind.Composition or EdgeKind.Aggregation => new[]
                {
                    tip,
                    tip + (end - tip) / 2 + side * 6,
                    end,
                    tip + (end - tip) / 2 - side * 6,
                },
                // 呼び出しなどの矢印（先端が tip）。
                _ => new[] { end + side * 5, tip, end - side * 5 },
            };

            var brush = DiagramStyle.BrushOf(kind);
            if (kind == EdgeKind.Nesting)
            {
                // UML の入れ子の印: 外側のクラスの側に、丸の中に十字。
                var radius = (end - tip).Length / 2;
                var center = tip + direction * radius;
                var cross = new GeometryGroup();
                cross.Children.Add(new EllipseGeometry(center, radius, radius));
                cross.Children.Add(new LineGeometry(center - direction * radius, center + direction * radius));
                cross.Children.Add(new LineGeometry(center - side * radius, center + side * radius));
                var nesting = new Path { Data = cross, Stroke = brush };
                nesting.SetResourceReference(Shape.FillProperty, VsBrushes.ToolWindowBackgroundKey);
                return nesting;
            }

            if (DiagramStyle.IsOpenArrow(kind))
            {
                // UML の関連・依存の矢印は中を塗らない「く」の字。線の残り（end から tip まで）も実線で一緒に引く。
                return new Polyline
                {
                    Points = new PointCollection { end + side * 5, tip, end - side * 5, tip, end },
                    Stroke = brush,
                    StrokeLineJoin = PenLineJoin.Round,
                };
            }

            var mark = new Polygon { Points = new PointCollection(points), Stroke = brush, StrokeLineJoin = PenLineJoin.Round };
            if (DiagramStyle.IsFilledMark(kind))
            {
                mark.Fill = brush;
            }
            else
            {
                // 白抜き: 背景色で塗って、下を通る線を隠す。
                mark.SetResourceReference(Shape.FillProperty, VsBrushes.ToolWindowBackgroundKey);
            }

            return mark;
        }

        private static Geometry ToGeometry(MsCurves.ICurve curve, Func<MsGeometry.Point, Point> toWpf)
        {
            var figure = new PathFigure { StartPoint = toWpf(curve.Start), IsFilled = false };
            var segments = curve is MsCurves.Curve composite ? composite.Segments : new List<MsCurves.ICurve> { curve };

            foreach (var segment in segments)
            {
                switch (segment)
                {
                    case MsCurves.LineSegment straight:
                        figure.Segments.Add(new LineSegment(toWpf(straight.End), true));
                        break;

                    case MsCurves.CubicBezierSegment bezier:
                        figure.Segments.Add(new BezierSegment(toWpf(bezier.B(1)), toWpf(bezier.B(2)), toWpf(bezier.B(3)), true));
                        break;

                    default:
                        // ほかの曲線は、細かく区切って折れ線で近似する。
                        for (var i = 1; i <= 16; i++)
                        {
                            var t = segment.ParStart + (segment.ParEnd - segment.ParStart) * i / 16;
                            figure.Segments.Add(new LineSegment(toWpf(segment[t]), true));
                        }

                        break;
                }
            }

            var geometry = new PathGeometry();
            geometry.Figures.Add(figure);
            return geometry;
        }

        // ---- 強調表示 ----

        private void SetHovered(string? id)
        {
            if (hoveredId == id)
            {
                return;
            }

            hoveredId = id;
            ApplyHighlight();
        }

        private void SetHoveredEdge(EdgeVisual? edge)
        {
            if (hoveredEdge == edge)
            {
                return;
            }

            hoveredEdge = edge;
            ApplyHighlight();
        }

        /// <summary>ノードを選んだ印（少し外側に点線の枠）を付ける。</summary>
        private void Select(string id)
        {
            selectedId = id;
            if (selectionFrame is not null)
            {
                canvas.Children.Remove(selectionFrame);
                selectionFrame = null;
            }

            if (!nodeVisuals.TryGetValue(id, out var visual))
            {
                return;
            }

            const double Gap = 4;
            var frame = new Rectangle
            {
                Width = visual.DesiredSize.Width + Gap * 2,
                Height = visual.DesiredSize.Height + Gap * 2,
                StrokeDashArray = new DoubleCollection { 3, 2 },
                RadiusX = 3,
                RadiusY = 3,
                IsHitTestVisible = false,
            };
            frame.SetResourceReference(Shape.StrokeProperty, VsBrushes.HighlightKey);
            Canvas.SetLeft(frame, Canvas.GetLeft(visual) - Gap);
            Canvas.SetTop(frame, Canvas.GetTop(visual) - Gap);
            canvas.Children.Add(frame);
            selectionFrame = frame;
            ApplyHighlight();
        }

        /// <summary>
        /// マウスを乗せたクラスにつながる線とクラスだけを濃く・太くし、ほかを薄くする。
        /// 線の太さは、拡大率に関係なく画面上で同じに見えるよう、拡大率で割って決める。
        /// </summary>
        private void ApplyHighlight()
        {
            var zoom = scale.ScaleX;
            var normal = LineThickness / zoom;
            var strong = LineThickness * 1.8 / zoom;

            // 線に乗せているときは、その線と両端のノードだけ。ノードに乗せているときは、そのノードにつながる線とノード。
            HashSet<string>? related = null;
            if (hoveredEdge is { } focusedEdge)
            {
                related = new HashSet<string> { focusedEdge.UpperId, focusedEdge.LowerId };
            }
            else if (hoveredId is { } id)
            {
                related = new HashSet<string> { id };
                foreach (var edge in edgeVisuals.Where(e => e.UpperId == id || e.LowerId == id))
                {
                    related.Add(edge.UpperId);
                    related.Add(edge.LowerId);
                }
            }

            bool IsRelatedEdge(string upperId, string lowerId) => hoveredEdge is { } e
                ? e.UpperId == upperId && e.LowerId == lowerId
                : hoveredId is null || upperId == hoveredId || lowerId == hoveredId;

            foreach (var edge in edgeVisuals)
            {
                var isRelated = hoveredEdge is not null ? edge == hoveredEdge : IsRelatedEdge(edge.UpperId, edge.LowerId);
                var emphasized = related is not null && isRelated;
                foreach (var line in edge.Lines)
                {
                    line.StrokeThickness = emphasized ? strong : normal;
                    line.Opacity = isRelated ? 1.0 : 0.12;
                }

                foreach (var label in edge.Labels)
                {
                    label.Opacity = isRelated ? 1.0 : 0.12;
                }

                foreach (var hit in edge.HitAreas)
                {
                    hit.StrokeThickness = 10 / zoom;
                }
            }

            foreach (var mark in markVisuals)
            {
                var isRelated = mark.LowerIds.Any(lower => IsRelatedEdge(mark.UpperId, lower))
                    || (hoveredEdge is null && hoveredId is not null && mark.UpperId == hoveredId);
                mark.Mark.StrokeThickness = related is not null && isRelated ? strong * 0.8 : normal * 0.8;
                mark.Mark.Opacity = isRelated ? 1.0 : 0.12;
            }

            if (selectionFrame is not null)
            {
                selectionFrame.StrokeThickness = 1.5 / zoom;
            }

            foreach (var pair in nodeVisuals)
            {
                pair.Value.Opacity = related is null || related.Contains(pair.Key) ? 1.0 : 0.3;
            }
        }

        // ---- ノード ----

        private FrameworkElement CreateNodeVisual(GraphNode node, GraphKind kind)
        {
            if (kind is GraphKind.Flowchart or GraphKind.StateMachine || node.Shape is NodeShape.Diamond or NodeShape.Terminal or NodeShape.Ellipse)
            {
                return CreateShapedNodeVisual(node, kind);
            }

            node.Attributes.TryGetValue("role", out var role);
            var isRoot = role == "root";
            var isAbstract = node.Attributes.ContainsKey("abstract");

            var panel = new StackPanel();

            // 見出し: «struct» などの種類と、クラス名。
            var header = new StackPanel { Margin = new Thickness(8, 4, 8, 4) };
            if (isRoot)
            {
                // どれが中心かを、枠の色だけでなく文字でも示す。入れ子の型なら、どのクラスの中かも書く。
                var badge = new Border
                {
                    CornerRadius = new CornerRadius(3),
                    Padding = new Thickness(5, 0, 5, 1),
                    Margin = new Thickness(0, 0, 0, 2),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = node.Attributes.TryGetValue("outer", out var outerName) ? F($"中心（{outerName} の中の型）") : L("中心"),
                        FontSize = 10,
                        FontWeight = FontWeights.Bold,
                    },
                };
                badge.SetResourceReference(Border.BackgroundProperty, VsBrushes.HighlightKey);
                ((TextBlock)badge.Child).SetResourceReference(TextBlock.ForegroundProperty, VsBrushes.HighlightTextKey);
                header.Children.Add(badge);
            }

            var stereotype = Stereotype(node, isAbstract);
            if (stereotype is not null)
            {
                header.Children.Add(new TextBlock
                {
                    Text = stereotype,
                    FontSize = 10,
                    Opacity = 0.75,
                    HorizontalAlignment = HorizontalAlignment.Center,
                });
            }

            var title = new TextBlock
            {
                Text = node.Label,
                FontWeight = FontWeights.Bold,
                FontStyle = isAbstract ? FontStyles.Italic : FontStyles.Normal,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            header.Children.Add(title);

            // 呼び出しグラフの関数: 名前の下に、場所や「virtual」「再帰」などを小さく出す。
            if (node.Attributes.TryGetValue("detail", out var detail) && !string.IsNullOrEmpty(detail))
            {
                header.Children.Add(new TextBlock
                {
                    Text = detail,
                    FontSize = 11,
                    Opacity = 0.75,
                    HorizontalAlignment = HorizontalAlignment.Center,
                });
            }

            if (node.Attributes.TryGetValue("signature", out var signature))
            {
                header.ToolTip = node.Location is null ? signature : F($"{signature}\n（ダブルクリックでコードへ移動）");
            }

            AttachNavigation(header, node.Location);
            panel.Children.Add(header);

            // 区切り: メンバ変数 / メンバ関数。中身が無くても、UML の書き方に合わせて空の区切りを描く。
            for (var s = 0; s < node.Sections.Count; s++)
            {
                var section = new StackPanel { Margin = new Thickness(6, 2, 8, 3), MinHeight = 6 };
                var lines = node.Sections[s];
                for (var i = 0; i < lines.Count; i++)
                {
                    var location = s < node.SectionLocations.Count && i < node.SectionLocations[s].Count ? node.SectionLocations[s][i] : null;

                    // 長い型名（std::vector<std::unique_ptr<…>> など）で箱が横に伸びないよう、途中で切る。全文はツールチップに出す。
                    var full = lines[i];
                    var shortened = full.Length > MaxLineLength ? full.Substring(0, MaxLineLength - 1) + "…" : full;
                    var line = new TextBlock
                    {
                        Text = shortened,
                        FontFamily = new FontFamily("Consolas"),
                        FontSize = 12,
                        Padding = new Thickness(0, 1, 0, 1),
                        ToolTip = location is null ? (shortened == full ? null : full) : F($"{full}\n（ダブルクリックでコードへ移動）"),
                    };
                    AttachNavigation(line, location);
                    section.Children.Add(line);
                }

                var separator = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Child = section };
                separator.SetResourceReference(Border.BorderBrushProperty, VsBrushes.WindowTextKey);
                panel.Children.Add(separator);
            }

            // オブジェクト図の気になる値（解放済みのメモリなど）がある箱と、変更の図の変えた関数は、橙の太枠にする。新しい関数は緑。
            var warn = node.Attributes.ContainsKey("warn");
            node.Attributes.TryGetValue("change", out var change);
            var border = new Border
            {
                BorderThickness = new Thickness(isRoot || warn || change is "changed" or "added" ? 2.5 : 1),
                CornerRadius = new CornerRadius(2),
                Child = panel,
            };
            border.SetResourceReference(Border.BackgroundProperty, VsBrushes.ToolWindowBackgroundKey);
            if (change == "added")
            {
                border.BorderBrush = DiagramStyle.Aggregation;
            }
            else if (warn || change == "changed")
            {
                border.BorderBrush = DiagramStyle.Composition;
            }
            else
            {
                border.SetResourceReference(Border.BorderBrushProperty, isRoot ? VsBrushes.HighlightKey : VsBrushes.WindowTextKey);
            }
            border.SetResourceReference(TextElement.ForegroundProperty, VsBrushes.WindowTextKey);
            return border;
        }

        /// <summary>
        /// フローチャートの箱と、#include グラフのシステムヘッダ。
        /// 四角 = 処理、角丸 = 始まり・終わり・return（システムヘッダも角丸を薄く）、六角形 = 分岐。
        /// 分岐をひし形にしないのは、条件の式が長いと、ひし形では文字を入れるのに縦横 2 倍の大きさが要るため。
        /// </summary>
        private FrameworkElement CreateShapedNodeVisual(GraphNode node, GraphKind kind)
        {
            node.Attributes.TryGetValue("role", out var role);
            var isCode = kind == GraphKind.Flowchart && role != "start" && role != "end";
            var text = new TextBlock
            {
                Text = node.Label,
                FontFamily = isCode ? new FontFamily("Consolas") : FontFamily,
                FontSize = isCode ? 12 : 13,
                FontWeight = role is "start" or "root" ? FontWeights.Bold : FontWeights.Normal,
                TextAlignment = node.Shape == NodeShape.Box ? TextAlignment.Left : TextAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
            };

            var content = new StackPanel();
            content.Children.Add(text);
            if (node.Attributes.TryGetValue("detail", out var detail) && !string.IsNullOrEmpty(detail))
            {
                content.Children.Add(new TextBlock { Text = detail, FontSize = 11, Opacity = 0.75, HorizontalAlignment = HorizontalAlignment.Center });
            }

            FrameworkElement visual;
            if (node.Shape == NodeShape.Diamond)
            {
                // 六角形: 文字の大きさを測ってから、左右をとがらせた枠を描く。
                content.Margin = new Thickness(0, 5, 0, 5);
                content.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                var height = content.DesiredSize.Height + 10;
                var point = Math.Min(18, height / 2);
                var width = content.DesiredSize.Width + point * 2 + 8;
                var hexagon = new Polygon
                {
                    Points = new PointCollection
                    {
                        new Point(0, height / 2), new Point(point, 0), new Point(width - point, 0),
                        new Point(width, height / 2), new Point(width - point, height), new Point(point, height),
                    },
                    StrokeThickness = 1.2,
                    StrokeLineJoin = PenLineJoin.Round,
                };
                hexagon.SetResourceReference(Shape.FillProperty, VsBrushes.ToolWindowBackgroundKey);
                hexagon.SetResourceReference(Shape.StrokeProperty, VsBrushes.WindowTextKey);
                var grid = new Grid { Width = width, Height = height };
                grid.Children.Add(hexagon);
                content.HorizontalAlignment = HorizontalAlignment.Center;
                content.VerticalAlignment = VerticalAlignment.Center;
                grid.Children.Add(content);
                visual = grid;
            }
            else
            {
                var rounded = node.Shape is NodeShape.Terminal or NodeShape.Ellipse;
                var border = new Border
                {
                    Child = content,
                    CornerRadius = new CornerRadius(rounded ? 14 : 2),
                    Padding = rounded ? new Thickness(14, 4, 14, 4) : new Thickness(8, 4, 8, 4),
                    BorderThickness = new Thickness(role is "start" or "root" ? 2.5 : role == "warning" ? 2 : 1),
                };
                border.SetResourceReference(Border.BackgroundProperty, VsBrushes.ToolWindowBackgroundKey);
                if (role is "throw" or "warning")
                {
                    border.BorderBrush = DiagramStyle.Composition;
                }
                else
                {
                    border.SetResourceReference(Border.BorderBrushProperty, role is "start" or "root" ? VsBrushes.HighlightKey : VsBrushes.WindowTextKey);
                }

                if (node.Shape == NodeShape.Ellipse && kind == GraphKind.IncludeGraph)
                {
                    // システムヘッダ: 中はたどらないので、目立たせない。
                    border.Opacity = 0.75;
                    text.FontStyle = FontStyles.Italic;
                }

                visual = border;
            }

            visual.SetResourceReference(TextElement.ForegroundProperty, VsBrushes.WindowTextKey);
            var tip = node.Attributes.TryGetValue("full", out var full) ? full
                : node.Attributes.TryGetValue("signature", out var signature) ? signature
                : null;
            if (node.Location is { } location)
            {
                tip = F($"{((tip is null ? "" : tip + "\n"))}{System.IO.Path.GetFileName(location.FilePath)}:{location.Line}（ダブルクリックでコードへ移動）");
            }

            if (tip is not null)
            {
                visual.ToolTip = tip;
                ToolTipService.SetShowDuration(visual, 60_000);
            }

            AttachNavigation(visual, node.Location);
            return visual;
        }

        private static string? Stereotype(GraphNode node, bool isAbstract)
        {
            node.Attributes.TryGetValue("kind", out var kind);
            var words = new List<string>();
            if (kind == "struct")
            {
                words.Add("struct");
            }
            else if (kind == "template")
            {
                words.Add("template");
            }

            if (isAbstract)
            {
                words.Add("abstract");
            }

            return words.Count == 0 ? null : "«" + string.Join(", ", words) + "»";
        }

        private void AttachNavigation(FrameworkElement element, SourceLocation? location)
        {
            if (location is null)
            {
                return;
            }

            element.Cursor = Cursors.Hand;
            element.MouseLeftButtonDown += (_, e) =>
            {
                if (e.ClickCount == 2)
                {
                    NavigateRequested?.Invoke(location);
                    e.Handled = true;
                }
            };
        }

        // ---- 拡大縮小・移動 ----

        private void OnMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) == 0)
            {
                return;
            }

            Zoom *= e.Delta > 0 ? 1.1 : 1 / 1.1;
            e.Handled = true;
        }

        private void OnDragStart(object sender, MouseButtonEventArgs e)
        {
            // ノードの上ではなく、空いているところを押したときだけ動かす。
            if (e.OriginalSource != canvas)
            {
                return;
            }

            dragStart = e.GetPosition(scroll);
            dragStartOffset = new Point(scroll.HorizontalOffset, scroll.VerticalOffset);
            canvas.CaptureMouse();
            canvas.Cursor = Cursors.SizeAll;
        }

        private void OnDragMove(object sender, MouseEventArgs e)
        {
            if (dragStart is not { } start)
            {
                return;
            }

            var now = e.GetPosition(scroll);
            scroll.ScrollToHorizontalOffset(dragStartOffset.X - (now.X - start.X));
            scroll.ScrollToVerticalOffset(dragStartOffset.Y - (now.Y - start.Y));
        }

        private void EndDrag()
        {
            dragStart = null;
            canvas.Cursor = null;
            canvas.ReleaseMouseCapture();
        }
    }
}
