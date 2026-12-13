using System.Diagnostics;
using ClangSharp.Interop;
using Mitori.Analyzer.Clang;
using Mitori.Analyzer.Indexing;
using Mitori.Analyzer.Parsing;
using Mitori.Analyzer.References;
using Mitori.Protocol;
using Mitori.Protocol.Graphs;

namespace Mitori.Analyzer.Diagrams;

/// <summary>
/// カーソル位置のクラスを中心に、範囲を決めてクラス図（Graph）を組み立てる。
/// </summary>
/// <remarks>
/// 範囲の決め方:
/// ・親クラス（基底）は最後までたどる。中心のクラスが何を受け継いでいるかは、理解に必ず要るため。
/// ・派生クラスは DerivedDepth 段まで。
/// ・メンバ変数の型（持っているクラス）は、中心から MemberDepth 段まで。
/// ・合計 MaxNodes まで。中心に近いものから入れる。
/// </remarks>
internal static class ClassDiagramBuilder
{
    public const string RoleAttribute = "role";

    public static ClassDiagramResult Build(TranslationUnitCache cache, ProjectIndex project, ClassDiagramRequest request, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var result = new ClassDiagramResult();

        try
        {
            var acquired = cache.Acquire(request.Parse);
            if (!acquired.Succeeded)
            {
                result.Message = acquired.FailureMessage;
                return result;
            }

            var translationUnit = acquired.TranslationUnit;
            var text = new SourceTextCache(acquired.FilePath, request.Parse.UnsavedContent);
            result.ParseErrorCount = TranslationUnitParser.CountErrors(translationUnit);

            // 今のファイルから読めるクラスに、プロジェクトの索引のクラス（ほかの .cpp だけが #include している派生クラスなど）を足す。
            var index = ClassIndex.Build(translationUnit, text, cancellationToken);
            index.AddExternal(project.Classes);
            result.Scope = project.DescribeScope();

            // 詳細欄の「中心にする」から来たときは、カーソル位置ではなく指定のクラスを中心にする。
            var rootKey = request.ClassKey is { } key && index.Classes.ContainsKey(key)
                ? key
                : FindRootClass(translationUnit, acquired.FilePath, request.Line, request.Column, text, index);
            if (rootKey is null || !index.Classes.ContainsKey(rootKey))
            {
                result.Message = "カーソル位置にクラスが見つかりません。クラス名の上か、クラスのメンバ関数の中にカーソルを置いてください。"
                    + "（標準ライブラリなどシステムヘッダのクラスは図に出しません）";
                return result;
            }

            var dependencies = request.Dependencies != DependencyLines.None
                ? DependencyFinder.Find(translationUnit, text, project, index, cancellationToken)
                : null;
            var roles = SelectClasses(index, rootKey, request, dependencies, out var truncated);
            result.Graph = CreateGraph(index, roles, rootKey, request);
            if (dependencies is not null)
            {
                AddDependencyEdges(result.Graph, index, roles, dependencies, request.Dependencies == DependencyLines.All ? null : rootKey);
            }

            result.RootId = rootKey;
            result.Truncated = truncated;
            result.Succeeded = true;
            return result;
        }
        finally
        {
            result.ElapsedMilliseconds = stopwatch.Elapsed.TotalMilliseconds;
        }
    }

    /// <summary>
    /// 中心にするクラスを決める。
    /// クラス名の上 → そのクラス。変数・メンバ変数の上 → その型のクラス（無ければ、それを持っているクラス）。
    /// メンバ関数の名前や中 → そのクラス。
    /// </summary>
    internal static string? FindRootClass(CXTranslationUnit translationUnit, string filePath, int line, int column, SourceTextCache text, ClassIndex index)
    {
        if (ReferenceFinder.ResolveTarget(translationUnit, filePath, line, column, text) is { } symbol
            && FromSymbol(symbol, index) is { } key)
        {
            return key;
        }

        // 名前の上ではない（関数の中の空白など）ときは、その位置を含む関数やクラスから決める。
        return FromEnclosingDeclaration(translationUnit, filePath, line, index);
    }

