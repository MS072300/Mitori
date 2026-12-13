using System.Text.RegularExpressions;
using ClangSharp.Interop;
using Mitori.Analyzer.Clang;
using Mitori.Analyzer.Flow;
using static Mitori.Localization.Text;

namespace Mitori.Analyzer.Smells;

/// <summary>
/// 「一覧」タブの材料: キー操作・当たり判定・ImGui の部品・調整値・シーンの切り替え。
/// 索引を作るついでに控える（ゲームの実行中は何もしない）。
/// </summary>
internal sealed partial class OwnershipExtractor
{
    private const int MaxListItemsPerFile = 3000;

    private static readonly Regex KeyArgument = new(@"^(DIK_\w+|XINPUT_GAMEPAD_\w+|VK_\w+|'[A-Z0-9]')$", RegexOptions.Compiled);
    private static readonly Regex InputFunction = new(@"^(Push|Trigger|Release|Press|Is|Get)?(Key|Button|Pad|Pressed|Triggered|Held|Down|Up|Released|Trigger|Push|Release|AsyncKeyState|KeyState)\w*$", RegexOptions.Compiled);
    private static readonly Regex CollisionFunction = new(@"(?i)(collision|collide|intersect|overlap|hittest|ishit|checkhit)", RegexOptions.Compiled);
    private static readonly Regex ImGuiWidget = new(@"^(Drag|Slider|Input|Checkbox|Color(Edit|Picker)|Combo|RadioButton|Button|SmallButton|Selectable|ListBox|MenuItem|TreeNode|CollapsingHeader)\w*$", RegexOptions.Compiled);
    private static readonly Regex SceneSwitch = new(@"^(Change|Switch|Request|Go|Transition|Set|Push|Reserve)(To)?(Next)?Scene(To)?$", RegexOptions.Compiled);
    private static readonly Regex NumberValue = new(@"^\s*(\w+(::\w+)*\s*)?[\s{}()\-+.,0-9eEfFuUlLxX*/]*[0-9][\s{}()\-+.,0-9eEfFuUlLxX*/]*$", RegexOptions.Compiled);
    private static readonly Regex Identifier = new(@"[A-Za-z_]\w*", RegexOptions.Compiled);

    private int listCount;
    private string imguiWindow = "";

    private void AddList(string kind, string a, string b, string c, string d, string key, CXCursor at)
    {
        if (listCount >= MaxListItemsPerFile || text.LocationOf(at) is not { } location)
        {
            return;
        }

        listCount++;
        facts.Lists.Add(new ListFact
        {
            Kind = kind,
            A = Shorten(a),
            B = Shorten(b),
            C = Shorten(c),
            D = d,
            Key = key,
            FunctionName = functionName,
            Location = location,
            Text = LineText(location),
        });
    }

    private static string Shorten(string value)
    {
        var flat = Regex.Replace(value, @"\s+", " ").Trim();
        return flat.Length > 80 ? flat[..77] + "…" : flat;
    }

    /// <summary>今の関数のクラス名（GameScene::Update なら GameScene）。クラスの外ならファイル名。</summary>
    private string OwnerName(CXCursor at)
    {
        var separator = functionName.LastIndexOf("::", StringComparison.Ordinal);
        if (separator > 0)
        {
            return functionName[..separator];
        }

        return text.LocationOf(at) is { } location ? Path.GetFileName(location.FilePath) : "";
    }

