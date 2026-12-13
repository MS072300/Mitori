using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Localizer;

/// <summary>
/// XAML の日本語を {l:T '…'}（Mitori.Infrastructure.TExtension）にする。
/// 属性（Content・ToolTip・Header・Text・Title）と、要素の中の文字（&lt;TextBlock&gt;日本語&lt;/TextBlock&gt;）。
/// </summary>
internal static partial class XamlRewriter
{
    public const string Namespace = "xmlns:l=\"clr-namespace:Mitori.Infrastructure\"";

    public static string Rewrite(string xaml, out int count)
    {
        var changed = 0;

        // 属性: Content="調べる" → Content="{l:T '調べる'}"
        xaml = Attribute().Replace(xaml, match =>
        {
            var raw = match.Groups["value"].Value;
            var value = WebUtility.HtmlDecode(raw);
            if (!Japanese.Contains(value) || raw.StartsWith('{'))
            {
                return match.Value;
            }

            changed++;
            return $"{match.Groups["name"].Value}=\"{{l:T '{EscapeAttribute(value)}'}}\"";
        });

        // 要素の中の文字: <TextBlock …>キー操作</TextBlock> → <TextBlock … Text="{l:T 'キー操作'}"/>
        xaml = ElementText().Replace(xaml, match =>
        {
            var value = WebUtility.HtmlDecode(match.Groups["text"].Value);
            if (!Japanese.Contains(value))
            {
                return match.Value;
            }

            changed++;
            var property = match.Groups["tag"].Value is "TextBlock" or "Run" ? "Text" : "Content";
            return $"<{match.Groups["tag"].Value}{match.Groups["attrs"].Value} {property}=\"{{l:T '{EscapeAttribute(value)}'}}\" />";
        });

        if (changed > 0 && !xaml.Contains(Namespace))
        {
            // 最初の要素の xmlns:x の後に足す。
            var index = xaml.IndexOf("xmlns:x=", StringComparison.Ordinal);
            var end = xaml.IndexOf('"', xaml.IndexOf('"', index) + 1) + 1;
            xaml = xaml.Insert(end, "\n             " + Namespace);
        }

        count = changed;
        return xaml;
    }

    /// <summary>マークアップ拡張の '…' の中: \ と ' と { } を \ で逃がし、XML として &amp; &lt; &quot; を逃がす。</summary>
    private static string EscapeAttribute(string value)
    {
        var builder = new StringBuilder();
        foreach (var c in value)
        {
            builder.Append(c switch
            {
                '\\' => "\\\\",
                '\'' => "\\'",
                '{' => "\\{",
                '}' => "\\}",
                '&' => "&amp;",
                '<' => "&lt;",
                '"' => "&quot;",
                '\n' => "&#10;",
                _ => c.ToString(),
            });
        }

        return builder.ToString();
    }

    /// <summary>XAML の '…' の中から元の文字に戻す（鍵を集めるとき）。</summary>
    public static string Unescape(string value)
    {
        var decoded = WebUtility.HtmlDecode(value);
        var builder = new StringBuilder();
        for (var i = 0; i < decoded.Length; i++)
        {
            if (decoded[i] == '\\' && i + 1 < decoded.Length)
            {
                i++;
            }

            builder.Append(decoded[i]);
        }

        return builder.ToString();
    }

    [GeneratedRegex(@"(?<name>\b(?:Content|ToolTip|Header|Text|Title))=""(?<value>[^""]*)""")]
    private static partial Regex Attribute();

    [GeneratedRegex(@"<(?<tag>TextBlock|Run|Label|Button|CheckBox|RadioButton|ComboBoxItem|ListBoxItem|TabItem)(?<attrs>(?:\s+[\w:.]+=""[^""]*"")*)\s*>(?<text>[^<>]+)</\k<tag>>")]
    private static partial Regex ElementText();
}
