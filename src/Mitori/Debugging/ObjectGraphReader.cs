using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using EnvDTE;
using EnvDTE80;
using Mitori.Protocol.Graphs;
using Microsoft.VisualStudio.Shell;
using static Mitori.Localization.Text;

namespace Mitori.Debugging
{
    internal enum ObjectFindingLevel
    {
        Info,
        Warning,
        Problem,
    }

    internal sealed class ObjectFinding
    {
        public ObjectFinding(ObjectFindingLevel level, string message, string? nodeId)
        {
            Level = level;
            Message = message;
            NodeId = nodeId;
        }

        public ObjectFindingLevel Level { get; }
        public string Message { get; }
        public string? NodeId { get; }
    }

    internal sealed class ObjectGraphReport
    {
        public Graph Graph { get; } = new Graph { Kind = GraphKind.ObjectGraph };
        public List<ObjectFinding> Findings { get; } = new List<ObjectFinding>();
        public bool Truncated { get; set; }
        public int Calls { get; set; }
        public int Objects { get; set; }
        public string? Message { get; set; }
    }

    /// <summary>
    /// デバッガで止まっている所から、this・ローカル変数（か、指定した式）のポインタをたどって、オブジェクト図を作る。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 箱 = 実際のオブジェクト（アドレスで見分ける。同じオブジェクトを 2 か所から指していれば、線が 2 本入る）。
    /// 線 = ポインタのメンバ（生ポインタ・unique_ptr・shared_ptr・weak_ptr、std::vector のポインタの要素）。
    /// 値で持っているメンバ（int・Vector3・構造体）は、箱の中の行にする。
    /// </para>
    /// <para>
    /// 気になる値も探す: 解放済み・初期化していないメモリの印（0xDDDDDDDD・0xFEEEFEEE・0xCDCDCDCD・0xCCCCCCCC）を指すポインタ、
    /// nullptr の近く（0x8 など。nullptr のメンバを触った跡）、読めない先、初期化していない値のメンバ、
    /// 同じオブジェクトを持つ 2 つの unique_ptr、shared_ptr の輪。
    /// </para>
    /// <para>
    /// 1 つ読むごとに VS のデバッガとやり取りするので、深さ・オブジェクトの数・やり取りの回数に上限を付ける。
    /// std のコンテナの中身の経路（_Mypair._Myval2 など）は MSVC の標準ライブラリのもの。
    /// </para>
    /// </remarks>
    internal static class ObjectGraphReader
    {
        private const int MaxCalls = 4000;
        private const int MaxLines = 14;
        private const int MaxElements = 8;
        private const int MaxValueLength = 48;

        private static readonly (string Pattern, string Meaning)[] FillPatterns =
        {
            ("dddddddd", L("delete したあとのメモリ（解放済み）")),
            ("feeefeee", L("HeapFree したあとのメモリ（解放済み）")),
            ("cdcdcdcd", L("new したまま初期化していないメモリ")),
            ("cccccccc", L("初期化していないローカル変数")),
            ("baadf00d", L("HeapAlloc したまま初期化していないメモリ")),
            ("abababab", L("確保した範囲の外（はみ出し）")),
            ("fdfdfdfd", L("確保した範囲の外（はみ出し）")),
        };

        private static readonly string[] ComPrefixes = { "ID3D", "IDXGI", "IDxc", "IUnknown", "IWIC", "IXAudio", "IDirect", "IMF", "IDWrite", "ID2D" };

        public sealed class Options
        {
            public int Depth { get; set; } = 3;
            public int MaxObjects { get; set; } = 40;

            /// <summary>起点の式。空なら this とローカル変数。</summary>
            public string? Root { get; set; }
        }

        private sealed class Walker
        {
            private readonly DTE2 dte;
            private readonly Options options;
            private readonly ObjectGraphReport report;
            private readonly Dictionary<string, GraphNode> nodes = new Dictionary<string, GraphNode>(StringComparer.Ordinal);
            private readonly Queue<(string Id, string Path, int Depth)> queue = new Queue<(string, string, int)>();
            private readonly HashSet<(string From, string To)> sharedEdges = new HashSet<(string, string)>();
            private readonly Dictionary<string, List<string>> uniqueOwners = new Dictionary<string, List<string>>(StringComparer.Ordinal);

