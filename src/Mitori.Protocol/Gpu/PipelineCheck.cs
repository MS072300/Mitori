using System.Collections.Generic;

namespace Mitori.Protocol.Gpu
{
    /// <summary>
    /// パイプライン（CreateGraphicsPipelineState）ごとに、C++ で作った設定とシェーダーを突き合わせる依頼。
    /// ・ルートシグネチャ ↔ シェーダーが使うレジスタ（b0・t0・s0 など）
    /// ・入力レイアウト ↔ 頂点シェーダーの入力（セマンティクス・形式）と C++ の頂点の構造体
    /// ・頂点シェーダーの出力 ↔ ピクセルシェーダーの入力
    /// ・レンダーターゲットの数・形式 ↔ ピクセルシェーダーの出力（SV_Target）
    /// </summary>
    public sealed class PipelineCheckRequest
    {
    }

    public sealed class PipelineCheckResult
    {
        public bool Succeeded { get; set; }
        public string? Message { get; set; }
        public int ShaderFileCount { get; set; }
        public string? Scope { get; set; }
        public double ElapsedMilliseconds { get; set; }

        /// <summary>問題のあるものが先。</summary>
        public List<PipelineInfo> Pipelines { get; set; } = new List<PipelineInfo>();
    }

    public sealed class PipelineInfo
    {
        /// <summary>CreateGraphicsPipelineState を呼んでいる関数（"ModelCommon::CreatePipelineState"）。</summary>
        public string Function { get; set; } = "";

        public SourceLocation? Location { get; set; }

        /// <summary>"Object3d.VS.hlsl / Object3d.PS.hlsl"。</summary>
        public string ShaderText { get; set; } = "";

        /// <summary>ルートシグネチャの変数（"rootSignature_"）。分からなければ ""。</summary>
        public string RootSignatureText { get; set; } = "";

        public SourceLocation? RootSignatureLocation { get; set; }

        public GpuMatchState State { get; set; }

        /// <summary>× の数。</summary>
        public int ErrorCount { get; set; }

        /// <summary>! の数。</summary>
        public int WarningCount { get; set; }

        /// <summary>一覧に出す一言（最初の問題、または一致）。</summary>
        public string Summary { get; set; } = "";

        public List<PipelineRow> Rows { get; set; } = new List<PipelineRow>();
    }

    public enum PipelineRowState
    {
        /// <summary>合っている。</summary>
        Match,

        /// <summary>動くが、気をつけること（使われていない・成分が足りない など）。</summary>
        Note,

        /// <summary>合っていない（PSO の作成に失敗する・描画が壊れる）。</summary>
        Error,

        /// <summary>C++ かシェーダーのどちらかを読み切れなかった。</summary>
        Unknown,
    }

    public sealed class PipelineRow
    {
        /// <summary>"ルートシグネチャ" / "頂点の入力" / "頂点の構造体" / "VS → PS" / "出力"。</summary>
        public string Section { get; set; } = "";

        public PipelineRowState State { get; set; }

        /// <summary>C++ 側（"[2] CBV b2 PIXEL"、"[1] TEXCOORD0 R32G32_FLOAT +16" など）。</summary>
        public string Cpp { get; set; } = "";

        /// <summary>シェーダー側（"PS: ConstantBuffer&lt;MaterialData&gt; gMaterial : b2" など）。</summary>
        public string Shader { get; set; } = "";

        public string Message { get; set; } = "";
        public SourceLocation? CppLocation { get; set; }
        public SourceLocation? ShaderLocation { get; set; }
    }
}
