using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Localizer;

/// <summary>
/// 日本語を含む文字列を、L("…")・F($"…") で包む。
/// </summary>
/// <remarks>
/// 包まないもの（包むとコンパイルできない・意味が変わるもの）は包まずに報告する:
/// const・属性・case やパターン・引数の既定値・比べる所（== や StartsWith の引数）・正規表現・
/// Key や Id など「データの鍵」になる所。
/// "…" + x + "…" の連結は、1 つの補間文字列 F($"…{x}…") にまとめる（英語で語順を変えられるように）。
/// </remarks>
internal sealed class CSharpRewriter : CSharpSyntaxRewriter
{
    private static readonly HashSet<string> CompareMethods = new(StringComparer.Ordinal)
    {
        "Equals", "Contains", "StartsWith", "EndsWith", "IndexOf", "LastIndexOf", "Replace", "Split",
        "ContainsKey", "TryGetValue", "Remove", "Trim", "TrimStart", "TrimEnd", "IndexOfAny",
    };

    private static readonly HashSet<string> RegexMethods = new(StringComparer.Ordinal)
    {
        "Match", "Matches", "IsMatch", "Replace", "Split",
    };

    private static readonly HashSet<string> KeyNames = new(StringComparer.Ordinal)
    {
        "Key", "Id", "Tag", "Kind", "StateName", "Category", "Marker", "Group", "GroupKey",
    };

    private readonly string file;
    private readonly Report report;

    private CSharpRewriter(string file, Report report)
    {
        this.file = file;
        this.report = report;
    }

    public static string Rewrite(string text, string file, Report report)
    {
        var tree = CSharpSyntaxTree.ParseText(text, new CSharpParseOptions(LanguageVersion.Preview));
        var root = tree.GetRoot();
        var rewritten = new CSharpRewriter(file, report).Visit(root)!;
        if (rewritten == root)
        {
            return text;
        }

        var result = rewritten.ToFullString();
        return EnsureUsing(result);
    }

    public override SyntaxNode? VisitLiteralExpression(LiteralExpressionSyntax node)
    {
        if (node.Kind() == SyntaxKind.CharacterLiteralExpression && Japanese.HasFullWidthPunctuation(node.Token.ValueText))
        {
            report.Add("文字（char）の全角の記号", Where(node));
            return node;
        }

        if (node.Kind() != SyntaxKind.StringLiteralExpression)
        {
            return node;
        }

        var value = node.Token.ValueText;
        if (!Japanese.Contains(value))
        {
            if (Japanese.HasFullWidthPunctuation(value))
            {
                report.Add("全角の記号だけの文字列", Where(node));
            }

            return node;
        }

        if (Skip(node) is { } reason)
        {
            report.Add(reason, Where(node));
            return node;
        }

        if (node.Token.IsKind(SyntaxKind.MultiLineRawStringLiteralToken) || node.Token.IsKind(SyntaxKind.SingleLineRawStringLiteralToken))
        {
            report.Add("生の文字列（\"\"\"）", Where(node));
            return node;
        }

        report.Wrapped++;
        return Wrap("L", node);
    }

    public override SyntaxNode? VisitInterpolatedStringExpression(InterpolatedStringExpressionSyntax node)
    {
        if (!HasJapaneseText(node))
        {
            return base.VisitInterpolatedStringExpression(node);
        }

        if (Skip(node) is { } reason)
        {
            report.Add(reason, Where(node));
            return base.VisitInterpolatedStringExpression(node);
        }

        var visited = (InterpolatedStringExpressionSyntax)base.VisitInterpolatedStringExpression(node)!;
        if (visited.StringStartToken.Text.Contains("\"\"\""))
        {
            report.Add("生の補間文字列（$\"\"\"）", Where(node));
            return visited;
        }

        report.Wrapped++;
        return Wrap("F", visited.WithoutTrivia()).WithTriviaFrom(node);
    }

