using System.Text.RegularExpressions;
using Mitori.Protocol.Smells;

namespace Mitori.Analyzer.Smells;

internal static partial class PitfallChecker
{
    private static readonly HashSet<string> CopyNames = new(StringComparer.Ordinal) { "memcpy", "memcpy_s", "memmove", "memmove_s", "memset" };

    // ---- C10: memcpy・memset の大きさ ----

    private static void CheckMemoryCopies(Input input, List<SmellFinding> findings)
    {
        foreach (var call in input.Calls.Where(c => CopyNames.Contains(c.Name)))
        {
            var sizeIndex = call.Name is "memcpy_s" or "memmove_s" ? 3 : 2;
            if (call.Args.Count <= sizeIndex)
            {
                continue;
            }

            var size = call.Args[sizeIndex];
            if (Extra(call, "sizeofptr") is { } pointer)
            {
                findings.Add(Finding(
                    SmellLevel.Problem,
                    SmellCategories.Memory,
                    $"{call.Name} の大きさが sizeof({pointer})（ポインタの大きさ = 8 バイト）になっている{Where(call)}",
                    $"{pointer} はポインタなので、sizeof はポインタそのものの大きさ（64 ビットでは 8）になり、指している先の大きさにはならない。"
                    + "8 バイトしか写らないので、残りは前の値・0 のままで、エラーは出ない。"
                    + $"sizeof(*{pointer})（1 つ分）か、sizeof(型) × 個数 にする。配列を引数で受けた所でも同じことが起きる。",
                    call,
                    $"sizeof-ptr|{FileOf(call)}|{call.FunctionName}|{pointer}",
                    new[] { ("呼んだ所", (PitEvent)call) }));
                continue;
            }

            var element = ElementSize(call, "dst") ?? ElementSize(call, "src");
            var compact = Spaces.Replace(size, "");
            if (element is > 1 && !compact.Contains("sizeof", StringComparison.Ordinal)
                && Regex.IsMatch(compact, @"(\.size\(\)|\.length\(\)|(?i:count|num)\w*)$|^(\w+\.)?(size|length)\(\)$"))
            {
                findings.Add(Finding(
                    SmellLevel.Problem,
                    SmellCategories.Memory,
                    $"{call.Name} に要素の数（{size}）をバイト数として渡している{Where(call)}",
                    $"{call.Name} の大きさはバイト数。1 つ {element} バイトの要素を {size} 個写すなら {size} × sizeof(要素) バイト要る。"
                    + $"このままだと 1/{element} しか写らず、残りの頂点・値が 0 や前のままになる（エラーは出ない）。",
                    call,
                    $"count-bytes|{FileOf(call)}|{call.FunctionName}|{compact}",
                    new[] { ("呼んだ所", (PitEvent)call) }));
            }

            if (Extra(call, "nonpod") is { } type)
            {
                findings.Add(Finding(
                    SmellLevel.Warning,
                    SmellCategories.Memory,
                    $"{call.Name} で {type} を丸ごと書き換えている{Where(call)}",
                    $"{type} は std::string・std::vector・仮想関数などを持つ型（コンストラクタで中を作る型）。{call.Name} でバイトを直接書くと、"
                    + "中のポインタや仮想関数の表が壊れ、あとで落ちる・メモリリークする。= {} で初期化するか、1 つずつ代入する。",
                    call,
                    $"nonpod|{FileOf(call)}|{call.FunctionName}|{type}",
                    new[] { ("呼んだ所", (PitEvent)call) }));
            }
        }
    }

    private static int? ElementSize(PitCall call, string key)
    {
        var value = Extra(call, key);
        if (value is null)
        {
            return null;
        }

        var colon = value.LastIndexOf(':');
        return colon > 0 && int.TryParse(value[(colon + 1)..], out var size) ? size : null;
    }

    // ---- Map した先からのはみ出し ----

