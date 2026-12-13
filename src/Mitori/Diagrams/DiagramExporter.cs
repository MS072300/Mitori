using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Mitori.Protocol.Graphs;
using Microsoft.VisualStudio.Shell;
using static Mitori.Localization.Text;

namespace Mitori.Diagrams
{
    /// <summary>
    /// 図の書き出し: Mermaid の文（Markdown に貼ると図になる）と、画像（PNG）。クラス図と呼び出しグラフで共通。
    /// </summary>
    /// <remarks>
    /// どれも、結果を一行の文で返す（ツールウィンドウの説明欄に出す）。失敗しても例外にせず、理由を返す。
    /// </remarks>
    internal static class DiagramExporter
    {
        /// <summary>Mermaid を Markdown の形（```mermaid で囲む）でクリップボードへ。GitHub・Notion・Obsidian などに貼ればそのまま図になる。</summary>
        public static string CopyMermaid(GraphCanvas canvas)
        {
            if (canvas.CurrentGraph is not { } graph)
            {
                return L("書き出す図がありません。先に図を出してください。");
            }

            return TrySetClipboard(() => Clipboard.SetText(MermaidWriter.WriteMarkdown(graph)))
                ?? F($"Mermaid をコピーしました（{graph.Nodes.Count} 個）。Markdown に貼ると図になります。");
        }

        /// <summary>画像をクリップボードへ。資料や Slack・Discord にそのまま貼れる。</summary>
        public static string CopyImage(GraphCanvas canvas)
        {
            if (canvas.RenderImage() is not { } image)
            {
                return L("書き出す図がありません。先に図を出してください。");
            }

            return TrySetClipboard(() => Clipboard.SetImage(image))
                ?? F($"画像をコピーしました（{image.PixelWidth} × {image.PixelHeight}）。");
        }

        /// <summary>ファイルに保存する。拡張子で形式を決める: .png = 画像、.md = Markdown、それ以外 = Mermaid の文だけ。</summary>
        public static string? SaveAs(GraphCanvas canvas)
        {
            if (canvas.CurrentGraph is not { } graph)
            {
                return L("書き出す図がありません。先に図を出してください。");
            }

            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = L("図を保存"),
                Filter = L("PNG 画像 (*.png)|*.png|Markdown（Mermaid 入り）(*.md)|*.md|Mermaid (*.mmd)|*.mmd"),
                FileName = SafeFileName(graph.Title),
                AddExtension = true,
                DefaultExt = ".png",
            };

            if (dialog.ShowDialog() != true)
            {
                return null;
            }

            var path = dialog.FileName;
            try
            {
                switch (Path.GetExtension(path).ToLowerInvariant())
                {
                    case ".png":
                        if (canvas.RenderImage() is not { } image)
                        {
                            return L("画像を作れませんでした。");
                        }

                        var encoder = new PngBitmapEncoder();
                        encoder.Frames.Add(BitmapFrame.Create(image));
                        using (var file = File.Create(path))
                        {
                            encoder.Save(file);
                        }

                        break;

                    case ".md":
                        File.WriteAllText(path, $"# {graph.Title}\n\n" + MermaidWriter.WriteMarkdown(graph), new UTF8Encoding(false));
                        break;

                    default:
                        File.WriteAllText(path, MermaidWriter.Write(graph), new UTF8Encoding(false));
                        break;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return F($"保存できませんでした: {e.Message}");
            }

            return F($"保存しました: {path}");
        }

        // ---- GraphCanvas 以外の図（シーケンス図・N-S チャート・タイミング図） ----

        /// <summary>画面の要素をそのまま画像にする（今のテーマの背景色で塗ってから）。まだ描いていなければ null。</summary>
        public static BitmapSource? RenderElement(FrameworkElement? element, double resolution = 2.0)
        {
            if (element is null || element.ActualWidth <= 0 || element.ActualHeight <= 0)
            {
                return null;
            }

            var width = element.ActualWidth;
            var height = element.ActualHeight;
            var factor = Math.Max(0.25, Math.Min(resolution, Math.Sqrt(40_000_000 / (width * height))));
            var bounds = new Rect(0, 0, width, height);
            var visual = new DrawingVisual();
            using (var context = visual.RenderOpen())
            {
                var background = element.TryFindResource(VsBrushes.ToolWindowBackgroundKey) as Brush ?? Brushes.White;
                context.DrawRectangle(background, null, bounds);
                context.DrawRectangle(new VisualBrush(element) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top }, null, bounds);
            }

            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(width * factor), (int)Math.Ceiling(height * factor), 96 * factor, 96 * factor, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            bitmap.Freeze();
            return bitmap;
        }

        public static string CopyElementImage(FrameworkElement? element)
        {
            if (RenderElement(element) is not { } image)
            {
                return L("書き出す図がありません。先に図を出してください。");
            }

            return TrySetClipboard(() => Clipboard.SetImage(image))
                ?? F($"画像をコピーしました（{image.PixelWidth} × {image.PixelHeight}）。");
        }

        /// <summary>PNG で保存する。mermaid があれば Markdown・Mermaid でも保存できる。</summary>
        public static string? SaveElement(FrameworkElement? element, string title, string? mermaid)
        {
            if (RenderElement(element) is not { } image)
            {
                return L("書き出す図がありません。先に図を出してください。");
            }

            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = L("図を保存"),
                Filter = mermaid is null
                    ? L("PNG 画像 (*.png)|*.png")
                    : L("PNG 画像 (*.png)|*.png|Markdown（Mermaid 入り）(*.md)|*.md|Mermaid (*.mmd)|*.mmd"),
                FileName = SafeFileName(title),
                AddExtension = true,
                DefaultExt = ".png",
            };

            if (dialog.ShowDialog() != true)
            {
                return null;
            }

            var path = dialog.FileName;
            try
            {
                switch (Path.GetExtension(path).ToLowerInvariant())
                {
                    case ".md" when mermaid is not null:
                        File.WriteAllText(path, $"# {title}\n\n```mermaid\n{mermaid}```\n", new UTF8Encoding(false));
                        break;

                    case ".mmd" when mermaid is not null:
                        File.WriteAllText(path, mermaid, new UTF8Encoding(false));
                        break;

                    default:
                        var encoder = new PngBitmapEncoder();
                        encoder.Frames.Add(BitmapFrame.Create(image));
                        using (var file = File.Create(path))
                        {
                            encoder.Save(file);
                        }

                        break;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return F($"保存できませんでした: {e.Message}");
            }

            return F($"保存しました: {path}");
        }

        public static string CopyText(string text, string done) => TrySetClipboard(() => Clipboard.SetText(text)) ?? done;

        /// <summary>ほかのアプリがクリップボードを使っていると失敗することがある。そのときは理由を返す。</summary>
        private static string? TrySetClipboard(Action set)
        {
            try
            {
                set();
                return null;
            }
            catch (ExternalException e)
            {
                return F($"クリップボードを使えませんでした（ほかのアプリが使用中かもしれません）: {e.Message}");
            }
        }

        /// <summary>"Game::Tick(float) の呼び出しグラフ" → "Game_Tick(float) の呼び出しグラフ"。ファイル名に使えない文字を置き換える。</summary>
        private static string SafeFileName(string title)
        {
            var invalid = Path.GetInvalidFileNameChars();
            var name = new string(title.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Replace("__", "_").Trim();
            return string.IsNullOrEmpty(name) ? "diagram" : name;
        }
    }
}
