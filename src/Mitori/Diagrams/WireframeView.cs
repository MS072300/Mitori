using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using static Mitori.Localization.Text;

namespace Mitori.Diagrams
{
    /// <summary>
    /// 「バッファ」タブの絵: 読んだ頂点を三角形の線で描く。ドラッグで回す・ホイールで拡大・クリックで近い頂点を選ぶ。
    /// おかしい三角形（面積 0・範囲の外の番号）は赤、印の付いた頂点は橙、選んだ頂点は丸で囲む。
    /// </summary>
    /// <remarks>描くのはデータを入れたときと、回したときだけ（ゲームが動いていても何もしない）。</remarks>
    internal sealed class WireframeView : FrameworkElement
    {
        private const int MaxEdges = 300000;
        private const int MaxPoints = 30000;
        private const double Padding = 16;

        private double[][] positions = Array.Empty<double[]>();
        private int[] triangles = Array.Empty<int>();
        private HashSet<int> badTriangles = new HashSet<int>();
        private HashSet<int> markedVertices = new HashSet<int>();
        private Point[] projected = Array.Empty<Point>();
        private double yaw = 30;
        private double pitch = 20;
        private double zoom = 1;
        private Point? dragStart;
        private bool dragged;

        public WireframeView()
        {
            ClipToBounds = true;
            Cursor = Cursors.SizeAll;
            Focusable = true;
        }

        /// <summary>頂点をクリックしたとき（頂点の番号）。</summary>
        public event Action<int>? VertexClicked;

        public string Message { get; set; } = "";

        public int Selected { get; private set; } = -1;

        public void SetMesh(double[][] values, int[]? positionColumns, int[] triangleIndices, HashSet<int> bad, HashSet<int> marked)
        {
            positions = new double[values.Length][];
            for (var i = 0; i < values.Length; i++)
            {
                positions[i] = positionColumns is null
                    ? new[] { 0.0, 0.0, 0.0 }
                    : new[] { Finite(values[i][positionColumns[0]]), Finite(values[i][positionColumns[1]]), Finite(values[i][positionColumns[2]]) };
            }

            triangles = positionColumns is null ? Array.Empty<int>() : triangleIndices;
            badTriangles = bad;
            markedVertices = marked;
            Selected = -1;
            zoom = 1;
            InvalidateVisual();
        }

        public void Clear(string message)
        {
            positions = Array.Empty<double[]>();
            triangles = Array.Empty<int>();
            Message = message;
            Selected = -1;
            InvalidateVisual();
        }

        public void Select(int vertex)
        {
            Selected = vertex;
            InvalidateVisual();
        }

        /// <summary>向きを決める（0 = 斜め・1 = 正面・2 = 上から・3 = 横から。「向き」の選択肢の順）。</summary>
        public void View(int index)
        {
            (yaw, pitch) = index switch
            {
                1 => (0.0, 0.0),
                2 => (0.0, 90.0),
                3 => (90.0, 0.0),
                _ => (30.0, 20.0),
            };
            zoom = 1;
            InvalidateVisual();
        }

        private static double Finite(double value) => double.IsNaN(value) || double.IsInfinity(value) ? 0 : value;

        protected override void OnRender(DrawingContext dc)
        {
            var width = ActualWidth;
            var height = ActualHeight;
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, width, height));
            var foreground = TextElement.GetForeground(this) ?? Brushes.Gray;
            if (positions.Length == 0 || width < 40 || height < 40)
            {
                dc.DrawText(Text(Message, foreground, 12), new Point(8, 8));
                return;
            }

