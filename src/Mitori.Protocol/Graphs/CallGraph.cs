namespace Mitori.Protocol.Graphs
{
    /// <summary>
    /// 呼び出しグラフの依頼。カーソル位置の関数を中心に、「誰がこれを呼ぶか」（上）と「これが何を呼ぶか」（下）を、指定した段数だけたどる。
    /// </summary>
    public sealed class CallGraphRequest
    {
        public ParseRequest Parse { get; set; } = new ParseRequest();

        /// <summary>カーソル位置（1 始まり、列は文字単位）。関数名の上、呼び出しの上、または関数の中。</summary>
        public int Line { get; set; }
        public int Column { get; set; }

        /// <summary>呼ぶ側（呼び出し元）を何段たどるか。0 なら出さない。</summary>
        public int CallerDepth { get; set; } = 2;

        /// <summary>呼ばれる側（呼び出し先）を何段たどるか。0 なら出さない。</summary>
        public int CalleeDepth { get; set; } = 2;

        /// <summary>
        /// 仮想関数の呼び出しを、派生クラスの上書きした関数までつなぐか。
        /// Entity::Update() の呼び出しは、実行時には Player::Update() や Enemy::Update() に行くことがある。
        /// </summary>
        public bool FollowVirtual { get; set; } = true;

        /// <summary>
        /// 細かい関数を省くか: 演算子（operator+ など）と、3 行以内でほかの関数を呼ばない関数（ゲッター・セッターなど）。
        /// Update() のような関数は 100 個近い関数を呼ぶことがあり、全部出すと流れが埋もれる。中心の関数は省かない。
        /// </summary>
        public bool HideTrivial { get; set; } = true;

        /// <summary>図に出す関数の上限。超えた分は出さず、Truncated を立てる。</summary>
        public int MaxNodes { get; set; } = 40;
    }

    public sealed class CallGraphResult
    {
        public bool Succeeded { get; set; }

        /// <summary>失敗したときの理由。</summary>
        public string? Message { get; set; }

        public Graph? Graph { get; set; }

        /// <summary>中心にした関数のノード ID（USR）。</summary>
        public string? RootId { get; set; }

        /// <summary>MaxNodes に達して、出さなかった関数があるか。</summary>
        public bool Truncated { get; set; }

        /// <summary>HideTrivial で省いた関数のうち、図に出ている関数から呼ばれていたものの数。</summary>
        public int HiddenTrivialCount { get; set; }

        public int ParseErrorCount { get; set; }

        /// <summary>呼び出しを探した範囲の説明。</summary>
        public string? Scope { get; set; }

        public double ElapsedMilliseconds { get; set; }
    }
}
