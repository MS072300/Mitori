using System.Text.RegularExpressions;
using Mitori.Analyzer.Performance;
using Mitori.Protocol.Smells;

namespace Mitori.Analyzer.Smells;

internal static partial class PitfallChecker
{
    // D3D12_RESOURCE_STATES の値。
    private const long StatePresent = 0;
    private const long StateRenderTarget = 0x4;
    private const long StatePixelShaderResource = 0x80;
    private const long StateAllShaderResource = 0xC0;
    private const long StateGenericRead = 0xAC3;

    // D3D12_COMPARISON_FUNC の値。
    private const long FuncLess = 2;
    private const long FuncLessEqual = 4;
    private const long FuncGreater = 5;
    private const long FuncGreaterEqual = 7;

    /// <summary>Map した先の変数の名前（ID3D12Resource::Map と、名前に Map を含む自作の関数に &amp;変数 を渡している所）。</summary>
    private static HashSet<string> MapTargets(Input input)
    {
        var targets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var call in input.Calls)
        {
            if (call.Name == "Map" && Extra(call, "target") is { } target)
            {
                targets.Add(target);
            }
            else if (call.User && call.Name.Contains("Map", StringComparison.Ordinal))
            {
                foreach (var arg in call.Args)
                {
                    if (Regex.Match(arg, @"&\s*(\w+)\s*\)*$") is { Success: true } m)
                    {
                        targets.Add(m.Groups[1].Value);
                    }
                }
            }
        }