    private void RecordLists(CXCursor call, CXCursor callee, string name, List<CXCursor> arguments, List<CXCursor> parents)
    {
        if (name.Length == 0)
        {
            return;
        }

        if (name is "make_unique" or "make_shared" && Regex.Match(text.Of(call) ?? "", @"<\s*(?:\w+::)*(\w+)\s*>") is { Success: true } made)
        {
            RecordSceneNew(call, made.Groups[1].Value, parents);
        }

        var inSystem = callee.Location.IsInSystemHeader;
        var calleeParent = ClangInterop.Take(callee.SemanticParent.Spelling);

        // ---- キー操作 ----
        if (!inSystem || name is "GetAsyncKeyState" or "GetKeyState")
        {
            foreach (var argument in arguments)
            {
                var argumentText = (text.Of(argument) ?? "").Trim();
                var isKey = KeyArgument.IsMatch(argumentText);
                var constant = Strip(argument).Referenced;
                var isAction = !isKey && calleeParent != "ImGui" && InputFunction.IsMatch(name) && constant.Kind == CXCursorKind.CXCursor_EnumConstantDecl
                    && Regex.IsMatch(ClangInterop.Take(constant.SemanticParent.Spelling), "(?i)(action|button|key|input|pad|command)");
                if (isKey || isAction)
                {
                    var style = Regex.IsMatch(name, "Trigger|Press(ed)?$|Down$") && !name.Contains("Push", StringComparison.Ordinal) ? L("押した瞬間")
                        : Regex.IsMatch(name, "Release|Up$") ? L("離した瞬間")
                        : L("押している間");
                    if (name is "GetAsyncKeyState" or "GetKeyState")
                    {
                        style = L("押している間");
                    }

                    var keyName = isAction ? ShortEnum(argumentText) : argumentText;
                    AddList("input", keyName, name, style, OwnerName(call), "", call);
                }
            }

            // XInput: state.Gamepad.wButtons & XINPUT_GAMEPAD_A は呼び出しではないので、下の OnButtonMask で拾う。
        }

        // ---- 当たり判定 ----
        if (!inSystem && CollisionFunction.IsMatch(name) && !Regex.IsMatch(name, "^(Get|Set|Draw|Debug|Show|Is.*Enabled)") && function.Length > 0)
        {
            var participants = new List<string>();
            if (Children(call).FirstOrDefault() is { Kind: CXCursorKind.CXCursor_MemberRefExpr } member && Children(member).FirstOrDefault() is { } self
                && Strip(self).Kind != CXCursorKind.CXCursor_CXXThisExpr && ParticipantOf(self, 0) is { } owner)
            {
                participants.Add(owner);
            }

            foreach (var argument in arguments)
            {
                if (ParticipantOf(argument, 0) is { } participant && !participants.Contains(participant, StringComparer.OrdinalIgnoreCase))
                {
                    participants.Add(participant);
                }
            }

            if (participants.Count >= 1)
            {
                var left = participants[0];
                var right = participants.Count > 1 ? participants[1] : "（" + OwnerName(call) + "）";
                AddList("collision", left, right, name, string.Join(", ", arguments.Select(a => text.Of(a) ?? "")), "", call);
            }
        }

        // ---- ImGui ----
        if (calleeParent == "ImGui")
        {
            var label = arguments.Count > 0 ? LiteralOrText(arguments[0]) : "";
            if (name is "Begin")
            {
                imguiWindow = label;
                AddList("imgui", label, "Begin", label, "", "", call);
            }
            else if (name is "End")
            {
                imguiWindow = "";
            }
            else if (ImGuiWidget.IsMatch(name))
            {
                var target = arguments.Count > 1 && Strip(arguments[1]).Type.CanonicalType.kind is CXTypeKind.CXType_Pointer or CXTypeKind.CXType_ConstantArray
                    ? arguments[1]
                    : default(CXCursor?);
                var variable = target is { } t ? (text.Of(t) ?? "").Trim().TrimStart('&') : "";
                var key = target is { } v && KeyOf(Strip(v).Kind == CXCursorKind.CXCursor_UnaryOperator && Children(Strip(v)) is { Count: > 0 } inner ? inner[0] : v) is { } k ? k.Key : "";
                AddList("imgui", imguiWindow.Length > 0 ? imguiWindow : "（" + functionName + "）", name, label, variable, key, call);
            }
        }

        // ---- シーンの切り替え（文字列・enum で指定するもの） ----
        if (!inSystem && SceneSwitch.IsMatch(name) && arguments.Count > 0)
        {
            var next = LiteralOrText(arguments[0]);
            if (Strip(arguments[0]).Kind is CXCursorKind.CXCursor_CXXNewExpr || Regex.IsMatch(next, @"^(std::)?make_(unique|shared)<"))
            {
                return; // new XScene は OnSceneNew で拾う
            }

            if (SceneSource(call, parents) is { } from)
            {
                AddList("scene", from, ShortEnum(next), name + "(…)", ConditionOf(parents), "", call);
            }
        }
    }

    /// <summary>new XScene・make_unique&lt;XScene&gt;。</summary>
    private void RecordSceneNew(CXCursor expression, string typeName, List<CXCursor> parents)
    {
        if (!typeName.EndsWith("Scene", StringComparison.Ordinal) || function.Length == 0)
        {
            return;
        }

        var source = SceneSource(expression, parents);
        if (source is null || source == typeName)
        {
            return;
        }

        AddList("scene", source, typeName, "new", ConditionOf(parents), "", expression);
    }

