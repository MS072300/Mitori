using System.Text.RegularExpressions;
using Mitori.Localization;

namespace Mitori.Tests;

/// <summary>
/// 英語の表（src/Mitori.Protocol/Localization/en.json）。
/// 鍵がコードのどこにも無い・英語が無い、は tools/Localizer の check で見る（CI でも動く）。
/// </summary>
[Collection(LanguageSwitching.Name)]
public sealed partial class TranslationTests
{
    [Fact]
    public void TableLoads() => Assert.NotNull(Text.EnglishTable);

    [Fact]
    public void PlaceholdersMatch()
    {
        // F($"…{x}…") の鍵は {0}・{1:F0} を含む。英語の側も同じ番号を同じ書式で使わないと、値が抜けたり例外になったりする。
        var broken = Text.EnglishTable
            .Where(pair => pair.Value.Length > 0 && !Placeholders(pair.Key).SetEquals(Placeholders(pair.Value)))
            .Select(pair => $"{pair.Key} → {pair.Value}")
            .ToList();

        Assert.True(broken.Count == 0, "番号が合っていない: " + string.Join("\n", broken.Take(20)));
    }

    [Fact]
    public void EnglishHasNoJapanese()
    {
        var japanese = Text.EnglishTable
            .Where(pair => pair.Value.Length > 0 && JapaneseText().IsMatch(pair.Value))
            .Select(pair => $"{pair.Key} → {pair.Value}")
            .ToList();

        Assert.True(japanese.Count == 0, "英語に日本語が残っている: " + string.Join("\n", japanese.Take(20)));
    }

    [Fact]
    public void FallsBackToJapaneseWhenMissing()
    {
        var before = Text.Language;
        try
        {
            Text.Language = "en";
            Assert.Equal("この文は表に無い", Text.L("この文は表に無い"));
            Assert.Equal("3 この文も表に無い", Text.F($"{3} この文も表に無い"));
        }
        finally
        {
            Text.Language = before;
        }
    }

    [Fact]
    public void ParsesEscapes()
    {
        var table = StringTable.Parse("{ \"a\\n\\\"b\\\"\": \"x\\u0041\", \"c\": \"\" }");

        Assert.Equal("xA", table["a\n\"b\""]);
        Assert.Equal("", table["c"]);
        Assert.Equal(table, StringTable.Parse(StringTable.Write(table)));
    }

    private static HashSet<string> Placeholders(string format) =>
        Placeholder().Matches(format.Replace("{{", "").Replace("}}", "")).Select(m => m.Value).ToHashSet();

    [GeneratedRegex(@"\{\d+(,-?\d+)?(:[^}]*)?\}")]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"[぀-ヿ一-鿿]")]
    private static partial Regex JapaneseText();
}