            // 回す（y 軸のまわりに yaw、x 軸のまわりに pitch）。画面の上が +y。
            var cy = Math.Cos(yaw * Math.PI / 180);
            var sy = Math.Sin(yaw * Math.PI / 180);
            var cp = Math.Cos(pitch * Math.PI / 180);
            var sp = Math.Sin(pitch * Math.PI / 180);
            var rotated = new Point[positions.Length];
            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            for (var i = 0; i < positions.Length; i++)
            {
                var p = positions[i];
                var x = p[0] * cy - p[2] * sy;
                var z = p[0] * sy + p[2] * cy;
                var y = p[1] * cp - z * sp;
                rotated[i] = new Point(x, y);
                minX = Math.Min(minX, x);
                maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y);
                maxY = Math.Max(maxY, y);
            }

            var spanX = Math.Max(maxX - minX, 1e-9);
            var spanY = Math.Max(maxY - minY, 1e-9);
            var scale = Math.Min((width - Padding * 2) / spanX, (height - Padding * 2) / spanY) * zoom;
            var centerX = (minX + maxX) / 2;
            var centerY = (minY + maxY) / 2;
            projected = new Point[rotated.Length];
            for (var i = 0; i < rotated.Length; i++)
            {
                projected[i] = new Point(width / 2 + (rotated[i].X - centerX) * scale, height / 2 - (rotated[i].Y - centerY) * scale);
            }

            var normalPen = new Pen(foreground, 0.6) { };
            normalPen.Freeze();
            var badPen = new Pen(Brushes.Red, 1.8);
            badPen.Freeze();
            var normal = new StreamGeometry();
            var bad = new StreamGeometry();
            var edges = 0;
            using (var good = normal.Open())
            using (var wrong = bad.Open())
            {
                for (var t = 0; t + 2 < triangles.Length && edges < MaxEdges; t += 3)
                {
                    var a = triangles[t];
                    var b = triangles[t + 1];
                    var c = triangles[t + 2];
                    if (a < 0 || b < 0 || c < 0)
                    {
                        continue;
                    }

                    var context = badTriangles.Contains(t / 3) ? wrong : good;
                    context.BeginFigure(projected[a], false, true);
                    context.LineTo(projected[b], true, false);
                    context.LineTo(projected[c], true, false);
                    edges += 3;
                }
            }

            normal.Freeze();
            bad.Freeze();
            dc.DrawGeometry(null, normalPen, normal);
            dc.DrawGeometry(null, badPen, bad);

            if (triangles.Length == 0)
            {
                for (var i = 0; i < projected.Length && i < MaxPoints; i++)
                {
                    dc.DrawRectangle(foreground, null, new Rect(projected[i].X - 1, projected[i].Y - 1, 2, 2));
                }
            }

            var marked = 0;
            foreach (var v in markedVertices)
            {
                if (v >= 0 && v < projected.Length && marked++ < 3000)
                {
                    dc.DrawEllipse(Brushes.Orange, null, projected[v], 2.5, 2.5);
                }
            }

            if (Selected >= 0 && Selected < projected.Length)
            {
                var ring = new Pen(Brushes.DeepSkyBlue, 2);
                dc.DrawEllipse(null, ring, projected[Selected], 6, 6);
                var p = positions[Selected];
                dc.DrawText(Text($"#{Selected} ({Format(p[0])}, {Format(p[1])}, {Format(p[2])})", foreground, 11), new Point(projected[Selected].X + 8, projected[Selected].Y - 8));
            }

            var info = F($"頂点 {positions.Length}・三角形 {triangles.Length / 3}{((edges >= MaxEdges ? L("（多いので途中まで）") : ""))}　ドラッグで回す・ホイールで拡大・クリックで頂点を選ぶ");
            dc.DrawText(Text(info, foreground, 11), new Point(6, height - 18));
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonDown(e);
            dragStart = e.GetPosition(this);
            dragged = false;
            CaptureMouse();
            Focus();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (dragStart is not { } start || e.LeftButton != MouseButtonState.Pressed)
            {
                return;
            }

            var now = e.GetPosition(this);
            if (!dragged && (Math.Abs(now.X - start.X) + Math.Abs(now.Y - start.Y)) < 4)
            {
                return;
            }

            dragged = true;
            yaw += (now.X - start.X) * 0.5;
            pitch = Math.Max(-90, Math.Min(90, pitch + (now.Y - start.Y) * 0.5));
            dragStart = now;
            InvalidateVisual();
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonUp(e);
            ReleaseMouseCapture();
            var clicked = !dragged;
            dragStart = null;
            if (!clicked || projected.Length == 0)
            {
                return;
            }

            var at = e.GetPosition(this);
            var best = -1;
            var bestDistance = 12.0 * 12.0;
            for (var i = 0; i < projected.Length; i++)
            {
                var dx = projected[i].X - at.X;
                var dy = projected[i].Y - at.Y;
                var d = dx * dx + dy * dy;
                if (d < bestDistance)
                {
                    best = i;
                    bestDistance = d;
                }
            }

            if (best >= 0)
            {
                Select(best);
                VertexClicked?.Invoke(best);
            }
        }

        protected override void OnMouseWheel(MouseWheelEventArgs e)
        {
            base.OnMouseWheel(e);
            zoom = Math.Max(0.1, Math.Min(50, zoom * (e.Delta > 0 ? 1.2 : 1 / 1.2)));
            InvalidateVisual();
            e.Handled = true;
        }

        private FormattedText Text(string text, Brush brush, double size) =>
            new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), size, brush,
                VisualTreeHelper.GetDpi(this).PixelsPerDip);

        private static string Format(double value) =>
            Math.Abs(value) >= 1e5 || (Math.Abs(value) < 1e-3 && value != 0) ? value.ToString("G4", CultureInfo.InvariantCulture) : value.ToString("0.###", CultureInfo.InvariantCulture);
    }
}
