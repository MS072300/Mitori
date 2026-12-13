using System.Text.RegularExpressions;
using ClangSharp.Interop;
using Mitori.Analyzer.Clang;
using Mitori.Analyzer.Flow;
using Mitori.Protocol;

namespace Mitori.Analyzer.Smells;

/// <summary>
/// Release でだけ壊れる所のうち「#ifdef _DEBUG の中でだけ作るメンバ・グローバル変数を、外で使う」。
/// 索引は Debug の設定で解析するので、#ifdef _DEBUG の中も解析される。中にあるかどうかは、ファイルの #if を数えて決める。
/// </summary>
internal sealed partial class OwnershipExtractor
{
    /// <summary>Debug ビルドでだけ有効になる #if の条件。</summary>
    private static readonly Regex DebugCondition = new(
        @"^\s*#\s*(ifdef\s+(_DEBUG|DEBUG|USE_IMGUI)\b|ifndef\s+NDEBUG\b|if\s+(defined\s*\(?\s*(_DEBUG|DEBUG|USE_IMGUI)\s*\)?|_DEBUG|DEBUG)\s*$)",
        RegexOptions.Compiled);

    private static readonly Regex ConditionStart = new(@"^\s*#\s*if", RegexOptions.Compiled);
    private static readonly Regex ConditionElse = new(@"^\s*#\s*(else|elif)\b", RegexOptions.Compiled);
    private static readonly Regex ConditionEnd = new(@"^\s*#\s*endif\b", RegexOptions.Compiled);

    /// <summary>呼ぶと中身を作るとみなすメンバ関数（x->Initialize() など）。</summary>
    private static readonly Regex CreatingMethod = new(@"^(Initialize|Init|Create|Load|Setup|SetUp|reset|GetAddressOf|ReleaseAndGetAddressOf|put|emplace|Attach)$", RegexOptions.Compiled);

    private readonly Dictionary<string, bool[]> debugLines = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(VariableKey Key, bool InDebug, SourceLocation At)> fieldWrites = new();
    private readonly Dictionary<string, (SourceLocation At, string Function)> fieldUses = new(StringComparer.Ordinal);

    /// <summary>この行が、Debug ビルドでだけ有効な #if の中か。</summary>
    private bool IsDebugOnly(SourceLocation at)
    {
        if (!debugLines.TryGetValue(at.FilePath, out var lines))
        {
            var flags = new List<bool> { false };
            var stack = new Stack<(bool Debug, bool Active)>();
            for (var line = 1; source.GetLineText(at.FilePath, line) is { } content && line < 200000; line++)
            {
                if (ConditionStart.IsMatch(content))
                {
                    var isDebug = DebugCondition.IsMatch(content);
                    stack.Push((isDebug, isDebug));
                }
                else if (ConditionElse.IsMatch(content) && stack.Count > 0)
                {
                    var (isDebug, _) = stack.Pop();
                    stack.Push((isDebug, false));
                }
                else if (ConditionEnd.IsMatch(content) && stack.Count > 0)
                {
                    stack.Pop();
                }

                flags.Add(stack.Any(s => s.Debug && s.Active));
            }

            lines = flags.ToArray();
            debugLines[at.FilePath] = lines;
        }

        return at.Line < lines.Length && lines[at.Line];
    }

    /// <summary>メンバ・グローバル変数への代入・作る呼び出しを控える。</summary>
    private void RecordFieldWrite(CXCursor target, CXCursor where)
    {
        if (FieldKeyOf(target) is { } key && text.LocationOf(where) is { } at)
        {
            fieldWrites.Add((key, IsDebugOnly(at), at));

            // クラスの中の初期化子（Foo* p = new Foo; など）・グローバル変数の初期化があれば、Release でも作られる。
            var declaration = Strip(target).Referenced;
            if (Children(declaration).Any(c => IsExpression(c) && Strip(c).Kind is not (CXCursorKind.CXCursor_CXXNullPtrLiteralExpr or CXCursorKind.CXCursor_IntegerLiteral or CXCursorKind.CXCursor_GNUNullExpr))
                && text.LocationOf(declaration) is { } declared && !IsDebugOnly(declared))
            {
                fieldWrites.Add((key, false, declared));
            }
        }
    }

