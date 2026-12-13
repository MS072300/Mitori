namespace Mitori.Protocol.Symbols
{
    public enum SymbolKind
    {
        Unknown,
        Namespace,
        Class,
        Struct,
        Union,
        Enum,
        EnumConstant,
        Function,
        Method,
        Constructor,
        Destructor,
        ConversionFunction,
        Field,
        Variable,
        Parameter,
        Typedef,
        TypeAlias,
        ClassTemplate,
        ClassTemplatePartialSpecialization,
        FunctionTemplate,
        Macro,
    }

    /// <summary>
    /// シンボル表の 1 行。宣言 1 つにつき 1 つ。
    /// </summary>
    public sealed class SymbolInfo
    {
        /// <summary>
        /// USR (Unified Symbol Resolution)。同じシンボルなら、どの .cpp から見ても同じ文字列になる。
        /// ファイルをまたいだ追跡はすべてこれをキーにする。名前は重複する（オーバーロード等）ので使わない。
        /// </summary>
        public string Usr { get; set; } = "";

        public string Name { get; set; } = "";

        /// <summary>"Game::Player::Update" のような完全修飾名。</summary>
        public string QualifiedName { get; set; } = "";

        public SymbolKind Kind { get; set; }

        public SourceLocation? Location { get; set; }

        /// <summary>定義か（関数なら本体あり、クラスなら { } あり）。false なら前方宣言。</summary>
        public bool IsDefinition { get; set; }

        /// <summary>外側のシンボル（クラスのメンバならそのクラス）の USR。最上位なら null。</summary>
        public string? ParentUsr { get; set; }
    }
}
