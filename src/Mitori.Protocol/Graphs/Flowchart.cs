using System.Collections.Generic;

namespace Mitori.Protocol.Graphs
{
    /// <summary>
    /// フローチャートの依頼。カーソル位置の関数（カーソルを含む関数の定義）の処理の流れを図にする。
    /// </summary>
    public sealed class FlowchartRequest
    {
        public ParseRequest Parse { get; set; } = new ParseRequest();

        /// <summary>カーソル位置（1 始まり、列は文字単位）。関数の中か、関数名の上。</summary>
        public int Line { get; set; }
        public int Column { get; set; }

        /// <summary>
        /// 分岐の無い文の並びを 1 つの箱にまとめるか。まとめないと、1 文 1 箱になる（細かい流れを追いたいとき）。
        /// </summary>
        public bool MergeStatements { get; set; } = true;

        /// <summary>図に出す箱の上限。超える関数は描かない（大きすぎて読めないため）。</summary>
        public int MaxNodes { get; set; } = 400;
    }

    public sealed class FlowchartResult
    {
        public bool Succeeded { get; set; }
        public string? Message { get; set; }
        public Graph? Graph { get; set; }

        /// <summary>描いた関数の複雑さ。</summary>
        public Metrics.FunctionMetrics? Metrics { get; set; }

        /// <summary>同じ関数の N-S チャート（上から順の箱）。フローチャートと同じ解析から作る。</summary>
        public List<NsBlock> NsChart { get; set; } = new List<NsBlock>();

        public int ParseErrorCount { get; set; }
        public double ElapsedMilliseconds { get; set; }
    }

    /// <summary>
    /// N-S チャートの箱 1 つ。
    /// Kind: "stmt"（処理。Text に複数行）・"if"（Branches が はい / いいえ）・"switch"（Branches が case ごと）・
    /// "loop"（前判定。Text が条件、Body が中身）・"doloop"（後判定）・"try"（Body が try の中、Branches が catch）・"exit"（return・break・continue・throw）。
    /// </summary>
    public sealed class NsBlock
    {
        public string Kind { get; set; } = "stmt";
        public string Text { get; set; } = "";

        /// <summary>省略していない文（マウスを乗せると出す）。</summary>
        public string FullText { get; set; } = "";

        public SourceLocation? Location { get; set; }
        public int FirstLine { get; set; }
        public int LastLine { get; set; }
        public List<NsBlock> Body { get; set; } = new List<NsBlock>();
        public List<NsBranch> Branches { get; set; } = new List<NsBranch>();
    }

    public sealed class NsBranch
    {
        public string Label { get; set; } = "";
        public List<NsBlock> Blocks { get; set; } = new List<NsBlock>();
    }

    /// <summary>
    /// #include グラフの依頼。今のファイルが #include しているファイル（下）と、今のファイルを #include しているファイル（上）。
    /// </summary>
    public sealed class IncludeGraphRequest
    {
        public ParseRequest Parse { get; set; } = new ParseRequest();

        /// <summary>#include している先を何段たどるか。0 なら出さない。</summary>
        public int DownDepth { get; set; } = 2;

        /// <summary>#include している元（このファイルを #include しているファイル）を何段たどるか。プロジェクトの索引から探す。</summary>
        public int UpDepth { get; set; } = 2;

        /// <summary>標準ライブラリ・Windows SDK などシステムヘッダも出すか（出すときも、その中までは たどらない）。</summary>
        public bool ShowSystemHeaders { get; set; } = true;

        public int MaxNodes { get; set; } = 80;
    }

    public sealed class IncludeGraphResult
    {
        public bool Succeeded { get; set; }
        public string? Message { get; set; }
        public Graph? Graph { get; set; }

        /// <summary>MaxNodes に達して、出さなかったファイルがあるか。</summary>
        public bool Truncated { get; set; }

        /// <summary>今のファイルをコンパイルすると読むファイルの数（システムヘッダも含む）。</summary>
        public int TotalFiles { get; set; }

        /// <summary>そのうちシステムヘッダでないもの。</summary>
        public int UserFiles { get; set; }

        public int ParseErrorCount { get; set; }
        public string? Scope { get; set; }
        public double ElapsedMilliseconds { get; set; }
    }
}

namespace Mitori.Protocol.Metrics
{
    /// <summary>今のファイルで定義している関数の、複雑さの一覧の依頼。</summary>
    public sealed class FunctionMetricsRequest
    {
        public ParseRequest Parse { get; set; } = new ParseRequest();
    }

    public sealed class FunctionMetricsResult
    {
        public bool Succeeded { get; set; }
        public string? Message { get; set; }

        /// <summary>定義している順。</summary>
        public List<FunctionMetrics> Functions { get; set; } = new List<FunctionMetrics>();

        public int ParseErrorCount { get; set; }
        public double ElapsedMilliseconds { get; set; }
    }

    /// <summary>関数 1 つの複雑さ。</summary>
    public sealed class FunctionMetrics
    {
        /// <summary>"GameScene::Update" など。</summary>
        public string Name { get; set; } = "";

        /// <summary>"GameScene::Update(float)" など。オーバーロードの見分け用。</summary>
        public string Signature { get; set; } = "";

        public SourceLocation? Location { get; set; }

        /// <summary>
        /// 循環的複雑度（McCabe）。1 + 分岐の数（if・for・while・do・範囲 for・case・catch・?:・&amp;&amp;・||）。
        /// 「この関数を通る道筋が何通りあるか」の目安で、全部の道を試すのに要るテストの数の下限でもある。
        /// </summary>
        public int Complexity { get; set; }

        /// <summary>if・ループ・switch・try の入れ子の深さの最大。</summary>
        public int MaxNesting { get; set; }

        /// <summary>関数の本体の行数（空行・コメントも含む）。</summary>
        public int Lines { get; set; }

        public int Parameters { get; set; }

        /// <summary>return の数。</summary>
        public int Returns { get; set; }
    }
}