            public Walker(DTE2 dte, Options options, ObjectGraphReport report)
            {
                this.dte = dte;
                this.options = options;
                this.report = report;
            }

            private bool Spend()
            {
                report.Calls++;
                if (report.Calls > MaxCalls)
                {
                    report.Truncated = true;
                    return false;
                }

                return true;
            }

            private Expression? Eval(string text)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (!Spend())
                {
                    return null;
                }

                try
                {
                    var expression = dte.Debugger.GetExpression(text, UseAutoExpandRules: false, Timeout: 500);
                    return expression.IsValidValue ? expression : null;
                }
                catch (System.Runtime.InteropServices.COMException)
                {
                    return null;
                }
            }

            private List<(string Name, string Type, string Value, Expression Expression)> Members(Expression expression)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                var list = new List<(string, string, string, Expression)>();
                if (!Spend())
                {
                    return list;
                }

                try
                {
                    foreach (Expression member in expression.DataMembers)
                    {
                        try
                        {
                            list.Add((member.Name, member.Type, member.Value, member));
                        }
                        catch (System.Runtime.InteropServices.COMException)
                        {
                        }
                    }
                }
                catch (System.Runtime.InteropServices.COMException)
                {
                }

                return list;
            }

            // ---- 起点 ----

            public void Run()
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (!string.IsNullOrWhiteSpace(options.Root))
                {
                    RunRoot(options.Root!.Trim());
                }
                else
                {
                    RunThis();
                    RunLocals();
                }

                while (queue.Count > 0 && !report.Truncated)
                {
                    var (id, path, depth) = queue.Dequeue();
                    Expand(id, path, depth);
                }