        return targets;
    }

    private static string? Extra(PitCall call, string key)
    {
        foreach (var part in call.Extra.Split(';'))
        {
            if (part.StartsWith(key + "=", StringComparison.Ordinal))
            {
                return part[(key.Length + 1)..];
            }
        }

        return null;
    }

    // ---- A1: 同じ定数バッファを、1 フレームの中でオブジェクトごとに書き換えている ----

    private static void CheckSharedConstantBuffer(Input input, List<SmellFinding> findings)
    {
        var targets = MapTargets(input);
        if (targets.Count == 0)
        {
            return;
        }

        foreach (var events in input.ByFunction.Values)
        {
            foreach (var loop in events.Where(e => e.Loop is not null).GroupBy(e => e.Loop!))
            {
                var writes = loop.OfType<PitAssign>()
                    .Where(a => a.Op != "return" && WrittenPointer(a.Lhs) is { } p && targets.Contains(p))
                    .ToList();
                if (writes.Count == 0)
                {
                    continue;
                }

                var draws = loop.OfType<PitCall>()
                    .Where(c => c.Name.StartsWith("Draw", StringComparison.Ordinal) && (IsCommandList(c) || c.User))
                    .ToList();
                if (draws.Count == 0)
                {
                    continue;
                }

                var first = writes[0];
                var pointer = WrittenPointer(first.Lhs)!;
                var api = draws.Any(IsCommandList);
                findings.Add(Finding(
                    api ? SmellLevel.Problem : SmellLevel.Warning,
                    SmellCategories.Draw,
                    $"ループの中で、同じ定数バッファ（{pointer}）を書き換えながら描いている{Where(first)}",
                    $"{pointer} が指す先は 1 つしかない。コマンドリストは「描け」という予約を積むだけで、GPU が実際に描くのは ExecuteCommandLists の後。"
                    + "そのときには、ループの最後に書いた値しか残っていないので、全部のオブジェクトが同じ位置・同じ色で（重なって）描かれる。"
                    + "オブジェクトごとに定数バッファを作る（Object3d のように 1 体ずつリソースを持つ）か、1 つの大きなバッファの別の場所に書いて、"
                    + "SetGraphicsRootConstantBufferView に渡すアドレスをずらす。",
                    first,
                    $"cb|{FileOf(first)}|{first.FunctionName}|{pointer}",
                    writes.Take(4).Select(w => ("書き換え", (PitEvent)w)).Concat(draws.Take(3).Select(d => ("描く", (PitEvent)d)))));
            }
        }
    }

    /// <summary>ポインタの先へ書き込む左辺なら、そのポインタの名前（"wvpData->WVP" → "wvpData"・"*colorData" → "colorData"）。添字付きは対象外。</summary>
    private static string? WrittenPointer(string lhs)
    {
        var s = Spaces.Replace(lhs, "").Replace("this->", "", StringComparison.Ordinal);
        if (Regex.Match(s, @"^\*\(?(\w+)\)?$") is { Success: true } star)
        {
            return star.Groups[1].Value;
        }

        return Regex.Match(s, @"^(\w+)->") is { Success: true } arrow ? arrow.Groups[1].Value : null;
    }

    // ---- A2: リソースバリアの状態の食い違い ----

    private sealed record Transition(string Resource, string Before, long? BeforeValue, string After, long? AfterValue, PitEvent At)
    {
        public bool SameState(string text, long? value, string otherText, long? otherValue) =>
            value is not null && otherValue is not null ? value == otherValue : Norm(text) == Norm(otherText);
    }

    private static List<Transition> Transitions(Input input)
    {
        var result = new List<Transition>();
        foreach (var events in input.ByFunction.Values)
        {
            // 構造体の変数ごとの、今の中身（barrier.Transition.pResource = … などの代入を順に覚える）。
            var current = new Dictionary<string, (string Res, string Before, long? BeforeValue, string After, long? AfterValue)>(StringComparer.Ordinal);
            foreach (var e in events)
            {
                if (e is PitAssign a && Regex.Match(Spaces.Replace(a.Lhs, ""), @"^(.+?)\.Transition\.(pResource|StateBefore|StateAfter)$") is { Success: true } m)
                {
                    var key = m.Groups[1].Value;
                    var item = current.GetValueOrDefault(key, ("", "", null, "", null));
                    switch (m.Groups[2].Value)
                    {
                        case "pResource": item.Res = a.Rhs; break;
                        case "StateBefore": item.Before = a.Rhs; item.BeforeValue = Int(a.Value); break;
                        default: item.After = a.Rhs; item.AfterValue = Int(a.Value); break;
                    }

                    current[key] = item;
                }
                else if (e is PitCall { Name: "swap" } swap && swap.Args.Count == 2 && swap.Args.All(x => x.Contains(".Transition.State", StringComparison.Ordinal)))
                {
                    var key = Spaces.Replace(swap.Args[0], "").Split(".Transition.")[0];
                    if (current.TryGetValue(key, out var item))
                    {
                        current[key] = (item.Res, item.After, item.AfterValue, item.Before, item.BeforeValue);
                    }
                }
                else if (e is PitCall { Name: "ResourceBarrier" } barrier && barrier.Args.Count >= 2)
                {
                    var name = Spaces.Replace(barrier.Args[1], "").TrimStart('&');
                    foreach (var (key, item) in current)
                    {
                        if ((key == name || key.StartsWith(name + "[", StringComparison.Ordinal)) && item.Res.Length > 0 && item.Before.Length > 0 && item.After.Length > 0)
                        {
                            result.Add(new Transition(Norm(item.Res), item.Before, item.BeforeValue, item.After, item.AfterValue, barrier));
                        }
                    }
                }
                else if (e is PitCall { Name: "Transition", Parent: "CD3DX12_RESOURCE_BARRIER" } helper && helper.Args.Count >= 3)
                {
                    result.Add(new Transition(Norm(helper.Args[0]), helper.Args[1], Int(helper.Values[1]), helper.Args[2], Int(helper.Values[2]), helper));
                }
            }
        }

        return result;
    }

    private static string StateName(string text) => Regex.Replace(Spaces.Replace(text, ""), @"^D3D12_RESOURCE_STATE_", "");

    private static void CheckBarriers(Input input, List<SmellFinding> findings)
    {
        var transitions = Transitions(input);
        if (transitions.Count == 0)
        {
            return;
        }

        // 1 つの関数の中で、前のバリアの StateAfter と次のバリアの StateBefore が違う。
        foreach (var group in transitions.GroupBy(t => (t.At.Function, t.Resource)))
        {
            var list = group.OrderBy(t => t.At.Order).ToList();
            for (var i = 1; i < list.Count; i++)
            {
                var previous = list[i - 1];
                var next = list[i];
                if (next.At.Conditional || previous.At.Conditional || next.SameState(next.Before, next.BeforeValue, previous.After, previous.AfterValue))
                {
                    continue;
                }

                findings.Add(Finding(
                    SmellLevel.Problem,
                    SmellCategories.Draw,
                    $"{group.Key.Resource} を {StateName(previous.After)} にしたのに、次のバリアは {StateName(next.Before)} から始めている{Where(next.At)}",
                    "バリアの StateBefore は「今の状態」を書く決まり。違う状態を書いても多くの場合エラーにならず、"
                    + "GPU が書き終わる前に読む・キャッシュが古いまま、などで絵が崩れたりちらついたりする（デバッグレイヤーを GPU ベースの検証まで有効にすると見つかる）。"
                    + $"StateBefore を {StateName(previous.After)} にする。",
                    next.At,
                    $"barrier-chain|{FileOf(next.At)}|{next.At.FunctionName}|{group.Key.Resource}|{StateName(next.Before)}",
                    new[] { ("前のバリア", previous.At), ("次のバリア", next.At) }));
            }
        }

        foreach (var group in transitions.GroupBy(t => Regex.Replace(t.Resource, @"\[[^\]]*\]", "[]"), StringComparer.Ordinal))
        {
            var list = group.ToList();
            var resource = group.Key;
            var swapChain = Regex.IsMatch(resource, "(?i)(swapchain|backbuffer)");

            bool AnyAfter(long value, string name) => list.Any(t => t.AfterValue == value || t.AfterValue is null && StateName(t.After) == name);
            bool AnyBefore(long value, string name) => list.Any(t => t.BeforeValue == value || t.BeforeValue is null && StateName(t.Before) == name);

            // スワップチェーンの絵は、Present の前に PRESENT に戻す。
            if (swapChain && !AnyAfter(StatePresent, "PRESENT") && !list.Any(t => StateName(t.After) == "COMMON"))
            {
                var at = list[^1].At;
                findings.Add(Finding(
                    SmellLevel.Problem,
                    SmellCategories.Draw,
                    $"画面の絵（{resource}）を PRESENT に戻すバリアが無い",
                    "Present する前に、描き込み用（RENDER_TARGET）から表示用（PRESENT）へ戻す決まり。戻さないと、描いた絵が画面に出ない・ちらつく・GPU によって動きが変わる。"
                    + "PostDraw などの Present の前に、StateBefore = RENDER_TARGET・StateAfter = PRESENT のバリアを積む。",
                    at,
                    $"barrier-present|{resource}",
                    list.Select(t => ("バリア", t.At))));
                continue;
            }

            // RENDER_TARGET にしたまま、どこでも戻していない（次のフレームの最初のバリアと合わなくなる）。
            if (AnyAfter(StateRenderTarget, "RENDER_TARGET") && !AnyBefore(StateRenderTarget, "RENDER_TARGET"))
            {
                var at = list.First(t => t.AfterValue == StateRenderTarget || StateName(t.After) == "RENDER_TARGET").At;
                findings.Add(Finding(
                    SmellLevel.Warning,
                    SmellCategories.Draw,
                    $"{resource} を RENDER_TARGET にしているが、元に戻すバリアがどこにも無い",
                    "毎フレーム「○○ → RENDER_TARGET」と変えているなら、フレームの終わりか読む前に「RENDER_TARGET → ○○」へ戻さないと、"
                    + "次のフレームの StateBefore が今の状態と合わなくなる。エラーにならないまま、絵が崩れる・前のフレームの絵が残ることがある。",
                    at,
                    $"barrier-rt|{resource}",
                    list.Select(t => ("バリア", t.At))));
            }

            // 描き込んだ絵をテクスチャとして読むのに、読む状態へ変えていない。
            if (!swapChain && AnyAfter(StateRenderTarget, "RENDER_TARGET"))
            {
                var name = LastName(resource);
                var srv = input.Calls.FirstOrDefault(c => c.Name == "CreateShaderResourceView" && c.Args.Count > 0 && LastName(c.Args[0]) == name);
                var readable = list.Any(t => t.AfterValue is StatePixelShaderResource or StateAllShaderResource or StateGenericRead
                    || t.AfterValue is long v && (v & StatePixelShaderResource) != 0
                    || StateName(t.After).Contains("SHADER_RESOURCE", StringComparison.Ordinal) || StateName(t.After) == "GENERIC_READ");
                if (srv is not null && !readable)
                {
                    findings.Add(Finding(
                        SmellLevel.Problem,
                        SmellCategories.Draw,
                        $"{resource} に描いた絵をテクスチャとして読むのに、PIXEL_SHADER_RESOURCE へ変えるバリアが無い",
                        "オフスクリーンに描いた絵をシェーダーで読むときは、描き終わった後に RENDER_TARGET → PIXEL_SHADER_RESOURCE のバリアが要る。"
                        + "無いと、描き終わる前のものや真っ黒な絵を読むことがある。",
                        srv,
                        $"barrier-srv|{resource}",
                        list.Select(t => ("バリア", t.At)).Append(("SRV を作った所", (PitEvent)srv))));
                }
            }
        }
    }

    // ---- A3: GPU が使っている間に、消す・書き換える ----

    private static void CheckGpuLifetime(Input input, List<SmellFinding> findings)
    {
        var executes = input.Calls.Where(c => c.Name == "ExecuteCommandLists").ToList();
        if (executes.Count > 0 && !input.Calls.Any(IsWait))
        {
            findings.Add(Finding(
                SmellLevel.Problem,
                SmellCategories.Draw,
                "GPU の処理が終わるのを待つ所（フェンスの待ち）が見つからない",
                "ExecuteCommandLists は GPU に頼むだけで、すぐ戻ってくる。待たずに次のフレームでコマンドアロケータを Reset したり、"
                + "定数バッファを書き換えたりすると、GPU がまだ使っているものを壊す。エラーにならず、ちらつく・たまに落ちる・GPU が止まる。"
                + "Signal の後に SetEventOnCompletion と WaitForSingleObject で待つ。",
                executes[0],
                "no-wait",
                executes.Select(c => ("実行", (PitEvent)c))));
        }

        foreach (var events in input.ByFunction.Values)
        {
            // 実行してから、待たずにアロケータを Reset している。
            PitCall? executed = null;
            foreach (var e in events)
            {
                if (e is not PitCall call)
                {
                    continue;
                }

                if (call.Name == "ExecuteCommandLists")
                {
                    executed = call;
                }
                else if (IsWait(call))
                {
                    executed = null;
                }
                else if (executed is not null && call.Name == "Reset" && call.Parent.StartsWith("ID3D12CommandAllocator", StringComparison.Ordinal))
                {
                    findings.Add(Finding(
                        SmellLevel.Problem,
                        SmellCategories.Draw,
                        $"ExecuteCommandLists の後、GPU を待たずにコマンドアロケータを Reset している{Where(call)}",
                        "アロケータには、GPU がこれから読むコマンドが入っている。GPU が読み終わる前に Reset すると、描いている途中のコマンドが消え、"
                        + "エラーなしに絵が欠ける・GPU が止まる（デバイスの削除）。Reset の前にフェンスで待つか、フレームごとにアロケータを分けて、そのフレームの分だけ待つ。",
                        call,
                        $"reset-before-wait|{FileOf(call)}|{call.FunctionName}",
                        new[] { ("実行", (PitEvent)executed), ("Reset", call) }));
                    executed = null;
                }
            }

            // UpdateSubresources の中間バッファを、GPU がコピーする前に解放する。
            foreach (var update in events.OfType<PitCall>().Where(c => c.Name == "UpdateSubresources" && c.Args.Count >= 3))
            {
                var name = LastName(update.Args[2]);
                var local = events.OfType<PitVar>().FirstOrDefault(v => v.IsLocal && v.Name.TrimEnd('_') == name);
                if (local is null)
                {
                    continue;
                }

                var later = events.Where(e => e.Order > update.Order).ToList();
                var waited = later.OfType<PitCall>().Any(IsWait);
                var kept = later.OfType<PitAssign>().Any(a => Regex.IsMatch(a.Rhs, $@"\b{Regex.Escape(local.Name)}\b"))
                    || later.OfType<PitCall>().Any(c => c.Name is "push_back" or "emplace_back" or "move" && c.Args.Any(x => x.Contains(local.Name, StringComparison.Ordinal)))
                    || later.OfType<PitAssign>().Any(a => a.Op == "return" && a.Rhs.Contains(local.Name, StringComparison.Ordinal));
                if (!waited && !kept && local.Type.Contains("ComPtr", StringComparison.Ordinal))
                {
                    findings.Add(Finding(
                        SmellLevel.Problem,
                        SmellCategories.Memory,
                        $"中間バッファ {local.Name} が、GPU がコピーする前に消える{Where(update)}",
                        "UpdateSubresources はコピーをコマンドリストに積むだけで、GPU が実際にコピーするのは ExecuteCommandLists の後。"
                        + $"{local.Name} はこの関数を出るときに ComPtr が Release するので、GPU は消えたメモリから読む。"
                        + "テクスチャが真っ黒・ゴミになる・たまに落ちる。中間バッファを return して実行が終わるまで持っておくか、この関数の中で実行して待つ。",
                        update,
                        $"intermediate|{FileOf(update)}|{update.FunctionName}|{local.Name}",
                        new[] { ("中間バッファ", (PitEvent)local), ("コピーを積む", update) }));
                }
            }
        }

        // 中間バッファを返す関数（UploadTexture など）の戻り値を、すぐ捨てている。
        var uploaders = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (usr, events) in input.ByFunction)
        {
            foreach (var update in events.OfType<PitCall>().Where(c => c.Name == "UpdateSubresources" && c.Args.Count >= 3))
            {
                var name = LastName(update.Args[2]);
                if (events.OfType<PitAssign>().Any(a => a.Op == "return" && LastName(a.Rhs) == name))
                {
                    uploaders.Add(usr);
                }
            }
        }

        foreach (var call in input.Calls.Where(c => c.User && uploaders.Contains(c.Callee)))
        {
            var at = call.Text.IndexOf(call.Name + "(", StringComparison.Ordinal);
            var before = at >= 0 ? call.Text[..at] : "=";
            if (before.Contains('=') || before.Contains("return", StringComparison.Ordinal) || before.Contains('(') || before.Contains(','))
            {
                continue;
            }

            findings.Add(Finding(
                SmellLevel.Problem,
                SmellCategories.Memory,
                $"{call.Name} が返す中間バッファを受け取らずに捨てている{Where(call)}",
                $"{call.Name} は、GPU がコピーし終わるまで持っておくべき中間バッファを返している。受け取らないとその場で解放され、"
                + "GPU は消えたメモリからコピーする（テクスチャが真っ黒・ゴミになる）。変数で受けて、ExecuteCommandLists の後に待ってから手放す。",
                call,
                $"intermediate-drop|{FileOf(call)}|{call.FunctionName}|{call.Name}",
                new[] { ("呼んだ所", (PitEvent)call) }));
        }
    }

    // ---- A4: デスクリプタの番号・大きさ・ヒープ ----

    private static void CheckDescriptors(Input input, List<SmellFinding> findings)
    {
        var hasIncrement = input.Calls.Any(c => c.Name == "GetDescriptorHandleIncrementSize");
        foreach (var assign in input.Assigns.Where(a => Spaces.Replace(a.Lhs, "").EndsWith(".ptr", StringComparison.Ordinal)))
        {
            var rhs = Spaces.Replace(assign.Rhs, "");
            var literal = assign.Op == "+=" && assign.Value is not null
                || assign.Op == "=" && Regex.IsMatch(rhs, @"\.ptr\+\d+$|\.ptr\+\(\d+\)$");
            if (!literal)
            {
                continue;
            }

            findings.Add(Finding(
                SmellLevel.Problem,
                SmellCategories.Draw,
                $"デスクリプタの位置を、決め打ちの数（{assign.Rhs}）でずらしている{Where(assign)}",
                "デスクリプタ 1 つ分の大きさは GPU やドライバーによって違う（32・64 バイトなど）。決め打ちの数でずらすと、ほかのパソコンでは"
                + "隣のデスクリプタの途中を指し、違うテクスチャが貼られる・真っ黒になる。device->GetDescriptorHandleIncrementSize(種類) × 番号 でずらす。"
                + (hasIncrement ? "" : "（プロジェクトの中に GetDescriptorHandleIncrementSize の呼び出しが 1 つも無い）"),
                assign,
                $"descriptor-literal|{FileOf(assign)}|{assign.FunctionName}|{Norm(assign.Lhs)}",
                new[] { ("ずらす所", (PitEvent)assign) }));
        }

        var tables = input.Calls.Where(c => c.Name is "SetGraphicsRootDescriptorTable" or "SetComputeRootDescriptorTable" && IsCommandList(c)).ToList();
        var heaps = input.Calls.Where(c => c.Name == "SetDescriptorHeaps" && IsCommandList(c)).ToList();
        if (tables.Count > 0 && heaps.Count == 0)
        {
            findings.Add(Finding(
                SmellLevel.Problem,
                SmellCategories.Draw,
                "SetGraphicsRootDescriptorTable を使っているのに、SetDescriptorHeaps がどこにも無い",
                "テクスチャを読むデスクリプタテーブルは、コマンドリストに SetDescriptorHeaps でヒープを渡しておかないと、どのヒープの番号か分からない。"
                + "描画の前（ルートシグネチャを渡す所の近く）に commandList->SetDescriptorHeaps(1, &srvHeap) を呼ぶ。",
                tables[0],
                "no-descriptor-heaps",
                tables.Take(4).Select(c => ("テーブル", (PitEvent)c))));
        }

        foreach (var events in input.ByFunction.Values)
        {
            var heap = events.OfType<PitCall>().FirstOrDefault(c => c.Name == "SetDescriptorHeaps" && IsCommandList(c));
            var table = events.OfType<PitCall>().FirstOrDefault(c => tables.Contains(c));
            if (heap is not null && table is not null && table.Order < heap.Order)
            {
                findings.Add(Finding(
                    SmellLevel.Warning,
                    SmellCategories.Draw,
                    $"SetDescriptorHeaps より先に SetGraphicsRootDescriptorTable を呼んでいる{Where(table)}",
                    "ヒープを渡す前に積んだテーブルは、どのヒープの番号か決まらない。SetDescriptorHeaps を先に呼ぶ。",
                    table,
                    $"descriptor-order|{FileOf(table)}|{table.FunctionName}",
                    new[] { ("テーブル", (PitEvent)table), ("ヒープ", heap) }));
            }
        }

        // 同じヒープの同じ番号に、ビューを 2 回作っている（あとから作ったほうで上書きされる）。
        var uses = new List<(string Heap, long Index, PitCall At)>();
        foreach (var call in input.Calls.Where(c => c.Loop is null && c.Name.Contains("CPUDescriptorHandle", StringComparison.Ordinal) && c.Name != "GetCPUDescriptorHandleForHeapStart"))
        {
            var index = call.Values.Count > 0 ? Int(call.Values[^1]) : null;
            if (index is null)
            {
                continue;
            }

            var heapText = call.Args.Count >= 2 ? call.Args[0] : call.Receiver;
            if (heapText.Length > 0)
            {
                uses.Add((LastName(heapText), index.Value, call));
            }
        }

        foreach (var call in input.Calls.Where(c => c.Name is "CreateShaderResourceView" or "ImGui_ImplDX12_Init"))
        {
            foreach (var arg in call.Args)
            {
                var m = Regex.Match(Spaces.Replace(arg, ""), @"^(.+?)->GetCPUDescriptorHandleForHeapStart\(\)$");
                if (m.Success)
                {
                    uses.Add((LastName(m.Groups[1].Value), 0, call));
                }
            }
        }

        foreach (var group in uses.GroupBy(u => (u.Heap, u.Index)))
        {
            var places = group.GroupBy(u => $"{u.At.Location?.FilePath}:{u.At.Location?.Line}").Select(g => g.First()).ToList();
            if (places.Count < 2 || !Regex.IsMatch(group.Key.Heap, "(?i)(srv|cbv|uav|descriptor|heap)") || Regex.IsMatch(group.Key.Heap, "(?i)(rtv|dsv)"))
            {
                continue;
            }

            var imgui = places.Any(p => p.At.Name == "ImGui_ImplDX12_Init");
            findings.Add(Finding(
                SmellLevel.Warning,
                SmellCategories.Draw,
                $"{group.Key.Heap} の {group.Key.Index} 番に、ビューを {places.Count} か所で作っている" + (imgui ? "（ImGui のフォントと重なる）" : ""),
                "同じ番号にビューを作ると、あとから作ったほうで上書きされ、先に作ったテクスチャを貼ったつもりの所に別の絵が出る。"
                + (imgui ? "ImGui_ImplDX12_Init に渡した番号は ImGui のフォントが使うので、テクスチャは 1 番から置く。" : "番号を 1 つずつ進めて、空いている番号を使う。"),
                places[^1].At,
                $"descriptor-same|{group.Key.Heap}|{group.Key.Index}",
                places.Select(p => ("作った所", (PitEvent)p.At))));
        }
    }

    // ---- A5: 何も描かれない ----

    private static void CheckNothingDrawn(Input input, List<SmellFinding> findings)
    {
        var draws = input.Calls.Where(c => c.Name.StartsWith("Draw", StringComparison.Ordinal) && IsCommandList(c)).ToList();
        if (draws.Count == 0)
        {
            return;
        }

        foreach (var (name, what) in new[] { ("RSSetViewports", "ビューポート（描く範囲）"), ("RSSetScissorRects", "シザー矩形（切り抜く範囲）") })
        {
            if (!input.Calls.Any(c => c.Name == name))
            {
                findings.Add(Finding(
                    SmellLevel.Problem,
                    SmellCategories.Draw,
                    $"{name} がどこにも無い（{what}を渡していない）",
                    $"{what}を渡さないと、描く範囲が 0 になり、エラーなしに何も描かれない。コマンドリストを Reset するたびに設定は消えるので、"
                    + $"毎フレーム、描画の前に commandList->{name}(1, &…) を呼ぶ。",
                    draws[0],
                    $"no-{name}",
                    draws.Take(3).Select(c => ("描く", (PitEvent)c))));
            }
        }

        // 深度のクリアの値と、比べ方が逆。
        var clears = input.Calls.Where(c => c.Name == "ClearDepthStencilView" && c.Values.Count >= 3 && Number(c.Values[2]) is not null).ToList();
        var funcs = input.Assigns.Where(a => Spaces.Replace(a.Lhs, "").EndsWith(".DepthFunc", StringComparison.Ordinal) && Int(a.Value) is not null).ToList();
        if (clears.Count > 0 && funcs.Count > 0)
        {
            var less = funcs.Where(f => Int(f.Value) is FuncLess or FuncLessEqual).ToList();
            var greater = funcs.Where(f => Int(f.Value) is FuncGreater or FuncGreaterEqual).ToList();
            foreach (var clear in clears)
            {
                var depth = Number(clear.Values[2])!.Value;
                var wrong = depth <= 0.0 && less.Count > 0 && greater.Count == 0 ? less
                    : depth >= 1.0 && greater.Count > 0 && less.Count == 0 ? greater
                    : null;
                if (wrong is null)
                {
                    continue;
                }

                var lessSide = wrong == less;
                findings.Add(Finding(
                    SmellLevel.Problem,
                    SmellCategories.Draw,
                    lessSide ? "深度を 0 でクリアしているのに、比べ方が LESS（手前なら描く）" : "深度を 1 でクリアしているのに、比べ方が GREATER（奥なら描く）",
                    lessSide
                        ? "LESS は「今の深度より小さい（手前）なら描く」。0 でクリアすると 0 より手前は無いので、全部のピクセルが捨てられ、エラーなしに何も描かれない。"
                          + "ふつうは 1.0f でクリアする（逆 Z にするなら GREATER を使う）。"
                        : "GREATER は「今の深度より大きい（奥）なら描く」。1 でクリアすると 1 より奥は無いので、何も描かれない。逆 Z なら 0.0f でクリアする。",
                    clear,
                    $"depth-clear|{FileOf(clear)}|{(lessSide ? "less" : "greater")}",
                    new[] { ("クリア", (PitEvent)clear) }.Concat(wrong.Take(4).Select(f => ("比べ方", (PitEvent)f)))));
            }
        }

        // 深度を使う設定なのに、深度バッファを渡していない。
        var depthOn = input.Assigns.Where(a => Spaces.Replace(a.Lhs, "").EndsWith(".DepthEnable", StringComparison.Ordinal) && Int(a.Value) == 1).ToList();
        var targets = input.Calls.Where(c => c.Name == "OMSetRenderTargets" && c.Args.Count >= 4).ToList();
        if (depthOn.Count > 0 && targets.Count > 0 && targets.All(t => IsNullText(t.Args[3])))
        {
            findings.Add(Finding(
                SmellLevel.Problem,
                SmellCategories.Draw,
                "深度テストを使う PSO があるのに、OMSetRenderTargets に深度バッファ（DSV）を渡していない",
                "DepthEnable = TRUE の PSO は、深度バッファが無いと前後関係を判定できない。奥の物が手前に描かれる・何も描かれないことがある。"
                + "OMSetRenderTargets の 4 番目の引数に、DSV のハンドルのアドレスを渡す。",
                targets[0],
                "depth-no-dsv",
                targets.Take(3).Select(t => ("描き先", (PitEvent)t)).Concat(depthOn.Take(2).Select(d => ("深度を使う", (PitEvent)d)))));
        }

        // ビューポートの MaxDepth を書いていない（0 のまま → 奥行きが全部 0）。
        foreach (var viewport in input.Assigns.Where(a => a.RootType.Contains("D3D12_VIEWPORT", StringComparison.Ordinal)).GroupBy(a => (FileOf(a), a.Root)))
        {
            var fields = viewport.Select(a => Regex.Match(Spaces.Replace(a.Lhs, ""), @"\.(\w+)$").Groups[1].Value).ToHashSet(StringComparer.Ordinal);
            var initialized = input.Vars.Any(v => v.Name == viewport.Key.Root && v.Init.Length > 0);
            if (fields.Contains("Width") && !fields.Contains("MaxDepth") && !initialized)
            {
                var at = viewport.First();
                findings.Add(Finding(
                    SmellLevel.Warning,
                    SmellCategories.Draw,
                    $"ビューポート {viewport.Key.Root} の MaxDepth を書いていない{Where(at)}",
                    "MaxDepth が 0 のままだと、全部の物の深度が 0 につぶれる。深度テストで後から描いた物が全部捨てられたり、前後が逆に見えたりする。"
                    + "MinDepth = 0.0f・MaxDepth = 1.0f を書く。",
                    at,
                    $"viewport-depth|{viewport.Key.Item1}|{viewport.Key.Root}",
                    viewport.Take(6).Select(a => ("書いた所", (PitEvent)a))));
            }
        }
    }

    // ---- A6: 行列の転置と、HLSL の mul の向き ----

    private static readonly Regex MatrixDecl = new(@"\b(row_major\s+|column_major\s+)?(float4x4|matrix|float4x3|float3x4)\s+(\w+)\s*(?:;|:)", RegexOptions.Compiled);
    private static readonly Regex PackMatrix = new(@"#\s*pragma\s+pack_matrix\s*\(\s*(row_major|column_major)\s*\)", RegexOptions.Compiled);

    private static void CheckMatrixLayout(Input input, List<SmellFinding> findings)
    {
        // C++ 側: Map した先に行列を書いている所と、転置しているか。
        var writes = input.Assigns.Where(a => a.Op == "=" && WrittenPointer(a.Lhs) is not null && IsMatrixType(a.LhsType)
            && !Regex.IsMatch(a.Lhs, "(?i)(normal|inverse|invtrans)") && !a.Rhs.Contains("Inverse", StringComparison.Ordinal)).ToList();
        if (writes.Count == 0)
        {
            return;
        }

        var transposed = writes.Where(a => a.Rhs.Contains("Transpose", StringComparison.Ordinal)).ToList();
        var plain = writes.Where(a => !a.Rhs.Contains("Transpose", StringComparison.Ordinal)).ToList();
        if (transposed.Count > 0 && plain.Count > 0)
        {
            findings.Add(Finding(
                SmellLevel.Warning,
                SmellCategories.Draw,
                $"定数バッファに行列を書く所で、転置しているもの（{transposed.Count}）としていないもの（{plain.Count}）が混ざっている",
                "シェーダーが行列をどちら向きに読むかは、プロジェクトで 1 つに決まっている（-Zpr・row_major・pack_matrix）。"
                + "転置するかどうかが所によって違うと、どちらかの物が変な向き・変な位置に描かれる（エラーにはならない）。",
                plain[0],
                "matrix-mixed",
                transposed.Take(3).Select(a => ("転置して書く", (PitEvent)a)).Concat(plain.Take(3).Select(a => ("そのまま書く", (PitEvent)a)))));
            return;
        }

        var shaders = ReadShaders(input);
        if (shaders.Count == 0)
        {
            return;
        }

        var zpr = input.Literals.FirstOrDefault(l => l.Kind == "zpr");
        var zpc = input.Literals.Any(l => l.Kind == "zpc");
        var pragmas = shaders.SelectMany(s => PackMatrix.Matches(s.Text).Select(m => m.Groups[1].Value)).Distinct().ToList();
        var matrices = shaders.SelectMany(s => MatrixDecl.Matches(s.Text)).ToList();
        var matrixNames = matrices.Select(m => m.Groups[3].Value).ToHashSet(StringComparer.Ordinal);
        var rowMembers = matrices.Count(m => m.Groups[1].Value.StartsWith("row_major", StringComparison.Ordinal));
        if (matrixNames.Count == 0 || pragmas.Count > 1 || zpr is not null && zpc || rowMembers > 0 && rowMembers < matrices.Count)
        {
            return;
        }

        var rowMajor = zpr is not null || pragmas.Contains("row_major") || rowMembers > 0 && rowMembers == matrices.Count;
        var transpose = transposed.Count > 0;

        // HLSL 側: mul(ベクトル, 行列) か mul(行列, ベクトル) か。
        var vm = new List<(string File, int Line, string Text)>();
        var mv = new List<(string File, int Line, string Text)>();
        foreach (var shader in shaders)
        {
            foreach (var (a, b, line, text) in MulCalls(shader.Text))
            {
                var aMatrix = matrixNames.Contains(LastName(a));
                var bMatrix = matrixNames.Contains(LastName(b));
                if (bMatrix && !aMatrix)
                {
                    vm.Add((shader.Path, line, text));
                }
                else if (aMatrix && !bMatrix)
                {
                    mv.Add((shader.Path, line, text));
                }
            }
        }

        if (vm.Count + mv.Count == 0 || vm.Count > 0 && mv.Count > 0)
        {
            return;
        }

        // シェーダーから見た行列が、C++ で作った行列そのものか（転置されて見えるか）。
        var seesSame = rowMajor ? !transpose : transpose;
        var usesVm = vm.Count > 0;
        if (usesVm == seesSame)
        {
            return;
        }

        var setup = (rowMajor ? zpr is not null ? "-Zpr（行優先で詰める）でコンパイル" : "row_major で宣言" : "シェーダーは列優先（何も指定しない既定）")
            + "・C++ は" + (transpose ? "転置して書いている" : "転置せずに書いている");
        var mulText = usesVm ? "mul(ベクトル, 行列)" : "mul(行列, ベクトル)";
        var example = (usesVm ? vm : mv)[0];
        var fix = usesVm
            ? rowMajor ? "C++ で転置するのをやめる（または mul(行列, ベクトル) にする）" : "C++ で書く前に転置する（XMMatrixTranspose）か、-Zpr でコンパイルする"
            : rowMajor ? "mul(ベクトル, 行列) にする（または C++ で転置する）" : "mul(ベクトル, 行列) にして C++ で転置する、か -Zpr にする";
        var first = writes[0];
        var finding = Finding(
            SmellLevel.Warning,
            SmellCategories.Draw,
            $"行列の向きが合っていないかもしれない（{setup}、シェーダーは {mulText}）",
            $"今の組み合わせだと、シェーダーには C++ で作った行列が{(seesSame ? "そのまま" : "転置されて")}見える。その行列で {mulText} を計算すると、"
            + "移動が効かない・ぐにゃっと歪む・何も映らない、がエラーなしに起きる。"
            + "（C++ の行列が「ベクトル × 行列」の書き方〔DirectXMath・授業の Matrix4x4〕である前提の判定。逆の書き方の数学ライブラリなら当てはまらない。）"
            + fix + "。",
            first,
            $"matrix-mul|{(rowMajor ? "row" : "col")}|{(transpose ? "t" : "n")}|{(usesVm ? "vm" : "mv")}",
            new[] { ("書く所", (PitEvent)first) });
        finding.IsGuess = true;
        finding.Evidence.Add(new SmellEvidence { Kind = "シェーダー", Text = example.Text, Path = example.File, Location = new Mitori.Protocol.SourceLocation { FilePath = example.File, Line = example.Line, Column = 1 } });
        if (zpr is not null)
        {
            finding.Evidence.Add(new SmellEvidence { Kind = "-Zpr", Text = zpr.Text, Location = zpr.Location });
        }

        findings.Add(finding);
    }

    private static bool IsMatrixType(string type) =>
        Regex.IsMatch(type, @"(Matrix4x4|XMMATRIX|XMFLOAT4X4|Matrix4|Mat4|float4x4)", RegexOptions.IgnoreCase) && !type.Contains('*');

    private sealed record ShaderText(string Path, string Text);

    /// <summary>プロジェクトのフォルダの .hlsl・.hlsli（外部のライブラリのフォルダは除く）。</summary>
    private static List<ShaderText> ReadShaders(Input input)
    {
        var roots = input.Request.Projects.Select(p => Path.GetDirectoryName(p.ProjectFile)).OfType<string>().Where(Directory.Exists).ToList();
        if (roots.Count == 0)
        {
            var files = input.Calls.Select(c => c.Location?.FilePath).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (CommonDirectory(files) is { } common)
            {
                roots.Add(common);
            }
        }

        var result = new List<ShaderText>();
        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            IEnumerable<string> paths;
            try
            {
                paths = Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories)
                    .Where(p => p.EndsWith(".hlsl", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".hlsli", StringComparison.OrdinalIgnoreCase))
                    .Where(p => !FrameCostExtractor.IsExternalPath(p))
                    .Take(300)
                    .ToList();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var path in paths)
            {
                try
                {
                    if (new FileInfo(path).Length < 1_000_000)
                    {
                        result.Add(new ShaderText(path, StripComments(File.ReadAllText(path))));
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                }
            }
        }

        return result;
    }

    private static string? CommonDirectory(List<string> files)
    {
        if (files.Count == 0)
        {
            return null;
        }

        var common = Path.GetDirectoryName(files[0]) ?? "";
        foreach (var file in files.Skip(1))
        {
            while (common.Length > 0 && !file.StartsWith(common + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                common = Path.GetDirectoryName(common) ?? "";
            }
        }

        return common.Length > 3 ? common : null;
    }

    /// <summary>コメントを、行の数を変えずに空白にする。</summary>
    private static string StripComments(string text) =>
        Regex.Replace(text, @"//[^\n]*|/\*.*?\*/", m => Regex.Replace(m.Value, @"[^\n]", " "), RegexOptions.Singleline);

    /// <summary>mul( a , b ) の a と b と行。</summary>
    private static IEnumerable<(string A, string B, int Line, string Text)> MulCalls(string text)
    {
        foreach (Match m in Regex.Matches(text, @"\bmul\s*\("))
        {
            var depth = 0;
            var comma = -1;
            var end = -1;
            for (var i = m.Index + m.Length; i < text.Length && end < 0; i++)
            {
                switch (text[i])
                {
                    case '(': depth++; break;
                    case ')' when depth == 0: end = i; break;
                    case ')': depth--; break;
                    case ',' when depth == 0 && comma < 0: comma = i; break;
                }
            }

            if (comma < 0 || end < 0)
            {
                continue;
            }

            var a = text[(m.Index + m.Length)..comma].Trim();
            var b = text[(comma + 1)..end].Trim();
            var line = 1 + text.AsSpan(0, m.Index).Count('\n');
            yield return (a, b, line, $"mul({a}, {b})");
        }
    }
}
