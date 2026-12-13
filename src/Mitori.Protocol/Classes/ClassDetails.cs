using System.Collections.Generic;

namespace Mitori.Protocol.Classes
{
    /// <summary>
    /// クラス図で選んだクラスの詳細の依頼。図に出しきれない情報（メンバ全部、どこで持たれ・作られ・使われているか）を返す。
    /// </summary>
    public sealed class ClassDetailsRequest
    {
        /// <summary>クラス図を作ったときと同じファイル（解析の起点）。</summary>
        public ParseRequest Parse { get; set; } = new ParseRequest();

        /// <summary>クラスのキー（クラス図のノード ID）。</summary>
        public string ClassKey { get; set; } = "";
    }

    public sealed class ClassDetailsResult
    {
        public bool Succeeded { get; set; }
        public string? Message { get; set; }

        public string Key { get; set; } = "";
        public string Name { get; set; } = "";
        public string QualifiedName { get; set; } = "";

        /// <summary>"class" / "struct" / "template"。</summary>
        public string Kind { get; set; } = "";
        public bool IsAbstract { get; set; }
        public string Namespace { get; set; } = "";
        public SourceLocation? Location { get; set; }

        /// <summary>sizeof / alignof（MSVC と同じ規則）。テンプレートなど、決まらなければ null。</summary>
        public long? Size { get; set; }
        public long? Alignment { get; set; }

        public List<ClassLink> Bases { get; set; } = new List<ClassLink>();

        /// <summary>このクラスを直接継承しているクラス。</summary>
        public List<ClassLink> Derived { get; set; } = new List<ClassLink>();

        /// <summary>このクラスをメンバ変数として持っているクラス（Note はメンバ変数と持ち方）。</summary>
        public List<ClassLink> HeldBy { get; set; } = new List<ClassLink>();

        public List<MemberLine> Fields { get; set; } = new List<MemberLine>();
        public List<MemberLine> Methods { get; set; } = new List<MemberLine>();

        /// <summary>new / std::make_unique / std::make_shared で作っている所。</summary>
        public List<UsageLine> Creations { get; set; } = new List<UsageLine>();

        /// <summary>このクラスを使っている関数（型として書いている所を、関数ごとにまとめたもの）。多い順。</summary>
        public List<UsageGroup> Users { get; set; } = new List<UsageGroup>();

        /// <summary>使っている所の合計（このクラス自身のメンバ関数の中と、継承の指定は除く）。</summary>
        public int UsageCount { get; set; }

        public string? Scope { get; set; }
        public double ElapsedMilliseconds { get; set; }
    }

    /// <summary>ほかのクラスへのつながり 1 つ。Key があれば、そのクラスを中心にクラス図を描き直せる。</summary>
    public sealed class ClassLink
    {
        public string Name { get; set; } = "";
        public string? Key { get; set; }

        /// <summary>"protected 継承"、"player_（ポインタで持つ）" など。</summary>
        public string? Note { get; set; }
        public SourceLocation? Location { get; set; }
    }

    public sealed class MemberLine
    {
        public string Text { get; set; } = "";
        public SourceLocation? Location { get; set; }
    }

    public sealed class UsageLine
    {
        /// <summary>その場所を含む関数。</summary>
        public string? Container { get; set; }
        public string? LineText { get; set; }
        public SourceLocation? Location { get; set; }
    }

    public sealed class UsageGroup
    {
        public string Container { get; set; } = "";
        public int Count { get; set; }

        /// <summary>その関数の中で最初に使っている場所。</summary>
        public SourceLocation? Location { get; set; }
    }
}