    private static VariableKey? FieldKeyOf(CXCursor expression)
    {
        var stripped = Strip(expression);
        if (stripped.Kind is not (CXCursorKind.CXCursor_MemberRefExpr or CXCursorKind.CXCursor_DeclRefExpr or CXCursorKind.CXCursor_MemberRef))
        {
            return null;
        }

        // メンバは自分のもの（this->x・x）だけ。v.x のような他のオブジェクトのメンバは、オブジェクトごとに別物なので数えない。
        if (stripped.Kind == CXCursorKind.CXCursor_MemberRefExpr && Children(stripped) is { Count: > 0 } bases
            && Strip(bases[0]).Kind != CXCursorKind.CXCursor_CXXThisExpr)
        {
            return null;
        }

        return KeyOfDeclaration(stripped.Referenced) is { } key && (key.Key.StartsWith("M:", StringComparison.Ordinal) || key.Key.StartsWith("G:", StringComparison.Ordinal))
            ? key
            : null;
    }

    /// <summary>メンバ・グローバル変数を使った所。x->Initialize() や &amp;x は作る側として数える。</summary>
    private void OnFieldUse(CXCursor reference, List<CXCursor> parents)
    {
        if (reference.Referenced.Kind is not (CXCursorKind.CXCursor_FieldDecl or CXCursorKind.CXCursor_VarDecl) || FieldKeyOf(reference) is not { } key)
        {
            return;
        }

        // 親をたどる（括弧・暗黙の変換は飛ばす）。
        var i = parents.Count - 1;
        while (i >= 0 && parents[i].Kind is CXCursorKind.CXCursor_UnexposedExpr or CXCursorKind.CXCursor_ParenExpr)
        {
            i--;
        }

        if (i < 0)
        {
            return;
        }

        var parent = parents[i];

        // 代入の左側は、OnAssign で書き込みとして数える。
        if (parent.Kind == CXCursorKind.CXCursor_BinaryOperator && parent.BinaryOperatorKind == CXBinaryOperatorKind.CXBinaryOperator_Assign
            && Children(parent) is { Count: > 0 } sides && ClangInterop.AreEqual(Strip(sides[0]), reference))
        {
            return;
        }

        // &x（CreateXxx(&x) などの受け取り）、x->Initialize()・x.reset(…)。
        if (parent.Kind == CXCursorKind.CXCursor_UnaryOperator && parent.UnaryOperatorKind == CXUnaryOperatorKind.CXUnaryOperator_AddrOf
            || parent.Kind == CXCursorKind.CXCursor_MemberRefExpr && CreatingMethod.IsMatch(ClangInterop.Take(parent.Spelling))
            || parent.Kind == CXCursorKind.CXCursor_CallExpr && ClangInterop.Take(parent.Spelling) == "operator&")
        {
            RecordFieldWrite(reference, reference);
            return;
        }

        if (fieldUses.ContainsKey(key.Key) || text.LocationOf(reference) is not { } at || IsDebugOnly(at))
        {
            return;
        }

        // if (x) …・x && …・x ? … のように、中身があるか確かめてから使っているなら、Release でも落ちない。
        var name = key.Name;
        for (var j = parents.Count - 1; j >= 0; j--)
        {
            var p = parents[j];
            if (p.Kind == CXCursorKind.CXCursor_IfStmt && StatementParts.If(p).Condition is { } condition && Mentions(condition, name)
                || p.Kind == CXCursorKind.CXCursor_ConditionalOperator && Children(p) is { Count: > 0 } parts && Mentions(parts[0], name)
                || p.Kind == CXCursorKind.CXCursor_BinaryOperator && p.BinaryOperatorKind == CXBinaryOperatorKind.CXBinaryOperator_LAnd
                    && Children(p) is { Count: > 0 } operands && Mentions(operands[0], name))
            {
                return;
            }
        }

        fieldUses[key.Key] = (at, functionName);
    }

    private bool Mentions(CXCursor expression, string name) =>
        text.Of(expression) is { } condition && Regex.IsMatch(condition, @"\b" + Regex.Escape(name) + @"\b");

    /// <summary>ファイルを読み終えたら、#ifdef _DEBUG の中でだけ作っていて外で使う変数を控える。</summary>
    private void FlushDebugOnly()
    {
        foreach (var group in fieldWrites.GroupBy(w => w.Key.Key, StringComparer.Ordinal))
        {
            if (group.Any(w => !w.InDebug) || !fieldUses.TryGetValue(group.Key, out var use))
            {
                continue;
            }

            var write = group.First();
            if (count++ < MaxItemsPerFile)
            {
                facts.DebugOnly.Add(new DebugOnlyInit
                {
                    Key = write.Key.Key,
                    Name = write.Key.Name,
                    TypeText = write.Key.TypeText,
                    WriteLocation = write.At,
                    WriteText = LineText(write.At),
                    Location = use.At,
                    Text = LineText(use.At),
                    FunctionName = use.Function,
                });
            }
        }
    }
}
