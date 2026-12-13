using Mitori.Protocol;

namespace Mitori.Analyzer.Gpu;

/// <summary>
/// .cpp 1 つから読んだ、パイプライン作りの材料（索引に保存する）。
/// 変数は「キー」（メンバ変数・グローバル変数なら USR、ローカル変数ならその関数の中の USR）でつなぐ。
/// ルートシグネチャ・シェーダー・PSO を別々の関数で作っていても、同じメンバ変数を通せばつながる。
/// </summary>
internal sealed class PipelineFacts
{
    public List<ShaderFact> Shaders { get; init; } = new();
    public List<RootSignatureFact> RootSignatures { get; init; } = new();
    public List<PsoFact> Pipelines { get; init; } = new();

    /// <summary>描画の関数で SetGraphicsRoot〜 を呼んでいる所。</summary>
    public List<RootBindingFact> Bindings { get; init; } = new();

    /// <summary>SetGraphicsRootSignature を呼んでいる所。</summary>
    public List<RootUseFact> RootUses { get; init; } = new();

    /// <summary>リソースを Map して、型の付いたポインタに入れている所。</summary>
    public List<MapFact> Maps { get; init; } = new();

    /// <summary>return x->GetGPUVirtualAddress(); だけの関数（LightGroup::GetGpuAddress など）。</summary>
    public List<AddressGetterFact> Getters { get; init; } = new();

    public bool IsEmpty => Shaders.Count == 0 && RootSignatures.Count == 0 && Pipelines.Count == 0
        && Bindings.Count == 0 && RootUses.Count == 0 && Maps.Count == 0 && Getters.Count == 0;
}

/// <summary>commandList-&gt;SetGraphicsRootConstantBufferView(1, transformResource_-&gt;GetGPUVirtualAddress()) など 1 つ。</summary>
internal sealed class RootBindingFact
{
    /// <summary>呼んでいる関数の USR（呼び出しグラフで、どのルートシグネチャが効いているかを探すため）。</summary>
    public string FunctionUsr { get; init; } = "";
    public string Function { get; init; } = "";

    /// <summary>"SetGraphicsRootConstantBufferView" など。</summary>
    public string Method { get; init; } = "";
    public long Index { get; init; }

    /// <summary>
    /// 渡しているもの。CBV・SRV・UAV なら GetGPUVirtualAddress を呼んだリソースのキー、
    /// アドレスを返す自作の関数なら "call:" + その関数の USR。分からなければ null。
    /// </summary>
    public string? TargetKey { get; init; }
    public string TargetText { get; init; } = "";

    /// <summary>
    /// 渡しているデータの型と大きさ。SetGraphicsRoot32BitConstants ならデータの型、
    /// CBV なら ConstantBuffer&lt;T&gt; のような包んだクラスの T（分かるときだけ）。
    /// </summary>
    public string? TypeName { get; init; }
    public long? Size { get; init; }

    /// <summary>SetGraphicsRoot32BitConstants の個数（32 ビット単位）。</summary>
    public long? Count { get; init; }
    public SourceLocation? Location { get; init; }
}

internal sealed class RootUseFact
{
    public string FunctionUsr { get; init; } = "";
    public string Function { get; init; } = "";
    public string RootKey { get; init; } = "";
    public SourceLocation? Location { get; init; }
}

/// <summary>resource-&gt;Map(0, nullptr, reinterpret_cast&lt;void**&gt;(&amp;materialData_)) の、リソースと書き込む型。</summary>
internal sealed class MapFact
{
    public string ResourceKey { get; init; } = "";
    public string TypeName { get; init; } = "";
    public long? Size { get; init; }
    public SourceLocation? Location { get; init; }
}

/// <summary>
/// GPU のアドレスを返す関数。return x-&gt;GetGPUVirtualAddress() なら x のキー、
/// return constantBuffer_.GetGpuAddress() のように別の関数を呼んでいれば "call:" + その関数の USR（型が分かれば TypeName も）。
/// </summary>
internal sealed class AddressGetterFact
{
    public string FunctionUsr { get; init; } = "";
    public string ResourceKey { get; init; } = "";
    public string? TypeName { get; init; }
    public long? Size { get; init; }
}

