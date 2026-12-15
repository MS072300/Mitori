using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Mitori.Analysis;
using static Mitori.Localization.Text;

namespace Mitori.ToolWindows
{
    /// <summary>
    /// .NET 10 のランタイムが無いときに、ウィンドウの一番上に出す帯。
    /// </summary>
    /// <remarks>
    /// ふつうの版は、使う人が .NET 10 のランタイムを入れておく必要がある。無いままだと、
    /// ボタンを押して初めて失敗が分かるので、開いた時点で知らせる。
    /// 入れた後は「もう一度確かめる」で消える（解析サーバーは押したときに起動するので、VS の起動し直しは要らない）。
    /// </remarks>
    public partial class MitoriToolWindowControl
    {
        private const string RuntimeDownloadUrl = "https://dotnet.microsoft.com/download/dotnet/10.0";

        private void CheckRuntime()
        {
            if (DotnetRuntime.IsAvailableFor(AnalyzerClient.DefaultExecutablePath))
            {
                RuntimeBanner.Visibility = Visibility.Collapsed;
                return;
            }

            var text = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
            text.Inlines.Add(new Run(L("解析に使う .NET 10 のランタイムが入っていません。このままでは図や一覧が出ません。")) { FontWeight = FontWeights.SemiBold });
            text.Inlines.Add(new LineBreak());
            text.Inlines.Add(new Run(L("「.NET Runtime 10」の x64 を入れてください。") + " "));
            text.Inlines.Add(BannerLink(L("ダウンロードの画面を開く"), () => OpenUrl(RuntimeDownloadUrl)));
            text.Inlines.Add(new Run(Gap));
            text.Inlines.Add(BannerLink(L("入れたので、もう一度確かめる"), CheckRuntime));
            text.Inlines.Add(new LineBreak());
            text.Inlines.Add(new Run(L("ランタイムを入れたくないときは、ランタイム入りの版（Mitori-dotnet-included.vsix）を入れ直すと、そのまま動きます。") + " ") { FontSize = 11 });
            text.Inlines.Add(BannerLink(L("配布している所を開く"), () => OpenUrl(RepositoryUrl + "/releases/latest")));

            var row = new DockPanel();
            var icon = new CrispImage { Moniker = KnownMonikers.StatusWarning, Width = 16, Height = 16, Margin = new Thickness(0, 1, 8, 0), VerticalAlignment = VerticalAlignment.Top };
            DockPanel.SetDock(icon, Dock.Left);
            row.Children.Add(icon);
            row.Children.Add(text);

            RuntimeBanner.Child = row;
            RuntimeBanner.SetResourceReference(Border.BackgroundProperty, VsBrushes.InfoBackgroundKey);
            RuntimeBanner.SetResourceReference(TextElement.ForegroundProperty, VsBrushes.InfoTextKey);
            RuntimeBanner.Visibility = Visibility.Visible;
        }

        private static Hyperlink BannerLink(string text, System.Action onClick)
        {
            var link = new Hyperlink(new Run(text));
            link.SetResourceReference(TextElement.ForegroundProperty, EnvironmentColors.ControlLinkTextBrushKey);
            link.Click += (_, _) => onClick();
            return link;
        }
    }
}
