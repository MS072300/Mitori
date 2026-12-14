using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Localizer;

/// <summary>翻訳の鍵 1 つと、最初に出てきた場所。</summary>
internal sealed record TranslationKey(string Key, string Where);

/// <summary>
/// src の下から、L("…")・F($"…")・XAML の {l:T '…'} の鍵を集める。
/// F の鍵は FormattableString.Format と同じ形（値の所が {0}・{1:F0} になったもの）。
/// </summary>
internal static partial class KeyExtractor
{
    public static List<TranslationKey> Collect(string repo)
    {
        var keys = new List<TranslationKey>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var src = Path.Combine(repo, "src");
        foreach (var file in Directory.EnumerateFiles(src, "*.*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            {
                continue;
            }

            var where = Path.GetRelativePath(repo, file);
            IEnumerable<(string Key, int Line)> found = Path.GetExtension(file) switch
            {
                ".cs" => FromCSharp(File.ReadAllText(file)),
                ".xaml" => FromXaml(File.ReadAllText(file)),
                _ => Array.Empty<(string, int)>(),
            };

            foreach (var (key, line) in found)
            {
                if (seen.Add(key))
                {
                    keys.Add(new TranslationKey(key, $"{where}:{line}"));
                }
            }
        }

        return keys;
    }

    public static IEnumerable<(string Key, int Line)> FromCSharp(string text)
    {
        var root = CSharpSyntaxTree.ParseText(text, new CSharpParseOptions(LanguageVersion.Preview)).GetRoot();
        foreach (var call in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (call.Expression is not IdentifierNameSyntax { Identifier.ValueText: "L" or "F" } || call.ArgumentList.Arguments.Count != 1)
            {
                continue;
            }

            var line = call.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            switch (call.ArgumentList.Arguments[0].Expression)
            {
                case LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.StringLiteralExpression):
                    yield return (literal.Token.ValueText, line);
                    break;
                case InterpolatedStringExpressionSyntax interpolated:
                    yield return (FormatOf(interpolated), line);
                    break;
            }
        }
    }

    /// <summary>補間文字列から、FormattableString.Format と同じ文字列を作る。</summary>
    public static string FormatOf(InterpolatedStringExpressionSyntax interpolated)
    {
        var builder = new StringBuilder();
        var index = 0;
        foreach (var content in interpolated.Contents)
        {
            switch (content)
            {
                case InterpolatedStringTextSyntax text:
                    // ValueText は \n などは戻してあるが、{{ }} は {{ }} のまま（Format と同じ形）。
                    builder.Append(text.TextToken.ValueText);
                    break;
                case InterpolationSyntax hole:
                    builder.Append('{').Append(index++);
                    if (hole.AlignmentClause is { } alignment)
                    {
                        builder.Append(',').Append(alignment.Value.ToString());
                    }

                    if (hole.FormatClause is { } format)
                    {
                        builder.Append(':').Append(format.FormatStringToken.ValueText);
                    }

                    builder.Append('}');
                    break;
            }
        }

        return builder.ToString();
    }

    public static IEnumerable<(string Key, int Line)> FromXaml(string text)
    {
        foreach (Match match in XamlKey().Matches(text))
        {
            var line = text.AsSpan(0, match.Index).Count('\n') + 1;
            yield return (XamlRewriter.Unescape(match.Groups[1].Value), line);
        }
    }

    [GeneratedRegex(@"\{l:T '((?:[^'\\]|\\.)*)'\}")]
    private static partial Regex XamlKey();
}