    public override SyntaxNode? VisitBinaryExpression(BinaryExpressionSyntax node)
    {
        if (!node.IsKind(SyntaxKind.AddExpression) || IsInsideConcatenation(node))
        {
            return base.VisitBinaryExpression(node);
        }

        var operands = new List<ExpressionSyntax>();
        Flatten(node, operands);

        // x + "…" は x が何の型でも文字列の連結。a + b + "…" は a + b が数の足し算かもしれないので触らない。
        var firstString = operands.FindIndex(IsStringLike);
        if (!operands.Any(IsJapaneseString) || firstString < 0 || firstString > 1)
        {
            if (operands.Any(IsJapaneseString))
            {
                report.Add("連結の先頭 2 つが文字列でない（そのまま包んだ。語順を見る）", Where(node));
            }

            return base.VisitBinaryExpression(node);
        }

        if (Skip(node) is { } reason)
        {
            report.Add(reason, Where(node));
            return node;
        }

        if (operands.Any(o => o is InterpolatedStringExpressionSyntax i && i.StringStartToken.Text.Contains("\"\"\"")))
        {
            report.Add("連結に生の文字列", Where(node));
            return base.VisitBinaryExpression(node);
        }

        // "…" + x + $"…{y}…" → $"…{x}…{y}…"
        var builder = new StringBuilder("$\"");
        foreach (var operand in operands)
        {
            switch (operand)
            {
                case LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.StringLiteralExpression) || literal.IsKind(SyntaxKind.CharacterLiteralExpression):
                    builder.Append(EscapeForInterpolation(literal.Token.ValueText));
                    break;
                case InterpolatedStringExpressionSyntax interpolated:
                    foreach (var content in interpolated.Contents)
                    {
                        if (content is InterpolatedStringTextSyntax text)
                        {
                            // 補間文字列の ValueText は \n などは戻してあるが、{{ }} は {{ }} のまま。
                            builder.Append(EscapeForInterpolation(text.TextToken.ValueText, doubleBraces: false));
                        }
                        else
                        {
                            builder.Append(content.ToString());
                        }
                    }

                    break;
                default:
                    builder.Append('{').Append(Hole(operand)).Append('}');
                    break;
            }
        }