/// <summary>シェーダーをコンパイルして変数に入れた所（Compile(L"Object3d.VS.hlsl", L"vs_6_0") など）。</summary>
internal sealed class ShaderFact
{
    public string Key { get; init; } = "";
    public string Name { get; init; } = "";

    /// <summary>コードに書いたファイル名（"resources/shaders/Object3d.VS.hlsl"）。</summary>
    public string File { get; init; } = "";
    public string? Profile { get; init; }

    /// <summary>D3DCompileFromFile のように、入口の関数名を渡しているとき。</summary>
    public string? Entry { get; init; }
    public SourceLocation? Location { get; init; }
}

internal sealed class RootSignatureFact
{
    public string Key { get; init; } = "";
    public string Name { get; init; } = "";
    public string Function { get; init; } = "";
    public SourceLocation? Location { get; init; }

    /// <summary>D3D12_ROOT_SIGNATURE_FLAGS。書いていなければ 0。</summary>
    public long? Flags { get; init; }
    public List<RootParameterFact> Parameters { get; init; } = new();
    public List<SamplerFact> Samplers { get; init; } = new();

    /// <summary>読み切れなかったこと（パラメータの数が分からない など）。</summary>
    public string? Problem { get; init; }
}

internal sealed class RootParameterFact
{
    public int Index { get; init; }

    /// <summary>D3D12_ROOT_PARAMETER_TYPE（0 = ディスクリプタテーブル、1 = 定数、2 = CBV、3 = SRV、4 = UAV）。</summary>
    public long? Type { get; init; }

    /// <summary>D3D12_SHADER_VISIBILITY（0 = ALL、1 = VERTEX、5 = PIXEL など）。</summary>
    public long? Visibility { get; init; }
    public long? Register { get; init; }
    public long? Space { get; init; }
    public long? Num32BitValues { get; init; }
    public List<RangeFact> Ranges { get; init; } = new();
    public SourceLocation? Location { get; init; }
}

internal sealed class RangeFact
{
    /// <summary>D3D12_DESCRIPTOR_RANGE_TYPE（0 = SRV、1 = UAV、2 = CBV、3 = SAMPLER）。</summary>
    public long? Type { get; init; }

    /// <summary>-1 = 上限なし（UINT_MAX）。</summary>
    public long? Count { get; init; }
    public long? Base { get; init; }
    public long? Space { get; init; }
}

internal sealed class SamplerFact
{
    public int Index { get; init; }
    public long? Register { get; init; }
    public long? Space { get; init; }
    public long? Visibility { get; init; }
    public SourceLocation? Location { get; init; }
}

internal sealed class InputElementFact
{
    public int Index { get; init; }
    public string? Semantic { get; init; }
    public long? SemanticIndex { get; init; }
    public long? Format { get; init; }
    public long? Slot { get; init; }

    /// <summary>-1 = D3D12_APPEND_ALIGNED_ELEMENT。</summary>
    public long? Offset { get; init; }

    /// <summary>1 = インスタンスごと。</summary>
    public long? Classification { get; init; }
    public SourceLocation? Location { get; init; }
}

/// <summary>CreateGraphicsPipelineState を呼んだ所と、そのときの設定。</summary>
internal sealed class PsoFact
{
    public string Function { get; init; } = "";
    public SourceLocation? Location { get; init; }

    public string? RootSignatureKey { get; init; }
    public string RootSignatureText { get; init; } = "";

    /// <summary>"VS" / "PS" / "GS" / "HS" / "DS" → シェーダーの変数のキー。"" = nullptr（使わない）。</summary>
    public Dictionary<string, string> ShaderKeys { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> ShaderTexts { get; init; } = new(StringComparer.Ordinal);

    /// <summary>null = 入力レイアウトが読めなかった。空 = 入力レイアウト無し。</summary>
    public List<InputElementFact>? InputElements { get; init; }
    public long? NumRenderTargets { get; init; }

    /// <summary>RTVFormats[0〜7]。書いていなければ 0（UNKNOWN）。</summary>
    public List<long?> RtvFormats { get; init; } = new();
    public List<string> RtvFormatTexts { get; init; } = new();
    public SourceLocation? InputLayoutLocation { get; init; }
    public SourceLocation? RenderTargetLocation { get; init; }
}
