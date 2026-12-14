using Mitori.Analyzer.Indexing;
using Mitori.Protocol;
using Mitori.Protocol.Gpu;
using static Mitori.Localization.Text;

namespace Mitori.Analyzer.Gpu;

/// <summary>
/// 「描画で渡すもの」: 描画の関数の SetGraphicsRoot〜(番号, 値) を、そのとき効いているルートシグネチャ・シェーダーと突き合わせる。
/// </summary>
/// <remarks>
/// <para>
/// 番号を取り違えても、種類（CBV 同士など）が同じならデバッグレイヤーは何も言わず、変な色・形になるだけ。
/// そこで、渡したバッファに Map で書いている C++ の型と、シェーダーがその番号で受ける型（名前・大きさ）を比べる。
/// </para>
/// <para>
/// どのルートシグネチャが効いているかは、同じ関数の SetGraphicsRootSignature → 呼び出し元をたどって、
/// その流れで呼んでいる関数の SetGraphicsRootSignature（4 段まで）の順に探す。
/// 候補が 2 つ以上・見つからないときは、番号と種類がいちばん合うものを選ぶ（同点なら調べない）。
/// </para>
/// </remarks>
internal static partial class PipelineChecker
{
    private static string BindingSection => L("描画で渡すもの");
    private const int MaxCallerDepth = 4;

    /// <summary>1 つの関数で渡しているルートパラメータと、そのとき効いているルートシグネチャ。</summary>
    private sealed class BindingSite
    {
        public required string Function { get; init; }
        public required List<RootBindingFact> Calls { get; init; }
        public required string RootKey { get; init; }

        /// <summary>ルートシグネチャをどうやって決めたか。</summary>
        public required string Basis { get; init; }
        public bool IsGuess { get; init; }
    }

    private sealed record BufferType(string Name, long? Size);

    private sealed class BindingContext
    {
        public Dictionary<string, List<BindingSite>> SitesByRoot { get; } = new(StringComparer.Ordinal);

        /// <summary>ルートシグネチャを決められなかった関数が渡している番号（候補のルートシグネチャごと）。「渡していない」と言わないため。</summary>
        public Dictionary<string, HashSet<long>> MaybePassed { get; } = new(StringComparer.Ordinal);

        /// <summary>リソースのキー → Map で書いている型。</summary>
        public Dictionary<string, MapFact> Maps { get; init; } = new(StringComparer.Ordinal);

        /// <summary>アドレスを返す関数の USR → リソースのキー。</summary>
        public Dictionary<string, AddressGetterFact> Getters { get; init; } = new(StringComparer.Ordinal);

        public Func<HlslBinding, BufferType?> TypeOf { get; init; } = _ => null;
    }

    private sealed record ShaderUser(string Stage, HlslBinding Binding);

    // ---- 準備 ----

