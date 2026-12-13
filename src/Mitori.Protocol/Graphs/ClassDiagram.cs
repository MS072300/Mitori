namespace Mitori.Protocol.Graphs
{
    /// <summary>
    /// クラス図の依頼。カーソル位置のクラスを中心に、継承とメンバの型をたどって範囲を決める。
    /// </summary>
    /// <remarks>
    /// 全クラスを出すと大きなプロジェクトでは読めない図になるので、「中心から何段たどるか」で範囲を指定する。
    /// 親クラス（基底）は、中心を理解するのに必ず要るので、段数に関係なく最後までたどる。
    /// </remarks>
    public sealed class ClassDiagramRequest
    {
        public ParseRequest Parse { get; set; } = new ParseRequest();

        /// <summary>カーソル位置（1 始まり、列は文字単位）。クラス名の上、またはメンバ関数の中など。</summary>
        public int Line { get; set; }
        public int Column { get; set; }

        /// <summary>中心にするクラスのキー（ノード ID）。指定すればカーソル位置より優先する（詳細欄の「中心にする」で使う）。</summary>
        public string? ClassKey { get; set; }

        /// <summary>派生クラスを何段たどるか。0 なら出さない。</summary>
        public int DerivedDepth { get; set; } = 2;

        /// <summary>メンバ変数の型（持っているクラス）を何段たどるか。0 なら出さない。</summary>
        public int MemberDepth { get; set; } = 1;

        /// <summary>図に出すクラスの上限。超えた分は出さず、Truncated を立てる。</summary>
        public int MaxNodes { get; set; } = 40;

        /// <summary>区切り（メンバ変数 / メンバ関数）ごとに出すメンバの上限。中心のクラスにもかける。</summary>
        public int MaxMembersPerSection { get; set; } = 12;

        public ClassDiagramStyle Style { get; set; } = ClassDiagramStyle.Simple;

        /// <summary>
        /// 依存（メンバとしては持たず、引数・戻り値・関数の中で使うだけ）の線をどこまで出すか。
        /// 出すときは、中心のクラスが使っているクラスも図に足す。参照を集め直すので少し重い。
        /// </summary>
        public DependencyLines Dependencies { get; set; } = DependencyLines.None;
    }

    /// <summary>メンバの書き方。</summary>
    public enum DependencyLines
    {
        /// <summary>出さない。</summary>
        None,

        /// <summary>中心のクラスが使う・中心のクラスを使う線だけ。</summary>
        Center,

        /// <summary>図に出ているクラスどうしすべて（線がとても多くなる）。</summary>
        All,
    }

    public enum ClassDiagramStyle
    {
        /// <summary>
        /// しくみ: 仕組みが分かる程度に省略する。例: "hp : int"、"inventory : Weapon[]"、"Update(dt) override"。
        /// 型の名前空間・const・ポインタ・スマートポインタは省き、デストラクタや = default / = delete の関数は出さない。
        /// </summary>
        Simple,

        /// <summary>コード: C++ の宣言のまま。例: "std::vector&lt;std::unique_ptr&lt;Weapon&gt;&gt; inventory_"、"virtual void Update(float dt) const override"。</summary>
        Code,
    }

    public sealed class ClassDiagramResult
    {
        public bool Succeeded { get; set; }

        /// <summary>失敗したときの理由。</summary>
        public string? Message { get; set; }

        public Graph? Graph { get; set; }

        /// <summary>中心にしたクラスのノード ID。</summary>
        public string? RootId { get; set; }

        /// <summary>MaxNodes に達して、出さなかったクラスがあるか。</summary>
        public bool Truncated { get; set; }

        public int ParseErrorCount { get; set; }

        /// <summary>クラスを探した範囲の説明。</summary>
        public string? Scope { get; set; }

        public double ElapsedMilliseconds { get; set; }
    }
}
