namespace Mitori.Protocol.Symbols
{
    /// <summary>
    /// 参照の種類。段階 0 で決めておく設計の 1 つ目。
    /// 後から足すと解析部分を全部見直すことになるので、最初から全部の種類を持たせておく。
    /// </summary>
    public enum ReferenceKind
    {
        /// <summary>前方宣言など、定義ではない宣言。</summary>
        Declaration,

        /// <summary>定義（関数本体、クラス本体、変数の定義）。</summary>
        Definition,

        /// <summary>値を読むだけ。 y = x; の x</summary>
        Read,

        /// <summary>値を上書きするだけ。 x = 1; の x</summary>
        Write,

        /// <summary>読んでから書く。 x += 1; x++; の x</summary>
        ReadWrite,

        /// <summary>関数・メソッドの呼び出し。</summary>
        Call,

        /// <summary>アドレスや参照を取る。 &amp;x や、非 const 参照引数への受け渡し。以降の読み書きは追えなくなる。</summary>
        AddressOf,

        /// <summary>型として使われている。 Player p; の Player</summary>
        TypeUsage,

        /// <summary>派生クラスでのオーバーライド、または基底クラスとしての指定。</summary>
        Override,
    }

    /// <summary>
    /// 参照 1 つ。「どのシンボルが、どこで、どう使われたか」。
    /// 追跡・書き込み箇所の絞り込み・呼び出しグラフは、すべてこのリストを絞り込んで作る。
    /// </summary>
    public sealed class SymbolReference
    {
        /// <summary>参照されているシンボルの USR。</summary>
        public string Usr { get; set; } = "";

        public ReferenceKind Kind { get; set; }

        public SourceLocation Location { get; set; } = new SourceLocation();

        /// <summary>
        /// この参照が書かれている関数（またはクラス）の USR。
        /// Call の参照をこれでまとめると「誰が誰を呼んでいるか」= 呼び出しグラフになる。
        /// </summary>
        public string? ContainerUsr { get; set; }

        /// <summary>ContainerUsr の表示用の名前。"Game::Player::Update" など。</summary>
        public string? ContainerName { get; set; }

        /// <summary>参照がある行のソースコード（前後の空白を除く）。一覧での表示用。</summary>
        public string? LineText { get; set; }

        /// <summary>
        /// その場所で値を読むための式（変数・メンバ変数の参照のみ）。"p.hp" "pp->hp" "hp" など。
        /// デバッガで値を記録するときに、この式をその行の文脈で評価する。
        /// </summary>
        public string? AccessExpression { get; set; }
    }
}
