using ClangSharp.Interop;
using Mitori.Analyzer.Clang;
using Mitori.Protocol.Graphs;
using static Mitori.Localization.Text;

namespace Mitori.Analyzer.Flow;

/// <summary>
/// N-S チャート（構造化チャート）。フローチャートと同じ構文木を、線ではなく「箱の入れ子」にする。
/// if = 上に条件の逆三角、下に はい / いいえ の 2 列。ループ = 左に縦の帯、右に中身。switch = case ごとの列。
/// break・continue・return・throw は「出口」の箱（N-S チャートは goto のような飛び先を描けないため、何で抜けるかを文字で残す）。
/// </summary>
internal sealed class NsChartBuilder
{
    private const int MaxLinesPerBox = 8;
    private const int MaxLineLength = 70;

    private readonly StatementText text;
    private readonly bool merge;
    private readonly CancellationToken cancellationToken;

    private NsChartBuilder(StatementText text, bool merge, CancellationToken cancellationToken)
    {
        this.text = text;
        this.merge = merge;
        this.cancellationToken = cancellationToken;
    }

    public static List<NsBlock> Build(CXCursor body, StatementText text, bool merge, CancellationToken cancellationToken)
    {
        var builder = new NsChartBuilder(text, merge, cancellationToken);
        var blocks = new List<NsBlock>();
        builder.Statement(body, blocks, inSwitch: false);
        return blocks;
    }

    private void Statement(CXCursor statement, List<NsBlock> output, bool inSwitch)
    {
        cancellationToken.ThrowIfCancellationRequested();
        switch (statement.Kind)
        {
            case CXCursorKind.CXCursor_CompoundStmt:
                foreach (var child in StatementParts.Children(statement))
                {
                    Statement(child, output, inSwitch);
                }

                return;

            case CXCursorKind.CXCursor_NullStmt:
                return;

            case CXCursorKind.CXCursor_DeclStmt when IsEmptyDeclaration(statement):
                return;

            case CXCursorKind.CXCursor_IfStmt:
            {
                var (condition, then, otherwise) = StatementParts.If(statement);
                var label = condition is { } c ? text.Of(c) ?? "?" : Header(statement, then);
                var block = NewBlock("if", Shorten(label) + " ?", statement);
                block.FullText = "if (" + label + ")";
                var yes = new NsBranch { Label = L("はい") };
                var no = new NsBranch { Label = L("いいえ") };
                if (then is { } t)
                {
                    Statement(t, yes.Blocks, inSwitch);
                }

                if (otherwise is { } e)
                {
                    Statement(e, no.Blocks, inSwitch);
                }

                block.Branches.Add(yes);
                block.Branches.Add(no);
                output.Add(block);
                return;
            }

            case CXCursorKind.CXCursor_ForStmt:
            case CXCursorKind.CXCursor_WhileStmt:
            case CXCursorKind.CXCursor_CXXForRangeStmt:
            {
                var body = StatementParts.Body(statement);
                var header = Header(statement, body);
                var block = NewBlock("loop", Shorten(header), statement);
                block.FullText = header;
                if (body is { } b)
                {
                    Statement(b, block.Body, inSwitch: false);
                }

                output.Add(block);
                return;
            }

            case CXCursorKind.CXCursor_DoStmt:
            {
                var body = StatementParts.Body(statement);
                var condition = StatementParts.Child(statement, 1);
                var label = "while (" + (condition is { } c ? text.Of(c) : "?") + ")";
                var block = NewBlock("doloop", Shorten(label), statement);
                block.FullText = "do { … } " + label;
                if (body is { } b)
                {
                    Statement(b, block.Body, inSwitch: false);
                }

                output.Add(block);
                return;
            }

            case CXCursorKind.CXCursor_SwitchStmt:
                output.Add(Switch(statement));
                return;

            case CXCursorKind.CXCursor_CXXTryStmt:
            {
                var block = NewBlock("try", "try", statement);
                foreach (var child in StatementParts.Children(statement))
                {
                    if (child.Kind == CXCursorKind.CXCursor_CXXCatchStmt)
                    {
                        var handler = StatementParts.Children(child).LastOrDefault();
                        var branch = new NsBranch { Label = Shorten(Header(child, handler.IsNull ? null : handler)) };
                        if (!handler.IsNull)
                        {
                            Statement(handler, branch.Blocks, inSwitch);
                        }

                        block.Branches.Add(branch);
                    }
                    else
                    {
                        Statement(child, block.Body, inSwitch);
                    }
                }

                output.Add(block);
                return;
            }

            case CXCursorKind.CXCursor_BreakStmt when inSwitch:
                // switch の case の終わりの break は、列が終わることで表す（書かない）。
                return;

            case CXCursorKind.CXCursor_ReturnStmt:
            case CXCursorKind.CXCursor_CXXThrowExpr:
            case CXCursorKind.CXCursor_BreakStmt:
            case CXCursorKind.CXCursor_ContinueStmt:
            case CXCursorKind.CXCursor_GotoStmt:
                output.Add(Exit(statement));
                return;

            case CXCursorKind.CXCursor_LabelStmt:
                if (StatementParts.Child(statement, 0) is { } labeled)
                {
                    Statement(labeled, output, inSwitch);
                }

                return;

            case CXCursorKind.CXCursor_UnexposedStmt when statement.NumChildren == 1 && StatementParts.Child(statement, 0) is { } inner:
                Statement(inner, output, inSwitch);
                return;

            case CXCursorKind.CXCursor_CaseStmt:
            case CXCursorKind.CXCursor_DefaultStmt:
                if (StatementParts.CaseBody(statement) is { } caseBody)
                {
                    Statement(caseBody, output, inSwitch);
                }

                return;

            default:
                Simple(statement, output);
                return;
        }
    }