    private static string? FromSymbol(CXCursor symbol, ClassIndex index)
    {
        switch (symbol.Kind)
        {
            case var kind when ClassIndex.IsClassKind(kind):
                return ClassIndex.KeyOf(symbol);

            case CXCursorKind.CXCursor_FieldDecl:
            case CXCursorKind.CXCursor_VarDecl:
            case CXCursorKind.CXCursor_ParmDecl:
                var found = new List<(string Key, Ownership Ownership, bool Many)>();
                index.CollectClassesInType(symbol.Type, Ownership.Value, many: false, found);
                foreach (var (key, _, _) in found)
                {
                    if (index.Classes.ContainsKey(key))
                    {
                        return key;
                    }
                }

                // int hp_ のように型がクラスでなければ、それを持っているクラス。
                return ClassOf(symbol.SemanticParent);

            default:
                // メンバ関数・コンストラクタ・入れ子の enum など。
                return ClassOf(symbol.SemanticParent);
        }
    }

    private static string? ClassOf(CXCursor cursor) =>
        !cursor.IsNull && ClassIndex.IsClassKind(cursor.Kind) ? ClassIndex.KeyOf(cursor) : null;

    private static string? FromEnclosingDeclaration(CXTranslationUnit translationUnit, string filePath, int line, ClassIndex index)
    {
        string? best = null;
        // 2 つ目の引数を _ にすると、下の out _ がその引数を指してしまう（引数が 1 つだけ _ だと破棄にならない）。
        ClangInterop.VisitChildren(translationUnit.Cursor, (cursor, parent) =>
        {
            if (!cursor.Location.IsFromMainFile)
            {
                return CXChildVisitResult.CXChildVisit_Continue;
            }

            cursor.Extent.Start.GetFileLocation(out _, out var startLine, out _, out _);
            cursor.Extent.End.GetFileLocation(out _, out var endLine, out _, out _);
            if (line < startLine || line > endLine)
            {
                return CXChildVisitResult.CXChildVisit_Continue;
            }

            switch (cursor.Kind)
            {
                case CXCursorKind.CXCursor_Namespace:
                case CXCursorKind.CXCursor_LinkageSpec:
                    return CXChildVisitResult.CXChildVisit_Recurse;

                case var kind when ClassIndex.IsClassKind(kind):
                    // クラスの中の、さらに内側（入れ子のクラス）を優先する。
                    best = ClassIndex.KeyOf(cursor);
                    return CXChildVisitResult.CXChildVisit_Recurse;

                case CXCursorKind.CXCursor_CXXMethod:
                case CXCursorKind.CXCursor_Constructor:
                case CXCursorKind.CXCursor_Destructor:
                case CXCursorKind.CXCursor_ConversionFunction:
                case CXCursorKind.CXCursor_FunctionTemplate:
                    // void GameScene::Update() { … } のようにクラスの外に書いた定義でも、SemanticParent はクラスになる。
                    best = ClassOf(cursor.SemanticParent) ?? best;
                    return CXChildVisitResult.CXChildVisit_Break;

                default:
                    return CXChildVisitResult.CXChildVisit_Continue;
            }
        });

        return best is not null && index.Classes.ContainsKey(best) ? best : null;
    }

