using System.Diagnostics;
using ClangSharp.Interop;
using Mitori.Analyzer.Calls;
using Mitori.Analyzer.Clang;
using Mitori.Analyzer.Diagrams;
using Mitori.Analyzer.Flow;
using Mitori.Analyzer.Indexing;
using Mitori.Analyzer.Parsing;
using Mitori.Analyzer.References;
using Mitori.Protocol;
using Mitori.Protocol.Graphs;
using static Mitori.Localization.Text;

namespace Mitori.Analyzer.StateMachines;

/// <summary>
/// 状態を表す enum（Behavior・State・Phase など）の状態遷移図を、今のファイルの関数から組み立てる。
/// </summary>
/// <remarks>
/// <para>
/// 集めるもの:
/// ・状態の分かれ目: switch (behavior_) の case Behavior::kRush:、if (behavior_ == Behavior::kRush)、if (behavior_ != X) return; のあと。
/// ・遷移: メンバ変数・グローバル変数への代入 behavior_ = Behavior::kRush;（std::optional への代入、? : も）、
///   ChangeState(Behavior::kRush) のような名前の関数への受け渡し、
///   behaviorRequest_ = BehaviorLottery(); のように enum を返す関数（中に書いてある状態を候補にする）。
/// </para>
/// <para>
/// 遷移の元の状態は、代入を囲む case・if から決める。囲んでいなければ、その関数を呼んでいる case から決める
/// （case Behavior::kRush: RushUpdate(); と書いて、RushUpdate の中で遷移させる書き方が多いため）。
/// どの状態からも呼ばれていない関数での遷移は、コンストラクタ・Initialize なら「開始」、それ以外は関数の箱（OnCollision など）から出す。
/// </para>
/// <para>ほかの .cpp に書いた遷移は描かない（索引があれば、その場所を「参考」として出す）。</para>
/// </remarks>
internal sealed class StateMachineBuilder
{
    private const int MaxLabelLength = 48;
    private const int MaxOtherFileNotes = 8;

    private static readonly string[] RequestWords = { "change", "request", "set", "transition", "switch", "goto", "next", "enter", "push" };
    private static readonly string[] SentinelNames = { "unknown", "none", "invalid", "count", "max", "num", "end", "size", "null", "last", "nothing", "undefined", "maxcount", "kind", "total" };
    private static readonly string[] AuxiliaryPrefixes = { "pre", "prev", "old", "last", "before", "saved", "backup" };

    private readonly StatementText text;
    private readonly CancellationToken cancellationToken;

    // ---- 集めたもの ----

    private readonly Dictionary<string, EnumInfo> enums = new(StringComparer.Ordinal);
    private readonly List<TransitionFact> transitions = new();
    private readonly List<SwitchFact> switches = new();
    private readonly List<CallFact> calls = new();
    private readonly Dictionary<string, FunctionInfo> functions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, HashSet<string>>> mentions = new(StringComparer.Ordinal);
    private readonly List<(string EnumUsr, string Constant, string Variable, SourceLocation? Location)> initialValues = new();
    private readonly Dictionary<string, Dictionary<string, VariableInfo>> variables = new(StringComparer.Ordinal);

    // ---- 今たどっている関数 ----

    private FunctionInfo? current;
    private int lambdaDepth;

    private StateMachineBuilder(StatementText text, CancellationToken cancellationToken)
    {
        this.text = text;
        this.cancellationToken = cancellationToken;
    }

    /// <summary>状態の分かれ目（case・if）。内側から外側へつながる。EnumUsr が null なら、ただの条件。</summary>
    private sealed record Frame(string? EnumUsr, HashSet<string>? States, bool Negated, string? Condition, Frame? Next);

    private sealed class EnumInfo
    {
        public string Usr { get; init; } = "";
        public string Name { get; init; } = "";
        public List<(string Name, string Usr, SourceLocation? Location)> Constants { get; } = new();
        public HashSet<string> Used { get; } = new(StringComparer.Ordinal);
    }

    private sealed class TransitionFact
    {
        public string EnumUsr { get; init; } = "";
        public string? Target { get; init; }
        public string? ChooserUsr { get; init; }
        public string? ChooserName { get; init; }
        public string Variable { get; init; } = "";
        public FunctionInfo Function { get; init; } = null!;
        public bool InLambda { get; init; }
        public Frame? Frames { get; init; }
        public string? ExtraCondition { get; init; }
        public SourceLocation? Location { get; init; }
        public string Text { get; init; } = "";
    }

    private sealed class SwitchFact
    {
        public string EnumUsr { get; init; } = "";
        public string Variable { get; init; } = "";
        public HashSet<string> Labels { get; } = new(StringComparer.Ordinal);
        public bool HasDefault { get; set; }
        public SourceLocation? Location { get; init; }
    }

    private sealed record CallFact(string Caller, string Callee, Frame? Frames, bool InLambda);

    private sealed class FunctionInfo
    {
        public string Usr { get; init; } = "";

        /// <summary>RushUpdate のような短い名前。</summary>
        public string Name { get; init; } = "";

        /// <summary>Boss::RushUpdate のような名前。</summary>
        public string FullName { get; init; } = "";

        public bool IsInit { get; init; }
        public SourceLocation? Location { get; init; }
        public int FirstLine { get; init; }
        public int LastLine { get; init; }
    }

    private sealed class VariableInfo
    {
        public string Name { get; init; } = "";
        public string? ClassName { get; init; }
        public int Switches { get; set; }
        public int Writes { get; set; }
    }

    // ---- 入口 ----

    public static StateMachineResult Build(TranslationUnitCache cache, ProjectIndex? project, StateMachineRequest request, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var result = new StateMachineResult();
        try
        {
            var acquired = cache.Acquire(request.Parse);
            if (!acquired.Succeeded)
            {
                result.Message = acquired.FailureMessage;
                return result;
            }

            var translationUnit = acquired.TranslationUnit;
            var source = new SourceTextCache(acquired.FilePath, request.Parse.UnsavedContent);
            result.ParseErrorCount = TranslationUnitParser.CountErrors(translationUnit);

            var builder = new StateMachineBuilder(new StatementText(source), cancellationToken);
            foreach (var function in FunctionMetricsCalculator.DefinitionsInMainFile(translationUnit))
            {
                builder.RunFunction(function);
            }

            builder.CollectInitialValues(translationUnit.Cursor);

            var candidates = builder.Candidates();
            result.Candidates = candidates;
            if (candidates.Count == 0)
            {
                result.Message = F($"このファイルには、状態を表す enum が見つかりません。switch (state_) {{ case State::Idle: … }} や state_ = State::Jump; のように、enum の変数で状態を切り替えている .cpp を開いてください。");
                return result;
            }

            var chosen = request.EnumUsr is { } wanted && candidates.Any(c => c.Usr == wanted)
                ? wanted
                : builder.EnumAtCaret(translationUnit, acquired.FilePath, request.Line, request.Column, source, candidates) ?? candidates[0].Usr;

            builder.Draw(chosen, request, result, project, acquired.FilePath);
            result.Succeeded = result.Graph is not null;
            return result;
        }
        finally
        {
            result.ElapsedMilliseconds = stopwatch.Elapsed.TotalMilliseconds;
        }
    }

    // ---- 関数をたどる ----

    private void RunFunction(CXCursor declaration)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var usr = ClangInterop.Take(declaration.Usr);
        if (usr.Length == 0 || FunctionMetricsCalculator.BodyOf(declaration) is null)
        {
            return;
        }