    /// <summary>
    /// シーンを切り替えた元。シーンのクラスの関数の中ならそのクラス。
    /// それ以外（main の switch など）は、囲む if の条件に出てくるシーンの変数の型（titleScene->IsFinished() なら TitleScene）、
    /// 囲む case のラベル、どれも無ければ「開始」（シーンでないクラスの中なら、切り替えではないので null）。
    /// </summary>
    private string? SceneSource(CXCursor at, List<CXCursor> parents)
    {
        var owner = OwnerName(at);
        if (owner.EndsWith("Scene", StringComparison.Ordinal))
        {
            return owner;
        }

        for (var i = parents.Count - 1; i >= 0; i--)
        {
            var p = parents[i];
            if (p.Kind == CXCursorKind.CXCursor_IfStmt && StatementParts.If(p).Condition is { } condition && SceneTypeIn(condition) is { } scene)
            {
                return scene;
            }

            if (p.Kind == CXCursorKind.CXCursor_CaseStmt && Children(p).FirstOrDefault() is { } label)
            {
                return ShortEnum((text.Of(label) ?? "").Trim());
            }
        }

        return functionName.Contains("::", StringComparison.Ordinal) && !functionName.Contains("Scene", StringComparison.Ordinal) ? null : L("開始");
    }

    private string? SceneTypeIn(CXCursor expression)
    {
        string? found = null;
        void Visit(CXCursor cursor, int depth)
        {
            if (found is not null || depth > 20)
            {
                return;
            }

            if (cursor.Kind is CXCursorKind.CXCursor_DeclRefExpr or CXCursorKind.CXCursor_MemberRefExpr
                && cursor.Referenced.Kind is CXCursorKind.CXCursor_VarDecl or CXCursorKind.CXCursor_FieldDecl)
            {
                var type = Regex.Replace(ClangInterop.Take(cursor.Referenced.Type.Spelling), @"(std::)?(unique_ptr|shared_ptr)<|[>*&]|\bconst\b|\s", "");
                type = type[(type.LastIndexOf("::", StringComparison.Ordinal) + 1)..].TrimStart(':');
                if (type.EndsWith("Scene", StringComparison.Ordinal))
                {
                    found = type;
                    return;
                }
            }

            foreach (var child in Children(cursor))
            {
                Visit(child, depth + 1);
            }
        }

        Visit(expression, 0);
        return found;
    }

    private string ConditionOf(List<CXCursor> parents)
    {
        for (var i = parents.Count - 1; i >= 0; i--)
        {
            if (parents[i].Kind == CXCursorKind.CXCursor_IfStmt && StatementParts.If(parents[i]).Condition is { } condition)
            {
                return Shorten(text.Of(condition) ?? "");
            }
        }

        return "";
    }

