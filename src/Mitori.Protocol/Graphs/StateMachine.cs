using System.Collections.Generic;

namespace Mitori.Protocol.Graphs
{
    /// <summary>
    /// 状態遷移図の依頼。状態を表す enum（Behavior・State・Phase など）について、
    /// 今のファイルの中の「switch (behavior_) の case」と「behavior_ = Behavior::kRush;」を集めて図にする。
    /// </summary>
    public sealed class StateMachineRequest
    {
        public ParseRequest Parse { get; set; } = new ParseRequest();

        /// <summary>カーソル位置（1 始まり）。enum の上・状態の変数の上・switch の中なら、その enum を描く。</summary>
        public int Line { get; set; }
        public int Column { get; set; }

        /// <summary>描く enum の USR。null ならカーソル位置から決める（決まらなければ、遷移のいちばん多い enum）。</summary>
        public string? EnumUsr { get; set; }

        /// <summary>状態の外から遷移させる関数（当たり判定の OnCollision など）も箱にして出すか。</summary>
        public bool ShowEvents { get; set; } = true;
    }

    public sealed class StateMachineResult
    {
        public bool Succeeded { get; set; }
        public string? Message { get; set; }
        public Graph? Graph { get; set; }

        /// <summary>描いた enum。</summary>
        public string? EnumUsr { get; set; }
        public string? EnumName { get; set; }

        /// <summary>このファイルで状態として使っている enum の一覧（切り替え用）。遷移の多い順。</summary>
        public List<StateMachineCandidate> Candidates { get; set; } = new List<StateMachineCandidate>();

        /// <summary>
        /// 状態を入れている変数（switch で分けている変数を先に）。デバッガで止まったときに今の状態を読むのに使う。
        /// </summary>
        public List<StateVariable> Variables { get; set; } = new List<StateVariable>();

        public List<StateMachineFinding> Findings { get; set; } = new List<StateMachineFinding>();

        public int ParseErrorCount { get; set; }
        public double ElapsedMilliseconds { get; set; }
    }

    public sealed class StateMachineCandidate
    {
        public string Usr { get; set; } = "";

        /// <summary>Boss::Behavior のような名前。</summary>
        public string Name { get; set; } = "";

        public int Transitions { get; set; }
        public int Switches { get; set; }
    }

    public sealed class StateVariable
    {
        /// <summary>behavior_ のような名前。</summary>
        public string Name { get; set; } = "";

        /// <summary>メンバ変数なら、そのクラスの名前。</summary>
        public string? ClassName { get; set; }

        /// <summary>switch で分けている回数（多いほど「今の状態」を表す変数らしい）。</summary>
        public int Switches { get; set; }

        /// <summary>前の状態（preBehavior_ など）・予約（behaviorRequest_）か。今の状態の表示には使わない。</summary>
        public bool IsAuxiliary { get; set; }
    }

    public enum StateMachineLevel
    {
        Info,
        Warning,
        Problem,
    }

    public sealed class StateMachineFinding
    {
        public StateMachineLevel Level { get; set; }
        public string Message { get; set; } = "";

        /// <summary>関係する状態の箱（図の中で選ぶ）。</summary>
        public string? NodeId { get; set; }

        public SourceLocation? Location { get; set; }
    }
}
