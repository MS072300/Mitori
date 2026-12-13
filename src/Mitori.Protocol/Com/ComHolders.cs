using System.Collections.Generic;

namespace Mitori.Protocol.Com
{
    /// <summary>プロジェクトのクラスが、COM オブジェクト（ID3D12Device など）をどう持っているかの一覧の依頼。索引を使う。</summary>
    public sealed class ComHoldersRequest
    {
    }

    public sealed class ComHoldersResult
    {
        public bool Succeeded { get; set; }
        public string? Message { get; set; }
        public string? Scope { get; set; }
        public double ElapsedMilliseconds { get; set; }

        /// <summary>気をつけるものが先。</summary>
        public List<ComHolder> Holders { get; set; } = new List<ComHolder>();
    }

    public enum ComHolderState
    {
        Ok,
        Note,
        Warning,
    }

    /// <summary>COM オブジェクトを持つメンバ変数 1 つ。</summary>
    public sealed class ComHolder
    {
        public string ClassName { get; set; } = "";
        public string ClassKey { get; set; } = "";
        public string Member { get; set; } = "";

        /// <summary>インターフェースの名前（"ID3D12Resource"）。</summary>
        public string Interface { get; set; } = "";

        /// <summary>宣言の型（"Microsoft::WRL::ComPtr&lt;ID3D12Resource&gt;"）。</summary>
        public string TypeText { get; set; } = "";

        public bool IsComPtr { get; set; }
        public bool IsStatic { get; set; }

        /// <summary>配列・vector などで複数持つ。</summary>
        public bool IsMany { get; set; }

        /// <summary>持ち方の一言（"ComPtr（自動で Release）"、"生ポインタ・借りている" など）。</summary>
        public string HoldText { get; set; } = "";

        public ComHolderState State { get; set; }
        public string Note { get; set; } = "";

        public SourceLocation? Location { get; set; }

        /// <summary>作っている・Release・Get() から受け取る などの所。</summary>
        public List<ComEvidence> Evidence { get; set; } = new List<ComEvidence>();
    }

    public sealed class ComEvidence
    {
        /// <summary>"作る" / "Release" / "AddRef" / "借りる" / "Detach" / "&amp; で渡す"。</summary>
        public string Kind { get; set; } = "";
        public SourceLocation Location { get; set; } = new SourceLocation();
        public string LineText { get; set; } = "";
        public string? Function { get; set; }
    }
}
