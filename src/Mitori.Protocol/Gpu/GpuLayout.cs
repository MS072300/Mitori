using System.Collections.Generic;

namespace Mitori.Protocol.Gpu
{
    /// <summary>
    /// シェーダーの定数バッファ（cbuffer / ConstantBuffer&lt;T&gt;）と StructuredBuffer&lt;T&gt; の並びを、C++ の構造体と比べる依頼。
    /// シェーダーはソリューションのフォルダの下の .hlsl / .hlsli を全部読む。C++ の構造体はプロジェクトの索引から探す。
    /// </summary>
    public sealed class GpuLayoutRequest
    {
        /// <summary>このバッファだけを調べる（GpuBufferInfo.Id）。null なら全部。</summary>
        public string? BufferId { get; set; }

        /// <summary>BufferId のバッファと比べる C++ の構造体（クラスのキー）。null なら名前と並びから自動で選ぶ。</summary>
        public string? CppKey { get; set; }
    }

    public sealed class GpuLayoutResult
    {
        public bool Succeeded { get; set; }
        public string? Message { get; set; }

        /// <summary>読んだシェーダーのファイル数。</summary>
        public int ShaderFileCount { get; set; }

        /// <summary>比べた C++ の構造体の候補の数（索引の中の、数値だけでできた構造体）。</summary>
        public int CppCandidateCount { get; set; }

        public string? Scope { get; set; }
        public double ElapsedMilliseconds { get; set; }

        /// <summary>問題のあるものが先。</summary>
        public List<GpuBufferInfo> Buffers { get; set; } = new List<GpuBufferInfo>();
    }

    public enum GpuMatchState
    {
        /// <summary>並びが一致している。</summary>
        Match,

        /// <summary>一致しているが、気をつけること（符号の違い・行列の向きなど）がある。</summary>
        Note,

        /// <summary>位置・大きさ・型がずれている。</summary>
        Mismatch,

        /// <summary>対応する C++ の構造体が見つからない（float の配列に memcpy しているなど）。</summary>
        NoCandidate,

        /// <summary>シェーダーの書き方を読み切れなかった。</summary>
        Unreadable,
    }

    public sealed class GpuBufferInfo
    {
        /// <summary>"ファイルのパス|名前"。</summary>
        public string Id { get; set; } = "";

        /// <summary>"cbuffer" / "ConstantBuffer" / "StructuredBuffer"（RW も含む）。</summary>
        public string Kind { get; set; } = "";

        /// <summary>見出し（"cbuffer Material : b2"、"StructuredBuffer&lt;Particle&gt; gParticles : t0" など）。</summary>
        public string Title { get; set; } = "";

        /// <summary>中身の型の名前（cbuffer の名前、または構造体の名前）。</summary>
        public string TypeName { get; set; } = "";

        public SourceLocation? Location { get; set; }

        /// <summary>同じ中身のバッファがほかのファイルにもある数（コピーしたシェーダーなど）。</summary>
        public int DuplicateCount { get; set; }

        /// <summary>HLSL での大きさ（cbuffer は最後のメンバの終わりまで。StructuredBuffer は 1 要素の大きさ）。</summary>
        public long HlslSize { get; set; }

        public GpuMatchState State { get; set; }

        /// <summary>一覧に出す一言（最初の問題、または一致）。</summary>
        public string Summary { get; set; } = "";

        public int ProblemCount { get; set; }

        public string? CppKey { get; set; }
        public string? CppName { get; set; }
        public SourceLocation? CppLocation { get; set; }
        public long? CppSize { get; set; }

        /// <summary>自動で選んだときの理由（"メンバ名 5/5 が一致" など）。</summary>
        public string? MatchReason { get; set; }

        /// <summary>比べる相手の候補（よく似ている順）。</summary>
        public List<GpuCandidate> Candidates { get; set; } = new List<GpuCandidate>();

        public List<GpuLayoutRow> Rows { get; set; } = new List<GpuLayoutRow>();
    }

    public sealed class GpuCandidate
    {
        public string Key { get; set; } = "";
        public string Name { get; set; } = "";
        public long Size { get; set; }

        /// <summary>0〜1。</summary>
        public double Score { get; set; }
    }

    public enum GpuRowState
    {
        Match,
        Note,

        /// <summary>C++ では別の位置にある（ずれ）。</summary>
        Shifted,

        /// <summary>位置は同じだが、型か大きさが違う。</summary>
        TypeMismatch,

        /// <summary>C++ のその位置に何も無い（C++ の方が小さい・途中にまたがっている）。</summary>
        Missing,

        /// <summary>HLSL の隙間に入っている C++ の詰め物（問題なし）。</summary>
        Padding,

        /// <summary>HLSL の隙間に入っている、詰め物ではない C++ のメンバ（シェーダーからは読まれない）。</summary>
        Unused,

        /// <summary>大きさの行。</summary>
        Size,
    }

    public sealed class GpuLayoutRow
    {
        public GpuRowState State { get; set; }

        /// <summary>HLSL での位置（バイト）。C++ だけの行は C++ の位置。</summary>
        public long Offset { get; set; }
        public long Size { get; set; }

        /// <summary>cbuffer のレジスタの書き方（"c2.w"）。StructuredBuffer では空。</summary>
        public string Register { get; set; } = "";

        /// <summary>HLSL の宣言（"float3 m_ambient"）。</summary>
        public string Hlsl { get; set; } = "";

        /// <summary>同じ位置の C++ のメンバ（"Vector3 ambient" など、複数なら「, 」区切り）。</summary>
        public string Cpp { get; set; } = "";

        /// <summary>C++ での位置（同じ名前のメンバが見つかったとき）。</summary>
        public long? CppOffset { get; set; }

        public string Note { get; set; } = "";

        /// <summary>大きさの行で、直したほうがよいもの（C++ の方が小さい・StructuredBuffer の要素の大きさが違う）。</summary>
        public bool IsSizeProblem { get; set; }

        public SourceLocation? HlslLocation { get; set; }
    }
}
