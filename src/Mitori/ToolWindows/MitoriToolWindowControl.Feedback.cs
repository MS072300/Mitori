using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Xml.Linq;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.PlatformUI;
using static Mitori.Localization.Text;

namespace Mitori.ToolWindows
{
    /// <summary>
    /// 「使い方」タブの最後の「不具合・要望」: GitHub の Issue の画面を、バージョンなどを書き込んだ状態でブラウザに開く。
    /// </summary>
    /// <remarks>
    /// 報告に要るのに、本人は調べ方を知らないことが多い値（Mitori と VS のバージョン・言葉）を URL で渡す。
    /// GitHub の Issue のフォームは、URL の <c>?template=…&amp;欄の id=値</c> で欄を埋められる
    /// （欄の id は .github/ISSUE_TEMPLATE/bug_report.yml・feature_request.yml の <c>id</c>）。
    /// 渡すのはバージョンと言葉だけ。ファイルの場所やコードは、本人が選んで貼るまで送らない。
    /// </remarks>
    public partial class MitoriToolWindowControl
    {
        private const string RepositoryUrl = "https://github.com/MS072300/Mitori";

        private void AddHelpFeedback()
        {
            AddHelpHeading(L("不具合・要望"));
            AddHelpText(L("おかしな結果・動かない所・ほしい機能は、GitHub の Issue に送ってください（GitHub のアカウントが要ります）。日本語でも英語でも書けます。"));
            AddHelpLink(KnownMonikers.StatusError, L("不具合を報告する"), L("Mitori・Visual Studio のバージョンと言葉を書き込んだ状態で開く"), () => OpenIssue("bug_report.yml"));
            AddHelpLink(KnownMonikers.IntellisenseLightBulb, L("要望を送る"), L("こうしてほしい・こういう機能がほしい"), () => OpenIssue("feature_request.yml"));
            AddHelpLink(KnownMonikers.Web, L("詳しい使い方（README）"), L("各機能の細かい決まり・出ないもの"), () => OpenUrl(IsJapanese ? RepositoryUrl + "#readme" : RepositoryUrl + "/blob/main/README.en.md"));
            AddHelpText(F($"Mitori {MitoriVersion()}・{VisualStudioVersion()}"));
        }

        /// <summary>アイコン・リンク・薄い説明の 1 行。</summary>
        private void AddHelpLink(Microsoft.VisualStudio.Imaging.Interop.ImageMoniker icon, string text, string note, Action open)
        {
            var link = new Hyperlink(new Run(text)) { ToolTip = note };
            link.SetResourceReference(TextElement.ForegroundProperty, EnvironmentColors.ControlLinkTextBrushKey);
            link.Click += (_, _) => open();

            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4, 3, 0, 3) };
            row.Children.Add(new Microsoft.VisualStudio.Imaging.CrispImage { Moniker = icon, Width = 16, Height = 16, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(new TextBlock(link) { VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(new TextBlock { Text = Gap + note, Opacity = 0.6, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
            HelpPanel.Children.Add(row);
        }

        private static void OpenIssue(string template)
        {
            var url = RepositoryUrl + "/issues/new?template=" + template
                + "&mitori-version=" + Uri.EscapeDataString(MitoriVersion());
            if (template == "bug_report.yml")
            {
                url += "&vs-version=" + Uri.EscapeDataString(VisualStudioVersion())
                    + "&language=" + Uri.EscapeDataString(IsJapanese ? "Japanese" : "English");
            }

            OpenUrl(url);
        }

        private static void OpenUrl(string url)
        {
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                // ブラウザが開けないときは、自分で開けるよう URL を見せる。
                Clipboard.SetText(url);
                MessageBox.Show(F($"ブラウザを開けませんでした。URL をクリップボードにコピーしました。\n{url}"), "Mitori", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        /// <summary>
        /// 入っている Mitori のバージョン（DLL の横の extension.vsixmanifest の Identity Version）。
        /// DLL のバージョンは上げ忘れやすく、Marketplace に出ている番号と食い違うため、マニフェストを読む。
        /// </summary>
        private static string MitoriVersion()
        {
            try
            {
                var folder = Path.GetDirectoryName(typeof(MitoriToolWindowControl).Assembly.Location);
                var manifest = folder is null ? null : Path.Combine(folder, "extension.vsixmanifest");
                if (manifest is not null && File.Exists(manifest))
                {
                    var version = XDocument.Load(manifest).Descendants().FirstOrDefault(e => e.Name.LocalName == "Identity")?.Attribute("Version")?.Value;
                    if (!string.IsNullOrEmpty(version))
                    {
                        return version!;
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Xml.XmlException)
            {
            }

            return typeof(MitoriToolWindowControl).Assembly.GetName().Version?.ToString() ?? "?";
        }

        /// <summary>動いている Visual Studio のバージョン（devenv.exe の製品バージョン。例: 18.1.11312.151）。</summary>
        private static string VisualStudioVersion()
        {
            try
            {
                using var process = Process.GetCurrentProcess();
                var version = process.MainModule?.FileVersionInfo.ProductVersion;
                return string.IsNullOrEmpty(version) ? "Visual Studio" : "Visual Studio " + version;
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                return "Visual Studio";
            }
        }
    }
}