    /// <summary>当たり判定の引数から、当たる物の名前を取り出す（playerPosition → player、boss_->GetPos() → boss）。</summary>
    private static readonly HashSet<string> GenericNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "", "position", "pos", "radius", "center", "size", "velocity", "a", "b", "lhs", "rhs", "other", "it", "p", "q", "v", "x", "y", "z",
        "half", "min", "max", "point", "offset", "result", "value", "target", "shape", "box", "sphere", "aabb",
    };

    private string? ParticipantOf(CXCursor argument, int depth)
    {
        // ローカル変数なら、初期化の式までさかのぼる（const Vector3 position = snow.GetPos(); → snow）。
        var stripped = Strip(argument);
        if (depth < 2 && stripped.Kind == CXCursorKind.CXCursor_DeclRefExpr && stripped.Referenced is { Kind: CXCursorKind.CXCursor_VarDecl } local
            && KeyOfDeclaration(local) is { Kind: "local" } && Children(local).LastOrDefault(IsExpression) is { IsNull: false } initializer && IsExpression(initializer)
            && ParticipantOf(initializer, depth + 1) is { } traced)
        {
            return traced;
        }

        var source = (text.Of(argument) ?? "").Trim();
        var match = Identifier.Match(source.TrimStart('&', '*', '('));
        if (!match.Success || source.Length == 0 || char.IsDigit(source[0]) || source[0] == '-')
        {
            return null;
        }

        var name = match.Value;
        if (name is "this" or "std" or "Vector3" or "Vector2" or "Vector4" or "float" or "int" or "static_cast" or "true" or "false" or "nullptr")
        {
            return null;
        }

        name = Regex.Replace(name, @"_+$", "");
        name = Regex.Replace(name, @"(World)?(Position|Pos|Radius|Rad|Size|HalfSize|Collider|AABB|Aabb|Sphere|Box|Center|Scale|Transform|Velocity|HalfWidth|HalfHeight|Width|Height)$", "");
        if (GenericNames.Contains(name))
        {
            return null;
        }

        return char.ToLowerInvariant(name[0]) + name[1..];
    }

    private string LiteralOrText(CXCursor argument)
    {
        var value = (text.Of(argument) ?? "").Trim();
        if (value.StartsWith("u8\"", StringComparison.Ordinal))
        {
            value = value[2..];
        }

        return value.Length >= 2 && value[0] == '"' && value[^1] == '"' ? value[1..^1] : value;
    }

    private static string ShortEnum(string value)
    {
        var parts = value.Split("::");
        return parts.Length > 2 ? string.Join("::", parts[^2..]) : value;
    }

    // ---- XInput のボタン（wButtons & XINPUT_GAMEPAD_A） ----

    private void OnButtonMask(CXCursor binary)
    {
        if (binary.BinaryOperatorKind != CXBinaryOperatorKind.CXBinaryOperator_And || function.Length == 0)
        {
            return;
        }

        foreach (var side in Children(binary))
        {
            var value = (text.Of(side) ?? "").Trim();
            if (value.StartsWith("XINPUT_GAMEPAD_", StringComparison.Ordinal) && KeyArgument.IsMatch(value))
            {
                AddList("input", value, "wButtons &", L("押している間"), OwnerName(binary), "", binary);
            }
        }
    }

    // ---- 調整値（const・constexpr の数・数の初期値を持つメンバ変数） ----

    private void RecordTuning(CXCursor declaration, bool isLocal)
    {
        if (listCount >= MaxListItemsPerFile || text.LocationOf(declaration) is not { } at)
        {
            return;
        }

        if (!owned.Contains(at.FilePath) || Performance.FrameCostExtractor.IsExternalPath(at.FilePath))
        {
            return;
        }

        var initializer = Children(declaration).LastOrDefault(IsExpression);
        if (initializer.IsNull || !IsExpression(initializer))
        {
            return;
        }

        var value = (text.Of(initializer) ?? "").Trim();
        if (value.Length == 0 || value.Length > 80 || !NumberValue.IsMatch(value))
        {
            return;
        }

        var name = ClangInterop.Take(declaration.Spelling);
        var type = declaration.Type;
        var isConst = type.IsConstQualified || clang.Cursor_getStorageClass(declaration) == CX_StorageClass.CX_SC_Static && type.IsConstQualified
            || (text.Of(declaration) ?? "").Contains("constexpr", StringComparison.Ordinal);
        if (isLocal && !(isConst && Regex.IsMatch(name, "^k[A-Z]")))
        {
            return; // 関数の中は、kSpeed のように名前で調整値とわかる const だけ
        }

        // 0 で埋めるだけの初期値（float t_ = 0.0f; Vector3 v_{};）は調整値ではない。
        if (!isConst && Regex.Matches(value, @"\d+(\.\d*)?([eE][-+]?\d+)?").All(m => double.TryParse(m.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var number) && number == 0))
        {
            return;
        }

        var parent = declaration.SemanticParent;
        var owner = parent.Kind is CXCursorKind.CXCursor_ClassDecl or CXCursorKind.CXCursor_StructDecl or CXCursorKind.CXCursor_ClassTemplate
            ? ClangInterop.Take(parent.Spelling)
            : isLocal ? functionName : Path.GetFileName(at.FilePath);
        var key = KeyOfDeclaration(declaration) is { } k ? k.Key : "";
        listCount++;
        facts.Lists.Add(new ListFact
        {
            Kind = "tuning",
            A = name,
            B = Shorten(value),
            C = isConst ? L("定数") : L("初期値"),
            D = owner,
            Key = key,
            FunctionName = isLocal ? functionName : owner,
            Location = at,
            Text = LineText(at),
        });
    }
}