    private static BindingContext BuildBindings(
        IReadOnlyList<PipelineFacts> all, IReadOnlyDictionary<string, RootSignatureFact> roots, CallData calls, List<HlslFile> files)
    {
        var context = new BindingContext
        {
            Maps = all.SelectMany(f => f.Maps).GroupBy(m => m.ResourceKey, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal),
            Getters = all.SelectMany(f => f.Getters).GroupBy(g => g.FunctionUsr, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal),
            TypeOf = BufferTypes(files),
        };

        if (roots.Count == 0)
        {
            return context;
        }

        var uses = all.SelectMany(f => f.RootUses).Where(u => roots.ContainsKey(u.RootKey)).ToLookup(u => u.FunctionUsr, StringComparer.Ordinal);
        var callers = calls.Calls.ToLookup(c => c.Usr, c => c.ContainerUsr!, StringComparer.Ordinal);
        var callees = calls.Calls.ToLookup(c => c.ContainerUsr!, c => c.Usr, StringComparer.Ordinal);

        var sites = all.SelectMany(f => f.Bindings)
            .GroupBy(b => $"{b.Location?.FilePath}|{b.Location?.Line}|{b.Location?.Column}|{b.Index}", StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .GroupBy(b => b.FunctionUsr.Length > 0 ? b.FunctionUsr : b.Function, StringComparer.Ordinal);
        foreach (var site in sites)
        {
            var list = site.OrderBy(b => b.Location?.Line).ThenBy(b => b.Index).ToList();
            var (candidates, basis) = FindRoots(site.Key, uses, callers, callees);
            var pool = candidates.Count > 0 ? candidates : roots.Keys.ToList();
            var scored = pool.Select(k => (Key: k, Score: Fit(roots[k], list))).OrderByDescending(s => s.Score).ToList();
            var perfect = list.Count * 3;
            string? chosenKey = null;
            string chosenBasis;
            if (scored.Count > 0 && scored[0].Score == perfect && (scored.Count == 1 || scored[1].Score < perfect))
            {
                chosenKey = scored[0].Key;
                chosenBasis = candidates.Count == 1 ? basis : "";
            }
            else if (roots.Keys.Where(k => Fit(roots[k], list) == perfect).Take(2).ToList() is { Count: 1 } only)
            {
                // たどった先のルートシグネチャとは合わないが、番号と種類がすべて合うものが 1 つだけある
                // （GameScene::Draw のように、パーティクルを描いてからスプライト用に切り替える関数など）。
                chosenKey = only[0];
                chosenBasis = "";
            }
            else if (scored.Count > 0 && scored[0].Score > 0 && (scored.Count == 1 || scored[1].Score < scored[0].Score))
            {
                chosenKey = scored[0].Key;
                chosenBasis = candidates.Count == 1 ? basis : "";
            }
            else
            {
                // 決められない。いちばん合う候補のどれかには渡しているかもしれない。
                foreach (var (key, score) in scored.Where(s => scored.Count > 0 && s.Score == scored[0].Score && s.Score > 0))
                {
                    if (!context.MaybePassed.TryGetValue(key, out var maybe))
                    {
                        context.MaybePassed[key] = maybe = new HashSet<long>();
                    }

                    maybe.UnionWith(list.Select(b => b.Index));
                }

                continue;
            }

            var chosen = roots[chosenKey];
            var sure = candidates.Count == 1 && candidates[0] == chosenKey;
            var site2 = new BindingSite
            {
                Function = list[0].Function,
                Calls = list,
                RootKey = chosenKey,
                IsGuess = !sure,
                Basis = sure
                    ? chosenBasis
                    : candidates.Count == 0
                        ? F($"ルートシグネチャは、SetGraphicsRootSignature をたどれなかったので、番号と種類がいちばん合う {RootName(chosen)}（{chosen.Function}）だと推測しました")
                        : F($"ルートシグネチャは、{basis}。番号と種類がいちばん合う {RootName(chosen)}（{chosen.Function}）だと推測しました"),
            };

            if (!context.SitesByRoot.TryGetValue(site2.RootKey, out var bucket))
            {
                context.SitesByRoot[site2.RootKey] = bucket = new List<BindingSite>();
            }

            bucket.Add(site2);
        }

        return context;
    }

    /// <summary>関数で効いているルートシグネチャの候補。同じ関数 → 呼び出し元と、そこから呼んでいる関数（2 段まで）。</summary>
    private static (List<string> Roots, string Basis) FindRoots(
        string function, ILookup<string, RootUseFact> uses, ILookup<string, string> callers, ILookup<string, string> callees)
    {
        var own = uses[function].ToList();
        if (own.Count > 0)
        {
            return (own.Select(u => u.RootKey).Distinct().ToList(), L("同じ関数で SetGraphicsRootSignature しています"));
        }

        var visited = new HashSet<string>(StringComparer.Ordinal) { function };
        var level = new List<string> { function };
        for (var depth = 1; depth <= MaxCallerDepth && level.Count > 0; depth++)
        {
            var next = level.SelectMany(f => callers[f]).Where(visited.Add).ToList();
            var found = new List<RootUseFact>();
            foreach (var caller in next)
            {
                found.AddRange(uses[caller]);
                foreach (var first in callees[caller].Distinct())
                {
                    found.AddRange(uses[first]);
                    foreach (var second in callees[first].Distinct())
                    {
                        found.AddRange(uses[second]);
                    }
                }
            }

            if (found.Count > 0)
            {
                var keys = found.Select(u => u.RootKey).Distinct().ToList();
                return (keys, keys.Count == 1
                    ? F($"呼び出し元の流れで {found[0].Function} が SetGraphicsRootSignature しています")
                    : F($"呼び出し元の流れで {keys.Count} つのルートシグネチャを設定しています（{string.Join(L("・"), found.Select(u => u.Function).Distinct())}）"));
            }

            level = next;
        }

        return (new List<string>(), "");
    }

    /// <summary>ルートシグネチャと、渡しているものの合い具合（番号があって種類が同じなら +3、番号が無ければ -3）。</summary>
    private static int Fit(RootSignatureFact root, List<RootBindingFact> calls)
    {
        var score = 0;
        foreach (var call in calls)
        {
            if (call.Index < 0 || call.Index >= root.Parameters.Count)
            {
                score -= 3;
            }
            else if (root.Parameters[(int)call.Index].Type == PipelineExtractor.BindingMethods[call.Method])
            {
                score += 3;
            }
        }

        return score;
    }

    /// <summary>シェーダーの定数バッファの型の名前と大きさ（cbuffer なら名前、ConstantBuffer&lt;T&gt; なら T）。</summary>
    private static Func<HlslBinding, BufferType?> BufferTypes(List<HlslFile> files)
    {
        var structs = files.SelectMany(f => f.Structs).GroupBy(s => s.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var constants = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            foreach (var (name, value) in file.Constants)
            {
                constants.TryAdd(name, value);
            }
        }

        HlslStruct? FindStruct(string name, string usedIn) =>
            structs.TryGetValue(name, out var list)
                ? list.FirstOrDefault(s => string.Equals(s.FilePath, usedIn, StringComparison.OrdinalIgnoreCase)) ?? list[0]
                : null;

        var buffers = files.SelectMany(f => f.Buffers)
            .GroupBy(b => $"{b.FilePath}|{b.Name}", StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var cache = new Dictionary<HlslBinding, BufferType?>();
        return binding =>
        {
            if (cache.TryGetValue(binding, out var known))
            {
                return known;
            }

            BufferType? result = null;
            if (buffers.TryGetValue($"{binding.FilePath}|{binding.Name}", out var buffer))
            {
                var members = buffer.Members ?? FindStruct(buffer.TypeName, buffer.FilePath)?.Members;
                long? size = null;
                if (members is not null)
                {
                    var layout = HlslLayout.Compute(members, false, buffer.RowMajorDefault, buffer.FilePath, FindStruct, constants);
                    size = layout.Problem is null ? layout.Size : null;
                }

                result = new BufferType(buffer.TypeName, size);
            }

            cache[binding] = result;
            return result;
        };
    }

    // ---- 突き合わせ ----

    private static void CheckBindings(PsoFact pso, RootSignatureFact? root, Dictionary<string, ShaderProgram> programs, BindingContext context, List<PipelineRow> rows)
    {
        if (root is null || pso.RootSignatureKey is not { } rootKey || !context.SitesByRoot.TryGetValue(rootKey, out var sites))
        {
            return;
        }

        var passed = new HashSet<long>(context.MaybePassed.GetValueOrDefault(rootKey) ?? new HashSet<long>());
        foreach (var site in sites)
        {
            foreach (var call in site.Calls)
            {
                passed.Add(call.Index);
                rows.Add(CheckBinding(site, call, root, programs, context));
            }
        }

        // シェーダーが使うのに、どの描画の関数でも渡していない番号。
        foreach (var parameter in root.Parameters.Where(p => !passed.Contains(p.Index)))
        {
            var users = ShaderUsers(parameter, programs);
            if (users.Count == 0)
            {
                continue;
            }

            rows.Add(Row(BindingSection, PipelineRowState.Note, $"[{parameter.Index}] {ParameterKind(parameter.Type)}", UsersText(users),
                F($"描画の関数で、この番号に値を渡している所が見つかりません。渡し忘れていると、前の描画の値か、でたらめな値を読みます（自作の関数を通して番号を渡しているなら、見つけられないだけです）。"),
                parameter.Location, At(users[0].Binding)));
        }
    }

    private static PipelineRow CheckBinding(BindingSite site, RootBindingFact call, RootSignatureFact root, Dictionary<string, ShaderProgram> programs, BindingContext context)
    {
        var index = call.Index;
        var cpp = $"{site.Function}: [{index}] ← {call.TargetText}";
        var guess = site.IsGuess ? Paren(site.Basis) : "";
        if (index < 0 || index >= root.Parameters.Count)
        {
            return Row(BindingSection, PipelineRowState.Error, cpp, "",
                F($"ルートシグネチャ {RootName(root)} のパラメータは {root.Parameters.Count} 個（[0]〜[{root.Parameters.Count - 1}]）なので、[{index}] はありません。描画のときにエラーになります。{guess}"),
                call.Location, null);
        }

        var parameter = root.Parameters[(int)index];
        var users = ShaderUsers(parameter, programs);
        var shader = users.Count == 0 ? L("（このパイプラインのシェーダーは使っていません）") : UsersText(users);
        var shaderAt = users.Count == 0 ? parameter.Location : At(users[0].Binding);
        var expected = PipelineExtractor.BindingMethods[call.Method];
        if (parameter.Type != expected)
        {
            var others = root.Parameters.Where(p => p.Type == expected).Select(p => $"[{p.Index}]").ToList();
            return Row(BindingSection, PipelineRowState.Error, cpp, shader,
                F($"[{index}] は {ParameterKind(parameter.Type)} ですが、{call.Method} で {ParameterKind(expected)} として渡しています。種類が違うので、描画のときにエラーになります。{((others.Count > 0 ? F($"{ParameterKind(expected)} を受けるのは {string.Join(L("・"), others)} です。番号を取り違えていませんか。") : ""))}{guess}"),
                call.Location, shaderAt);
        }

        BufferType? cppType = null;
        if (expected == 1)
        {
            if (call.Count is { } count && parameter.Num32BitValues is { } capacity && count > capacity)
            {
                return Row(BindingSection, PipelineRowState.Error, cpp, shader,
                    F($"[{index}] の Num32BitValues は {capacity} なのに、{count} 個（{count * 4} バイト）書いています。描画のときにエラーになります。{guess}"),
                    call.Location, shaderAt);
            }

            if (call.TypeName is { } name)
            {
                cppType = new BufferType(name, call.Size ?? call.Count * 4);
            }
        }
        else if (expected == 2)
        {
            cppType = call.TypeName is { } direct ? new BufferType(direct, call.Size) : MappedType(call.TargetKey, context);
        }

        if (expected is not (1 or 2))
        {
            return Row(BindingSection, PipelineRowState.Match, cpp, shader, L("種類が合っています"), call.Location, shaderAt);
        }

        var constant = users.FirstOrDefault(u => u.Binding.Class == 'b');
        var shaderType = constant is null ? null : context.TypeOf(constant.Binding);
        if (cppType is null || constant is null || shaderType is null)
        {
            var reason = cppType is null ? L("渡しているバッファに何を書いているかは分かりませんでした")
                : constant is null ? L("このパイプラインのシェーダーは、この番号を使っていません")
                : L("シェーダー側の型を読めませんでした");
            return Row(BindingSection, PipelineRowState.Match, cpp, shader, F($"種類が合っています（{reason}）"), call.Location, shaderAt);
        }

        cpp += Paren(cppType.Name + SizeText(cppType.Size));
        var shaderName = $"{shaderType.Name}{SizeText(shaderType.Size)}";
        if (SameTypeName(cppType.Name, shaderType.Name))
        {
            return cppType.Size is { } a && shaderType.Size is { } b && a < b
                ? Row(BindingSection, PipelineRowState.Note, cpp, shader,
                    F($"型の名前は同じ {shaderType.Name} ですが、C++ は {a} バイト、シェーダーは {b} バイトです。後ろのメンバは、書いていない値を読みます（並びは「GPU」タブで確かめられます）。{guess}"),
                    call.Location, shaderAt)
                : Row(BindingSection, PipelineRowState.Match, cpp, shader,
                    F($"{cppType.Name} {(expected == 1 ? L("を直接") : L("を書いたバッファを"))}渡していて、シェーダーも {shaderName} で受けています"), call.Location, shaderAt);
        }

        // 同じルートシグネチャの別の番号で、この型を受けているか（番号の取り違え）。
        var swapped = root.Parameters
            .Where(p => p.Index != parameter.Index && p.Type is 1 or 2)
            .Where(p => ShaderUsers(p, programs).FirstOrDefault(u => u.Binding.Class == 'b') is { } other
                && context.TypeOf(other.Binding) is { } otherType && SameTypeName(otherType.Name, cppType.Name))
            .Select(p => p.Index)
            .ToList();
        if (swapped.Count > 0)
        {
            return Row(BindingSection, PipelineRowState.Error, cpp, shader,
                F($"[{index}] でシェーダーが受けるのは {shaderName}（{constant.Stage}: {constant.Binding.Name}）ですが、{cppType.Name} {(expected == 1 ? L("を直接") : L("を書いたバッファを"))}渡しています。{cppType.Name} を受けるのは [{swapped[0]}] です。番号を取り違えていませんか（エラーにはならず、変な値で描かれます）。{guess}"),
                call.Location, shaderAt);
        }

        if (cppType.Size is not { } cppSize || shaderType.Size is not { } shaderSize || HlslLayout.AlignUp(cppSize, 16) == HlslLayout.AlignUp(shaderSize, 16))
        {
            return Row(BindingSection, PipelineRowState.Match, cpp, shader,
                F($"C++ は {cppType.Name}、シェーダーは {shaderType.Name} で名前は違いますが、大きさは同じです"), call.Location, shaderAt);
        }

        return cppSize < shaderSize
            ? Row(BindingSection, PipelineRowState.Error, cpp, shader,
                F($"C++ の {cppType.Name}（{cppSize} バイト）は、シェーダーが受ける {shaderType.Name}（{shaderSize} バイト）より小さいので、後ろは書いていない値を読みます。渡すバッファを取り違えていないか確かめてください。{guess}"),
                call.Location, shaderAt)
            : Row(BindingSection, PipelineRowState.Note, cpp, shader,
                F($"C++ の {cppType.Name}（{cppSize} バイト）と、シェーダーが受ける {shaderType.Name}（{shaderSize} バイト）は大きさが違います。渡すバッファを取り違えていないか確かめてください。{guess}"),
                call.Location, shaderAt);
    }

    /// <summary>
    /// 渡しているリソースに Map で書いている型。アドレスを返す関数（Camera::GetGpuAddress → ConstantBuffer&lt;CameraData&gt;::GetGpuAddress）は 6 段までたどる。
    /// </summary>
    private static BufferType? MappedType(string? target, BindingContext context)
    {
        for (var depth = 0; depth < 6 && target is not null; depth++)
        {
            if (!target.StartsWith("call:", StringComparison.Ordinal))
            {
                return context.Maps.TryGetValue(target, out var map) ? new BufferType(map.TypeName, map.Size) : null;
            }

            if (!context.Getters.TryGetValue(target.Substring(5), out var getter))
            {
                return null;
            }

            if (getter.TypeName is { } name)
            {
                return new BufferType(name, getter.Size);
            }

            target = getter.ResourceKey;
        }

        return null;
    }

    /// <summary>このルートパラメータを使っているシェーダーのリソース（見える段だけ）。</summary>
    private static List<ShaderUser> ShaderUsers(RootParameterFact parameter, Dictionary<string, ShaderProgram> programs)
    {
        var users = new List<ShaderUser>();
        foreach (var (stage, program) in programs)
        {
            if (!Visible(parameter.Visibility, stage))
            {
                continue;
            }

            foreach (var binding in program.UsedBindings)
            {
                if (binding.Index is not { } register)
                {
                    continue;
                }

                var hit = parameter.Type switch
                {
                    0 => parameter.Ranges.Any(r => RangeClass(r.Type) == binding.Class && (r.Space ?? 0) == binding.Space && r.Base is { } start
                        && register >= start && (r.Count is not { } n || n < 0 || register < start + n)),
                    1 or 2 => binding.Class == 'b' && parameter.Register == register && (parameter.Space ?? 0) == binding.Space,
                    3 => binding.Class == 't' && parameter.Register == register && (parameter.Space ?? 0) == binding.Space,
                    4 => binding.Class == 'u' && parameter.Register == register && (parameter.Space ?? 0) == binding.Space,
                    _ => false,
                };
                if (hit)
                {
                    users.Add(new ShaderUser(stage, binding));
                }
            }
        }

        return users;
    }

    private static string UsersText(List<ShaderUser> users) =>
        string.Join(L("、"), users.Select(u => $"{u.Stage}: {u.Binding.Kind} {u.Binding.Name} : {u.Binding.RegisterText}").Distinct());

    private static string ParameterKind(long? type) => type switch
    {
        0 => L("ディスクリプタテーブル"),
        1 => L("ルート定数"),
        2 => "CBV",
        3 => "SRV",
        4 => "UAV",
        _ => L("（読めない種類）"),
    };

    /// <summary>ルートシグネチャの変数名。読めなかったときは USR（c:@S@Object3dCommon@FI@rootSignature_）から Object3dCommon::rootSignature_ を作る。</summary>
    private static string RootName(RootSignatureFact root)
    {
        if (!root.Name.StartsWith("c:", StringComparison.Ordinal))
        {
            return root.Name;
        }

        var parts = root.Name.Split('@');
        var owner = Array.FindLastIndex(parts, p => p is "S" or "C");
        var name = parts[^1];
        return owner >= 0 && owner + 1 < parts.Length - 1 ? $"{parts[owner + 1]}::{name}" : name;
    }

    private static string SizeText(long? size) => size is { } value ? F($"、{value} バイト") : "";

    // 定数バッファの型の名前によく付く飾り（ConstBufferDataCamera ↔ CameraData）。長いものから外す。
    private static readonly string[] NameDecorations =
    {
        "constantbufferdata", "constbufferdata", "constantbuffer", "constbuffer", "cbufferdata", "cbuffer", "forgpu", "gpudata", "data", "constants", "params",
    };

    /// <summary>
    /// Material ↔ Material・MaterialData・gMaterial のように、片方がもう片方を含めば同じとみなす（大文字小文字と _ は無視）。
    /// ConstBufferData・Data などの飾りを外して同じになるものも同じとみなす。
    /// </summary>
    private static bool SameTypeName(string a, string b)
    {
        static string Bare(string normalized)
        {
            foreach (var decoration in NameDecorations)
            {
                normalized = normalized.Replace(decoration, "", StringComparison.Ordinal);
            }

            if (normalized.StartsWith("cb", StringComparison.Ordinal) && normalized.Length > 4)
            {
                normalized = normalized.Substring(2);
            }

            return normalized;
        }

        static string Normalize(string name)
        {
            var separator = name.LastIndexOf("::", StringComparison.Ordinal);
            var bare = separator >= 0 ? name.Substring(separator + 2) : name;
            return new string(bare.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        }

        var x = Normalize(a);
        var y = Normalize(b);
        if (x.Length == 0 || y.Length == 0)
        {
            return false;
        }

        if (x == y || x.Length >= 4 && y.Contains(x, StringComparison.Ordinal) || y.Length >= 4 && x.Contains(y, StringComparison.Ordinal))
        {
            return true;
        }

        var bareX = Bare(x);
        return bareX.Length >= 3 && bareX == Bare(y);
    }
}
