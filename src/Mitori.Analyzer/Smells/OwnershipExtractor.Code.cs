using System.Globalization;
using System.Text.RegularExpressions;
using ClangSharp.Interop;
using Mitori.Analyzer.Clang;
using Mitori.Analyzer.Flow;
using Mitori.Protocol;

namespace Mitori.Analyzer.Smells;

/// <summary>
/// 関数の本体から、度とラジアンの取り違え・対で呼ぶ関数の呼び忘れ・D3D12 のリソースの名前の付け忘れの材料を控える。
/// </summary>
internal sealed partial class OwnershipExtractor
{
    private const int MaxWords = 3000;

    // ---- 度とラジアン ----

    /// <summary>ラジアンを受け取る関数と、その引数の番号。</summary>
    private static readonly Dictionary<string, int[]> RadianFunctions = new(StringComparer.Ordinal)
    {
        ["sin"] = new[] { 0 }, ["cos"] = new[] { 0 }, ["tan"] = new[] { 0 },
        ["sinf"] = new[] { 0 }, ["cosf"] = new[] { 0 }, ["tanf"] = new[] { 0 },
        ["sinl"] = new[] { 0 }, ["cosl"] = new[] { 0 }, ["tanl"] = new[] { 0 },
        ["XMScalarSin"] = new[] { 0 }, ["XMScalarCos"] = new[] { 0 }, ["XMScalarSinEst"] = new[] { 0 }, ["XMScalarCosEst"] = new[] { 0 },
        ["XMScalarSinCos"] = new[] { 2 }, ["XMScalarSinCosEst"] = new[] { 2 },
        ["XMMatrixRotationX"] = new[] { 0 }, ["XMMatrixRotationY"] = new[] { 0 }, ["XMMatrixRotationZ"] = new[] { 0 },
        ["XMMatrixRotationRollPitchYaw"] = new[] { 0, 1, 2 }, ["XMQuaternionRotationRollPitchYaw"] = new[] { 0, 1, 2 },
        ["XMMatrixRotationAxis"] = new[] { 1 }, ["XMMatrixRotationNormal"] = new[] { 1 },
        ["XMQuaternionRotationAxis"] = new[] { 1 }, ["XMQuaternionRotationNormal"] = new[] { 1 },
        ["XMMatrixPerspectiveFovLH"] = new[] { 0 }, ["XMMatrixPerspectiveFovRH"] = new[] { 0 },
    };

    private static readonly Regex WordPattern = new(@"[A-Z]?[a-z]+|[A-Z]+(?![a-z])|\d+", RegexOptions.Compiled);
    private static readonly HashSet<string> DegreeWords = new(StringComparer.Ordinal) { "deg", "degree", "degrees", "kakudo" };
    private static readonly HashSet<string> RadianWords = new(StringComparer.Ordinal) { "rad", "radian", "radians" };
    private static readonly Regex NumberText = new(@"^\s*-?\s*([0-9]+(\.[0-9]*)?|\.[0-9]+)([eE][-+]?[0-9]+)?[fFlLuU]*\s*$", RegexOptions.Compiled);

    // ---- 対で呼ぶ関数 ----

    /// <summary>ImGui の始める関数 → 終える関数。</summary>
    private static readonly Dictionary<string, string> ImGuiBegins = new(StringComparer.Ordinal)
    {
        ["Begin"] = "End", ["BeginChild"] = "EndChild", ["BeginChildFrame"] = "EndChildFrame", ["BeginGroup"] = "EndGroup",
        ["BeginMenuBar"] = "EndMenuBar", ["BeginMainMenuBar"] = "EndMainMenuBar", ["BeginMenu"] = "EndMenu", ["BeginCombo"] = "EndCombo",
        ["BeginListBox"] = "EndListBox", ["ListBoxHeader"] = "ListBoxFooter", ["BeginTabBar"] = "EndTabBar", ["BeginTabItem"] = "EndTabItem",
        ["BeginTable"] = "EndTable", ["BeginTooltip"] = "EndTooltip", ["BeginItemTooltip"] = "EndTooltip",
        ["BeginPopup"] = "EndPopup", ["BeginPopupModal"] = "EndPopup", ["BeginPopupContextItem"] = "EndPopup",
        ["BeginPopupContextWindow"] = "EndPopup", ["BeginPopupContextVoid"] = "EndPopup",
        ["BeginDragDropSource"] = "EndDragDropSource", ["BeginDragDropTarget"] = "EndDragDropTarget", ["BeginDisabled"] = "EndDisabled",
        ["BeginMultiSelect"] = "EndMultiSelect",
        ["TreeNode"] = "TreePop", ["TreeNodeEx"] = "TreePop", ["TreeNodeV"] = "TreePop", ["TreeNodeExV"] = "TreePop", ["TreePush"] = "TreePop",
        ["PushID"] = "PopID", ["PushStyleVar"] = "PopStyleVar", ["PushStyleVarX"] = "PopStyleVar", ["PushStyleVarY"] = "PopStyleVar",
        ["PushStyleColor"] = "PopStyleColor", ["PushItemWidth"] = "PopItemWidth", ["PushFont"] = "PopFont", ["PushTextWrapPos"] = "PopTextWrapPos",
        ["PushClipRect"] = "PopClipRect", ["PushButtonRepeat"] = "PopButtonRepeat", ["PushItemFlag"] = "PopItemFlag", ["PushTabStop"] = "PopTabStop",
        ["PushAllowKeyboardFocus"] = "PopAllowKeyboardFocus",
    };

