using System;
using System.Windows.Markup;

namespace Mitori.Infrastructure
{
    /// <summary>
    /// XAML の中の文字を、今の言葉（日本語・英語）にする。<c>Content="{l:T '調べる'}"</c> のように書く。
    /// </summary>
    /// <remarks>
    /// 鍵は日本語の文そのもの（<see cref="Mitori.Localization.Text"/>）。英語は Mitori.Protocol/Localization/en.json。
    /// XAML を読むときに 1 回だけ訳す（言葉を変えたら、ツールウィンドウを開き直す）。
    /// </remarks>
    [MarkupExtensionReturnType(typeof(string))]
    public sealed class TExtension : MarkupExtension
    {
        public TExtension()
        {
        }

        public TExtension(string text)
        {
            Text = text;
        }

        [ConstructorArgument("text")]
        public string Text { get; set; } = "";

        public override object ProvideValue(IServiceProvider serviceProvider) => Localization.Text.L(Text);
    }
}
