using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Mitori.Debugging
{
    /// <summary>出力ウィンドウ（デバッグ）に出た D3D12・DXGI のデバッグレイヤーのメッセージ 1 つ。</summary>
    internal sealed class D3dMessage
    {
        /// <summary>"D3D12" / "DXGI" / "D3D11"。</summary>
        public string Api { get; set; } = "";

        /// <summary>"ERROR" / "WARNING" / "CORRUPTION"。</summary>
        public string Severity { get; set; } = "";

        /// <summary>"ID3D12Device::CreateGraphicsPipelineState"。書いていなければ ""。</summary>
        public string Function { get; set; } = "";

        /// <summary>"CreateGraphicsPipelineState"。</summary>
        public string Method { get; set; } = "";

        /// <summary>関数名と [ … ] を除いた本文。</summary>
        public string Body { get; set; } = "";

        /// <summary>"STATE_CREATION" など。</summary>
        public string Category { get; set; } = "";

        public int Id { get; set; }

        /// <summary>"CREATEGRAPHICSPIPELINESTATE_PS_ROOT_SIGNATURE_MISMATCH" など。</summary>
        public string Name { get; set; } = "";

        /// <summary>出力ウィンドウの 1 行そのもの。</summary>
        public string Raw { get; set; } = "";

        /// <summary>同じメッセージを 1 つにまとめるキー（アドレスの違いは同じとみなす）。</summary>
        public string Key => Id != 0 ? $"{Api}#{Id}|{Function}|{D3dMessageParser.WithoutAddresses(Body)}" : $"{Api}|{D3dMessageParser.WithoutAddresses(Raw)}";
    }

    /// <summary>メッセージの日本語の説明。</summary>
    internal sealed class D3dExplanation
    {
        public D3dExplanation(string summary, string detail, bool pipeline, params string[] search)
        {
            Summary = summary;
            Detail = detail;
            Pipeline = pipeline;
            Search = search;
        }

        /// <summary>一覧に出す一言。</summary>
        public string Summary { get; }

        /// <summary>何が起きているか・何を確かめるか。</summary>
        public string Detail { get; }

        /// <summary>パイプラインタブで突き合わせられる種類（ルートシグネチャ・入力レイアウト・出力の形式など）。</summary>
        public bool Pipeline { get; }

        /// <summary>候補の行を探すときの関数名（空ならメッセージの関数）。</summary>
        public string[] Search { get; }
    }

    /// <summary>
    /// デバッグレイヤーのメッセージを読み、日本語の説明を付ける。
    /// 形: "D3D12 ERROR: ID3D12Device::CreateGraphicsPipelineState: 本文 [ STATE_CREATION ERROR #688: CREATEGRAPHICSPIPELINESTATE_PS_ROOT_SIGNATURE_MISMATCH]"
    /// </summary>
    internal static class D3dMessageParser
    {
        private static readonly Regex Line = new Regex(
            @"^(?<api>D3D12|D3D11|DXGI)\s+(?<sev>ERROR|WARNING|CORRUPTION):\s*(?<body>.*?)\s*(\[\s*(?<cat>[A-Z_]+)\s+[A-Z]+\s+#(?<id>\d+):\s*(?<name>[A-Z0-9_]*)\s*\])?\s*$",
            RegexOptions.Compiled);

        private static readonly Regex FunctionPrefix = new Regex(@"^(?<function>I\w+::(?<method>[\w<>\-]+)):\s*", RegexOptions.Compiled);
        private static readonly Regex Address = new Regex(@"0x[0-9A-Fa-f]{6,16}", RegexOptions.Compiled);
        private static readonly Regex ObjectName = new Regex(@":\s*'(?<name>[^']+)'", RegexOptions.Compiled);

        public static List<D3dMessage> Parse(string text)
        {
            var messages = new List<D3dMessage>();
            foreach (var rawLine in text.Split('\n'))
            {
                var line = rawLine.TrimEnd('\r');
                if (line.IndexOf("D3D", StringComparison.Ordinal) < 0 && line.IndexOf("DXGI", StringComparison.Ordinal) < 0)
                {
                    continue;
                }

                if (line.StartsWith("D3D12: Removing Device", StringComparison.Ordinal))
                {
                    messages.Add(new D3dMessage { Api = "D3D12", Severity = "ERROR", Name = "DEVICE_REMOVED", Body = line, Raw = line });
                    continue;
                }

                var m = Line.Match(line);
                if (!m.Success || m.Groups["body"].Value.StartsWith("Live ", StringComparison.Ordinal))
                {
                    continue;
                }

                var message = new D3dMessage
                {
                    Api = m.Groups["api"].Value,
                    Severity = m.Groups["sev"].Value,
                    Category = m.Groups["cat"].Value,
                    Id = m.Groups["id"].Success ? int.Parse(m.Groups["id"].Value) : 0,
                    Name = m.Groups["name"].Value,
                    Raw = line,
                };

                var body = m.Groups["body"].Value;
                if (FunctionPrefix.Match(body) is { Success: true } f)
                {
                    message.Function = f.Groups["function"].Value;
                    message.Method = f.Groups["method"].Value;
                    body = body.Substring(f.Length);
                }

                message.Body = body;
                messages.Add(message);
            }

            return messages;
        }

        public static string WithoutAddresses(string text) => Address.Replace(text, "0x…");

        /// <summary>メッセージに書いてあるオブジェクトの名前（SetName で付けたもの）。名前の無いものは除く。</summary>
        public static List<string> ObjectNames(D3dMessage message) =>
            ObjectName.Matches(message.Body).Cast<Match>()
                .Select(m => m.Groups["name"].Value.Trim())
                .Where(n => n.Length > 0 && !n.StartsWith("Unnamed", StringComparison.Ordinal))
                .Distinct()
                .ToList();

        public static string SeverityMark(string severity) => severity switch
        {
            "CORRUPTION" => "※",
            "ERROR" => "×",
            _ => "!",
        };

        private sealed class Rule
        {
            public Rule(Func<D3dMessage, bool> match, D3dExplanation explanation)
            {
                Match = match;
                Explanation = explanation;
            }

            public Func<D3dMessage, bool> Match { get; }
            public D3dExplanation Explanation { get; }
        }

        private static bool NameHas(D3dMessage m, params string[] parts) => parts.Any(p => m.Name.IndexOf(p, StringComparison.Ordinal) >= 0);

        private static bool BodyHas(D3dMessage m, params string[] parts) => parts.Any(p => m.Body.IndexOf(p, StringComparison.OrdinalIgnoreCase) >= 0);

        // 上から順に見て、最初に当てはまったもの。
        private static readonly Rule[] Rules =
        {
            new Rule(m => m.Name == "DEVICE_REMOVED" || NameHas(m, "DEVICE_REMOVED") || BodyHas(m, "device removed", "Removing Device"),
                new D3dExplanation("デバイスが消えた（GPU がエラーで止まった）",
                    "GPU がコマンドの実行に失敗し、デバイスが使えなくなりました。原因はこれより前に出たエラーにあることが多いです（範囲の外の読み書き・解放済みのリソースを使った・無限ループのシェーダーなど）。"
                    + "GetDeviceRemovedReason の値と、直前のエラーを確かめてください。DRED（デバイスが消えたときの記録）をオンにすると、最後に実行したコマンドが分かります。",
                    false)),

            new Rule(m => m.Api == "DXGI" && m.Method.StartsWith("CreateSwapChain", StringComparison.Ordinal),
                new D3dExplanation("スワップチェーンの設定が正しくない",
                    "DXGI_SWAP_CHAIN_DESC1 の組み合わせが正しくありません。FLIP_DISCARD・FLIP_SEQUENTIAL では、Format は R8G8B8A8_UNORM・B8G8R8A8_UNORM・R16G16B16A16_FLOAT・R10G10B10A2_UNORM だけ"
                    + "（_SRGB にしたいときは、RTV の Format を _SRGB にする）、BufferCount は 2 以上、SampleDesc.Count は 1 です。",
                    false, "CreateSwapChainForHwnd", "CreateSwapChain")),

            new Rule(m => NameHas(m, "ROOT_SIGNATURE_MISMATCH") || BodyHas(m, "Root Signature doesn't match", "Root Signature does not match"),
                new D3dExplanation("ルートシグネチャとシェーダーが合わない",
                    "シェーダーが使うレジスタ（b0・t0・s0 など）が、ルートシグネチャに無いか、種類（CBV・SRV・サンプラー）や見えるシェーダー（ShaderVisibility）が違います。"
                    + "本文の BaseShaderRegister・RegisterSpace が、足りないレジスタです。PSO の作成に失敗し、その PSO が null のまま使われます。パイプラインタブで、その PSO のルートシグネチャの行を見てください。",
                    true, "CreateGraphicsPipelineState")),

            new Rule(m => NameHas(m, "LINKAGE") || BodyHas(m, "linkage error"),
                new D3dExplanation("頂点シェーダーの出力とピクセルシェーダーの入力が合わない",
                    "VS の出力の構造体と PS の入力の構造体で、セマンティクス（SV_POSITION・TEXCOORD0 など）の名前・順番・型が合っていません。"
                    + "両方で同じ構造体（.hlsli に書いたもの）を使うのが確実です。パイプラインタブの「VS → PS」の行を見てください。",
                    true, "CreateGraphicsPipelineState")),

            new Rule(m => NameHas(m, "INPUTLAYOUT", "INPUT_LAYOUT", "CREATEINPUTLAYOUT") || BodyHas(m, "input layout", "Input Assembler"),
                new D3dExplanation("入力レイアウトと頂点シェーダーの入力が合わない",
                    "D3D12_INPUT_ELEMENT_DESC の SemanticName・SemanticIndex・Format・AlignedByteOffset が、VS の入力の構造体と合っていません。"
                    + "パイプラインタブの「頂点の入力」「頂点の構造体」の行を見てください。",
                    true, "CreateGraphicsPipelineState")),

            new Rule(m => NameHas(m, "RENDER_TARGET_FORMAT", "RENDERTARGET_FORMAT", "RTV_FORMAT", "RENDERTARGETVIEW_NOT_SET") || BodyHas(m, "RTVFormats", "render target format"),
                new D3dExplanation("レンダーターゲットの形式が PSO と合わない",
                    "PSO の NumRenderTargets・RTVFormats と、OMSetRenderTargets で設定した RTV の形式（スワップチェーンは R8G8B8A8_UNORM_SRGB など）が違います。"
                    + "パイプラインタブの「出力」の行と、RTV を作るときの Format を見てください。",
                    true, "CreateGraphicsPipelineState", "OMSetRenderTargets")),

            new Rule(m => NameHas(m, "DEPTH_STENCIL_FORMAT", "DSV_FORMAT", "DEPTHSTENCILVIEW_FORMAT") || BodyHas(m, "DSVFormat"),
                new D3dExplanation("深度バッファの形式が PSO と合わない",
                    "PSO の DSVFormat と、OMSetRenderTargets で設定した DSV の形式が違います（深度を使わない PSO なら DSVFormat を UNKNOWN、使うならそろえる）。",
                    true, "CreateGraphicsPipelineState", "OMSetRenderTargets")),

            new Rule(m => NameHas(m, "SAMPLE_DESC") || BodyHas(m, "SampleDesc"),
                new D3dExplanation("マルチサンプルの設定が合わない",
                    "PSO の SampleDesc（Count・Quality）と、レンダーターゲット・深度バッファを作ったときの SampleDesc が違います。",
                    true, "CreateGraphicsPipelineState")),

            new Rule(m => NameHas(m, "TOPOLOGY"),
                new D3dExplanation("プリミティブの種類（トポロジ）が合わない",
                    "IASetPrimitiveTopology（TRIANGLELIST など）と、PSO の PrimitiveTopologyType（TRIANGLE など）が合っていません。",
                    true, "IASetPrimitiveTopology", "CreateGraphicsPipelineState")),

            new Rule(m => NameHas(m, "ROOT_SIGNATURE_NOT_SET") || BodyHas(m, "root signature has not been set", "No root signature"),
                new D3dExplanation("ルートシグネチャを設定していない",
                    "描画（DrawInstanced など）の前に SetGraphicsRootSignature を呼んでいません。PSO を切り替えたときも、ルートシグネチャを設定し直してください。",
                    true, "SetGraphicsRootSignature")),

            new Rule(m => NameHas(m, "PIPELINE_STATE_NOT_SET") || BodyHas(m, "No pipeline state"),
                new D3dExplanation("PSO を設定していない",
                    "描画の前に SetPipelineState を呼んでいないか、作るのに失敗して null の PSO を設定しています（その前の CreateGraphicsPipelineState のエラーを確かめてください）。",
                    true, "SetPipelineState")),

            new Rule(m => NameHas(m, "DESCRIPTOR_HEAP_NOT_SET", "SETDESCRIPTORHEAPS") || BodyHas(m, "SetDescriptorHeaps"),
                new D3dExplanation("ディスクリプタヒープを設定していない・違うヒープ",
                    "SetGraphicsRootDescriptorTable で渡したハンドルのヒープを、SetDescriptorHeaps で設定していません（ImGui など、ほかの所でヒープを切り替えたあとに戻していない、もよくあります）。",
                    false, "SetDescriptorHeaps", "SetGraphicsRootDescriptorTable")),

            new Rule(m => NameHas(m, "DESCRIPTOR_TABLE", "DESCRIPTOR_HANDLE", "GPU_DESCRIPTOR") || BodyHas(m, "descriptor heap", "Descriptor Table"),
                new D3dExplanation("ディスクリプタ（テーブル）の指す先が正しくない",
                    "SetGraphicsRootDescriptorTable に渡した GPU ハンドルが、設定中のヒープの範囲の外か、まだ書いていない（ビューを作っていない）場所を指しています。"
                    + "ヒープの何番目に作ったか（GetCPUDescriptorHandle の番号）と、渡している番号を確かめてください。",
                    true, "SetGraphicsRootDescriptorTable")),

            new Rule(m => NameHas(m, "_NOT_SET") && (NameHas(m, "ROOT") || BodyHas(m, "root parameter", "Root Parameter")),
                new D3dExplanation("ルートパラメータを設定していない",
                    "シェーダーが使うルートパラメータを、描画の前に SetGraphicsRoot〜 で設定していません。パイプラインタブの「描画で渡すもの」で、設定している番号を見てください。",
                    true, "SetGraphicsRootConstantBufferView", "SetGraphicsRootDescriptorTable")),

            new Rule(m => NameHas(m, "VERTEX_BUFFER_NOT_SET"),
                new D3dExplanation("頂点バッファを設定していない",
                    "描画の前に IASetVertexBuffers を呼んでいません（入力レイアウトがある PSO で描くには必要）。",
                    false, "IASetVertexBuffers")),

            new Rule(m => NameHas(m, "INDEX_BUFFER_NOT_SET"),
                new D3dExplanation("インデックスバッファを設定していない",
                    "DrawIndexedInstanced の前に IASetIndexBuffer を呼んでいません。",
                    false, "IASetIndexBuffer")),

            new Rule(m => NameHas(m, "TOO_SMALL", "STRIDE"),
                new D3dExplanation("頂点・インデックスの数がバッファより多い",
                    "Draw〜 に渡した頂点数・インデックス数（と開始位置）が、バッファの大きさ（SizeInBytes ÷ StrideInBytes）を超えています。"
                    + "D3D12_VERTEX_BUFFER_VIEW の SizeInBytes・StrideInBytes（sizeof(頂点)）と、描く数を確かめてください。",
                    false, "IASetVertexBuffers", "IASetIndexBuffer", "DrawInstanced", "DrawIndexedInstanced")),

            new Rule(m => NameHas(m, "BEFORE_AFTER_MISMATCH") || BodyHas(m, "Before state", "does not match with the state"),
                new D3dExplanation("バリアの StateBefore が今の状態と違う",
                    "ResourceBarrier の StateBefore が、そのリソースの今の状態（直前のバリアの StateAfter、まだなら作ったときの初期状態）と違います。"
                    + "例: PRESENT → RENDER_TARGET にしたあと、戻すときの StateBefore を PRESENT と書いている。本文の resource の名前で、どのリソースか分かります。",
                    false, "ResourceBarrier")),

            new Rule(m => NameHas(m, "DUPLICATE_SUBRESOURCE_TRANSITIONS", "DUPLICATE"),
                new D3dExplanation("同じリソースのバリアを 1 回に 2 つ渡している",
                    "1 回の ResourceBarrier の中で、同じリソース（サブリソース）の状態を 2 回変えています。",
                    false, "ResourceBarrier")),

            new Rule(m => NameHas(m, "SUBRESOURCE_STATE", "RESOURCE_STATE", "INCOMPATIBLE") || BodyHas(m, "Resource state", "resource state"),
                new D3dExplanation("リソースの状態が使い方と合わない",
                    "使う時点のリソースの状態が違います。例: RENDER_TARGET のまま Present した・描画先にする前に RENDER_TARGET へ変えていない・"
                    + "コピーしたあと PIXEL_SHADER_RESOURCE に変えずにテクスチャとして使った。その前の ResourceBarrier を確かめてください。",
                    false, "ResourceBarrier")),

            new Rule(m => NameHas(m, "MISMATCHINGCLEARVALUE") || BodyHas(m, "ClearValue"),
                new D3dExplanation("クリアの色・値が、作ったときの最適値と違う（遅くなるだけ）",
                    "ClearRenderTargetView・ClearDepthStencilView の値が、CreateCommittedResource の pOptimizedClearValue と違います。描画は正しく、少し遅くなるだけです。"
                    + "同じ値にそろえると消えます。",
                    false, "ClearRenderTargetView", "ClearDepthStencilView")),

            new Rule(m => NameHas(m, "STILL_IN_USE", "DELETED_WHILE") || BodyHas(m, "still in use", "deleted while"),
                new D3dExplanation("GPU が使っている最中に解放した",
                    "GPU がまだ実行中のコマンドで使っているリソース・PSO などを Release しました（ComPtr を捨てた・Reset した）。"
                    + "フェンスで GPU の終わりを待ってから解放してください。終了時なら、最後にフェンスで待ってから後片付けをします。",
                    false)),

            new Rule(m => BodyHas(m, "currently being recorded", "being recorded"),
                new D3dExplanation("記録中のコマンドリストのアロケータを Reset した",
                    "そのアロケータを使うコマンドリストを Close する前に、アロケータを Reset しています。フレームの終わりで Close → ExecuteCommandLists → フェンスで待つ、"
                    + "次のフレームの始めにアロケータ → コマンドリストの順に Reset、の順番になっているか確かめてください。",
                    false, "Close", "ExecuteCommandLists")),

            new Rule(m => NameHas(m, "COMMAND_ALLOCATOR_SYNC", "ALLOCATOR") || BodyHas(m, "CommandAllocator", "command allocator"),
                new D3dExplanation("GPU が実行中のコマンドアロケータを Reset した",
                    "ExecuteCommandLists したコマンドを GPU が実行し終わる前に、そのアロケータを Reset しています。フェンスで待ってから Reset してください"
                    + "（フレームごとにアロケータを分けるなら、そのアロケータを最後に使ったフレームのフェンスを待つ）。",
                    false, "ExecuteCommandLists", "WaitForSingleObject")),

            new Rule(m => NameHas(m, "OPENCOMMANDLIST", "COMMAND_LIST_OPEN") || BodyHas(m, "has not been closed", "not closed"),
                new D3dExplanation("Close していないコマンドリストを実行した",
                    "ExecuteCommandLists の前に、コマンドリストの Close を呼んでいません。",
                    false, "Close", "ExecuteCommandLists")),

            new Rule(m => NameHas(m, "COMMAND_LIST_CLOSED", "CLOSED") || BodyHas(m, "is closed", "closed command list"),
                new D3dExplanation("Close したコマンドリストに記録した",
                    "Close したあとで、Reset せずにコマンドを積んでいます。フレームの始めにアロケータとコマンドリストを Reset してください。",
                    false, "Close")),

            new Rule(m => NameHas(m, "CONSTANTBUFFERVIEW", "CONSTANT_BUFFER") || BodyHas(m, "multiple of 256", "256 byte", "256-byte"),
                new D3dExplanation("定数バッファの大きさ・位置が 256 バイト単位でない",
                    "CBV の SizeInBytes と BufferLocation（GPU アドレス）は 256 の倍数でなければなりません。大きさは (sizeof(T) + 255) & ~255 で切り上げてください。",
                    false, "CreateConstantBufferView", "SetGraphicsRootConstantBufferView")),

            new Rule(m => NameHas(m, "MAP_") || m.Method == "Map",
                new D3dExplanation("Map できないリソースを Map した",
                    "CPU から書けるのは UPLOAD（か READBACK）ヒープのリソースだけです。DEFAULT ヒープのリソースへは、UPLOAD ヒープを通してコピーします。",
                    false, "Map")),

            new Rule(m => NameHas(m, "CREATESHADERRESOURCEVIEW", "CREATERENDERTARGETVIEW", "CREATEDEPTHSTENCILVIEW", "CREATEUNORDEREDACCESSVIEW"),
                new D3dExplanation("ビューの設定がリソースと合わない",
                    "ビュー（SRV・RTV・DSV）の Format・ViewDimension・MipLevels などが、元のリソースと合っていません。"
                    + "ビューの設定を作るときに、リソースの desc（GetDesc）の値を使うと合います。",
                    false)),

            new Rule(m => NameHas(m, "CREATERESOURCE", "CREATECOMMITTEDRESOURCE", "HEAP"),
                new D3dExplanation("リソースの作り方が正しくない",
                    "D3D12_RESOURCE_DESC（Width・Height・Format・Flags）と、ヒープの種類・初期状態の組み合わせが正しくありません。"
                    + "例: UPLOAD ヒープは初期状態 GENERIC_READ、バッファの Format は UNKNOWN、レンダーターゲットには ALLOW_RENDER_TARGET の Flags。",
                    false, "CreateCommittedResource")),
        };

        public static D3dExplanation Explain(D3dMessage message)
        {
            foreach (var rule in Rules)
            {
                if (rule.Match(message))
                {
                    return rule.Explanation;
                }
            }

            var what = message.Category switch
            {
                "STATE_CREATION" => "作るときの設定が正しくない",
                "EXECUTION" => "コマンドの実行・描画の設定が正しくない",
                "RESOURCE_MANIPULATION" => "リソースの操作（Map・コピー・バリア）が正しくない",
                "STATE_SETTING" => "設定の呼び出しが正しくない",
                "CLEANUP" => "後片付け（解放）の順番が正しくない",
                "INITIALIZATION" => "初期化が正しくない",
                "COMPILATION" => "シェーダーのコンパイル",
                _ => message.Severity == "WARNING" ? "D3D12 の警告" : "D3D12 のエラー",
            };
            var function = message.Function.Length > 0 ? $"{message.Function} を呼んだときに出ました。" : "";
            return new D3dExplanation(what, function + "本文（英語）に、どの値が正しくないかが書いてあります。", false);
        }
    }
}