    private static readonly HashSet<string> ImGuiEnds = new(ImGuiBegins.Values, StringComparer.Ordinal);

    /// <summary>false が返っても End を呼ばなければならない ImGui の関数（ほかの bool を返す Begin… は true のときだけ End）。</summary>
    private static readonly HashSet<string> ImGuiEndAlways = new(StringComparer.Ordinal) { "Begin", "BeginChild", "BeginChildFrame" };

    private static readonly HashSet<string> ResourceCreators = new(StringComparer.Ordinal)
    {
        "CreateCommittedResource", "CreateCommittedResource1", "CreateCommittedResource2", "CreateCommittedResource3",
        "CreatePlacedResource", "CreatePlacedResource1", "CreatePlacedResource2",
        "CreateReservedResource", "CreateReservedResource1", "CreateReservedResource2",
    };

    private enum BeginContext
    {
        /// <summary>戻り値を使っていない（文として呼んだだけ）。</summary>
        Discarded,

        /// <summary>if の条件の中。</summary>
        InCondition,

        /// <summary>変数に入れた・式の途中など。</summary>
        Other,
    }

    private sealed class PairEvent
    {
        public string Group = "";
        public string BeginName = "";
        public string EndName = "";
        public bool IsBegin;
        public bool IsReturn;
        public bool EndAlways;
        public bool CheckMissing;
        public int Count = 1;
        public uint Offset;
        public BeginContext Context;
        public bool Negated;

        /// <summary>if の条件だが、FAILED(…)・== false などで、true のときに then へ入るのか分からない。</summary>
        public bool PolarityUnknown;
        public uint ThenStart;
        public uint ThenEnd;
        public SourceLocation? Location;
        public string Text = "";
    }

    private readonly List<PairEvent> pairEvents = new();
    private readonly HashSet<string> functionResourceLocals = new(StringComparer.Ordinal);
    private readonly HashSet<string> wordSeen = new(StringComparer.Ordinal);
    private int lambdaDepth;

    /// <summary>OnCall から呼ぶ。角度・対の関数・リソースを見る。</summary>
    private void OnCodeCall(CXCursor call, CXCursor callee, string name, List<CXCursor> arguments, List<CXCursor> parents)
    {
        if (function.Length == 0 || callee.IsNull)
        {
            return;
        }

        if (name is "_wassert" or "_assert" or "__assert_fail" or "__assert_rtn")
        {
            CheckAssert(call, parents);
            return;
        }

        CheckAngles(call, callee, name, arguments);
        if (lambdaDepth == 0)
        {
            RecordPair(call, callee, name, arguments, parents);
        }

        RecordResource(call, callee, name, arguments, parents);
        RecordLists(call, callee, name, arguments, parents);
    }

    // ---- Release でだけ壊れる所 ----

    /// <summary>
    /// 副作用が無いとみなす関数（Get・Is・size など）。const のメンバ関数もそうみなす。
    /// </summary>
    private static readonly Regex PureName = new(
        @"^(Get|get|Is|is|Has|has|Can|can|Find|find|Contains|contains|Count|count|Exists|exists|Equals|Valid|valid|Check|check)|^(size|empty|length|data|c_str|at|begin|end|front|back|strcmp|wcscmp|strncmp|strlen|wcslen|_stricmp|abs|fabs|fabsf|isnan|isinf|isfinite|SUCCEEDED|FAILED|operator.*)$",
        RegexOptions.Compiled);