    /// <summary>図に出すクラスと、その役割（root / base / derived / member）。中心に近い順に入れる。</summary>
    private static Dictionary<string, string> SelectClasses(ClassIndex index, string rootKey, ClassDiagramRequest request, DependencyFinder? dependencies, out bool truncated)
    {
        var roles = new Dictionary<string, string>(StringComparer.Ordinal) { [rootKey] = "root" };
        var limit = Math.Max(1, request.MaxNodes);
        truncated = false;

        bool TryAdd(string key, string role, ref bool overflow)
        {
            if (roles.ContainsKey(key) || !index.Classes.ContainsKey(key))
            {
                return false;
            }

            if (roles.Count >= limit)
            {
                overflow = true;
                return false;
            }

            roles.Add(key, role);
            return true;
        }

        // 0. 中心が入れ子の型（Boss::SpawnSettings など）なら、囲んでいるクラス。何の一部かが分かるように。
        for (var outer = index.OuterOf(rootKey); outer is not null; outer = index.OuterOf(outer))
        {
            TryAdd(outer, "outer", ref truncated);
        }

        // 1. 親クラス（最後まで）。
        var pending = new Queue<string>(new[] { rootKey });
        while (pending.Count > 0)
        {
            foreach (var b in index.Classes[pending.Dequeue()].Bases)
            {
                if (TryAdd(b.Key, "base", ref truncated))
                {
                    pending.Enqueue(b.Key);
                }
            }
        }

        // 2. 派生クラス（DerivedDepth 段まで）。
        var derivedOf = index.Classes.Values
            .SelectMany(c => c.Bases.Select(b => (Base: b.Key, Derived: c.Key)))
            .ToLookup(p => p.Base, p => p.Derived);
        var frontier = new List<string> { rootKey };
        for (var depth = 0; depth < request.DerivedDepth && frontier.Count > 0; depth++)
        {
            var next = new List<string>();
            foreach (var key in frontier)
            {
                foreach (var derived in derivedOf[key].OrderBy(k => index.Classes[k].Name))
                {
                    if (TryAdd(derived, "derived", ref truncated))
                    {
                        next.Add(derived);
                    }
                }
            }

            frontier = next;
        }

        // 3. メンバ変数の型（MemberDepth 段まで）。
        frontier = new List<string> { rootKey };
        for (var depth = 0; depth < request.MemberDepth && frontier.Count > 0; depth++)
        {
            var next = new List<string>();
            foreach (var key in frontier)
            {
                foreach (var use in index.Classes[key].Uses)
                {
                    if (TryAdd(use.TargetKey, "member", ref truncated))
                    {
                        next.Add(use.TargetKey);
                    }
                }
            }

            frontier = next;
        }

        // 4. 依存: 中心のクラスが使っているクラス、中心のクラスを使っているクラス（それぞれ使っている所の多い順）。
        if (dependencies is not null)
        {
            foreach (var target in dependencies.TargetsOf(rootKey))
            {
                TryAdd(target, "uses", ref truncated);
            }

            // 中心のクラスを持っている・継承しているクラスは、依存の線を引かないので足さない（持っているクラスは詳細欄に出る）。
            foreach (var source in dependencies.SourcesOf(rootKey))
            {
                var model = index.Classes[source];
                if (!model.Uses.Any(u => u.TargetKey == rootKey) && !model.Bases.Any(b => b.Key == rootKey))
                {
                    TryAdd(source, "user", ref truncated);
                }
            }
        }

        return roles;
    }

    /// <summary>
    /// 依存の線: 図に出ているクラスどうしで、メンバとしては持たずに使っているもの。
    /// 同じ向きに継承・持っている線があるなら、そちらで足りるので引かない。
    /// center を渡したら、そのクラスが使う・そのクラスを使う線だけにする（全部だと線が多すぎて読めないことが多い）。
    /// </summary>
    private static void AddDependencyEdges(Graph graph, ClassIndex index, Dictionary<string, string> roles, DependencyFinder dependencies, string? center)
    {
        var stronger = graph.Edges.Select(e => (e.SourceId, e.TargetId)).ToHashSet();
        foreach (var ((from, to), references) in dependencies.Uses.OrderBy(p => p.Key.From, StringComparer.Ordinal).ThenBy(p => p.Key.To, StringComparer.Ordinal))
        {
            if (!roles.ContainsKey(from) || !roles.ContainsKey(to) || stronger.Contains((from, to))
                || (center is not null && from != center && to != center))
            {
                continue;
            }

            var sites = references
                .GroupBy(r => (r.Location.FilePath, r.Location.Line))
                .Select(g => g.First())
                .OrderBy(r => r.Location.FilePath, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.Location.Line)
                .ToList();
            var user = index.Classes[from].QualifiedName;
            var used = index.Classes[to].QualifiedName;
            var lines = sites.Take(8).Select(r =>
                $"・{r.ContainerName}　{Path.GetFileName(r.Location.FilePath)}:{r.Location.Line}"
                + (string.IsNullOrWhiteSpace(r.LineText) ? "" : $"\n　{Shorten(r.LineText!.Trim(), 80)}"));
            graph.Edges.Add(new GraphEdge
            {
                SourceId = from,
                TargetId = to,
                Kind = EdgeKind.Dependency,
                Description = $"依存: {user} が {used} を使っている（メンバとしては持たない。引数・戻り値・関数の中で使うだけ）\n"
                    + $"{used} を変えると、{user} も直すことになるかもしれない\n"
                    + string.Join("\n", lines)
                    + (sites.Count > 8 ? $"\nほか {sites.Count - 8} か所" : ""),
                Location = sites.FirstOrDefault()?.Location,
            });
        }
    }

    private static string Shorten(string value, int max) => value.Length <= max ? value : value.Substring(0, max - 1) + "…";

