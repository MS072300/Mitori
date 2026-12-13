using System.Collections.Generic;

namespace Mitori.Protocol.Graphs
{
    /// <summary>
    /// 図のデータ構造。段階 0 で決めておく設計の 2 つ目。
    /// クラス図・フローチャート・呼び出しグラフ・#include グラフは、すべてこの形で表す。
    /// 描画（MSAGL）や書き出し（Mermaid, SVG）はこれを入力に取るだけにして、描画ライブラリに依存させない。
    /// </summary>
    public sealed class Graph
    {
        public string Title { get; set; } = "";

        /// <summary>何の図か（関数のシグネチャなど）。VS 側で別の図の題を作るときに使う（言葉によって語順が変わるので Title を置き換えない）。</summary>
        public string Subject { get; set; } = "";
        public GraphKind Kind { get; set; }
        public List<GraphNode> Nodes { get; set; } = new List<GraphNode>();
        public List<GraphEdge> Edges { get; set; } = new List<GraphEdge>();
    }

    public enum GraphKind
    {
        ClassDiagram,
        Flowchart,
        CallGraph,
        IncludeGraph,

        /// <summary>状態遷移図（状態 = 角丸、遷移 = 矢印と条件）。</summary>
        StateMachine,

        /// <summary>デバッガで止まったときのオブジェクト図（オブジェクト = 箱、ポインタ = 矢印）。</summary>
        ObjectGraph,
    }

    public enum NodeShape
    {
        /// <summary>普通の四角（処理）。</summary>
        Box,

        /// <summary>角丸（フローチャートの開始・終了）。</summary>
        Terminal,

        /// <summary>ひし形（分岐）。</summary>
        Diamond,

        /// <summary>区切り付きの四角（クラス図のクラス: 名前 / メンバ変数 / メンバ関数）。</summary>
        ClassBox,

        /// <summary>楕円（ファイルなど）。</summary>
        Ellipse,
    }

    public sealed class GraphNode
    {
        /// <summary>グラフ内で一意な ID。シンボルに対応するなら USR を使ってよい。</summary>
        public string Id { get; set; } = "";

        public string Label { get; set; } = "";

        public NodeShape Shape { get; set; }

        /// <summary>
        /// ClassBox の区切りごとの行。例: [ ["- int hp", "- float speed"], ["+ void Update()"] ]
        /// </summary>
        public List<List<string>> Sections { get; set; } = new List<List<string>>();

        /// <summary>Sections の各行に対応する場所（メンバの宣言など）。ダブルクリックで飛ぶ。無い行は null。</summary>
        public List<List<SourceLocation?>> SectionLocations { get; set; } = new List<List<SourceLocation?>>();

        /// <summary>ダブルクリックで飛ぶ先。</summary>
        public SourceLocation? Location { get; set; }

        /// <summary>対応するシンボル。フローチャートのノードのように、シンボルでないものは null。</summary>
        public string? Usr { get; set; }

        /// <summary>
        /// フローチャートのノードが占めるソースの行範囲（両端を含む）。
        /// デバッガで止まった行から「今どのノードにいるか」を引くのに使う。
        /// </summary>
        public int? FirstLine { get; set; }
        public int? LastLine { get; set; }

        /// <summary>複雑度など、図の種類ごとの追加情報。キーは自由。</summary>
        public Dictionary<string, string> Attributes { get; set; } = new Dictionary<string, string>();
    }

    public enum EdgeKind
    {
        /// <summary>フローチャートの流れ。</summary>
        Flow,

        /// <summary>関数呼び出し。</summary>
        Call,

        /// <summary>継承（白抜き三角の矢印）。</summary>
        Inheritance,

        /// <summary>コンポジション: 値・unique_ptr で持つ。持ち主と一緒に消える（黒ひし形）。</summary>
        Composition,

        /// <summary>集約: shared_ptr・ComPtr で共有して持つ（白ひし形）。</summary>
        Aggregation,

        /// <summary>関連: 生ポインタ・参照・weak_ptr で指しているだけ（矢印）。</summary>
        Association,

        /// <summary>#include。</summary>
        Include,

        /// <summary>仮想関数のオーバーライド。</summary>
        Override,

        /// <summary>依存: メンバとしては持たず、引数・戻り値・関数の中で使うだけ（点線の矢印）。</summary>
        Dependency,

        /// <summary>入れ子: 外側のクラス → その中で宣言した型（外側に ⊕ の印）。</summary>
        Nesting,
    }

    public sealed class GraphEdge
    {
        public string SourceId { get; set; } = "";
        public string TargetId { get; set; } = "";
        public EdgeKind Kind { get; set; }

        /// <summary>フローチャートの分岐の "true" / "false" など。</summary>
        public string? Label { get; set; }

        /// <summary>線の説明（マウスを乗せると出す）。どのメンバ変数か、どこで呼んでいるか、など。</summary>
        public string? Description { get; set; }

        /// <summary>線をダブルクリックしたときに飛ぶ先（メンバ変数の宣言、呼び出している行など）。</summary>
        public SourceLocation? Location { get; set; }
    }
}