    private void CheckAssert(CXCursor wassert, List<CXCursor> parents)
    {
        // assert(e) は (void)((!!(e)) || (_wassert(…), 0)) に展開される。|| の左が e。
        CXCursor? condition = null;
        for (var i = parents.Count - 1; i >= 0; i--)
        {
            if (parents[i].Kind == CXCursorKind.CXCursor_BinaryOperator && parents[i].BinaryOperatorKind == CXBinaryOperatorKind.CXBinaryOperator_LOr)
            {
                condition = FirstExpression(parents[i]);
                break;
            }
        }

        if (condition is not { } e)
        {
            return;
        }

        var at = text.LocationOf(e);
        var line = LineText(at);
        var found = new List<(string Kind, string What)>();
        FindSideEffects(e, found, 0);
        foreach (var (kind, what) in found.Distinct().Take(3))
        {
            if (count++ < MaxItemsPerFile)
            {
                facts.Asserts.Add(new AssertSideEffect { Kind = kind, What = what, Condition = line, FunctionName = functionName, Location = at, Text = line });
            }
        }
    }

    private void FindSideEffects(CXCursor cursor, List<(string, string)> found, int depth)
    {
        if (depth > 40)
        {
            return;
        }

        switch (cursor.Kind)
        {
            case CXCursorKind.CXCursor_LambdaExpr:
                return;

            case CXCursorKind.CXCursor_CallExpr:
            {
                var callee = cursor.Referenced;
                var name = ClangInterop.Take(cursor.Spelling);
                var isConst = callee.Kind == CXCursorKind.CXCursor_CXXMethod && callee.CXXMethod_IsConst;
                if (name.Length > 0 && callee.Kind != CXCursorKind.CXCursor_Constructor && !isConst && !PureName.IsMatch(name))
                {
                    found.Add(("call", name));
                }

                break;
            }

            case CXCursorKind.CXCursor_BinaryOperator when cursor.BinaryOperatorKind == CXBinaryOperatorKind.CXBinaryOperator_Assign:
            case CXCursorKind.CXCursor_CompoundAssignOperator:
                found.Add(("assign", text.Of(cursor) ?? "="));
                break;

            case CXCursorKind.CXCursor_UnaryOperator when cursor.UnaryOperatorKind is CXUnaryOperatorKind.CXUnaryOperator_PreInc or CXUnaryOperatorKind.CXUnaryOperator_PreDec
                or CXUnaryOperatorKind.CXUnaryOperator_PostInc or CXUnaryOperatorKind.CXUnaryOperator_PostDec:
                found.Add(("assign", text.Of(cursor) ?? "++"));
                break;
        }

        foreach (var child in Children(cursor))
        {
            FindSideEffects(child, found, depth + 1);
        }
    }

    // ---- 度とラジアン ----

    private void CheckAngles(CXCursor call, CXCursor callee, string name, List<CXCursor> arguments)
    {
        if (RadianFunctions.TryGetValue(name, out var indices) && (callee.Location.IsInSystemHeader || name.StartsWith("XM", StringComparison.Ordinal) || !IsUserFunction(callee)))
        {
            foreach (var index in indices)
            {
                if (index < arguments.Count)
                {
                    CheckRadianArgument(call, name, "", arguments[index]);
                }
            }

            return;
        }

        if (!IsUserFunction(callee) || callee.Location.IsInSystemHeader)
        {
            return;
        }

        var count = Math.Min(arguments.Count, Math.Max(0, clang.Cursor_getNumArguments(callee)));
        for (var i = 0; i < count; i++)
        {
            var parameter = ClangInterop.Take(clang.Cursor_getArgument(callee, (uint)i).Spelling);
            if (parameter.Length == 0)
            {
                continue;
            }

            var words = Words(parameter);
            if (words.Overlaps(RadianWords) || parameter.StartsWith("fov", StringComparison.OrdinalIgnoreCase))
            {
                CheckRadianArgument(call, name, parameter, arguments[i]);
            }
            else if (words.Overlaps(DegreeWords) && ArgumentName(arguments[i]) is { } argumentName && Words(argumentName).Overlaps(RadianWords))
            {
                AddAngle(call, name, parameter, arguments[i], "radian-to-degree");
            }
        }
    }