    private static Graph CreateGraph(ClassIndex index, Dictionary<string, string> roles, string rootKey, ClassDiagramRequest request)
    {
        var root = index.Classes[rootKey];
        var graph = new Graph { Kind = GraphKind.ClassDiagram, Title = root.QualifiedName + " のクラス図" };

        foreach (var (key, role) in roles)
        {
            var model = index.Classes[key];
            // 中心のクラスにも上限をかける。GameScene のように 100 を超えるメンバを持つクラスだと、図が縦に伸びて読めなくなるため。
            var limit = Math.Max(0, request.MaxMembersPerSection);

            var node = new GraphNode
            {
                Id = key,
                Usr = key,
                Label = model.QualifiedName,
                Shape = NodeShape.ClassBox,
                Location = model.Location,
            };
            node.Attributes[RoleAttribute] = role;
            node.Attributes["kind"] = model.Kind.ToString().ToLowerInvariant();
            if (model.IsAbstract)
            {
                node.Attributes["abstract"] = "true";
            }

            node.Attributes["namespace"] = model.Namespace;
            if (index.OuterOf(key) is { } outerKey)
            {
                node.Attributes["outer"] = index.Classes[outerKey].QualifiedName;
            }

            AddSection(node, model.Fields, limit, request.Style);
            AddSection(node, model.Methods, limit, request.Style);
            graph.Nodes.Add(node);
        }

        foreach (var key in roles.Keys)
        {
            var model = index.Classes[key];

            // 継承: 派生 → 基底。
            foreach (var b in model.Bases.Where(b => roles.ContainsKey(b.Key)).DistinctBy(b => b.Key))
            {
                // public 継承がふつうなので、それ以外のときだけ書く。
                var notes = new List<string>();
                if (b.Access == "#")
                {
                    notes.Add("protected");
                }
                else if (b.Access == "-")
                {
                    notes.Add("private");
                }

                if (b.IsVirtual)
                {
                    notes.Add("virtual");
                }

                var baseName = index.Classes[b.Key].QualifiedName;
                var access = b.Access switch { "#" => "protected", "-" => "private", _ => "public" };
                graph.Edges.Add(new GraphEdge
                {
                    SourceId = key,
                    TargetId = b.Key,
                    Kind = EdgeKind.Inheritance,
                    Label = notes.Count == 0 ? null : string.Join(" ", notes),
                    Description = $"継承: {model.QualifiedName} は {baseName} を {access}{(b.IsVirtual ? " virtual" : "")} 継承している\n"
                        + InheritanceMeaning(access, b.IsVirtual)
                        + (b.Location is { } at ? $"\n{Path.GetFileName(at.FilePath)}:{at.Line}" : ""),
                    Location = b.Location,
                });
            }

            // 持っている: 持ち主 → 持たれているクラス。同じクラスを複数のメンバで持つなら 1 本にまとめて、名前を並べる。
            foreach (var group in model.Uses.Where(u => roles.ContainsKey(u.TargetKey)).GroupBy(u => (u.TargetKey, u.Kind)))
            {
                var uses = group.DistinctBy(u => u.FieldName).ToList();
                var target = index.Classes[group.Key.TargetKey].QualifiedName;
                var heading = group.Key.Kind switch
                {
                    EdgeKind.Composition => $"コンポジション: {model.QualifiedName} が {target} を持ち、一緒に消える（{target} は独立して残れない）",
                    EdgeKind.Aggregation => $"集約: {model.QualifiedName} が {target} をほかと共有して持つ（{target} は独立して残れる）",
                    _ => $"関連: {model.QualifiedName} が {target} を指している（持ってはいない。寿命はほかが決める）",
                };
                graph.Edges.Add(new GraphEdge
                {
                    SourceId = key,
                    TargetId = group.Key.TargetKey,
                    Kind = group.Key.Kind,
                    Label = string.Join(", ", uses.Select(u => u.IsMany ? u.FieldName + "[*]" : u.FieldName)),
                    Description = heading + "\n"
                        + string.Join("\n", uses.Select(u =>
                            $"・{u.FieldName} : {u.TypeText}"
                            + (u.Location is { } at ? $"　{Path.GetFileName(at.FilePath)}:{at.Line}" : "")
                            + $"\n　→ {OwnershipMeaning(u, model.Name)}")),
                    Location = uses.Select(u => u.Location).FirstOrDefault(l => l is not null),
                });
            }
        }

        AddNestingEdges(graph, index, roles);
        return graph;
    }