        var name = ClangInterop.Take(declaration.Spelling);
        var parent = declaration.SemanticParent;
        var fullName = ClassIndex.IsClassKind(parent.Kind) ? $"{ClangInterop.Take(parent.Spelling)}::{name}" : name;
        declaration.Extent.Start.GetFileLocation(out _, out var firstLine, out _, out _);
        declaration.Extent.End.GetFileLocation(out _, out var lastLine, out _, out _);
        var lower = name.ToLowerInvariant();
        current = new FunctionInfo
        {
            Usr = usr,
            Name = name,
            FullName = fullName,
            IsInit = declaration.Kind == CXCursorKind.CXCursor_Constructor || IsInitName(lower),
            Location = text.LocationOf(declaration),
            FirstLine = (int)firstLine,
            LastLine = (int)lastLine,
        };
        functions[usr] = current;
        lambdaDepth = 0;

        // コンストラクタの初期化子（: behavior_(Behavior::kRoot)）は、メンバの名前のあとに式が来る。
        CXCursor? member = null;
        foreach (var child in Children(declaration))
        {
            if (child.Kind == CXCursorKind.CXCursor_MemberRef)
            {
                member = child;
                continue;
            }

            if (member is { } m && IsExpression(child))
            {
                RecordWrite(m, child, child, null);
                Walk(child, null);
                member = null;
                continue;
            }

            member = null;
            if (child.Kind is CXCursorKind.CXCursor_CompoundStmt or CXCursorKind.CXCursor_CXXTryStmt)
            {
                Walk(child, null);
            }
        }

