using System.Collections.Generic;

namespace Mitori.Protocol.Performance
{
    /// <summary>
    /// メインループから毎フレーム呼ばれる関数の中の、重い処理（GPU のリソースを作る・シェーダーのコンパイル・ファイルを読む・new など）を探す依頼。
    /// 索引（プロジェクト全体）だけで調べる。
    /// </summary>
    public sealed class FrameCostRequest
    {
    }

    public sealed class FrameCostResult
    {
        public bool Succeeded { get; set; }
        public string? Message { get; set; }
        public string? Scope { get; set; }
        public double ElapsedMilliseconds { get; set; }

        /// <summary>メインループ（見つからなければ、名前で選んだ Update・Draw の関数）。</summary>
        public List<FrameRootInfo> Roots { get; set; } = new List<FrameRootInfo>();

        /// <summary>メインループが見つからず、名前（Update・Draw など）で選んだ。</summary>
        public bool GuessedRoots { get; set; }

        /// <summary>毎フレーム（か、条件しだいで）呼ばれる関数の数。</summary>
        public int ReachedFunctions { get; set; }

        /// <summary>そのうち毎フレーム必ず呼ばれる関数の数。</summary>
        public int EveryFrameFunctions { get; set; }

        /// <summary>重いものが先。</summary>
        public List<FrameCostFinding> Findings { get; set; } = new List<FrameCostFinding>();
    }

    public sealed class FrameRootInfo
    {
        public string Function { get; set; } = "";
        public SourceLocation? Location { get; set; }
        public string Reason { get; set; } = "";
    }

    public enum FrameCostState
    {
        /// <summary>条件しだいで呼ばれる、軽めのもの（参考）。</summary>
        Info,

        /// <summary>気をつける（条件しだいで重いもの、毎フレームの new など）。</summary>
        Warning,

        /// <summary>毎フレーム必ず、重い処理をしている。</summary>
        Problem,
    }

    public sealed class FrameCostFinding
    {
        public FrameCostState State { get; set; }

        /// <summary>"GPU のリソースを作る"・"シェーダーのコンパイル"・"ファイルを読む"・"OS のオブジェクトを作る"・"メモリの確保"・"デバッグ出力"。</summary>
        public string Kind { get; set; } = "";

        /// <summary>呼んでいるもの（"CreateCommittedResource"・"new"）。</summary>
        public string Call { get; set; } = "";

        /// <summary>重い処理を書いている関数（"Model::Draw"）。</summary>
        public string Function { get; set; } = "";

        /// <summary>その行の書き出し。</summary>
        public string Text { get; set; } = "";

        public SourceLocation? Location { get; set; }

        /// <summary>毎フレーム必ず通る（途中に条件が無い）。</summary>
        public bool EveryFrame { get; set; }

        /// <summary>途中にループがあり、1 フレームに何回も通る。</summary>
        public bool InLoop { get; set; }

        /// <summary>メインループからここまでの呼び出しの道すじ（最初がメインループの関数）。</summary>
        public List<FrameStep> Path { get; set; } = new List<FrameStep>();

        public string Explanation { get; set; } = "";
    }

    public sealed class FrameStep
    {
        /// <summary>呼んでいる関数。</summary>
        public string Function { get; set; } = "";

        /// <summary>呼んでいる所（次の関数を呼ぶ行）。</summary>
        public SourceLocation? Location { get; set; }

        /// <summary>この呼び出しが条件の中か。</summary>
        public bool Conditional { get; set; }

        /// <summary>この呼び出しがループの中か。</summary>
        public bool InLoop { get; set; }
    }
}