    private static void CheckMappedOverflow(Input input, List<SmellFinding> findings)
    {
        // リソースの大きさ（バイト）。CreateBufferResource(device, sizeof(X) * 3) のような呼び出しの結果を代入した変数と、
        // desc.Width = … の後に CreateCommittedResource(…, IID_PPV_ARGS(&resource)) した変数。
        var sizes = new Dictionary<(string File, string Name), (long Bytes, PitEvent At)>();
        var callsByLine = input.Calls.Where(c => c.Location is not null)
            .GroupBy(c => (c.Location!.FilePath, c.Location.Line))
            .ToDictionary(g => g.Key, g => g.ToList());
        foreach (var assign in input.Assigns.Where(a => a.Op == "=" && a.Location is not null))
        {
            if (!callsByLine.TryGetValue((assign.Location!.FilePath, assign.Location.Line), out var calls))
            {
                continue;
            }

            foreach (var call in calls.Where(c => Regex.IsMatch(c.Name, "(?i)(buffer|resource)") && c.Name != "CreateCommittedResource"))
            {
                if (call.Values.LastOrDefault(v => Int(v) is > 0) is { } bytes)
                {
                    sizes[(FileOf(assign), LastName(assign.Lhs))] = (Int(bytes)!.Value, call);
                }
            }
        }

        foreach (var var in input.Vars.Where(v => v.Init.Length > 0 && v.Location is not null))
        {
            if (callsByLine.TryGetValue((var.Location!.FilePath, var.Location.Line), out var calls)
                && calls.FirstOrDefault(c => Regex.IsMatch(c.Name, "(?i)(buffer|resource)")) is { } call
                && call.Values.LastOrDefault(v => Int(v) is > 0) is { } bytes)
            {
                sizes[(FileOf(var), var.Name.TrimEnd('_'))] = (Int(bytes)!.Value, call);
            }
        }

        foreach (var events in input.ByFunction.Values)
        {
            long? width = null;
            foreach (var e in events)
            {
                if (e is PitAssign a && Spaces.Replace(a.Lhs, "").EndsWith(".Width", StringComparison.Ordinal) && a.RootType.Contains("RESOURCE_DESC", StringComparison.Ordinal))
                {
                    width = Int(a.Value);
                }
                else if (e is PitCall { Name: "CreateCommittedResource" } create && width is > 0 && create.Args.Count > 0
                    && Regex.Match(Spaces.Replace(create.Args[^1], ""), @"&(?:this->)?(\w+)\)*$") is { Success: true } m)
                {
                    sizes[(FileOf(create), m.Groups[1].Value.TrimEnd('_'))] = (width.Value, create);
                }
            }
        }

        // Map した先のポインタ → (リソースの大きさ, 1 つ分の大きさ)。
        var mapped = new Dictionary<(string File, string Name), (long Bytes, long Element, PitCall Map, PitEvent Size)>();
        foreach (var map in input.Calls.Where(c => c.Name == "Map" && Extra(c, "target") is not null))
        {
            var target = Extra(map, "target")!;
            var element = long.TryParse(Extra(map, "size"), out var s) ? s : 0;
            if (element > 0 && sizes.TryGetValue((FileOf(map), LastName(map.Receiver)), out var size))
            {
                mapped[(FileOf(map), target.TrimEnd('_'))] = (size.Bytes, element, map, size.At);
            }
        }

        if (mapped.Count == 0)
        {
            return;
        }

        foreach (var assign in input.Assigns.Where(a => a.Op == "=" || a.Op == "+="))
        {
            var m = Regex.Match(Spaces.Replace(assign.Lhs, ""), @"^(?:this->)?(\w+)\[(\d+)\]");
            if (!m.Success || !mapped.TryGetValue((FileOf(assign), m.Groups[1].Value.TrimEnd('_')), out var buffer))
            {
                continue;
            }

            var index = long.Parse(m.Groups[2].Value);
            var count = buffer.Bytes / buffer.Element;
            if (index < count)
            {
                continue;
            }

            findings.Add(Finding(
                SmellLevel.Problem,
                SmellCategories.Memory,
                $"{m.Groups[1].Value}[{index}] に書いているが、バッファは {count} 個分（{buffer.Bytes} バイト）しかない{Where(assign)}",
                $"Map した先は、リソースを作ったときの大きさまでしか無い。はみ出して書くと、ほかのリソースや GPU のメモリを壊すか、書いても無視される。"
                + "頂点を増やしたのにバッファの大きさを直し忘れた、がよくある原因。リソースを作る所の大きさ（sizeof(型) × 個数）を増やす。",
                assign,
                $"map-overflow|{FileOf(assign)}|{m.Groups[1].Value}|{index}",
                new[] { ("書いた所", (PitEvent)assign), ("大きさを決めた所", buffer.Size), ("Map", buffer.Map) }));
        }

        foreach (var copy in input.Calls.Where(c => c.Name is "memcpy" or "memmove" && c.Args.Count >= 3 && Int(c.Values[2]) is > 0))
        {
            if (!mapped.TryGetValue((FileOf(copy), LastName(copy.Args[0])), out var buffer))
            {
                continue;
            }

            var bytes = Int(copy.Values[2])!.Value;
            if (bytes <= buffer.Bytes || copy.Args[0].Contains('+', StringComparison.Ordinal))
            {
                continue;
            }

            findings.Add(Finding(
                SmellLevel.Problem,
                SmellCategories.Memory,
                $"Map した {copy.Args[0]} に {bytes} バイト写しているが、バッファは {buffer.Bytes} バイトしかない{Where(copy)}",
                "Map した先は、リソースを作ったときの大きさまでしか無い。はみ出した分はほかのメモリを壊す。リソースを作る所の大きさを合わせる。",
                copy,
                $"map-copy|{FileOf(copy)}|{copy.FunctionName}|{copy.Args[0]}",
                new[] { ("写す所", (PitEvent)copy), ("大きさを決めた所", buffer.Size), ("Map", buffer.Map) }));
        }
    }
}