        current = null;
    }

    private void Walk(CXCursor cursor, Frame? frames)
    {
        cancellationToken.ThrowIfCancellationRequested();
        switch (cursor.Kind)
        {
            case CXCursorKind.CXCursor_CompoundStmt:
            {
                // if (behavior_ != Behavior::kRush) return; のあとは、kRush のときだけ通る。
                var inside = frames;
                foreach (var child in StatementParts.Children(cursor))
                {
                    Walk(child, inside);
                    if (child.Kind == CXCursorKind.CXCursor_IfStmt && !child.HasElseStorage
                        && StatementParts.If(child) is { Condition: { } condition, Then: { } then } && Exits(then)
                        && ElseFrames(condition, inside) is { } after && after.EnumUsr is not null)
                    {
                        inside = after;
                    }
                }

                return;
            }

            case CXCursorKind.CXCursor_IfStmt:
            {
                var (condition, then, otherwise) = StatementParts.If(cursor);
                var first = (cursor.HasInitStorage ? 1 : 0) + (cursor.HasVarStorage ? 1 : 0);
                for (var i = 0; i < first; i++)
                {
                    WalkOptional(StatementParts.Child(cursor, i), frames);
                }

                if (condition is not { } c)
                {
                    return;
                }

                Walk(c, frames);
                Mention(c);
                WalkOptional(then, ThenFrames(c, frames));
                WalkOptional(otherwise, ElseFrames(c, frames));
                return;
            }

            case CXCursorKind.CXCursor_SwitchStmt:
                WalkSwitch(cursor, frames);
                return;

            case CXCursorKind.CXCursor_LambdaExpr:
                // ラムダの中身は、いつ呼ばれるか分からない（当たり判定のコールバックなど）。外の case・if は引き継がない。
                lambdaDepth++;
                foreach (var child in Children(cursor))
                {
                    if (child.Kind == CXCursorKind.CXCursor_CompoundStmt)
                    {
                        Walk(child, null);
                    }
                }

                lambdaDepth--;
                return;

            case CXCursorKind.CXCursor_BinaryOperator when cursor.BinaryOperatorKind == CXBinaryOperatorKind.CXBinaryOperator_Assign:
            {
                var parts = ExpressionChildren(cursor);
                if (parts.Count == 2)
                {
                    RecordWrite(parts[0], parts[1], cursor, frames);
                }

                break;
            }

            case CXCursorKind.CXCursor_CallExpr:
                RecordCall(cursor, frames);
                break;

            case CXCursorKind.CXCursor_DeclRefExpr:
                Mention(cursor);
                break;
        }

        foreach (var child in Children(cursor))
        {
            Walk(child, frames);
        }
    }

    private void WalkOptional(CXCursor? cursor, Frame? frames)
    {
        if (cursor is { } c)
        {
            Walk(c, frames);
        }
    }

    /// <summary>switch: case のまとまりごとに、どの状態のときかを付けてたどる。case A: case B: と続く書き方・break の無い落ち込みも扱う。</summary>
    private void WalkSwitch(CXCursor cursor, Frame? frames)
    {
        var body = StatementParts.Body(cursor);
        var parts = StatementParts.Children(cursor).ToList();
        CXCursor? condition = parts.Count >= 2 ? parts[parts.Count - 2] : null;
        WalkOptional(condition, frames);
        if (body is not { } b)
        {
            return;
        }

        var conditionText = condition is { } ct ? Clean(text.Of(ct) ?? "?") : "?";

        // どの enum の switch か（case の値から決める）と、case の一覧。
        string? enumUsr = null;
        var all = new HashSet<string>(StringComparer.Ordinal);
        var hasDefault = false;
        var statements = b.Kind == CXCursorKind.CXCursor_CompoundStmt ? StatementParts.Children(b).ToList() : new List<CXCursor> { b };
        foreach (var statement in statements)
        {
            for (var label = (CXCursor?)statement; label is { } l && l.Kind is CXCursorKind.CXCursor_CaseStmt or CXCursorKind.CXCursor_DefaultStmt; label = StatementParts.CaseBody(l))
            {
                if (l.Kind == CXCursorKind.CXCursor_DefaultStmt)
                {
                    hasDefault = true;
                }
                else if (StatementParts.Child(l, 0) is { } value && EnumConstant(value) is { } constant)
                {
                    enumUsr ??= constant.EnumUsr;
                    if (constant.EnumUsr == enumUsr)
                    {
                        all.Add(constant.Name);
                    }
                }
            }
        }

        var variable = condition is { } cv ? VariableName(cv) ?? conditionText : conditionText;
        if (enumUsr is not null)
        {
            var fact = new SwitchFact { EnumUsr = enumUsr, Variable = variable, HasDefault = hasDefault, Location = text.LocationOf(cursor) };
            fact.Labels.UnionWith(all);
            switches.Add(fact);
            enums[enumUsr].Used.UnionWith(all);
            if (condition is { } cc)
            {
                NoteVariable(enumUsr, cc, isSwitch: true);
            }
        }

        var labels = new HashSet<string>(StringComparer.Ordinal);
        var labelTexts = new List<string>();
        var isDefault = false;
        var fallsThrough = false;
        foreach (var statement in statements)
        {
            var inner = statement;
            if (statement.Kind is CXCursorKind.CXCursor_CaseStmt or CXCursorKind.CXCursor_DefaultStmt)
            {
                if (!fallsThrough)
                {
                    labels.Clear();
                    labelTexts.Clear();
                    isDefault = false;
                }

                while (inner.Kind is CXCursorKind.CXCursor_CaseStmt or CXCursorKind.CXCursor_DefaultStmt)
                {
                    if (inner.Kind == CXCursorKind.CXCursor_DefaultStmt)
                    {
                        isDefault = true;
                        labelTexts.Add("default");
                    }
                    else if (StatementParts.Child(inner, 0) is { } value)
                    {
                        if (EnumConstant(value) is { } constant && constant.EnumUsr == enumUsr)
                        {
                            labels.Add(constant.Name);
                            labelTexts.Add(constant.Name);
                        }
                        else
                        {
                            labelTexts.Add(Clean(text.Of(value) ?? "?"));
                        }
                    }

                    if (StatementParts.CaseBody(inner) is not { } next)
                    {
                        break;
                    }

                    inner = next;
                }
            }

            Frame? inside = frames;
            if (labelTexts.Count > 0)
            {
                var condition2 = F($"{variable} が {string.Join(L("・"), labelTexts)}");
                inside = enumUsr is null
                    ? new Frame(null, null, false, condition2, frames)
                    : isDefault
                        ? new Frame(enumUsr, new HashSet<string>(all.Except(labels), StringComparer.Ordinal), true, condition2, frames)
                        : new Frame(enumUsr, new HashSet<string>(labels, StringComparer.Ordinal), false, condition2, frames);
            }

            if (inner.Kind is not (CXCursorKind.CXCursor_CaseStmt or CXCursorKind.CXCursor_DefaultStmt))
            {
                Walk(inner, inside);
            }

            fallsThrough = !Exits(inner);
        }
    }

    // ---- 条件 ----

    /// <summary>if の条件が成り立つ側。&& でつないだ条件は 1 つずつ分ける（behavior_ == kRush && timer > 60）。</summary>
    private Frame? ThenFrames(CXCursor condition, Frame? frames)
    {
        foreach (var part in Conjuncts(condition))
        {
            frames = StateTest(part) is { } compare
                ? new Frame(compare.EnumUsr, compare.Constants, !compare.Equal, Clean(text.Of(part) ?? ""), frames)
                : new Frame(null, null, false, Clean(text.Of(part) ?? "?"), frames);
        }

        return frames;
    }

    /// <summary>if の条件が成り立たない側。状態の比べ 1 つだけなら、反対の状態にする。</summary>
    private Frame? ElseFrames(CXCursor condition, Frame? frames)
    {
        var parts = Conjuncts(condition);
        var whole = Clean(text.Of(condition) ?? "?");
        if (parts.Count == 1 && StateTest(parts[0]) is { } compare)
        {
            return new Frame(compare.EnumUsr, compare.Constants, compare.Equal, "!(" + whole + ")", frames);
        }

        return new Frame(null, null, false, "!(" + whole + ")", frames);
    }

    private List<CXCursor> Conjuncts(CXCursor condition)
    {
        var list = new List<CXCursor>();
        void Add(CXCursor c)
        {
            var u = Unwrap(c);
            if (u.Kind == CXCursorKind.CXCursor_BinaryOperator && u.BinaryOperatorKind == CXBinaryOperatorKind.CXBinaryOperator_LAnd)
            {
                foreach (var child in ExpressionChildren(u))
                {
                    Add(child);
                }
            }
            else
            {
                list.Add(c);
            }
        }

        Add(condition);
        return list;
    }

    /// <summary>状態の比べ。(phase_ == kAim || phase_ == kPower) のように || でつないだ == もまとめる。</summary>
    private (string EnumUsr, HashSet<string> Constants, bool Equal)? StateTest(CXCursor expression)
    {
        var u = Unwrap(expression);
        if (u.Kind == CXCursorKind.CXCursor_BinaryOperator && u.BinaryOperatorKind == CXBinaryOperatorKind.CXBinaryOperator_LOr)
        {
            var sides = ExpressionChildren(u);
            if (sides.Count == 2 && StateTest(sides[0]) is { Equal: true } a && StateTest(sides[1]) is { Equal: true } b && a.EnumUsr == b.EnumUsr)
            {
                var union = new HashSet<string>(a.Constants, StringComparer.Ordinal);
                union.UnionWith(b.Constants);
                return (a.EnumUsr, union, true);
            }

            return null;
        }

        return Comparison(expression) is { } c ? (c.EnumUsr, new HashSet<string>(StringComparer.Ordinal) { c.Constant }, c.Equal) : null;
    }

    /// <summary>behavior_ == Behavior::kRush・behavior_ != X（std::optional との比べも）。</summary>
    private (string EnumUsr, string Constant, bool Equal)? Comparison(CXCursor expression)
    {
        var u = Unwrap(expression);
        bool equal;
        List<CXCursor> sides;
        if (u.Kind == CXCursorKind.CXCursor_BinaryOperator
            && u.BinaryOperatorKind is CXBinaryOperatorKind.CXBinaryOperator_EQ or CXBinaryOperatorKind.CXBinaryOperator_NE)
        {
            equal = u.BinaryOperatorKind == CXBinaryOperatorKind.CXBinaryOperator_EQ;
            sides = ExpressionChildren(u);
        }
        else if (u.Kind == CXCursorKind.CXCursor_CallExpr && ClangInterop.Take(u.Referenced.Spelling) is "operator==" or "operator!=")
        {
            equal = ClangInterop.Take(u.Referenced.Spelling) == "operator==";
            sides = Arguments(u);
        }
        else
        {
            return null;
        }

        if (sides.Count != 2)
        {
            return null;
        }

        var constant = EnumConstant(sides[1]) ?? EnumConstant(sides[0]);
        var other = EnumConstant(sides[1]) is null ? sides[1] : sides[0];
        if (constant is not { } c || EnumConstant(other) is not null)
        {
            return null;
        }

        return (c.EnumUsr, c.Name, equal);
    }

    /// <summary>その文のあとへは進まないか（return・break・continue・goto・throw で終わる）。</summary>
    private static bool Exits(CXCursor statement)
    {
        switch (statement.Kind)
        {
            case CXCursorKind.CXCursor_ReturnStmt:
            case CXCursorKind.CXCursor_BreakStmt:
            case CXCursorKind.CXCursor_ContinueStmt:
            case CXCursorKind.CXCursor_GotoStmt:
            case CXCursorKind.CXCursor_CXXThrowExpr:
                return true;
            case CXCursorKind.CXCursor_CompoundStmt:
                return StatementParts.Children(statement).LastOrDefault() is { } last && !last.IsNull && Exits(last);
            default:
                return false;
        }
    }

    // ---- 遷移を控える ----

    /// <summary>target = value の形。target がメンバ変数・グローバル変数で、value が状態（か、状態を返す関数）なら遷移。</summary>
    private void RecordWrite(CXCursor target, CXCursor value, CXCursor at, Frame? frames)
    {
        if (current is null)
        {
            return;
        }

        var lhs = Unwrap(target);
        var declaration = lhs.Kind is CXCursorKind.CXCursor_MemberRefExpr or CXCursorKind.CXCursor_DeclRefExpr or CXCursorKind.CXCursor_MemberRef
            ? lhs.Referenced
            : default;
        if (declaration.IsNull || !IsStateHolder(declaration))
        {
            return;
        }

        var variable = ClangInterop.Take(declaration.Spelling);
        var targets = new List<(string EnumUsr, string? Constant, CXCursor? Chooser, string? Extra)>();
        CollectTargets(value, null, targets);
        if (targets.Count == 0)
        {
            return;
        }

        foreach (var (enumUsr, constant, chooser, extra) in targets)
        {
            if (constant is not null && IsSentinel(constant))
            {
                continue;
            }

            NoteVariable(enumUsr, target, isSwitch: false);
            if (IsAuxiliary(variable))
            {
                continue;
            }

            Add(enumUsr, constant, chooser, variable, extra, at, frames);
        }
    }

    /// <summary>ChangeState(Behavior::kRush) のような、状態を渡して切り替える関数。</summary>
    private void RecordCall(CXCursor call, Frame? frames)
    {
        if (current is null)
        {
            return;
        }

        var callee = call.Referenced;
        if (callee.IsNull)
        {
            return;
        }

        var name = ClangInterop.Take(callee.Spelling);
        if (name == "operator=")
        {
            var arguments = Arguments(call);
            if (arguments.Count == 2)
            {
                RecordWrite(arguments[0], arguments[1], call, frames);
            }

            return;
        }

        if (callee.Location.IsInSystemHeader || callee.IsImplicit || name.StartsWith("operator", StringComparison.Ordinal) || callee.Kind == CXCursorKind.CXCursor_Constructor)
        {
            return;
        }

        var usr = ClangInterop.Take(callee.Usr);
        if (usr.Length > 0)
        {
            calls.Add(new CallFact(current.Usr, usr, frames, lambdaDepth > 0));
        }

        var lower = name.ToLowerInvariant();
        if (!RequestWords.Any(w => lower.Contains(w)))
        {
            return;
        }

        foreach (var argument in Arguments(call))
        {
            if (EnumConstant(argument) is { } constant && !IsSentinel(constant.Name))
            {
                Add(constant.EnumUsr, constant.Name, null, name + "()", null, call, frames);
            }
        }
    }

    private void Add(string enumUsr, string? constant, CXCursor? chooser, string variable, string? extra, CXCursor at, Frame? frames)
    {
        if (constant is not null)
        {
            enums[enumUsr].Used.Add(constant);
        }

        transitions.Add(new TransitionFact
        {
            EnumUsr = enumUsr,
            Target = constant,
            ChooserUsr = chooser is { } c ? ClangInterop.Take(c.Usr) : null,
            ChooserName = chooser is { } n ? ClangInterop.Take(n.Spelling) : null,
            Variable = variable,
            Function = current!,
            InLambda = lambdaDepth > 0,
            Frames = frames,
            ExtraCondition = extra,
            Location = text.LocationOf(at),
            Text = Clean(text.Of(at) ?? ""),
        });
    }

    /// <summary>代入する値から、行き先の状態を取り出す。? : なら両方、enum を返す関数ならその関数。</summary>
    private void CollectTargets(CXCursor value, string? extra, List<(string EnumUsr, string? Constant, CXCursor? Chooser, string? Extra)> output)
    {
        var u = Unwrap(value);
        if (EnumConstant(u) is { } constant)
        {
            output.Add((constant.EnumUsr, constant.Name, null, extra));
            return;
        }

        if (u.Kind == CXCursorKind.CXCursor_ConditionalOperator)
        {
            var parts = ExpressionChildren(u);
            if (parts.Count == 3)
            {
                var condition = Clean(text.Of(parts[0]) ?? "?");
                CollectTargets(parts[1], Join(extra, condition), output);
                CollectTargets(parts[2], Join(extra, "!(" + condition + ")"), output);
            }

            return;
        }

        if (u.Kind == CXCursorKind.CXCursor_CallExpr)
        {
            var callee = u.Referenced;
            if (callee.IsNull || callee.Location.IsInSystemHeader || callee.Kind == CXCursorKind.CXCursor_Constructor
                || ClangInterop.Take(callee.Spelling).StartsWith("operator", StringComparison.Ordinal))
            {
                return;
            }

            if (EnumOfType(u.Type) is { } enumUsr)
            {
                EnsureEnum(enumUsr, u.Type);
                if (enums.ContainsKey(enumUsr))
                {
                    output.Add((enumUsr, null, callee, extra));
                }
            }
        }
    }

    private static string? Join(string? a, string b) => a is null ? b : a + " && " + b;

    /// <summary>状態を入れておく変数か（メンバ変数・グローバル変数・static 変数。関数の中の変数は除く）。</summary>
    private static bool IsStateHolder(CXCursor declaration)
    {
        if (declaration.Kind == CXCursorKind.CXCursor_FieldDecl)
        {
            return true;
        }

        if (declaration.Kind != CXCursorKind.CXCursor_VarDecl)
        {
            return false;
        }

        var parent = declaration.SemanticParent;
        return !FunctionModel.IsFunctionKind(parent.Kind) && parent.Kind != CXCursorKind.CXCursor_LambdaExpr;
    }

    /// <summary>preBehavior_・lastState のような、前の状態を覚えておく変数。遷移には数えない。</summary>
    private static bool IsAuxiliary(string variable)
    {
        var name = variable.TrimEnd('_');
        if (name.StartsWith("m_", StringComparison.Ordinal))
        {
            name = name.Substring(2);
        }

        var lower = name.ToLowerInvariant();
        foreach (var prefix in AuxiliaryPrefixes)
        {
            if (lower.StartsWith(prefix, StringComparison.Ordinal) && lower.Length > prefix.Length
                && (char.IsUpper(name[prefix.Length]) || name[prefix.Length] == '_'))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>最初の状態を入れる関数（Initialize・RushInitialize・Reset・Setup など。StartAttack のような「始める」関数は遷移なので含めない）。Update を含む名前は除く。</summary>
    private static bool IsInitName(string lower) =>
        !lower.Contains("update")
        && (lower.Contains("init") || lower.Contains("reset") || lower.Contains("setup"));

    /// <summary>予約の変数（behaviorRequest_・nextState_）。今の状態の表示には使わない。</summary>
    private static bool IsRequest(string variable)
    {
        var lower = variable.ToLowerInvariant();
        return lower.Contains("request") || lower.Contains("next") || lower.Contains("req_") || lower.EndsWith("req", StringComparison.Ordinal);
    }

    /// <summary>kUnknown・None・Count のような、状態ではない印。</summary>
    private static bool IsSentinel(string constant)
    {
        var name = constant;
        if (name.Length > 1 && name[0] is 'k' or 'e' && char.IsUpper(name[1]))
        {
            name = name.Substring(1);
        }

        var lower = name.TrimStart('_').ToLowerInvariant();
        foreach (var prefix in new[] { "state_", "phase_", "behavior_", "mode_", "scene_" })
        {
            if (lower.StartsWith(prefix, StringComparison.Ordinal))
            {
                lower = lower.Substring(prefix.Length);
            }
        }

        return SentinelNames.Contains(lower);
    }

    private void NoteVariable(string enumUsr, CXCursor expression, bool isSwitch)
    {
        var u = Unwrap(expression);
        if (u.Kind is not (CXCursorKind.CXCursor_MemberRefExpr or CXCursorKind.CXCursor_DeclRefExpr or CXCursorKind.CXCursor_MemberRef))
        {
            return;
        }

        var declaration = u.Referenced;
        if (declaration.IsNull || !IsStateHolder(declaration))
        {
            return;
        }

        var name = ClangInterop.Take(declaration.Spelling);
        if (!variables.TryGetValue(enumUsr, out var list))
        {
            variables[enumUsr] = list = new Dictionary<string, VariableInfo>(StringComparer.Ordinal);
        }

        if (!list.TryGetValue(name, out var info))
        {
            var parent = declaration.SemanticParent;
            list[name] = info = new VariableInfo
            {
                Name = name,
                ClassName = ClassIndex.IsClassKind(parent.Kind) ? ClangInterop.Take(parent.Spelling) : null,
            };
        }

        if (isSwitch)
        {
            info.Switches++;
        }
        else
        {
            info.Writes++;
        }
    }

    /// <summary>式の中に書いてある状態を控える（enum を返す関数の候補・図に出す状態を決めるのに使う）。</summary>
    private void Mention(CXCursor cursor)
    {
        if (current is null)
        {
            return;
        }

        void One(CXCursor c)
        {
            if (EnumConstant(c) is { } constant)
            {
                if (!mentions.TryGetValue(current!.Usr, out var byEnum))
                {
                    mentions[current.Usr] = byEnum = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
                }

                if (!byEnum.TryGetValue(constant.EnumUsr, out var set))
                {
                    byEnum[constant.EnumUsr] = set = new HashSet<string>(StringComparer.Ordinal);
                }

                set.Add(constant.Name);
                enums[constant.EnumUsr].Used.Add(constant.Name);
            }
        }

        if (cursor.Kind == CXCursorKind.CXCursor_DeclRefExpr)
        {
            One(cursor);
            return;
        }

        // if の条件の中（Walk でも通るが、ここで比べている状態をまとめて拾う）。
        ClangInterop.VisitChildren(cursor, (child, _) =>
        {
            if (child.Kind == CXCursorKind.CXCursor_DeclRefExpr)
            {
                One(child);
            }

            return CXChildVisitResult.CXChildVisit_Recurse;
        });
    }

    /// <summary>メンバ変数・グローバル変数の初期値（Behavior behavior_ = Behavior::kRoot;）。ヘッダに書いてあるものも見る。</summary>
    private void CollectInitialValues(CXCursor root)
    {
        ClangInterop.VisitChildren(root, (cursor, _) =>
        {
            if (cursor.Location.IsInSystemHeader)
            {
                return CXChildVisitResult.CXChildVisit_Continue;
            }

            switch (cursor.Kind)
            {
                case CXCursorKind.CXCursor_Namespace:
                case CXCursorKind.CXCursor_LinkageSpec:
                case var kind when ClassIndex.IsClassKind(kind):
                    return CXChildVisitResult.CXChildVisit_Recurse;

                case CXCursorKind.CXCursor_FieldDecl:
                case CXCursorKind.CXCursor_VarDecl:
                {
                    var name = ClangInterop.Take(cursor.Spelling);
                    if (IsAuxiliary(name))
                    {
                        return CXChildVisitResult.CXChildVisit_Continue;
                    }

                    foreach (var child in Children(cursor))
                    {
                        if (IsExpression(child) && EnumConstant(child) is { } constant && enums.ContainsKey(constant.EnumUsr) && !IsSentinel(constant.Name))
                        {
                            initialValues.Add((constant.EnumUsr, constant.Name, name, text.LocationOf(cursor)));
                        }
                    }

                    return CXChildVisitResult.CXChildVisit_Continue;
                }

                default:
                    return CXChildVisitResult.CXChildVisit_Continue;
            }
        });
    }

    // ---- enum を決める ----

    private List<StateMachineCandidate> Candidates()
    {
        var list = new List<StateMachineCandidate>();
        foreach (var info in enums.Values)
        {
            var transitionCount = transitions.Count(t => t.EnumUsr == info.Usr);
            var switchCount = switches.Count(s => s.EnumUsr == info.Usr);
            var states = info.Constants.Count(c => !IsSentinel(c.Name));
            if (states < 2 || transitionCount == 0 && switchCount == 0 || transitionCount == 0 && !variables.ContainsKey(info.Usr))
            {
                continue;
            }

            list.Add(new StateMachineCandidate { Usr = info.Usr, Name = info.Name, Transitions = transitionCount, Switches = switchCount });
        }

        return list.OrderByDescending(c => c.Transitions + c.Switches * 2).ThenBy(c => c.Name, StringComparer.Ordinal).ToList();
    }

    /// <summary>カーソルが enum・状態・状態の変数の上なら、その enum。関数の中なら、その関数で使っている enum のうち遷移の多いもの。</summary>
    private string? EnumAtCaret(CXTranslationUnit translationUnit, string filePath, int line, int column, SourceTextCache source, List<StateMachineCandidate> candidates)
    {
        var known = candidates.Select(c => c.Usr).ToHashSet(StringComparer.Ordinal);
        if (ReferenceFinder.ResolveTarget(translationUnit, filePath, line, column, source) is { } symbol)
        {
            string? usr = symbol.Kind switch
            {
                CXCursorKind.CXCursor_EnumDecl => ClangInterop.Take(symbol.Usr),
                CXCursorKind.CXCursor_EnumConstantDecl => ClangInterop.Take(symbol.SemanticParent.Usr),
                CXCursorKind.CXCursor_FieldDecl or CXCursorKind.CXCursor_VarDecl => EnumOfType(symbol.Type),
                _ => null,
            };
            if (usr is not null && known.Contains(usr))
            {
                return usr;
            }
        }

        var inside = functions.Values.FirstOrDefault(f => line >= f.FirstLine && line <= f.LastLine);
        if (inside is null)
        {
            return null;
        }

        var used = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var t in transitions.Where(t => t.Function == inside))
        {
            used[t.EnumUsr] = used.GetValueOrDefault(t.EnumUsr) + 1;
        }

        foreach (var s in switches.Where(s => s.Location is { } at && at.Line >= inside.FirstLine && at.Line <= inside.LastLine))
        {
            used[s.EnumUsr] = used.GetValueOrDefault(s.EnumUsr) + 2;
        }

        return used.Where(p => known.Contains(p.Key)).OrderByDescending(p => p.Value).Select(p => p.Key).FirstOrDefault();
    }

    // ---- 図にする ----

    private void Draw(string enumUsr, StateMachineRequest request, StateMachineResult result, ProjectIndex? project, string mainFile)
    {
        var info = enums[enumUsr];
        result.EnumUsr = enumUsr;
        result.EnumName = info.Name;
        var graph = new Graph { Kind = GraphKind.StateMachine, Title = F($"状態遷移図: {info.Name}（{Path.GetFileName(mainFile)}）") };
        result.Graph = graph;

        var states = info.Constants.Where(c => !IsSentinel(c.Name)).Select(c => c.Name).ToList();
        var stateSet = states.ToHashSet(StringComparer.Ordinal);
        var functionStates = PropagateStates(enumUsr, stateSet);

        // 行き先の状態ごとの遷移（箱をつなぐ前に、出す状態を決めるため）。
        var edges = new Dictionary<(string From, string To, string Label, EdgeKind Kind), EdgeInfo>();
        var extraNodes = new Dictionary<string, GraphNode>(StringComparer.Ordinal);
        var selfLoops = new Dictionary<string, int>(StringComparer.Ordinal);
        var starts = new HashSet<string>(StringComparer.Ordinal);

        void Connect(string from, string to, string label, EdgeKind kind, TransitionFact? fact, string? description)
        {
            if (from == to)
            {
                selfLoops[from] = selfLoops.GetValueOrDefault(from) + 1;
                return;
            }

            var key = (from, to, label, kind);
            if (!edges.TryGetValue(key, out var edge))
            {
                edges[key] = edge = new EdgeInfo();
            }

            edge.Count++;
            if (fact is not null)
            {
                edge.Facts.Add(fact);
            }

            if (description is not null)
            {
                edge.Description ??= description;
            }
        }

        foreach (var fact in transitions.Where(t => t.EnumUsr == enumUsr))
        {
            var label = LabelOf(fact, enumUsr);
            var targets = new List<string>();
            string? chooserId = null;
            if (fact.Target is { } target && stateSet.Contains(target))
            {
                targets.Add("state:" + target);
            }
            else if (fact.ChooserUsr is { } chooser)
            {
                var candidates = mentions.TryGetValue(chooser, out var byEnum) && byEnum.TryGetValue(enumUsr, out var set)
                    ? states.Where(set.Contains).ToList()
                    : new List<string>();
                if (candidates.Count == 0)
                {
                    continue;
                }

                chooserId = "pick:" + chooser;
                if (!extraNodes.ContainsKey(chooserId))
                {
                    extraNodes[chooserId] = new GraphNode
                    {
                        Id = chooserId,
                        Label = fact.ChooserName + "()",
                        Shape = NodeShape.Diamond,
                        Location = functions.TryGetValue(chooser, out var chooserInfo) ? chooserInfo.Location : null,
                        Attributes = { ["role"] = "pick", ["detail"] = L("戻り値で決まる"), ["full"] = F($"{fact.ChooserName}() の戻り値で次の状態が決まる。点線の先は、この関数の中に書いてある状態（候補）") },
                    };
                    foreach (var candidate in candidates)
                    {
                        Connect(chooserId, "state:" + candidate, "", EdgeKind.Dependency, null, F($"{fact.ChooserName}() の中に {candidate} が書いてある（候補）"));
                    }
                }

                targets.Add(chooserId);
            }

            foreach (var from in SourcesOf(fact, enumUsr, stateSet, functionStates, extraNodes, starts))
            {
                foreach (var to in targets)
                {
                    // 開始からの線には、どの関数で入れるかを書く（条件があれば条件）。
                    Connect(from, to, from == "start" && label.Length == 0 ? fact.Function.Name + "()" : label, EdgeKind.Flow, fact, null);
                }
            }
        }

        // メンバ変数の初期値。
        foreach (var (e, constant, variable, location) in initialValues)
        {
            if (e == enumUsr && stateSet.Contains(constant) && !edges.Keys.Any(k => k.From == "start" && k.To == "state:" + constant))
            {
                EnsureStart(extraNodes);
                starts.Add(constant);
                Connect("start", "state:" + constant, L("初期値"), EdgeKind.Flow, null, F($"{variable} の初期値{((location is null ? "" : Paren($"{Path.GetFileName(location.FilePath)}:{location.Line}")))}"));
            }
        }

        // 図に出す状態: どこかで使っているもの。
        var shown = states.Where(s => info.Used.Contains(s) || edges.Keys.Any(k => k.To == "state:" + s)).ToList();
        var switchFacts = switches.Where(s => s.EnumUsr == enumUsr).ToList();
        var incoming = new HashSet<string>(StringComparer.Ordinal);
        var outgoing = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in edges.Keys)
        {
            incoming.Add(key.To);
            outgoing.Add(key.From);
            if (key.From.StartsWith("any:", StringComparison.Ordinal))
            {
                var excluded = key.From.Substring(4).Split(',');
                foreach (var s in states.Except(excluded))
                {
                    outgoing.Add("state:" + s);
                }
            }
        }

        var hasStart = edges.Keys.Any(k => k.From == "start");
        foreach (var state in shown)
        {
            var id = "state:" + state;
            var constant = info.Constants.First(c => c.Name == state);
            var node = new GraphNode
            {
                Id = id,
                Label = state,
                Shape = NodeShape.Terminal,
                Location = constant.Location,
                Attributes = { ["role"] = "state" },
            };
            var notes = new List<string>();
            if (selfLoops.TryGetValue(id, out var loops))
            {
                notes.Add(F($"↺ 自分へ {loops}"));
            }

            var hasIncoming = incoming.Contains(id);
            var hasCase = switchFacts.Any(s => s.Labels.Contains(state));
            if (!hasIncoming && (hasStart || state != shown[0]))
            {
                var elsewhere = OtherFileUses(project, constant.Usr, mainFile);
                if (elsewhere.Count == 0)
                {
                    node.Attributes["role"] = "warning";
                    notes.Add(L("どこからも来ない"));
                    result.Findings.Add(new StateMachineFinding
                    {
                        Level = StateMachineLevel.Warning,
                        NodeId = id,
                        Location = constant.Location,
                        Message = F($"{state} へ遷移する所が、このファイルにありません（case はあっても、この状態にはならない）。遷移を書き忘れていないか、ほかのファイルで切り替えていないかを確かめてください。"),
                    });
                }
                else
                {
                    notes.Add(L("ほかのファイルから"));
                    result.Findings.Add(new StateMachineFinding
                    {
                        Level = StateMachineLevel.Info,
                        NodeId = id,
                        Location = elsewhere[0].Location,
                        Message = F($"{state} へは、このファイルでは遷移していません。ほかのファイルで使っています: {(string.Join("、", elsewhere.Take(3).Select(r => $"{Path.GetFileName(r.Location.FilePath)}:{r.Location.Line}「{Clean(r.LineText ?? "")}」")))}"),
                    });
                }
            }

            if (hasIncoming && switchFacts.Count > 0 && !hasCase)
            {
                var defaulted = switchFacts.All(s => s.HasDefault);
                if (!defaulted)
                {
                    node.Attributes["role"] = "warning";
                }

                notes.Add(defaulted ? L("case が無い（default）") : L("case が無い"));
                result.Findings.Add(new StateMachineFinding
                {
                    Level = defaulted ? StateMachineLevel.Info : StateMachineLevel.Warning,
                    NodeId = id,
                    Location = switchFacts[0].Location,
                    Message = defaulted
                        ? F($"{state} に遷移しますが、switch ({switchFacts[0].Variable}) に case {state}: が無く、default の処理になります。")
                        : F($"{state} に遷移しますが、switch ({switchFacts[0].Variable}) に case {state}: がありません。この状態のあいだは何もしません（動きが止まる・抜け出せない原因になります）。"),
                });
            }

            if (hasIncoming && !outgoing.Contains(id))
            {
                var final = LooksFinal(state);
                notes.Add(final ? L("終わり") : L("出口なし"));
                result.Findings.Add(new StateMachineFinding
                {
                    Level = StateMachineLevel.Info,
                    NodeId = id,
                    Location = constant.Location,
                    Message = final
                        ? F($"{state} から出る遷移はありません（終わりの状態として正しそうです）。")
                        : F($"{state} から出る遷移が、このファイルにありません。一度この状態になると、ほかの状態に戻りません（外から切り替えるなら問題ありません）。"),
                });
            }

            if (notes.Count > 0)
            {
                node.Attributes["detail"] = string.Join(" / ", notes);
            }

            graph.Nodes.Add(node);
        }

        // 使っていない状態。
        var unused = states.Where(s => !shown.Contains(s)).ToList();
        if (unused.Count > 0)
        {
            result.Findings.Add(new StateMachineFinding
            {
                Level = StateMachineLevel.Info,
                Location = info.Constants.First(c => c.Name == unused[0]).Location,
                Message = F($"このファイルで使っていない状態: {string.Join("、", unused)}（図には出していません）"),
            });
        }

        if (!hasStart && shown.Count > 0)
        {
            result.Findings.Add(new StateMachineFinding
            {
                Level = StateMachineLevel.Info,
                Message = L("最初の状態（コンストラクタ・Initialize での代入、メンバ変数の初期値）が、このファイルとヘッダに見つかりません。"),
            });
        }

        // 同じ状態から、同じ条件で別の状態へ。
        foreach (var group in edges.Keys.Where(k => k.Kind == EdgeKind.Flow && k.Label.Length > 0 && k.From.StartsWith("state:", StringComparison.Ordinal))
                     .GroupBy(k => (k.From, k.Label)))
        {
            var targets = group.Select(k => k.To).Distinct().ToList();
            if (targets.Count < 2)
            {
                continue;
            }

            var names = targets.Select(t => graph.Nodes.FirstOrDefault(n => n.Id == t)?.Label ?? extraNodes.GetValueOrDefault(t)?.Label ?? t);
            var fact = edges[group.First()].Facts.FirstOrDefault();
            result.Findings.Add(new StateMachineFinding
            {
                Level = StateMachineLevel.Warning,
                NodeId = group.Key.From,
                Location = fact?.Location,
                Message = F($"{group.Key.From.Substring(6)} から、同じ条件「{group.Key.Label}」で {string.Join(L(" と "), names)} へ遷移します。両方が同じフレームで通ると、あとに書いた方だけが残ります。"),
            });
        }

        // ほかのファイルの遷移（索引があるとき）。
        var otherNotes = 0;
        foreach (var constant in info.Constants.Where(c => shown.Contains(c.Name)))
        {
            foreach (var use in OtherFileUses(project, constant.Usr, mainFile))
            {
                var line = use.LineText ?? "";
                if (otherNotes >= MaxOtherFileNotes || !LooksLikeAssignment(line) || result.Findings.Any(f => f.Location == use.Location))
                {
                    continue;
                }

                otherNotes++;
                result.Findings.Add(new StateMachineFinding
                {
                    Level = StateMachineLevel.Info,
                    NodeId = "state:" + constant.Name,
                    Location = use.Location,
                    Message = F($"ほかのファイルで {constant.Name} にしています（図には入っていません）: {Path.GetFileName(use.Location.FilePath)}:{use.Location.Line}「{Clean(line)}」"),
                });
            }
        }

        foreach (var node in extraNodes.Values.OrderBy(n => n.Id == "start" ? 0 : 1))
        {
            graph.Nodes.Insert(node.Id == "start" ? 0 : graph.Nodes.Count, node);
        }

        var ids = graph.Nodes.Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var pair in edges.Where(p => ids.Contains(p.Key.From) && ids.Contains(p.Key.To)))
        {
            var facts = pair.Value.Facts;
            var description = pair.Value.Description ?? string.Join("\n", facts.Take(4).Select(f =>
                $"{f.Function.FullName}{Paren(f.Location is { } at ? $"{Path.GetFileName(at.FilePath)}:{at.Line}" : "?")}: {StatementText.Shorten(f.Text, 80)}"))
                + (facts.Count > 4 ? F($"\nほか {facts.Count - 4} か所") : "");
            var fullLabel = facts.Select(f => FullLabelOf(f, enumUsr)).FirstOrDefault(l => l.Length > pair.Key.Label.Length);
            if (fullLabel is not null)
            {
                description = F($"条件: {fullLabel}\n{description}");
            }

            graph.Edges.Add(new GraphEdge
            {
                SourceId = pair.Key.From,
                TargetId = pair.Key.To,
                Kind = pair.Key.Kind,
                Label = pair.Key.Label.Length == 0 ? null : pair.Key.Label + (pair.Value.Count > 1 ? $" ×{pair.Value.Count}" : ""),
                Description = description,
                Location = facts.FirstOrDefault()?.Location,
            });
        }

        // デバッガで今の状態を読むための変数（switch している変数を先に）。
        if (variables.TryGetValue(enumUsr, out var holders))
        {
            result.Variables = holders.Values
                .OrderByDescending(v => v.Switches).ThenByDescending(v => v.Writes)
                .Select(v => new StateVariable { Name = v.Name, ClassName = v.ClassName, Switches = v.Switches, IsAuxiliary = IsAuxiliary(v.Name) || IsRequest(v.Name) })
                .ToList();
        }

        result.Findings.Sort((a, b) => b.Level.CompareTo(a.Level));
    }

    private sealed class EdgeInfo
    {
        public int Count { get; set; }
        public List<TransitionFact> Facts { get; } = new();
        public string? Description { get; set; }
    }

    private static void EnsureStart(Dictionary<string, GraphNode> extraNodes)
    {
        if (!extraNodes.ContainsKey("start"))
        {
            extraNodes["start"] = new GraphNode
            {
                Id = "start",
                Label = L("開始"),
                Shape = NodeShape.Ellipse,
                Attributes = { ["role"] = "start", ["full"] = L("コンストラクタ・Initialize などで最初に入れる状態") },
            };
        }
    }

    /// <summary>遷移の元。囲む case・if → 呼んでいる case → 初期化の関数なら「開始」→ それ以外は関数の箱。</summary>
    private IEnumerable<string> SourcesOf(TransitionFact fact, string enumUsr, HashSet<string> stateSet,
        Dictionary<string, HashSet<string>> functionStates, Dictionary<string, GraphNode> extraNodes, HashSet<string> starts)
    {
        for (var frame = fact.Frames; frame is not null; frame = frame.Next)
        {
            if (frame.EnumUsr != enumUsr || frame.States is null)
            {
                continue;
            }

            if (!frame.Negated)
            {
                return frame.States.Where(stateSet.Contains).Select(s => "state:" + s).ToList();
            }

            var excluded = frame.States.Where(stateSet.Contains).OrderBy(s => s, StringComparer.Ordinal).ToList();
            var id = "any:" + string.Join(",", excluded);
            if (!extraNodes.ContainsKey(id))
            {
                extraNodes[id] = new GraphNode
                {
                    Id = id,
                    Label = excluded.Count == 0 ? L("（どの状態でも）") : F($"（{string.Join(L("・"), excluded)} 以外）"),
                    Shape = NodeShape.Box,
                    Attributes = { ["role"] = "any", ["detail"] = L("どの状態からでも"), ["full"] = frame.Condition ?? "" },
                };
            }

            return new[] { id };
        }

        if (!fact.InLambda && functionStates.TryGetValue(fact.Function.Usr, out var inherited) && inherited.Count > 0)
        {
            return inherited.Select(s => "state:" + s).ToList();
        }

        if (fact.Function.IsInit && !fact.InLambda)
        {
            EnsureStart(extraNodes);
            if (fact.Target is not null)
            {
                starts.Add(fact.Target);
            }

            return new[] { "start" };
        }

        var eventId = "event:" + fact.Function.Usr + (fact.InLambda ? "#lambda" : "");
        if (!extraNodes.ContainsKey(eventId))
        {
            extraNodes[eventId] = new GraphNode
            {
                Id = eventId,
                Label = fact.Function.FullName + "()" + (fact.InLambda ? L(" のラムダ") : ""),
                Shape = NodeShape.Box,
                Location = fact.Function.Location,
                Attributes =
                {
                    ["role"] = "event",
                    ["detail"] = L("どの状態でも呼ばれる関数"),
                    ["full"] = L("状態の case の外で呼ばれる関数（当たり判定・入力のコールバックなど）。呼ばれたときの状態から、矢印の先へ遷移する"),
                },
            };
        }

        return new[] { eventId };
    }

    /// <summary>関数ごとに「どの状態のときに呼ばれるか」。case の中で呼んでいる関数から、呼ばれる関数へ伝える。</summary>
    private Dictionary<string, HashSet<string>> PropagateStates(string enumUsr, HashSet<string> stateSet)
    {
        var states = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        for (var round = 0; round < 6; round++)
        {
            var changed = false;
            foreach (var call in calls)
            {
                if (call.InLambda || !functions.ContainsKey(call.Callee))
                {
                    continue;
                }

                HashSet<string>? from = null;
                for (var frame = call.Frames; frame is not null; frame = frame.Next)
                {
                    if (frame.EnumUsr == enumUsr && frame.States is not null)
                    {
                        from = frame.Negated
                            ? stateSet.Except(frame.States).ToHashSet(StringComparer.Ordinal)
                            : frame.States.Where(stateSet.Contains).ToHashSet(StringComparer.Ordinal);
                        break;
                    }
                }

                from ??= states.GetValueOrDefault(call.Caller);
                if (from is null || from.Count == 0)
                {
                    continue;
                }

                if (!states.TryGetValue(call.Callee, out var set))
                {
                    states[call.Callee] = set = new HashSet<string>(StringComparer.Ordinal);
                }

                var before = set.Count;
                set.UnionWith(from);
                changed |= set.Count != before;
            }

            if (!changed)
            {
                break;
            }
        }

        return states;
    }

    /// <summary>矢印に付ける条件（短く）。同じ enum の case・if は元の状態なので入れない。</summary>
    private static string LabelOf(TransitionFact fact, string enumUsr)
    {
        var full = FullLabelOf(fact, enumUsr);
        return full.Length == 0 ? "" : StatementText.Shorten(full, MaxLabelLength);
    }

    private static string FullLabelOf(TransitionFact fact, string enumUsr)
    {
        var parts = new List<string>();
        for (var frame = fact.Frames; frame is not null; frame = frame.Next)
        {
            if (frame.EnumUsr == enumUsr || frame.Condition is not { Length: > 0 } condition)
            {
                continue;
            }

            parts.Insert(0, condition);
        }

        if (fact.ExtraCondition is { } extra)
        {
            parts.Add(extra);
        }

        return string.Join(" && ", parts);
    }

    private static bool LooksFinal(string state)
    {
        var lower = state.ToLowerInvariant();
        return new[] { "dead", "death", "die", "clear", "gameover", "over", "end", "finish", "result", "goal", "exit", "quit", "destroy" }.Any(lower.Contains);
    }

    private static bool LooksLikeAssignment(string line)
    {
        var index = line.IndexOf('=');
        while (index >= 0)
        {
            var before = index > 0 ? line[index - 1] : ' ';
            var after = index + 1 < line.Length ? line[index + 1] : ' ';
            if (after != '=' && before is not ('=' or '!' or '<' or '>'))
            {
                return true;
            }

            index = line.IndexOf('=', index + 2 > line.Length ? line.Length : index + 2);
        }

        var lower = line.ToLowerInvariant();
        return RequestWords.Any(w => lower.Contains(w + "(") || lower.Contains(w + "state(") || lower.Contains(w + "behavior("));
    }

    /// <summary>索引から、ほかの .cpp でこの状態を使っている所（宣言しているヘッダは除く）。</summary>
    private static List<Mitori.Protocol.Symbols.SymbolReference> OtherFileUses(ProjectIndex? project, string usr, string mainFile)
    {
        if (project is null || usr.Length == 0)
        {
            return new List<Mitori.Protocol.Symbols.SymbolReference>();
        }

        return project.ReferencesTo(usr)
            .Where(r => r.Kind is not (Mitori.Protocol.Symbols.ReferenceKind.Declaration or Mitori.Protocol.Symbols.ReferenceKind.Definition)
                        && !string.Equals(r.Location.FilePath, mainFile, StringComparison.OrdinalIgnoreCase)
                        && !r.Location.FilePath.EndsWith(".h", StringComparison.OrdinalIgnoreCase)
                        && !r.Location.FilePath.EndsWith(".hpp", StringComparison.OrdinalIgnoreCase))
            .OrderBy(r => r.Location.FilePath, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Location.Line)
            .ToList();
    }

    // ---- 式の小道具 ----

    /// <summary>括弧・暗黙の変換・一時オブジェクト・std::optional の作成など、1 つの式を包むだけのものをはがす。</summary>
    private static CXCursor Unwrap(CXCursor cursor)
    {
        for (var i = 0; i < 12; i++)
        {
            switch (cursor.Kind)
            {
                case CXCursorKind.CXCursor_DeclRefExpr:
                case CXCursorKind.CXCursor_MemberRefExpr:
                case CXCursorKind.CXCursor_ConditionalOperator:
                case CXCursorKind.CXCursor_BinaryOperator:
                case CXCursorKind.CXCursor_UnaryOperator:
                case CXCursorKind.CXCursor_IntegerLiteral:
                    return cursor;
                case CXCursorKind.CXCursor_CallExpr when cursor.Referenced.Kind != CXCursorKind.CXCursor_Constructor:
                    return cursor;
            }

            var children = ExpressionChildren(cursor);
            if (children.Count != 1)
            {
                return cursor;
            }

            cursor = children[0];
        }

        return cursor;
    }

    /// <summary>状態の値（Behavior::kRush・plain enum の Rush）なら、その enum と名前。</summary>
    private (string EnumUsr, string Name)? EnumConstant(CXCursor cursor)
    {
        var u = Unwrap(cursor);
        if (u.Kind != CXCursorKind.CXCursor_DeclRefExpr)
        {
            return null;
        }

        var declaration = u.Referenced;
        if (declaration.Kind != CXCursorKind.CXCursor_EnumConstantDecl)
        {
            return null;
        }

        var parent = declaration.SemanticParent;
        if (parent.Kind != CXCursorKind.CXCursor_EnumDecl || parent.Location.IsInSystemHeader)
        {
            return null;
        }

        var usr = ClangInterop.Take(parent.Usr);
        if (usr.Length == 0)
        {
            return null;
        }

        EnsureEnum(usr, parent);
        return (usr, ClangInterop.Take(declaration.Spelling));
    }

    private void EnsureEnum(string usr, CXType type)
    {
        if (enums.ContainsKey(usr))
        {
            return;
        }

        var declaration = Strip(type).Declaration;
        if (declaration.Kind != CXCursorKind.CXCursor_EnumDecl)
        {
            var c = Strip(type);
            if (c.NumTemplateArguments >= 1)
            {
                declaration = Strip(clang.Type_getTemplateArgumentAsType(c, 0)).Declaration;
            }
        }

        if (declaration.Kind == CXCursorKind.CXCursor_EnumDecl && !declaration.Location.IsInSystemHeader)
        {
            EnsureEnum(usr, declaration);
        }
    }

    private void EnsureEnum(string usr, CXCursor declaration)
    {
        if (enums.ContainsKey(usr))
        {
            return;
        }

        var name = ClangInterop.Take(declaration.Spelling);
        var parent = declaration.SemanticParent;
        if (ClassIndex.IsClassKind(parent.Kind))
        {
            name = ClangInterop.Take(parent.Spelling) + "::" + name;
        }

        var info = new EnumInfo { Usr = usr, Name = name.Length == 0 ? L("(名前の無い enum)") : name };
        ClangInterop.VisitChildren(declaration, (child, _) =>
        {
            if (child.Kind == CXCursorKind.CXCursor_EnumConstantDecl)
            {
                info.Constants.Add((ClangInterop.Take(child.Spelling), ClangInterop.Take(child.Usr), text.LocationOf(child)));
            }

            return CXChildVisitResult.CXChildVisit_Continue;
        });
        enums[usr] = info;
    }

    /// <summary>型が enum（か、std::optional&lt;enum&gt;）なら、その enum の USR。</summary>
    private static string? EnumOfType(CXType type)
    {
        var c = Strip(type);
        var declaration = c.Declaration;
        if (declaration.Kind != CXCursorKind.CXCursor_EnumDecl && c.NumTemplateArguments >= 1)
        {
            declaration = Strip(clang.Type_getTemplateArgumentAsType(c, 0)).Declaration;
        }

        return declaration.Kind == CXCursorKind.CXCursor_EnumDecl && !declaration.Location.IsInSystemHeader
            ? ClangInterop.Take(declaration.Usr) is { Length: > 0 } usr ? usr : null
            : null;
    }

    private static CXType Strip(CXType type)
    {
        var c = type.CanonicalType;
        if (c.kind is CXTypeKind.CXType_LValueReference or CXTypeKind.CXType_RValueReference)
        {
            c = c.PointeeType.CanonicalType;
        }

        return c;
    }

    /// <summary>switch の条件・代入の左側の変数の名前（behavior_）。</summary>
    private static string? VariableName(CXCursor expression)
    {
        var u = Unwrap(expression);
        return u.Kind is CXCursorKind.CXCursor_MemberRefExpr or CXCursorKind.CXCursor_DeclRefExpr
            ? ClangInterop.Take(u.Referenced.Spelling)
            : null;
    }

    private static List<CXCursor> Arguments(CXCursor call)
    {
        var list = new List<CXCursor>();
        var count = call.NumArguments;
        for (var i = 0; i < count; i++)
        {
            list.Add(call.GetArgument((uint)i));
        }

        return list;
    }

    private static List<CXCursor> Children(CXCursor cursor)
    {
        var children = new List<CXCursor>();
        ClangInterop.VisitChildren(cursor, (child, _) =>
        {
            children.Add(child);
            return CXChildVisitResult.CXChildVisit_Continue;
        });
        return children;
    }

    private static List<CXCursor> ExpressionChildren(CXCursor cursor) => Children(cursor).Where(IsExpression).ToList();

    private static bool IsExpression(CXCursor cursor) =>
        cursor.Kind >= CXCursorKind.CXCursor_FirstExpr && cursor.Kind <= CXCursorKind.CXCursor_LastExpr;

    /// <summary>条件の文字列: 空白をまとめ、外側の括弧をはずす。</summary>
    private static string Clean(string value)
    {
        var s = StatementText.CollapseSpaces(value).Trim().TrimEnd(';').Trim();
        while (s.Length >= 2 && s[0] == '(' && s[s.Length - 1] == ')' && Balanced(s.Substring(1, s.Length - 2)))
        {
            s = s.Substring(1, s.Length - 2).Trim();
        }

        return s;
    }

    private static bool Balanced(string s)
    {
        var depth = 0;
        foreach (var ch in s)
        {
            depth += ch == '(' ? 1 : ch == ')' ? -1 : 0;
            if (depth < 0)
            {
                return false;
            }
        }

        return depth == 0;
    }
}