    private void CheckRadianArgument(CXCursor call, string callee, string parameter, CXCursor argument)
    {
        if (ArgumentName(argument) is { } argumentName)
        {
            if (Words(argumentName).Overlaps(DegreeWords))
            {
                AddAngle(call, callee, parameter, argument, "name");
            }

            return;
        }

        var value = Unwrap(argument);
        if (value.Kind is CXCursorKind.CXCursor_IntegerLiteral or CXCursorKind.CXCursor_FloatingLiteral
            && text.Of(value) is { } literal && NumberText.IsMatch(literal)
            && double.TryParse(literal.Trim().TrimEnd('f', 'F', 'l', 'L', 'u', 'U'), NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
        {
            // 7 以上（2π より大きい）で 5 の倍数（15・30・45・90・180・360 など）なら、度で書いたとみなす。
            var magnitude = Math.Abs(number);
            if (magnitude >= 7 && magnitude <= 720 && Math.Abs(magnitude / 5 - Math.Round(magnitude / 5)) < 1e-6)
            {
                AddAngle(call, callee, parameter, argument, "number");
            }
        }
    }

    private void AddAngle(CXCursor call, string callee, string parameter, CXCursor argument, string why)
    {
        if (count++ >= MaxItemsPerFile)
        {
            return;
        }

        var at = text.LocationOf(argument) ?? text.LocationOf(call);
        facts.Angles.Add(new AngleUse
        {
            Callee = callee,
            Parameter = parameter,
            Argument = text.Of(argument) ?? "",
            Why = why,
            FunctionName = functionName,
            Location = at,
            Text = LineText(at),
        });
    }

    /// <summary>括弧・キャスト・単項の - をはがした中身。</summary>
    private static CXCursor Unwrap(CXCursor expression)
    {
        var e = Strip(expression);
        for (var i = 0; i < 4 && e.Kind == CXCursorKind.CXCursor_UnaryOperator
            && e.UnaryOperatorKind is CXUnaryOperatorKind.CXUnaryOperator_Minus or CXUnaryOperatorKind.CXUnaryOperator_Plus; i++)
        {
            if (FirstExpression(e) is not { } inner)
            {
                break;
            }

            e = Strip(inner);
        }

        return e;
    }

    /// <summary>引数が変数・メンバ変数なら、その名前。</summary>
    private static string? ArgumentName(CXCursor argument)
    {
        var e = Unwrap(argument);
        return e.Kind is CXCursorKind.CXCursor_DeclRefExpr or CXCursorKind.CXCursor_MemberRefExpr
            && e.Referenced.Kind is CXCursorKind.CXCursor_VarDecl or CXCursorKind.CXCursor_FieldDecl or CXCursorKind.CXCursor_ParmDecl
            ? ClangInterop.Take(e.Referenced.Spelling)
            : null;
    }

    private static HashSet<string> Words(string name) =>
        WordPattern.Matches(name).Select(m => m.Value.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);

    // ---- 対で呼ぶ関数 ----

    private void RecordPair(CXCursor call, CXCursor callee, string name, List<CXCursor> arguments, List<CXCursor> parents)
    {
        var parent = ClangInterop.Take(callee.SemanticParent.Spelling);
        string group;
        string beginName;
        string endName;
        bool isBegin;
        var endAlways = true;
        var checkMissing = true;
        var countOf = 1;

        if (parent == "ImGui" && ImGuiBegins.TryGetValue(name, out var end))
        {
            if (name == "TreeNodeEx" && (text.Of(call) ?? "").Contains("NoTreePushOnOpen", StringComparison.Ordinal))
            {
                return;
            }

            group = "ImGui::" + end;
            beginName = "ImGui::" + name;
            endName = "ImGui::" + end;
            isBegin = true;
            endAlways = ImGuiEndAlways.Contains(name) || callee.ResultType.kind == CXTypeKind.CXType_Void;
        }
        else if (parent == "ImGui" && ImGuiEnds.Contains(name))
        {
            group = "ImGui::" + name;
            beginName = "";
            endName = "ImGui::" + name;
            isBegin = false;
            if (name is "PopStyleVar" or "PopStyleColor")
            {
                countOf = arguments.Count == 0 ? 1 : IntegerValue(arguments[0]) ?? -1;
            }
        }
        else if (name is "PIXBeginEvent" or "PIXEndEvent")
        {
            group = "PIXEndEvent";
            beginName = "PIXBeginEvent";
            endName = "PIXEndEvent";
            isBegin = name == "PIXBeginEvent";
        }
        else if (name is "Map" or "Unmap" && parent.StartsWith("ID3D12Resource", StringComparison.Ordinal)
            && ObjectOfMemberCall(call) is { } mapped && KeyOfObject(mapped) is { } mappedKey)
        {
            // D3D12 は Map したままでもよい（アップロード用のバッファはずっと Map しておくのが普通）ので、間の return だけ見る。
            group = "Unmap|" + mappedKey.Key;
            beginName = mappedKey.Name + "->Map";
            endName = mappedKey.Name + "->Unmap";
            isBegin = name == "Map";
            checkMissing = false;
            endAlways = false; // Map に失敗したら Unmap は要らない。
        }
        else if (name is "EnterCriticalSection" or "LeaveCriticalSection" && arguments.Count > 0 && KeyOf(arguments[0], allowAddressOf: true) is { } section)
        {
            group = "LeaveCriticalSection|" + section.Key;
            beginName = "EnterCriticalSection";
            endName = "LeaveCriticalSection";
            isBegin = name == "EnterCriticalSection";
            checkMissing = false;
        }
        else if (name is "lock" or "unlock" && parent.Contains("mutex", StringComparison.Ordinal)
            && ObjectOfMemberCall(call) is { } locked && KeyOfObject(locked) is { } lockKey)
        {
            group = "unlock|" + lockKey.Key;
            beginName = lockKey.Name + ".lock";
            endName = lockKey.Name + ".unlock";
            isBegin = name == "lock";
            checkMissing = false;
        }
        else
        {
            return;
        }

        var at = text.LocationOf(call);
        var e = new PairEvent
        {
            Group = group,
            BeginName = beginName,
            EndName = endName,
            IsBegin = isBegin,
            EndAlways = endAlways,
            CheckMissing = checkMissing,
            Count = countOf,
            Offset = Offset(call.Extent.Start),
            Location = at,
            Text = LineText(at),
        };

        if (isBegin)
        {
            Classify(call, parents, e);
        }

        pairEvents.Add(e);
    }

    /// <summary>始める関数の戻り値の使い方（使っていない・if の条件・それ以外）。</summary>
    private static void Classify(CXCursor call, List<CXCursor> parents, PairEvent e)
    {
        var slot = call;
        var negated = false;
        var unknown = false;
        for (var i = parents.Count - 1; i >= 0; i--)
        {
            var p = parents[i];
            switch (p.Kind)
            {
                case CXCursorKind.CXCursor_UnexposedExpr:
                case CXCursorKind.CXCursor_ParenExpr:
                case CXCursorKind.CXCursor_CStyleCastExpr:
                case CXCursorKind.CXCursor_CXXStaticCastExpr:
                case CXCursorKind.CXCursor_CXXFunctionalCastExpr:
                    slot = p;
                    continue;

                case CXCursorKind.CXCursor_UnaryOperator when p.UnaryOperatorKind == CXUnaryOperatorKind.CXUnaryOperator_LNot:
                    negated = !negated;
                    slot = p;
                    continue;

                case CXCursorKind.CXCursor_BinaryOperator when p.BinaryOperatorKind == CXBinaryOperatorKind.CXBinaryOperator_LAnd:
                    slot = p;
                    continue;

                case CXCursorKind.CXCursor_IfStmt:
                {
                    var (condition, then, _) = StatementParts.If(p);
                    if (condition is { } c && ClangInterop.AreEqual(c, slot) && then is { } body)
                    {
                        e.Context = BeginContext.InCondition;
                        e.Negated = negated;
                        e.PolarityUnknown = unknown;
                        e.ThenStart = Offset(body.Extent.Start);
                        e.ThenEnd = Offset(body.Extent.End);
                    }
                    else
                    {
                        e.Context = BeginContext.Discarded;
                    }

                    return;
                }

                default:
                    if (p.Kind >= CXCursorKind.CXCursor_FirstExpr && p.Kind <= CXCursorKind.CXCursor_LastExpr)
                    {
                        // FAILED(x->Map(...)) の < 0・== false など。if まで上る。
                        unknown = true;
                        slot = p;
                        continue;
                    }

                    var isStatement = p.Kind >= CXCursorKind.CXCursor_FirstStmt && p.Kind <= CXCursorKind.CXCursor_LastStmt
                        && p.Kind is not (CXCursorKind.CXCursor_ReturnStmt or CXCursorKind.CXCursor_DeclStmt or CXCursorKind.CXCursor_WhileStmt
                            or CXCursorKind.CXCursor_DoStmt or CXCursorKind.CXCursor_ForStmt or CXCursorKind.CXCursor_SwitchStmt);
                    e.Context = isStatement && !negated && !unknown ? BeginContext.Discarded : BeginContext.Other;
                    return;
            }
        }

        e.Context = BeginContext.Other;
    }

    private void RecordReturnForPairs(CXCursor statement)
    {
        if (lambdaDepth > 0 || function.Length == 0)
        {
            return;
        }

        var at = text.LocationOf(statement);
        pairEvents.Add(new PairEvent { IsReturn = true, Offset = Offset(statement.Extent.Start), Location = at, Text = LineText(at) });
    }

    /// <summary>関数を読み終えたら、上から順に始めた・終えたを数え、間の return と if の中だけの End を探す。</summary>
    private void FlushPairs()
    {
        if (pairEvents.Count == 0 || function.Length == 0)
        {
            pairEvents.Clear();
            return;
        }

        var events = pairEvents.OrderBy(e => e.Offset).ToList();
        pairEvents.Clear();
        if (!events.Any(e => !e.IsReturn))
        {
            return;
        }

        var hasEnd = events.Where(e => !e.IsReturn && !e.IsBegin).Select(e => e.Group).ToHashSet(StringComparer.Ordinal);
        var open = new Dictionary<string, List<PairEvent>>(StringComparer.Ordinal);
        var uncountable = new HashSet<string>(StringComparer.Ordinal);
        var reported = new HashSet<(PairEvent, string)>();

        foreach (var e in events)
        {
            if (e.IsReturn)
            {
                foreach (var (group, stack) in open)
                {
                    if (!hasEnd.Contains(group) || uncountable.Contains(group))
                    {
                        continue;
                    }

                    foreach (var begin in stack)
                    {
                        var insideThen = e.Offset >= begin.ThenStart && e.Offset <= begin.ThenEnd;
                        var skip = begin.Context == BeginContext.InCondition
                            && (begin.PolarityUnknown ? insideThen : !begin.EndAlways && begin.Negated == insideThen);
                        if (skip)
                        {
                            // if (!BeginMenu()) return; … Begin が失敗した道なので End は要らない。
                            // if (BeginMenu()) { … } のあとの return … then の中で End まで済んでいるはず（済んでいなければ、終えていない回数で出る）。
                            continue;
                        }

                        if (reported.Add((begin, "return")) && count++ < MaxItemsPerFile)
                        {
                            facts.PairIssues.Add(new PairIssue
                            {
                                Begin = begin.BeginName,
                                End = begin.EndName,
                                Kind = "return",
                                Function = function,
                                FunctionName = functionName,
                                Location = e.Location,
                                Text = e.Text,
                                BeginLocation = begin.Location,
                                BeginText = begin.Text,
                            });
                        }
                    }
                }

                continue;
            }

            if (!open.TryGetValue(e.Group, out var list))
            {
                open[e.Group] = list = new List<PairEvent>();
            }

            if (e.IsBegin)
            {
                list.Add(e);
                continue;
            }

            if (e.Count < 0)
            {
                uncountable.Add(e.Group);
                list.Clear();
                continue;
            }

            for (var i = 0; i < e.Count && list.Count > 0; i++)
            {
                list.RemoveAt(list.Count - 1);
            }
        }

        foreach (var group in events.Where(e => !e.IsReturn).GroupBy(e => e.Group, StringComparer.Ordinal))
        {
            var items = group.ToList();
            var begins = items.Where(e => e.IsBegin).ToList();
            var ends = items.Where(e => !e.IsBegin).ToList();

            foreach (var begin in begins)
            {
                // if (ImGui::Begin(...)) { …; ImGui::End(); } … Begin が false のとき End が呼ばれない。
                if (begin.EndAlways && begin.Context == BeginContext.InCondition && !begin.Negated && !begin.PolarityUnknown)
                {
                    var next = begins.FirstOrDefault(b => b.Offset > begin.Offset)?.Offset ?? uint.MaxValue;
                    var after = ends.Where(x => x.Offset > begin.Offset && x.Offset < next).ToList();
                    if (after.Count > 0 && after.All(x => x.Offset >= begin.ThenStart && x.Offset <= begin.ThenEnd))
                    {
                        AddPairIssue(begin, "conditional-end", after[0]);
                    }
                }

                // ImGui::BeginMenu(...); …; ImGui::EndMenu(); … false が返っても End を呼んでしまう。
                if (!begin.EndAlways && begin.Context == BeginContext.Discarded && ends.Count > 0 && begin.Group.StartsWith("ImGui::", StringComparison.Ordinal))
                {
                    AddPairIssue(begin, "unchecked-begin", ends.FirstOrDefault(x => x.Offset > begin.Offset) ?? ends[0]);
                }
            }

            if (items[0].CheckMissing || begins.Any(b => b.CheckMissing))
            {
                var openCount = open.TryGetValue(group.Key, out var left) ? left.Count : 0;
                var endCount = uncountable.Contains(group.Key) ? -1 : ends.Sum(x => x.Count);
                if (count++ < MaxItemsPerFile)
                {
                    facts.PairUses.Add(new PairUse
                    {
                        Begin = begins.FirstOrDefault()?.BeginName ?? "",
                        End = items[0].EndName,
                        Function = function,
                        FunctionName = functionName,
                        Begins = begins.Count,
                        Ends = endCount,
                        Open = uncountable.Contains(group.Key) ? 0 : openCount,
                        Location = (left is { Count: > 0 } ? left[0] : items[0]).Location,
                        Text = (left is { Count: > 0 } ? left[0] : items[0]).Text,
                    });
                }
            }
        }
    }

    private void AddPairIssue(PairEvent begin, string kind, PairEvent other)
    {
        if (count++ >= MaxItemsPerFile)
        {
            return;
        }

        facts.PairIssues.Add(new PairIssue
        {
            Begin = begin.BeginName,
            End = begin.EndName,
            Kind = kind,
            Function = function,
            FunctionName = functionName,
            Location = other.Location,
            Text = other.Text,
            BeginLocation = begin.Location,
            BeginText = begin.Text,
        });
    }

    private int? IntegerValue(CXCursor expression)
    {
        var e = Strip(expression);
        return e.Kind == CXCursorKind.CXCursor_IntegerLiteral && text.Of(e) is { } literal
            && int.TryParse(literal.Trim().TrimEnd('u', 'U', 'l', 'L'), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }

    private static uint Offset(CXSourceLocation location)
    {
        location.GetFileLocation(out _, out _, out _, out var offset);
        return offset;
    }

    // ---- D3D12 のリソースの名前 ----

    private void RecordResource(CXCursor call, CXCursor callee, string name, List<CXCursor> arguments, List<CXCursor> parents)
    {
        var parent = ClangInterop.Take(callee.SemanticParent.Spelling);
        if (ResourceCreators.Contains(name) && parent.StartsWith("ID3D12Device", StringComparison.Ordinal))
        {
            if (arguments.Count > 0 && FindOutVariable(arguments[^1], 0) is { } created)
            {
                AddResource(call, created, "create", null, name);
            }

            return;
        }

        if (name is "SetName" or "SetPrivateData")
        {
            if (ObjectOfMemberCall(call) is { } named && KeyOfObject(named) is { } namedKey)
            {
                AddDistinct(facts.NamedKeys, namedKey.Key);
            }

            return;
        }

        if (!IsUserFunction(callee) || callee.Location.IsInSystemHeader)
        {
            return;
        }

        // 名前を付ける自作の関数（SetDebugName(resource, L"…") など）。
        if (name.Contains("Name", StringComparison.Ordinal))
        {
            foreach (var argument in arguments)
            {
                if (KeyOfObject(argument) is { } key)
                {
                    AddDistinct(facts.NamedKeys, key.Key);
                }
            }

            return;
        }

        // リソースを返す自作の関数（CreateBufferResource など）の戻り値を受けた所。
        var result = ClangInterop.Take(callee.ResultType.Spelling);
        if (result.Contains("ID3D12Resource", StringComparison.Ordinal) && !LooksLikeAccessor(name) && TargetOf(call, parents) is { } target)
        {
            AddResource(call, target, "call", ClangInterop.Take(callee.Usr), name);
        }
    }

    private void AddResource(CXCursor call, VariableKey key, string kind, string? calleeUsr, string callee)
    {
        if (count++ >= MaxItemsPerFile)
        {
            return;
        }

        if (key.Kind == "local")
        {
            functionResourceLocals.Add(key.Key);
        }

        var at = text.LocationOf(call);
        facts.Resources.Add(new ResourceCreate
        {
            Key = key.Key,
            Name = key.Name,
            Kind = kind,
            CalleeUsr = calleeUsr,
            Callee = callee,
            Function = function,
            FunctionName = functionName,
            Location = at,
            Text = LineText(at),
        });
    }

    /// <summary>関数を読み終えたら、作ったリソースを入れたローカル変数の行き先を控える。</summary>
    private void FlushResources()
    {
        if (functionResourceLocals.Count == 0)
        {
            return;
        }

        foreach (var flow in functionFlows)
        {
            if (!functionResourceLocals.Contains(flow.From))
            {
                continue;
            }

            if (flow.Kind == "return")
            {
                AddDistinct(facts.ResourceFactories, function);
            }
            else if (flow.Kind is "assign" or "smart" or "container" && flow.To is not null && count++ < MaxItemsPerFile)
            {
                facts.ResourceFlows.Add(flow);
            }
        }

        functionResourceLocals.Clear();
    }

    /// <summary>IID_PPV_ARGS(&amp;x)・x.GetAddressOf()・x.ReleaseAndGetAddressOf() の x。</summary>
    private VariableKey? FindOutVariable(CXCursor cursor, int depth)
    {
        if (depth > 8)
        {
            return null;
        }

        var e = Strip(cursor);
        if (e.Kind == CXCursorKind.CXCursor_UnaryOperator && e.UnaryOperatorKind == CXUnaryOperatorKind.CXUnaryOperator_AddrOf)
        {
            return FirstExpression(e) is { } inner ? KeyOfObject(inner) : null;
        }

        if (e.Kind == CXCursorKind.CXCursor_CallExpr)
        {
            var name = ClangInterop.Take(e.Spelling);
            if (name is "GetAddressOf" or "ReleaseAndGetAddressOf" or "put" or "ReleaseAndPut")
            {
                return ObjectOfMemberCall(e) is { } owner ? KeyOfObject(owner) : null;
            }

            if (name == "operator&")
            {
                foreach (var child in Children(e).Where(IsExpression))
                {
                    if (!IsCalleeReference(child) && KeyOfObject(child) is { } key)
                    {
                        return key;
                    }
                }
            }
        }

        foreach (var child in Children(e).Where(IsExpression))
        {
            if (FindOutVariable(child, depth + 1) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>変数か、ComPtr の x-&gt;・x.Get() の x。</summary>
    private VariableKey? KeyOfObject(CXCursor expression)
    {
        var e = Strip(expression);
        if (e.Kind == CXCursorKind.CXCursor_CallExpr)
        {
            var name = ClangInterop.Take(e.Spelling);
            if (name == "operator->")
            {
                foreach (var child in Children(e).Where(IsExpression))
                {
                    if (!IsCalleeReference(child) && KeyOfObject(child) is { } key)
                    {
                        return key;
                    }
                }

                return null;
            }

            if (name is "Get" or "get")
            {
                return ObjectOfMemberCall(e) is { } owner ? KeyOfObject(owner) : null;
            }

            // ComPtr のコピー（暗黙のコンストラクタ）。
            if (e.Referenced.Kind == CXCursorKind.CXCursor_Constructor)
            {
                var inner = Children(e).Where(IsExpression).ToList();
                return inner.Count == 1 ? KeyOfObject(inner[0]) : null;
            }
        }

        return KeyOf(e, allowAddressOf: true);
    }

    /// <summary>式の値を入れた変数（代入・初期化・ComPtr の operator=）。</summary>
    private VariableKey? TargetOf(CXCursor expression, List<CXCursor> parents)
    {
        var slot = expression;
        for (var i = parents.Count - 1; i >= 0; i--)
        {
            var p = parents[i];
            if (p.Kind is CXCursorKind.CXCursor_UnexposedExpr or CXCursorKind.CXCursor_ParenExpr or CXCursorKind.CXCursor_CStyleCastExpr
                or CXCursorKind.CXCursor_CXXStaticCastExpr or CXCursorKind.CXCursor_CXXFunctionalCastExpr
                || p.Kind == CXCursorKind.CXCursor_CallExpr && p.Referenced.Kind == CXCursorKind.CXCursor_Constructor)
            {
                slot = p;
                continue;
            }

            switch (p.Kind)
            {
                case CXCursorKind.CXCursor_BinaryOperator when p.BinaryOperatorKind == CXBinaryOperatorKind.CXBinaryOperator_Assign:
                {
                    var children = Children(p);
                    return children.Count >= 2 && ClangInterop.AreEqual(children[1], slot) ? KeyOf(children[0]) : null;
                }

                case CXCursorKind.CXCursor_VarDecl:
                    return KeyOfDeclaration(p);

                case CXCursorKind.CXCursor_CallExpr when ClangInterop.Take(p.Spelling) == "operator=":
                {
                    var arguments = Children(p).Where(IsExpression).Where(a => !IsCalleeReference(a)).ToList();
                    return arguments.Count >= 2 && ClangInterop.AreEqual(arguments[1], slot) ? KeyOf(arguments[0]) : null;
                }

                default:
                    return null;
            }
        }

        return null;
    }

    // ---- 短い文字列 ----

    private void AddWord(string value)
    {
        if (facts.Words.Count >= MaxWords || value.Length < 2 || value.Length > 64 || !Regex.IsMatch(value, @"^[A-Za-z0-9_\-.]+$") || !Regex.IsMatch(value, "[A-Za-z]"))
        {
            return;
        }

        if (wordSeen.Add(value))
        {
            facts.Words.Add(value);
        }
    }
}