                Finish();
            }

            private void RunRoot(string text)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                var expression = Eval(text);
                if (expression is null)
                {
                    report.Message = F($"「{text}」を読めません（止まっている所から見えない名前か、式の書き方が違います）。");
                    return;
                }

                var type = expression.Type;
                var value = expression.Value;
                if (IsPointer(type))
                {
                    if (ParseAddress(value) is not { } address || IsNull(address))
                    {
                        report.Message = F($"「{text}」は nullptr です。");
                        return;
                    }

                    var id = "obj:" + address;
                    nodes[id] = NewNode(id, PointeeType(type), text + " · " + ShortAddress(address), "root");
                    queue.Enqueue((id, "*(" + text + ")", 0));
                    return;
                }

                var rootId = "root:" + text;
                nodes[rootId] = NewNode(rootId, CleanType(type), text, "root");
                queue.Enqueue((rootId, text, 0));
            }

            private void RunThis()
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                var self = Eval("this");
                if (self is null || ParseAddress(self.Value) is not { } address || IsNull(address))
                {
                    return;
                }

                var id = "obj:" + address;
                nodes[id] = NewNode(id, PointeeType(self.Type), "this · " + ShortAddress(address), "root");
                queue.Enqueue((id, "*this", 0));
            }

            private void RunLocals()
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                Expressions? locals;
                string function;
                try
                {
                    locals = dte.Debugger.CurrentStackFrame?.Locals;
                    function = dte.Debugger.CurrentStackFrame?.FunctionName ?? "";
                }
                catch (System.Runtime.InteropServices.COMException)
                {
                    return;
                }

                if (locals is null)
                {
                    return;
                }

                var node = NewNode("locals", F($"{ShortFunction(function)} のローカル変数"), null, "locals");
                nodes["locals"] = node;
                var lines = new List<string>();
                foreach (Expression local in locals)
                {
                    if (!Spend())
                    {
                        break;
                    }

                    string name, type, value;
                    try
                    {
                        name = local.Name;
                        type = local.Type;
                        value = local.Value;
                    }
                    catch (System.Runtime.InteropServices.COMException)
                    {
                        continue;
                    }

                    if (name == "this" || name.StartsWith("[", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    // 値で持つユーザーの型のローカル変数（Player player;）は、別の箱にする。
                    if (IsUserObject(type, value))
                    {
                        var id = "local:" + name;
                        nodes[id] = NewNode(id, CleanType(type), name, null);
                        AddEdge("locals", id, name, EdgeKind.Composition);
                        queue.Enqueue((id, name, 1));
                        continue;
                    }

                    Member("locals", name, type, value, local, name, 0, lines, node);
                }

                if (lines.Count > 0 || report.Graph.Edges.Any(e => e.SourceId == "locals"))
                {
                    SetLines(node, lines);
                }
                else
                {
                    nodes.Remove("locals");
                }
            }

            // ---- オブジェクトの中 ----

            private void Expand(string id, string path, int depth)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                var node = nodes[id];
                var expression = Eval(path);
                if (expression is null)
                {
                    node.Attributes["warn"] = "1";
                    SetLines(node, new List<string> { L("⚠ 中身を読めません") });
                    report.Findings.Add(new ObjectFinding(ObjectFindingLevel.Problem, F($"{node.Label}（{Detail(node)}）の中身を読めません。解放済み・壊れたポインタの可能性があります。"), id));
                    return;
                }

                var lines = new List<string>();
                ExpandMembers(id, path, expression, depth, lines, node, 0);
                SetLines(node, lines);
            }

            private void ExpandMembers(string id, string path, Expression expression, int depth, List<string> lines, GraphNode node, int baseDepth)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                foreach (var (name, type, value, member) in Members(expression))
                {
                    if (report.Truncated)
                    {
                        return;
                    }

                    // 基底クラス: 中のメンバを、同じ箱に並べる（this->hp_ のように、派生の式からそのまま読める）。
                    if (IsBaseClass(name, type))
                    {
                        if (baseDepth < 3)
                        {
                            ExpandMembers(id, path, member, depth, lines, node, baseDepth + 1);
                        }

                        continue;
                    }

                    if (name.StartsWith("[", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (name == "__vfptr")
                    {
                        if (ParseAddress(value) is { } table && FillPattern(table) is { } meaning)
                        {
                            Warn(node, lines, F($"⚠ 仮想関数表 = {ShortAddress(table)}（{meaning}）"),
                                ObjectFindingLevel.Problem, F($"{node.Label}（{Detail(node)}）の仮想関数表のポインタが {meaning} の印です。解放済みのオブジェクトを使っています（ダングリングポインタ）。"));
                        }

                        continue;
                    }

                    Member(id, name, type, value, member, "(" + path + ")." + name, depth, lines, node);
                }
            }

            /// <summary>メンバ 1 つ: ポインタなら線、それ以外は箱の中の行。</summary>
            private void Member(string id, string name, string type, string value, Expression member, string path, int depth, List<string> lines, GraphNode node)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                var clean = CleanType(type);

                // スマートポインタ。
                if (SmartPointer(clean) is { } smart)
                {
                    if (value.Contains("empty") || value.Contains("nullptr") || value.StartsWith("0x0000000000000000", StringComparison.Ordinal))
                    {
                        lines.Add($"{name} = nullptr");
                        return;
                    }

                    if (smart.Kind == null)
                    {
                        lines.Add($"{name} = {Shorten(clean)}");
                        return;
                    }

                    var raw = Eval(path + smart.RawPath);
                    if (raw is null || ParseAddress(raw.Value) is not { } smartAddress)
                    {
                        lines.Add($"{name} = {Shorten(value)}");
                        return;
                    }

                    Pointer(id, name, smartAddress, raw.Value, smart.Pointee, "*(" + path + smart.RawPath + ")", smart.Kind.Value, smart.Shared, depth, lines, node);
                    return;
                }

                if (IsPointer(clean))
                {
                    var pointee = PointeeType(clean);
                    if (pointee.Contains("char") || pointee == "void" || clean.Contains("(*)") || pointee.StartsWith("std::", StringComparison.Ordinal) || IsCom(pointee))
                    {
                        lines.Add($"{name} = {Shorten(value)}");
                        return;
                    }

                    if (ParseAddress(value) is not { } address)
                    {
                        lines.Add($"{name} = {Shorten(value)}");
                        return;
                    }

                    Pointer(id, name, address, value, pointee, "*(" + path + ")", EdgeKind.Association, false, depth, lines, node);
                    return;
                }

                // ポインタの配列（Enemy* enemies[4]）。
                if (clean.Contains("*[") || clean.Contains("* ["))
                {
                    var index = 0;
                    foreach (var element in Members(member))
                    {
                        if (index >= MaxElements || ParseAddress(element.Value) is not { } address)
                        {
                            break;
                        }

                        Pointer(id, $"{name}[{index}]", address, element.Value, PointeeType(CleanType(element.Type)), $"*(({path})[{index}])", EdgeKind.Association, false, depth, lines, node);
                        index++;
                    }

                    return;
                }

                // std::vector のポインタ・スマートポインタの要素。
                if (clean.StartsWith("std::vector<", StringComparison.Ordinal) && FirstTemplateArgument(clean) is { } elementType
                    && (IsPointer(elementType) || SmartPointer(elementType) is { Kind: not null }))
                {
                    Elements(id, name, path, member, value, elementType, depth, lines, node);
                    return;
                }

                // ほかは値。
                var text = Shorten(value);
                if (UninitializedValue(clean, value) is { } meaning)
                {
                    Warn(node, lines, $"⚠ {name} = {text}{Paren(meaning)}",
                        ObjectFindingLevel.Warning, F($"{node.Label}（{Detail(node)}）の {name} が {text} です。{meaning}の値に見えます。"));
                    return;
                }

                lines.Add($"{name} = {text}");
            }

            private void Elements(string id, string name, string path, Expression member, string value, string elementType, int depth, List<string> lines, GraphNode node)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                var smart = SmartPointer(elementType);
                var count = 0;
                var shown = 0;
                foreach (var element in Members(member))
                {
                    if (!element.Name.StartsWith("[", StringComparison.Ordinal) || !int.TryParse(element.Name.Trim('[', ']'), out var index))
                    {
                        continue;
                    }

                    count++;
                    if (shown >= MaxElements)
                    {
                        continue;
                    }

                    var elementPath = $"({path})._Mypair._Myval2._Myfirst[{index}]";
                    if (smart is { Kind: { } kind })
                    {
                        var raw = Eval(elementPath + smart.RawPath);
                        if (raw is null || ParseAddress(raw.Value) is not { } smartAddress)
                        {
                            continue;
                        }

                        Pointer(id, $"{name}[{index}]", smartAddress, raw.Value, smart.Pointee, "*(" + elementPath + smart.RawPath + ")", kind, smart.Shared, depth, lines, node);
                    }
                    else if (ParseAddress(element.Value) is { } address)
                    {
                        Pointer(id, $"{name}[{index}]", address, element.Value, PointeeType(elementType), "*(" + elementPath + ")", EdgeKind.Association, false, depth, lines, node);
                    }

                    shown++;
                }

                var size = value.Contains("size=") ? value : $"{{ size={count} }}";
                lines.Add($"{name} = {Shorten(size)}" + (count > shown ? F($"（先頭 {shown} 個だけ線にしています）") : ""));
            }

            /// <summary>ポインタ 1 本: 気になる値なら行に印、そうでなければ指している先の箱へ線を引く。</summary>
            private void Pointer(string id, string name, string address, string value, string pointee, string targetPath, EdgeKind kind, bool shared, int depth, List<string> lines, GraphNode node)
            {
                if (IsNull(address))
                {
                    lines.Add($"{name} = nullptr");
                    return;
                }

                if (FillPattern(address) is { } meaning)
                {
                    Warn(node, lines, $"⚠ {name} = {ShortAddress(address)}{Paren(meaning)}",
                        ObjectFindingLevel.Problem, F($"{node.Label}（{Detail(node)}）の {name} は {meaning} を指しています。使うと落ちるか、こわれた値を読みます。"));
                    return;
                }

                if (IsNearNull(address))
                {
                    Warn(node, lines, F($"⚠ {name} = {ShortAddress(address)}（nullptr の近く）"),
                        ObjectFindingLevel.Problem, F($"{node.Label}（{Detail(node)}）の {name} が {ShortAddress(address)} です。nullptr のオブジェクトのメンバのアドレスを入れた跡に見えます。"));
                    return;
                }

                if (value.Contains("???") || value.Contains("読み取れません") || value.Contains("Unable to read"))
                {
                    Warn(node, lines, F($"⚠ {name} = {ShortAddress(address)}（先を読めない）"),
                        ObjectFindingLevel.Problem, F($"{node.Label}（{Detail(node)}）の {name} の指している先を読めません。解放済み・壊れたポインタの可能性があります。"));
                    return;
                }

                var target = "obj:" + address;
                if (!nodes.ContainsKey(target))
                {
                    if (nodes.Count >= options.MaxObjects)
                    {
                        report.Truncated = true;
                        lines.Add(F($"{name} → {ShortAddress(address)}（上限で省略）"));
                        return;
                    }

                    var created = NewNode(target, pointee, ShortAddress(address), null);
                    nodes[target] = created;
                    if (depth + 1 < options.Depth)
                    {
                        queue.Enqueue((target, targetPath, depth + 1));
                    }
                    else
                    {
                        created.Attributes["detail"] = F($"{ShortAddress(address)}（深さの上限で中は省略）");
                    }
                }

                AddEdge(id, target, name, kind);
                if (shared)
                {
                    sharedEdges.Add((id, target));
                }

                if (kind == EdgeKind.Composition)
                {
                    if (!uniqueOwners.TryGetValue(target, out var owners))
                    {
                        uniqueOwners[target] = owners = new List<string>();
                    }

                    owners.Add($"{nodes[id].Label}.{name}");
                }
            }

            private void AddEdge(string from, string to, string label, EdgeKind kind)
            {
                report.Graph.Edges.Add(new GraphEdge
                {
                    SourceId = from,
                    TargetId = to,
                    Kind = kind,
                    Label = label,
                    Description = kind switch
                    {
                        EdgeKind.Composition => F($"{label}（unique_ptr・値: 持ち主と一緒に消える）"),
                        EdgeKind.Aggregation => F($"{label}（shared_ptr・ComPtr: 共有して持つ）"),
                        EdgeKind.Dependency => label + Paren("weak_ptr"),
                        _ => F($"{label}（ポインタ: 指しているだけ）"),
                    },
                });
            }

            /// <summary>気になる値: 箱を橙の枠にし、行に ⚠ を付け、一覧にも出す。</summary>
            private void Warn(GraphNode node, List<string> lines, string line, ObjectFindingLevel level, string message)
            {
                node.Attributes["warn"] = "1";
                lines.Add(line);
                report.Findings.Add(new ObjectFinding(level, message, node.Id));
            }

            // ---- 仕上げ ----

            private void Finish()
            {
                foreach (var pair in uniqueOwners.Where(p => p.Value.Count >= 2))
                {
                    if (nodes.TryGetValue(pair.Key, out var target))
                    {
                        target.Attributes["warn"] = "1";
                    }

                    report.Findings.Add(new ObjectFinding(ObjectFindingLevel.Problem,
                        F($"{string.Join(L(" と "), pair.Value)} が、同じオブジェクト（{(target is null ? pair.Key : target.Label + " " + Detail(target))}）を unique_ptr で持っています。片方が消すと、もう片方が解放済みを指し、最後に 2 回 delete されます。"),
                        pair.Key));
                }

                foreach (var cycle in SharedCycles())
                {
                    report.Findings.Add(new ObjectFinding(ObjectFindingLevel.Warning,
                        F($"shared_ptr が輪になっています: {(string.Join(" → ", cycle.Select(id => nodes[id].Label)))}。お互いを持ち合うので、どちらも解放されません（片方を weak_ptr にします）。"),
                        cycle[0]));
                }

                // 何本も指されているオブジェクト（共有されている・持ち主がはっきりしない）。
                foreach (var group in report.Graph.Edges.GroupBy(e => e.TargetId).Where(g => g.Count() >= 3 && nodes.ContainsKey(g.Key)))
                {
                    report.Findings.Add(new ObjectFinding(ObjectFindingLevel.Info,
                        F($"{nodes[group.Key].Label}（{Detail(nodes[group.Key])}）は {group.Count()} か所から指されています: {(string.Join("、", group.Take(5).Select(e => nodes.TryGetValue(e.SourceId, out var s) ? $"{s.Label}.{e.Label}" : e.Label)))}"),
                        group.Key));
                }

                report.Graph.Nodes.AddRange(nodes.Values.OrderBy(n => n.Attributes.TryGetValue("role", out var role) ? role == "root" ? 0 : role == "locals" ? 1 : 2 : 2));
                report.Objects = nodes.Count;
                report.Findings.Sort((a, b) => b.Level.CompareTo(a.Level));
            }

            private List<List<string>> SharedCycles()
            {
                var cycles = new List<List<string>>();
                var next = sharedEdges.GroupBy(e => e.From).ToDictionary(g => g.Key, g => g.Select(e => e.To).ToList(), StringComparer.Ordinal);
                var reported = new HashSet<string>(StringComparer.Ordinal);
                foreach (var start in next.Keys)
                {
                    var stack = new List<string> { start };
                    void Visit(string current)
                    {
                        if (stack.Count > 8 || !next.TryGetValue(current, out var targets))
                        {
                            return;
                        }

                        foreach (var target in targets)
                        {
                            if (target == start)
                            {
                                var key = string.Join(",", stack.OrderBy(s => s, StringComparer.Ordinal));
                                if (reported.Add(key))
                                {
                                    cycles.Add(new List<string>(stack) { start });
                                }
                            }
                            else if (!stack.Contains(target))
                            {
                                stack.Add(target);
                                Visit(target);
                                stack.RemoveAt(stack.Count - 1);
                            }
                        }
                    }

                    Visit(start);
                }

                return cycles;
            }

            private static GraphNode NewNode(string id, string type, string? detail, string? role)
            {
                var node = new GraphNode { Id = id, Label = Shorten(CleanType(type)), Shape = NodeShape.ClassBox };
                node.Attributes["full"] = CleanType(type);
                node.Attributes["signature"] = CleanType(type) + (detail is null ? "" : "\n" + detail);
                if (detail is not null)
                {
                    node.Attributes["detail"] = detail;
                }

                if (role is not null)
                {
                    node.Attributes["role"] = role;
                }

                return node;
            }

            private static void SetLines(GraphNode node, List<string> lines)
            {
                var section = lines.Take(MaxLines).ToList();
                if (lines.Count > MaxLines)
                {
                    // 気になる行は、上限より後でも残す。
                    section.AddRange(lines.Skip(MaxLines).Where(l => l.StartsWith("⚠", StringComparison.Ordinal)));
                    var hidden = lines.Count - section.Count;
                    if (hidden > 0)
                    {
                        section.Add(F($"… ほか {hidden} 個"));
                    }
                }

                node.Sections.Clear();
                node.Sections.Add(section);
            }

            private static string Detail(GraphNode node) => node.Attributes.TryGetValue("detail", out var detail) ? detail : node.Id;
        }

        /// <summary>止まっている所から読む。UI スレッドで呼ぶ（デバッガとのやり取りは UI スレッド）。</summary>
        public static ObjectGraphReport Read(DTE2 dte, Options options)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var report = new ObjectGraphReport();
            new Walker(dte, options, report).Run();
            report.Graph.Title = string.IsNullOrWhiteSpace(options.Root) ? L("オブジェクト図（this とローカル変数から）") : F($"オブジェクト図（{options.Root!.Trim()} から）");
            return report;
        }

        // ---- 型と値の小道具 ----

        private sealed class SmartInfo
        {
            public SmartInfo(EdgeKind? kind, string rawPath, string pointee, bool shared)
            {
                Kind = kind;
                RawPath = rawPath;
                Pointee = pointee;
                Shared = shared;
            }

            /// <summary>null なら、たどらずに行にする（COM のインターフェースを指す ComPtr）。</summary>
            public EdgeKind? Kind { get; }
            public string RawPath { get; }
            public string Pointee { get; }
            public bool Shared { get; }
        }

        private static SmartInfo? SmartPointer(string type)
        {
            var argument = FirstTemplateArgument(type) ?? "";
            if (type.StartsWith("std::unique_ptr<", StringComparison.Ordinal))
            {
                return new SmartInfo(EdgeKind.Composition, "._Mypair._Myval2", argument, false);
            }

            if (type.StartsWith("std::shared_ptr<", StringComparison.Ordinal))
            {
                return new SmartInfo(EdgeKind.Aggregation, "._Ptr", argument, true);
            }

            if (type.StartsWith("std::weak_ptr<", StringComparison.Ordinal))
            {
                return new SmartInfo(EdgeKind.Dependency, "._Ptr", argument, false);
            }

            if (type.StartsWith("Microsoft::WRL::ComPtr<", StringComparison.Ordinal))
            {
                return new SmartInfo(IsCom(argument) ? null : EdgeKind.Aggregation, ".ptr_", argument, false);
            }

            return null;
        }

        /// <summary>vector&lt;Enemy*, allocator&gt; の Enemy*（入れ子の &lt;&gt; も数える）。</summary>
        private static string? FirstTemplateArgument(string type)
        {
            var open = type.IndexOf('<');
            if (open < 0)
            {
                return null;
            }

            var depth = 0;
            for (var i = open + 1; i < type.Length; i++)
            {
                var ch = type[i];
                if (ch == '<')
                {
                    depth++;
                }
                else if (ch == '>' && depth > 0)
                {
                    depth--;
                }
                else if ((ch == ',' || ch == '>') && depth == 0)
                {
                    return type.Substring(open + 1, i - open - 1).Trim();
                }
            }

            return null;
        }

        private static bool IsCom(string type)
        {
            var name = CleanType(type).TrimEnd('*', ' ');
            var colon = name.LastIndexOf("::", StringComparison.Ordinal);
            if (colon >= 0)
            {
                name = name.Substring(colon + 2);
            }

            return ComPrefixes.Any(p => name.StartsWith(p, StringComparison.Ordinal));
        }

        private static bool IsPointer(string type)
        {
            var t = type.TrimEnd();
            return t.EndsWith("*", StringComparison.Ordinal) || t.EndsWith("* const", StringComparison.Ordinal) || t.EndsWith("*const", StringComparison.Ordinal);
        }

        private static string PointeeType(string type)
        {
            var t = CleanType(type).TrimEnd();
            if (t.EndsWith("const", StringComparison.Ordinal))
            {
                t = t.Substring(0, t.Length - 5).TrimEnd();
            }

            return t.EndsWith("*", StringComparison.Ordinal) ? t.Substring(0, t.Length - 1).Trim() : t;
        }

        private static string CleanType(string type) =>
            type.Replace("class ", "").Replace("struct ", "").Replace("const ", "").Trim();

        /// <summary>基底クラスの部分（名前が型と同じ、か「型 名前」の形）。</summary>
        private static bool IsBaseClass(string name, string type) =>
            name == type || CleanType(type) == name || type.EndsWith(" " + name, StringComparison.Ordinal) && !name.Contains(" ");

        /// <summary>値で持つユーザーの型（std:: でも数でもポインタでもない、{ } で表示される値）。</summary>
        private static bool IsUserObject(string type, string value)
        {
            var clean = CleanType(type);
            return value.StartsWith("{", StringComparison.Ordinal) && !IsPointer(clean) && !clean.StartsWith("std::", StringComparison.Ordinal)
                   && !clean.StartsWith("Microsoft::", StringComparison.Ordinal) && !clean.Contains("[") && !LooksMath(clean);
        }

        private static bool LooksMath(string type)
        {
            var lower = type.ToLowerInvariant();
            return lower.Contains("vector") || lower.Contains("matrix") || lower.Contains("float") || lower.Contains("quaternion") || lower.Contains("color") || lower.Contains("xm");
        }

        private static string? ParseAddress(string value)
        {
            var text = value.TrimStart();
            if (!text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var end = 2;
            while (end < text.Length && Uri.IsHexDigit(text[end]))
            {
                end++;
            }

            return end > 2 ? "0x" + text.Substring(2, end - 2).ToLowerInvariant() : null;
        }

        private static ulong AddressValue(string address) =>
            ulong.TryParse(address.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value) ? value : ulong.MaxValue;

        private static bool IsNull(string address) => AddressValue(address) == 0;

        /// <summary>0x8・0x10 など、nullptr のオブジェクトのメンバのアドレス。</summary>
        private static bool IsNearNull(string address)
        {
            var value = AddressValue(address);
            return value != 0 && value < 0x10000;
        }

        private static string? FillPattern(string address)
        {
            var hex = address.Substring(2).TrimStart('0');
            foreach (var (pattern, meaning) in FillPatterns)
            {
                if (hex.Contains(pattern))
                {
                    return meaning;
                }
            }

            return null;
        }

        /// <summary>初期化していないメモリの印と同じ値（int の -842150451 = 0xCDCDCDCD、float の -4.31602e+08 など）。</summary>
        private static string? UninitializedValue(string type, string value)
        {
            var text = value.Trim();
            var space = text.IndexOf(' ');
            if (space > 0)
            {
                text = text.Substring(0, space);
            }

            if (!double.TryParse(text.TrimEnd('f'), NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
            {
                return null;
            }

            var lower = type.ToLowerInvariant();
            if (lower.Contains("int") || lower.Contains("long") || lower.Contains("short") || lower == "unsigned")
            {
                return number switch
                {
                    -842150451 or 3452816845 => L("new したまま初期化していない"),
                    -858993460 or 3435973836 => L("初期化していないローカル変数"),
                    -572662307 or 3722304989 => L("delete したあとのメモリ"),
                    -17891602 or 4277075694 => L("HeapFree したあとのメモリ"),
                    _ => null,
                };
            }

            if (lower.Contains("float") || lower.Contains("double"))
            {
                if (Near(number, -431602080)) return L("new したまま初期化していない");
                if (Near(number, -107374176)) return L("初期化していないローカル変数");
                if (Near(number, -1.9984e18)) return L("delete したあとのメモリ");
                if (Near(number, -6.27744e66)) return L("new したまま初期化していない");
                if (Near(number, -9.25596e61)) return L("初期化していないローカル変数");
                if (Near(number, -1.45682e144)) return L("delete したあとのメモリ");
            }

            return null;
        }

        private static bool Near(double value, double target) => Math.Abs(value - target) <= Math.Abs(target) * 1e-4;

        private static string ShortAddress(string address)
        {
            var hex = address.Substring(2).TrimStart('0');
            return "0x" + (hex.Length == 0 ? "0" : hex);
        }

        private static string ShortFunction(string function)
        {
            var paren = function.IndexOf('(');
            var name = paren > 0 ? function.Substring(0, paren) : function;
            var space = name.LastIndexOf(' ');
            name = space >= 0 ? name.Substring(space + 1) : name;

            // "Game.exe!GameScene::Update" のモジュール名をはずす。
            var bang = name.IndexOf('!');
            return bang >= 0 ? name.Substring(bang + 1) : name;
        }

        private static string Shorten(string value)
        {
            var text = value.Replace("\r", " ").Replace("\n", " ");
            return text.Length > MaxValueLength ? text.Substring(0, MaxValueLength - 1) + "…" : text;
        }
    }
}
