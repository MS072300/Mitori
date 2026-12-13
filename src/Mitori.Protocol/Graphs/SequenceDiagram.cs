using System.Collections.Generic;

namespace Mitori.Protocol.Graphs
{
    /// <summary>
    /// シーケンス図の依頼。カーソル位置の関数の中の呼び出しを、書いてある順に、呼んだ先の中まで指定の段数だけたどる。
    /// 縦に時間（呼ぶ順）、横にオブジェクト（player_ : Player など）を並べる。
    /// </summary>
    public sealed class SequenceDiagramRequest
    {
        public ParseRequest Parse { get; set; } = new ParseRequest();

        /// <summary>カーソル位置（1 始まり）。関数名の上・呼び出しの上・関数の中。</summary>
        public int Line { get; set; }
        public int Column { get; set; }

        /// <summary>呼んだ先の中を何段たどるか（1 = 中心の関数の中の呼び出しだけ）。</summary>
        public int Depth { get; set; } = 2;

        /// <summary>演算子と、3 行以内でほかの関数を呼ばない関数（ゲッター・セッターなど）を省くか。</summary>
        public bool HideTrivial { get; set; } = true;

        /// <summary>矢印の上限。超えたら打ち切って Truncated を立てる。</summary>
        public int MaxMessages { get; set; } = 150;
    }

    public sealed class SequenceDiagramResult
    {
        public bool Succeeded { get; set; }
        public string? Message { get; set; }

        /// <summary>"GameScene::Update(float) のシーケンス図" など。</summary>
        public string Title { get; set; } = "";

        /// <summary>起点の関数のシグネチャ（"GameScene::Update(float)"）。コミュニケーション図の題に使う。</summary>
        public string Subject { get; set; } = "";

        /// <summary>左から並べる順。最初が中心の関数のオブジェクト。</summary>
        public List<SequenceLifeline> Lifelines { get; set; } = new List<SequenceLifeline>();

        /// <summary>上から並べる順（呼ぶ順）。</summary>
        public List<SequenceMessage> Messages { get; set; } = new List<SequenceMessage>();

        public bool Truncated { get; set; }

        /// <summary>省いた細かい関数の呼び出しの数。</summary>
        public int HiddenTrivialCount { get; set; }

        public int ParseErrorCount { get; set; }
        public string? Scope { get; set; }
        public double ElapsedMilliseconds { get; set; }
    }

    /// <summary>横に並ぶ 1 本（オブジェクト、またはクラスに属さない関数のまとまり）。</summary>
    public sealed class SequenceLifeline
    {
        public string Id { get; set; } = "";

        /// <summary>"player_"・"this"・"enemies_[i]"。クラスそのもの（static・グローバル関数）なら空。</summary>
        public string Name { get; set; } = "";

        /// <summary>"Player"。グローバル関数なら "（関数）"。</summary>
        public string TypeName { get; set; } = "";
    }

    /// <summary>矢印 1 本（呼び出し 1 つ）。</summary>
    public sealed class SequenceMessage
    {
        /// <summary>"1"・"1.2"・"2.1.3"。上の段の番号 + 何番目か。</summary>
        public string Number { get; set; } = "";

        public string From { get; set; } = "";
        public string To { get; set; } = "";

        /// <summary>呼んでいる関数の名前（"Update"）。</summary>
        public string Name { get; set; } = "";

        /// <summary>呼んでいる関数の完全な名前（"Player::Update"）。</summary>
        public string FunctionName { get; set; } = "";

        /// <summary>呼んでいる行（前後の空白を除く）。</summary>
        public string Text { get; set; } = "";

        public SourceLocation? Location { get; set; }

        /// <summary>0 = 中心の関数の中の呼び出し、1 = その先の中、…。</summary>
        public int Depth { get; set; }

        /// <summary>この呼び出しの中で起きる最後の矢印の番号（Messages の添え字）。中で何も呼ばなければ自分。活性区間の長さに使う。</summary>
        public int EndIndex { get; set; }

        /// <summary>if・switch・?: などの中（毎回は呼ばないかもしれない）。</summary>
        public bool Conditional { get; set; }

        /// <summary>ループの中（何回も呼ぶ）。</summary>
        public bool InLoop { get; set; }

        /// <summary>中をたどらなかった理由（"段数の上限"・"再帰" など）。たどった・中で何も呼ばないなら空。</summary>
        public string NotExpanded { get; set; } = "";
    }

    /// <summary>
    /// 構造図（ストラクチャチャート）の依頼。main（WinMain）から、呼ぶ関数を上から下へ、書いてある順に指定の段数だけたどる。
    /// カーソル位置は使わず、索引だけで作る。
    /// </summary>
    public sealed class StructureChartRequest
    {
        /// <summary>始める関数の名前（"Game::Run" など）。空なら WinMain・wWinMain・main。</summary>
        public string RootName { get; set; } = "";

        public int Depth { get; set; } = 3;
        public bool HideTrivial { get; set; } = true;
        public int MaxNodes { get; set; } = 60;
    }

    public sealed class StructureChartResult
    {
        public bool Succeeded { get; set; }
        public string? Message { get; set; }
        public Graph? Graph { get; set; }
        public string? RootId { get; set; }
        public bool Truncated { get; set; }
        public int HiddenTrivialCount { get; set; }
        public double ElapsedMilliseconds { get; set; }
    }

    /// <summary>フォルダ単位の依存図の依頼。#include をフォルダごとにまとめる。索引だけで作る。</summary>
    public sealed class FolderGraphRequest
    {
        /// <summary>.sln のパス。この .sln のフォルダを一番上として、フォルダを分ける。</summary>
        public string SolutionFile { get; set; } = "";

        /// <summary>何段目のフォルダまで分けるか（1 = Engine・Game、2 = Engine/Graphics・Engine/Audio）。</summary>
        public int Depth { get; set; } = 1;

        /// <summary>.sln のフォルダの外（External など）も出すか。</summary>
        public bool ShowOutside { get; set; }
    }

    public sealed class FolderGraphResult
    {
        public bool Succeeded { get; set; }
        public string? Message { get; set; }
        public Graph? Graph { get; set; }

        /// <summary>互いに #include し合っているフォルダの組（"Engine ⇄ Game"）。</summary>
        public List<string> Cycles { get; set; } = new List<string>();

        public double ElapsedMilliseconds { get; set; }
    }
}
