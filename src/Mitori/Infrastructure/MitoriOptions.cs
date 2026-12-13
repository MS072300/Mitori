using System.ComponentModel;
using System.Windows;
using Microsoft.VisualStudio.Shell;
using static Mitori.Localization.Text;

namespace Mitori.Infrastructure
{
    /// <summary>画面と解析の結果の言葉。</summary>
    public enum MitoriLanguage
    {
        /// <summary>Visual Studio の表示言語に合わせる（日本語なら日本語、それ以外は英語）。</summary>
        Auto,
        Japanese,
        English,
    }

    /// <summary>
    /// 「ツール &gt; オプション &gt; Mitori &gt; 全般」。
    /// </summary>
    /// <remarks>
    /// オプションの画面の文字は属性に書くので L() で訳せない。日本語と英語を並べて書く。
    /// 言葉は起動したときに 1 回だけ決める（XAML は開いたときに訳し、解析サーバーには起動時に渡すため）。
    /// </remarks>
    public sealed class MitoriOptions : DialogPage
    {
        private MitoriLanguage loadedLanguage;
        private bool loaded;

        [Category("Mitori")]
        [DisplayName("言語 / Language")]
        [Description("画面と解析の結果の言葉。Auto は Visual Studio の表示言語に合わせる。変えたら Visual Studio を起動し直す。\n"
            + "Language of the UI and analysis results. Auto follows the Visual Studio display language. Restart Visual Studio after changing it.")]
        [DefaultValue(MitoriLanguage.Auto)]
        public MitoriLanguage Language { get; set; } = MitoriLanguage.Auto;

        /// <summary>Text.Language に入れる値（"ja"・"en"。Auto なら null）。</summary>
        public string? LanguageCode => Language switch
        {
            MitoriLanguage.Japanese => Japanese,
            MitoriLanguage.English => English,
            _ => null,
        };

        public override void LoadSettingsFromStorage()
        {
            base.LoadSettingsFromStorage();
            if (!loaded)
            {
                loadedLanguage = Language;
                loaded = true;
            }
        }

        protected override void OnApply(PageApplyEventArgs e)
        {
            base.OnApply(e);
            if (e.ApplyBehavior == ApplyKind.Apply && Language != loadedLanguage)
            {
                MessageBox.Show(
                    L("言葉は Visual Studio を起動し直すと変わります。"),
                    "Mitori",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                loadedLanguage = Language;
            }
        }
    }
}