    /// <summary>
    /// 入れ子の線: 外側のクラス → 中で宣言した型。外側のクラスがその型をメンバ変数として持っているなら、
    /// 持っている線で足りるので引かない（GameScene と GameScene::SoundSettings など、線が二重になるため）。
    /// </summary>
    private static void AddNestingEdges(Graph graph, ClassIndex index, Dictionary<string, string> roles)
    {
        var connected = graph.Edges.Select(e => (e.SourceId, e.TargetId)).ToHashSet();
        foreach (var key in roles.Keys)
        {
            if (index.OuterOf(key) is not { } outer || !roles.ContainsKey(outer) || connected.Contains((outer, key)))
            {
                continue;
            }

            var inner = index.Classes[key];
            var outerName = index.Classes[outer].QualifiedName;
            graph.Edges.Add(new GraphEdge
            {
                SourceId = outer,
                TargetId = key,
                Kind = EdgeKind.Nesting,
                Description = $"入れ子: {inner.QualifiedName} は {outerName} の中で宣言された型\n"
                    + $"外からは {inner.QualifiedName} と書いて使う。{outerName} の private / protected の中なら、{outerName} の中でしか使えない\n"
                    + $"{outerName} がこの型のメンバ変数を持っているわけではない（持っていれば、持っている線を引く）"
                    + (inner.Location is { } at ? $"\n{Path.GetFileName(at.FilePath)}:{at.Line}" : ""),
                Location = inner.Location,
            });
        }
    }

    /// <summary>メンバ変数の持ち方が、寿命（いつ作られ・いつ消えるか）について何を意味するか。型の書き方から判断する。</summary>
    private static string OwnershipMeaning(TypeUse use, string owner)
    {
        var type = use.TypeText;
        var many = use.IsMany ? "（複数）" : "";
        if (type.StartsWith("static ", StringComparison.Ordinal))
        {
            return $"static: {owner} のオブジェクトごとではなく、クラスに 1 つだけある（持ち主はクラス全体）";
        }

        switch (use.Kind)
        {
            case EdgeKind.Composition when type.Contains("unique_ptr"):
                return $"unique_ptr{many}: {owner} だけが持ち主。{owner} が消えると一緒に消える（ほかとは共有しない）";

            case EdgeKind.Composition:
                return $"値{many}: {owner} の中に埋め込まれ、{owner} と一緒に作られて一緒に消える";

            case EdgeKind.Aggregation when type.Contains("shared_ptr"):
                return $"shared_ptr{many}: ほかと共有している。最後の持ち主が手放したときに消える";

            case EdgeKind.Aggregation:
                return $"参照カウント{many}（ComPtr など）: 全員が手放したときに消える";
        }

        if (type.Contains("weak_ptr"))
        {
            return $"weak_ptr{many}: 見ているだけ。相手が先に消えることがある（使う前に lock() で確かめる）";
        }

        if (type.Contains('&'))
        {
            return $"参照: 別の所で作られたものを指しているだけ。{owner} より長く生きている前提";
        }

        return $"ポインタ{many}: 指しているだけ。作る・消すのが誰かは型からは分からない（{owner} が new / delete しているなら、実際は持ち主）";
    }

    /// <summary>継承の仕方が何を意味するか（線の説明に添える一文）。</summary>
    private static string InheritanceMeaning(string access, bool isVirtual)
    {
        var text = access switch
        {
            "public" => "基底の public メンバは、派生でも外から使える（「〜は〜の一種」の関係）",
            "protected" => "基底の public メンバは、派生の中と、さらにその派生からだけ使える",
            _ => "基底のメンバは派生の中でだけ使える（外からは基底として扱えない。実装を借りるための継承）",
        };
        return isVirtual ? text + "。virtual 継承なので、ひし形の継承でも基底は 1 つだけになる" : text;
    }

    private static void AddSection(GraphNode node, List<MemberModel> allMembers, int limit, ClassDiagramStyle style)
    {
        var simple = style == ClassDiagramStyle.Simple;
        var members = simple ? allMembers.Where(m => !m.IsNoise).ToList() : allMembers;
        var lines = members.Take(limit).Select(m => simple ? m.Simple : m.Code).ToList();
        var locations = members.Take(limit).Select(m => m.Location).ToList();
        if (members.Count > limit)
        {
            lines.Add($"… ほか {members.Count - limit} 件");
            locations.Add(null);
        }

        node.Sections.Add(lines);
        node.SectionLocations.Add(locations);
    }
}