        builder.Append('"');
        var merged = (InterpolatedStringExpressionSyntax)SyntaxFactory.ParseExpression(builder.ToString());
        report.Concatenations++;
        var visited = (InterpolatedStringExpressionSyntax)base.VisitInterpolatedStringExpression(merged)!;
        report.Wrapped++;
        return Wrap("F", visited).WithTriviaFrom(node);
    }

    /// <summary>包まない理由。null なら包む。</summary>
    private static string? Skip(ExpressionSyntax node)
    {
        for (SyntaxNode? current = node.Parent, child = node; current is not null; child = current, current = current.Parent)
        {
            switch (current)
            {
                case InvocationExpressionSyntax invocation when Name(invocation.Expression) is "L" or "F" or "nameof":
                    return "もう包んである";
                case AttributeSyntax:
                    return "属性";
                case FieldDeclarationSyntax field when field.Modifiers.Any(SyntaxKind.ConstKeyword):
                    return "const（表示する所で L(…) が要る）";
                case LocalDeclarationStatementSyntax local when local.Modifiers.Any(SyntaxKind.ConstKeyword):
                    return "const（表示する所で L(…) が要る）";
                case CaseSwitchLabelSyntax or ConstantPatternSyntax or CasePatternSwitchLabelSyntax:
                    return "case・パターン";
                case ParameterSyntax:
                    return "引数の既定値";
                case BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.EqualsExpression) || binary.IsKind(SyntaxKind.NotEqualsExpression):
                    return "== で比べている";
                case ArgumentSyntax argument when argument.Parent?.Parent is InvocationExpressionSyntax call:
                {
                    var name = Name(call.Expression);
                    if (name is not null && call.Expression.ToString().Contains("Regex") && RegexMethods.Contains(name))
                    {
                        return "正規表現";
                    }

                    if (name is not null && CompareMethods.Contains(name))
                    {
                        return $"{name} の引数（データと比べている）";
                    }

                    break;
                }

                case ArgumentSyntax argument when argument.Parent?.Parent is ObjectCreationExpressionSyntax creation
                    && creation.Type.ToString().Contains("Regex"):
                    return "正規表現";
                case AssignmentExpressionSyntax assignment when assignment.Right == child && Name(assignment.Left) is { } left && KeyNames.Contains(left):
                    return $"{left} に入れている（データの鍵かもしれない）";
                case InitializerExpressionSyntax initializer when initializer.Parent is ImplicitElementAccessSyntax:
                    return "辞書の鍵";
                case ImplicitElementAccessSyntax or ElementAccessExpressionSyntax when child is BracketedArgumentListSyntax:
                    return "[ ] の中（辞書の鍵）";
                case StatementSyntax or MemberDeclarationSyntax:
                    return null;
            }
        }

        return null;
    }

    private static string? Name(ExpressionSyntax expression) => expression switch
    {
        IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
        GenericNameSyntax generic => generic.Identifier.ValueText,
        MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
        MemberBindingExpressionSyntax binding => binding.Name.Identifier.ValueText,
        _ => null,
    };

    private static bool HasJapaneseText(InterpolatedStringExpressionSyntax node) =>
        node.Contents.OfType<InterpolatedStringTextSyntax>().Any(t => Japanese.Contains(t.TextToken.ValueText));

    private static bool IsJapaneseString(ExpressionSyntax expression) => expression switch
    {
        LiteralExpressionSyntax literal => literal.IsKind(SyntaxKind.StringLiteralExpression) && Japanese.Contains(literal.Token.ValueText),
        InterpolatedStringExpressionSyntax interpolated => HasJapaneseText(interpolated),
        _ => false,
    };

    private static bool IsStringLike(ExpressionSyntax expression) =>
        expression is InterpolatedStringExpressionSyntax
        || (expression is LiteralExpressionSyntax literal && literal.IsKind(SyntaxKind.StringLiteralExpression));

    private static bool IsInsideConcatenation(BinaryExpressionSyntax node) =>
        node.Parent is BinaryExpressionSyntax parent && parent.IsKind(SyntaxKind.AddExpression) && parent.Left == node;

    private static void Flatten(ExpressionSyntax expression, List<ExpressionSyntax> operands)
    {
        if (expression is BinaryExpressionSyntax binary && binary.IsKind(SyntaxKind.AddExpression))
        {
            Flatten(binary.Left, operands);
            operands.Add(binary.Right);
            return;
        }

        operands.Add(expression);
    }

    /// <summary>補間の穴に入れる式。単純なもの以外は ( ) で囲む（? : や : の書式と混ざらないように）。</summary>
    private static string Hole(ExpressionSyntax expression)
    {
        var text = expression.WithoutTrivia().ToString();
        var simple = expression is IdentifierNameSyntax or MemberAccessExpressionSyntax or InvocationExpressionSyntax
            or ElementAccessExpressionSyntax or ParenthesizedExpressionSyntax or LiteralExpressionSyntax;
        return simple && !text.Contains(':') && !text.Contains('?') && !text.Contains('"') ? text : $"({text})";
    }

    private static string EscapeForInterpolation(string text, bool doubleBraces = true)
    {
        var builder = new StringBuilder();
        foreach (var c in text)
        {
            builder.Append(c switch
            {
                '{' when doubleBraces => "{{",
                '}' when doubleBraces => "}}",
                '"' => "\\\"",
                '\\' => "\\\\",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                _ => c.ToString(),
            });
        }

        return builder.ToString();
    }

    private static ExpressionSyntax Wrap(string method, ExpressionSyntax expression) =>
        SyntaxFactory.InvocationExpression(
                SyntaxFactory.IdentifierName(method),
                SyntaxFactory.ArgumentList(SyntaxFactory.SingletonSeparatedList(SyntaxFactory.Argument(expression.WithoutTrivia()))))
            .WithTriviaFrom(expression);

    private string Where(SyntaxNode node)
    {
        var line = node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
        var text = node.ToString().Replace("\r", "").Replace("\n", " ");
        return $"{file}:{line}  {(text.Length > 110 ? text[..110] + "…" : text)}";
    }

    /// <summary>using static Mitori.Localization.Text; が無ければ足す。</summary>
    private static string EnsureUsing(string text)
    {
        const string line = "using static Mitori.Localization.Text;";
        if (text.Contains(line))
        {
            return text;
        }

        var newline = text.Contains("\r\n") ? "\r\n" : "\n";
        var lines = text.Split(newline).ToList();
        var lastUsing = lines.FindLastIndex(l => l.StartsWith("using ", StringComparison.Ordinal) && l.TrimEnd().EndsWith(';'));
        if (lastUsing < 0)
        {
            // 先頭の BOM・コメントの後
            var first = lines.FindIndex(l => l.StartsWith("namespace", StringComparison.Ordinal));
            lines.Insert(Math.Max(first, 0), line);
            lines.Insert(Math.Max(first, 0) + 1, "");
        }
        else
        {
            lines.Insert(lastUsing + 1, line);
        }

        return string.Join(newline, lines);
    }
}
