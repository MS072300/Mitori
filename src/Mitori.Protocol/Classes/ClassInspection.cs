using System.Collections.Generic;

namespace Mitori.Protocol.Classes
{
    /// <summary>
    /// カーソル位置のクラスについて、仮想関数（オーバーライド一覧）とメモリ配置を調べる依頼。
    /// </summary>
    public sealed class ClassInspectionRequest
    {
        public ParseRequest Parse { get; set; } = new ParseRequest();

        /// <summary>カーソル位置（1 始まり、列は文字単位）。クラス名の上、メンバ関数の中、仮想関数の名前の上など。</summary>
        public int Line { get; set; }
        public int Column { get; set; }
    }

    public sealed class ClassInspectionResult
    {
        public bool Succeeded { get; set; }

        /// <summary>失敗したときの理由。</summary>
        public string? Message { get; set; }

        /// <summary>"Game::Player" のような完全修飾名。</summary>
        public string ClassName { get; set; } = "";

        public SourceLocation? ClassLocation { get; set; }

        /// <summary>
        /// このクラスから見える仮想関数（仮想関数表の 1 枠ずつ）。基底から受け継いだものも含む。
        /// 並びは、基底クラスの分が先、このクラスで増やした分が後。
        /// </summary>
        public List<VirtualFunctionInfo> VirtualFunctions { get; set; } = new List<VirtualFunctionInfo>();

        /// <summary>カーソルが仮想関数の上にあったとき、その枠の Slot。一覧でその行を選ぶのに使う。</summary>
        public string? FocusSlot { get; set; }

        /// <summary>間違いの可能性があるところ（デストラクタが virtual でない、引数違いで上書きになっていない など）。</summary>
        public List<ClassWarning> Warnings { get; set; } = new List<ClassWarning>();

        /// <summary>メモリ配置。出せないとき（テンプレートなど）は null で、理由は LayoutUnavailableReason。</summary>
        public MemoryLayoutInfo? Layout { get; set; }

        public string? LayoutUnavailableReason { get; set; }

        public int ParseErrorCount { get; set; }

        /// <summary>派生クラスを探した範囲の説明。</summary>
        public string? Scope { get; set; }

        public double ElapsedMilliseconds { get; set; }
    }

    /// <summary>このクラスでの、その仮想関数の扱い。</summary>
    public enum VirtualFunctionState
    {
        /// <summary>このクラスで初めて virtual にした（新しい枠）。</summary>
        Introduced,

        /// <summary>このクラスで上書きしている。</summary>
        Overridden,

        /// <summary>上書きしていない。基底の実装をそのまま使う。</summary>
        Inherited,

        /// <summary>書いていないが、コンパイラが作ったもので上書きされる（デストラクタ）。</summary>
        ImplicitlyOverridden,
    }

    public sealed class VirtualFunctionInfo
    {
        /// <summary>枠の識別子（最初に virtual にした関数の USR。デストラクタは "~"）。</summary>
        public string Slot { get; set; } = "";

        /// <summary>"Update(float)" のような、名前と引数の型。</summary>
        public string Name { get; set; } = "";

        /// <summary>このクラスから見た実装の宣言（"virtual void Update(float dt) override" など）。</summary>
        public string Signature { get; set; } = "";

        /// <summary>最初に virtual にしたクラス。</summary>
        public string IntroducedIn { get; set; } = "";

        /// <summary>このクラスで呼ばれる実装を持つクラス。</summary>
        public string ImplementedIn { get; set; } = "";

        public VirtualFunctionState State { get; set; }

        /// <summary>実装が純粋仮想（= 0）のまま。このクラスは抽象クラスになる。</summary>
        public bool IsPure { get; set; }

        /// <summary>上書きしているのに override と書いていない。</summary>
        public bool MissingOverrideKeyword { get; set; }

        public bool IsFinal { get; set; }

        /// <summary>実装の場所（ダブルクリックで飛ぶ先）。</summary>
        public SourceLocation? Location { get; set; }

        /// <summary>このクラスの派生クラスのうち、この関数を上書きしているもの（解析範囲内）。</summary>
        public List<OverriderInfo> Overriders { get; set; } = new List<OverriderInfo>();
    }

    public sealed class OverriderInfo
    {
        public string ClassName { get; set; } = "";
        public SourceLocation? Location { get; set; }
    }

    public sealed class ClassWarning
    {
        public string Message { get; set; } = "";
        public SourceLocation? Location { get; set; }
    }

    /// <summary>
    /// クラスのメモリ配置。解析は clang-cl（MSVC と同じ規則）で行うので、MSVC でビルドしたときの配置と一致する。
    /// </summary>
    public sealed class MemoryLayoutInfo
    {
        /// <summary>sizeof（バイト）。</summary>
        public long Size { get; set; }

        /// <summary>alignof（バイト）。</summary>
        public long Alignment { get; set; }

        /// <summary>パディング（どのメンバにも使われていないバイト）の合計。基底クラスの中の分も含む。</summary>
        public long PaddingBytes { get; set; }

        /// <summary>このクラスのメンバ変数を大きい順（境界の大きい順）に並べ替えたときの sizeof。今より小さくならなければ null。</summary>
        public long? ReorderedSize { get; set; }

        /// <summary>ポインタの大きさ（x64 なら 8）。</summary>
        public int PointerSize { get; set; }

        /// <summary>先頭から順に。基底クラス・無名 union の中身は Depth を 1 つ深くして、その直後に並ぶ。</summary>
        public List<LayoutEntry> Entries { get; set; } = new List<LayoutEntry>();
    }

    public enum LayoutEntryKind
    {
        Base,
        VirtualBase,
        Field,
        BitField,

        /// <summary>無名の struct / union。中身が後ろに続く。</summary>
        AnonymousRecord,

        /// <summary>仮想関数表へのポインタ（コンパイラが足す）。</summary>
        VfPtr,

        /// <summary>仮想基底クラスの位置表へのポインタ（コンパイラが足す）。</summary>
        VbPtr,

        /// <summary>境界合わせのための隙間。</summary>
        Padding,
    }

    public sealed class LayoutEntry
    {
        /// <summary>クラスの先頭からの位置（バイト）。</summary>
        public long Offset { get; set; }

        /// <summary>大きさ（バイト）。ビットフィールドは、使っているバイトを切り上げた値。</summary>
        public long Size { get; set; }

        public long Alignment { get; set; }

        /// <summary>入れ子の深さ。0 がこのクラス直下。</summary>
        public int Depth { get; set; }

        public LayoutEntryKind Kind { get; set; }

        public string Name { get; set; } = "";

        /// <summary>型（C++ の書き方のまま）。</summary>
        public string TypeName { get; set; } = "";

        /// <summary>ビットフィールドの、Offset のバイト内での開始ビット。</summary>
        public int? BitOffset { get; set; }

        public int? BitWidth { get; set; }

        /// <summary>基底クラス・無名 struct のように、中身が後ろに続く行か。図ではこの行ではなく中身を描く。</summary>
        public bool IsContainer { get; set; }

        public SourceLocation? Location { get; set; }
    }
}