    /// <summary>分岐の無い文。直前が処理の箱なら、そこに行を足す。</summary>
    private void Simple(CXCursor statement, List<NsBlock> output)
    {
        var line = Line(statement);
        if (line.StartsWith("throw", StringComparison.Ordinal) && (line.Length == 5 || !char.IsLetterOrDigit(line[5])))
        {
            output.Add(Exit(statement));
            return;
        }

        statement.Extent.End.GetFileLocation(out _, out var lastLine, out _, out _);
        if (merge && output.Count > 0 && output[^1] is { Kind: "stmt" } open && open.Text.Count(c => c == '\n') + 1 < MaxLinesPerBox)
        {
            open.Text += "\n" + line;
            open.FullText += "\n" + (text.Of(statement) ?? line);
            open.LastLine = (int)lastLine;
            return;
        }

        var block = NewBlock("stmt", line, statement);
        block.FullText = text.Of(statement) ?? line;
        output.Add(block);
    }

    private NsBlock Exit(CXCursor statement)
    {
        var block = NewBlock("exit", Line(statement), statement);
        block.FullText = text.Of(statement) ?? block.Text;
        return block;
    }

    /// <summary>switch。case のラベルが続くものは 1 列にまとめる。break を書かずに次の case へ流れるときは、列の最後に「↓ 次の case へ」。</summary>
    private NsBlock Switch(CXCursor statement)
    {
        var body = StatementParts.Body(statement);
        var header = Header(statement, body);
        var block = NewBlock("switch", Shorten(header), statement);
        block.FullText = header;
        var statements = body is { } b && b.Kind == CXCursorKind.CXCursor_CompoundStmt
            ? StatementParts.Children(b).ToList()
            : body is { } single ? new List<CXCursor> { single } : new List<CXCursor>();

        NsBranch? current = null;
        var ended = true;
        foreach (var child in statements)
        {
            if (child.Kind is CXCursorKind.CXCursor_CaseStmt or CXCursorKind.CXCursor_DefaultStmt)
            {
                var names = new List<string>();
                var inner = child;
                while (inner.Kind is CXCursorKind.CXCursor_CaseStmt or CXCursorKind.CXCursor_DefaultStmt)
                {
                    names.Add(inner.Kind == CXCursorKind.CXCursor_DefaultStmt
                        ? "default"
                        : StatementParts.Child(inner, 0) is { } value ? Shorten(text.Of(value) ?? "case") : "case");
                    if (StatementParts.CaseBody(inner) is not { } next)
                    {
                        break;
                    }

                    inner = next;
                }

                if (current is not null && !ended)
                {
                    current.Blocks.Add(new NsBlock { Kind = "exit", Text = L("↓ 次の case へ（break が無い）"), FullText = L("break を書いていないので、次の case の中身も続けて実行する") });
                }

                current = new NsBranch { Label = string.Join(", ", names) };
                block.Branches.Add(current);
                ended = false;
                if (inner.Kind is not (CXCursorKind.CXCursor_CaseStmt or CXCursorKind.CXCursor_DefaultStmt))
                {
                    ended = EndsCase(inner);
                    Statement(inner, current.Blocks, inSwitch: true);
                }
            }
            else if (current is not null)
            {
                ended = EndsCase(child);
                Statement(child, current.Blocks, inSwitch: true);
            }
        }

        return block;
    }

    private static bool EndsCase(CXCursor statement) => statement.Kind is
        CXCursorKind.CXCursor_BreakStmt or CXCursorKind.CXCursor_ReturnStmt or CXCursorKind.CXCursor_ContinueStmt or CXCursorKind.CXCursor_GotoStmt or CXCursorKind.CXCursor_CXXThrowExpr
        || (statement.Kind == CXCursorKind.CXCursor_CompoundStmt && StatementParts.Children(statement).LastOrDefault() is { IsNull: false } last && EndsCase(last));

    private NsBlock NewBlock(string kind, string label, CXCursor statement)
    {
        statement.Extent.Start.GetFileLocation(out _, out var firstLine, out _, out _);
        statement.Extent.End.GetFileLocation(out _, out var lastLine, out _, out _);
        return new NsBlock
        {
            Kind = kind,
            Text = label,
            Location = text.LocationOf(statement),
            FirstLine = (int)firstLine,
            LastLine = (int)lastLine,
        };
    }

    private string Line(CXCursor statement) => Shorten((text.Of(statement) ?? ClangInterop.Take(statement.KindSpelling)).TrimEnd(';', ' '));

    private static string Shorten(string value) => StatementText.Shorten(value, MaxLineLength);

    private string Header(CXCursor statement, CXCursor? body)
    {
        var header = body is { } b ? text.Between(statement.Extent.Start, b.Extent.Start) : text.Of(statement);
        return StatementText.CollapseSpaces((header ?? ClangInterop.Take(statement.KindSpelling)).TrimEnd('{', ' '));
    }

    private static bool IsEmptyDeclaration(CXCursor statement)
    {
        var declarations = new List<CXCursorKind>();
        ClangInterop.VisitChildren(statement, (child, parent) =>
        {
            declarations.Add(child.Kind);
            return CXChildVisitResult.CXChildVisit_Continue;
        });

        return declarations.Count > 0 && declarations.All(kind => kind is
            CXCursorKind.CXCursor_TypedefDecl or
            CXCursorKind.CXCursor_TypeAliasDecl or
            CXCursorKind.CXCursor_UsingDeclaration or
            CXCursorKind.CXCursor_UsingDirective or
            CXCursorKind.CXCursor_StaticAssert or
            CXCursorKind.CXCursor_StructDecl or
            CXCursorKind.CXCursor_ClassDecl or
            CXCursorKind.CXCursor_EnumDecl);
    }
}
