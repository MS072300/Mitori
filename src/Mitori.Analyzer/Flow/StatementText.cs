using ClangSharp.Interop;
using Mitori.Analyzer.Clang;
using Mitori.Analyzer.Parsing;
using Mitori.Protocol;

namespace Mitori.Analyzer.Flow;

/// <summary>文・式のソースの文字列を取り出す（フローチャートの箱の中身）。</summary>
internal sealed class StatementText
{
    private readonly SourceTextCache text;

    public StatementText(SourceTextCache text)
    {
        this.text = text;
    }

    public SourceTextCache Source => text;

    /// <summary>カーソルの範囲の文字列。複数行は 1 行につなぎ、行末の // コメントは除く。取れなければ null。</summary>
    public string? Of(CXCursor cursor) => Between(cursor.Extent.Start, cursor.Extent.End);

    /// <summary>start から end の手前まで（"if (x) {" の "if (x)" のように、本体の前まで取りたいとき）。</summary>
    public string? Between(CXSourceLocation start, CXSourceLocation end)
    {
        // マクロの中の文は、展開した場所（ファイル上の位置）に読み替える。範囲がおかしければ、その行を丸ごと使う。
        start.GetFileLocation(out var startFile, out var startLine, out var startColumn, out _);
        end.GetFileLocation(out var endFile, out var endLine, out var endColumn, out _);
        if (startFile.Handle == IntPtr.Zero)
        {
            return null;
        }

        var path = ClangInterop.NormalizePath(ClangInterop.Take(startFile.Name));
        if (endFile.Handle != startFile.Handle || endLine < startLine || (endLine == startLine && endColumn < startColumn))
        {
            return text.GetLineText(path, (int)startLine);
        }

        var parts = new List<string>();
        for (var line = (int)startLine; line <= (int)endLine; line++)
        {
            var from = line == (int)startLine ? (int)startColumn : 1;
            var to = line == (int)endLine ? (int)endColumn : int.MaxValue / 2;
            var part = text.GetText(path, line, from, line, to);
            if (part is null)
            {
                continue;
            }

            part = StripLineComment(part).Trim();
            if (part.Length > 0)
            {
                parts.Add(part);
            }
        }

        return parts.Count == 0 ? null : string.Join(" ", parts);
    }

    public SourceLocation? LocationOf(CXCursor cursor) => ClangInterop.ToLocation(cursor.Extent.Start, text);

    /// <summary>長い文は途中で切る（全文はツールチップに出す）。</summary>
    public static string Shorten(string value, int max)
    {
        value = CollapseSpaces(value);
        return value.Length <= max ? value : value[..(max - 1)] + "…";
    }

    public static string CollapseSpaces(string value)
    {
        var builder = new System.Text.StringBuilder(value.Length);
        var space = false;
        foreach (var c in value)
        {
            if (char.IsWhiteSpace(c))
            {
                space = true;
                continue;
            }

            if (space && builder.Length > 0)
            {
                builder.Append(' ');
            }

            space = false;
            builder.Append(c);
        }

        return builder.ToString();
    }

    /// <summary>// から行末を除く（文字列・文字の中の // は残す）。</summary>
    private static string StripLineComment(string line)
    {
        var inString = false;
        var quote = '\0';
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (inString)
            {
                if (c == '\\')
                {
                    i++;
                }
                else if (c == quote)
                {
                    inString = false;
                }

                continue;
            }

            if (c is '"' or '\'')
            {
                inString = true;
                quote = c;
            }
            else if (c == '/' && i + 1 < line.Length && line[i + 1] == '/')
            {
                return line[..i];
            }
        }

        return line;
    }
}

/// <summary>文（Stmt）の子を、Clang の並びどおりに取り出す。</summary>
internal static class StatementParts
{
    /// <summary>Clang の Stmt::children()。省略された部分（for の初期化など）は null になる。</summary>
    public static CXCursor? Child(CXCursor statement, int index)
    {
        if (index < 0 || index >= statement.NumChildren)
        {
            return null;
        }

        var child = statement.GetChild((uint)index);
        return child.IsNull || child.Kind == CXCursorKind.CXCursor_InvalidCode ? null : child;
    }

    public static IEnumerable<CXCursor> Children(CXCursor statement)
    {
        for (var i = 0; i < statement.NumChildren; i++)
        {
            if (Child(statement, i) is { } child)
            {
                yield return child;
            }
        }
    }

    /// <summary>if の子は [初期化文][条件の変数] 条件, then, [else] の順（無いものは詰める）。</summary>
    public static (CXCursor? Condition, CXCursor? Then, CXCursor? Else) If(CXCursor statement)
    {
        var condition = (statement.HasInitStorage ? 1 : 0) + (statement.HasVarStorage ? 1 : 0);
        return (Child(statement, condition), Child(statement, condition + 1), statement.HasElseStorage ? Child(statement, condition + 2) : null);
    }

    /// <summary>case の子は 値, [GNU の範囲 case の上限], 中身。default の子は 中身 だけ。どちらも中身は最後の子。</summary>
    public static CXCursor? CaseBody(CXCursor statement) => Child(statement, (int)statement.NumChildren - 1) is { } last
        && (statement.Kind == CXCursorKind.CXCursor_DefaultStmt || statement.NumChildren >= 2)
            ? last
            : null;

    /// <summary>for・while・範囲 for・switch の本体は最後の子、do-while の本体は最初の子。</summary>
    public static CXCursor? Body(CXCursor statement) => statement.Kind == CXCursorKind.CXCursor_DoStmt
        ? Child(statement, 0)
        : Child(statement, (int)statement.NumChildren - 1);
}
