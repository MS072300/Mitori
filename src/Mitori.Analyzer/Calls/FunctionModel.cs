using ClangSharp.Interop;
using Mitori.Analyzer.Clang;
using Mitori.Analyzer.Diagrams;
using Mitori.Analyzer.Parsing;
using Mitori.Protocol;

namespace Mitori.Analyzer.Calls;

/// <summary>
/// 関数 1 つ分の、呼び出しグラフに出すための情報。索引にも保存する（ほかのファイルの関数の名前と場所を、構文木なしで出すため）。
/// </summary>
/// <param name="Name">図に出す名前。メンバ関数なら "Player::Update"、それ以外は名前空間付きの "Math::Lerp"。</param>
/// <param name="Signature">引数の型付き。"Player::Update(float)"。同じ名前の関数（オーバーロード）を見分けるのに使う。</param>
/// <param name="ClassKey">メンバ関数なら、そのクラスのキー（ClassIndex.KeyOf）。</param>
/// <param name="IsDefinition">Location が定義（本体）の場所か。宣言しか見つかっていなければ false。</param>
/// <param name="BodyLines">定義の行数（宣言の行から閉じ括弧の行まで）。定義を見ていなければ 0。ゲッターなどの細かい関数を見分けるのに使う。</param>
internal sealed record FunctionModel(
    string Usr,
    string Name,
    string Signature,
    string? ClassKey,
    bool IsVirtual,
    bool IsDefinition,
    SourceLocation? Location,
    bool IsPure = false,
    int BodyLines = 0)
{
    /// <summary>operator+ や operator= など。ゲームのコードではベクトルの計算などで大量に出て、流れが読みにくくなる。</summary>
    public bool IsOperator
    {
        get
        {
            var separator = Name.LastIndexOf("::", StringComparison.Ordinal);
            var name = separator < 0 ? Name : Name[(separator + 2)..];
            return name.StartsWith("operator", StringComparison.Ordinal)
                && (name.Length == 8 || !(char.IsLetterOrDigit(name[8]) || name[8] == '_'));
        }
    }

    public static bool IsFunctionKind(CXCursorKind kind) => kind is
        CXCursorKind.CXCursor_FunctionDecl or
        CXCursorKind.CXCursor_CXXMethod or
        CXCursorKind.CXCursor_Constructor or
        CXCursorKind.CXCursor_Destructor or
        CXCursorKind.CXCursor_ConversionFunction or
        CXCursorKind.CXCursor_FunctionTemplate;

    /// <summary>ラムダ式の中身（operator()）。名前が "(lambda at …)" になり図では読めないので、呼び出しグラフには出さない。</summary>
    public bool IsLambda => Name.StartsWith("(", StringComparison.Ordinal);

    public static FunctionModel From(CXCursor function, string usr, bool isDefinition, SourceTextCache text)
    {
        var spelling = ClangInterop.Take(function.Spelling);
        var displayName = ClangInterop.Take(function.DisplayName);
        if (string.IsNullOrEmpty(displayName))
        {
            displayName = spelling;
        }

        var parent = function.SemanticParent;
        string? classKey = null;
        string prefix;
        if (!parent.IsNull && IsRecordKind(parent.Kind))
        {
            // void Player::Update() {} のようにクラスの外で定義していても、SemanticParent はクラスになる。
            classKey = ClassIndex.KeyOf(parent);
            prefix = ClangInterop.Take(parent.Spelling) + "::";
        }
        else
        {
            var qualified = ClangInterop.Take(function.QualifiedName);
            prefix = qualified.EndsWith(spelling, StringComparison.Ordinal) ? qualified[..^spelling.Length] : "";
        }

        var isVirtual = function.Kind is CXCursorKind.CXCursor_CXXMethod or CXCursorKind.CXCursor_Destructor && function.CXXMethod_IsVirtual;
        var bodyLines = 0;
        if (isDefinition)
        {
            function.Extent.Start.GetFileLocation(out _, out var startLine, out _, out _);
            function.Extent.End.GetFileLocation(out _, out var endLine, out _, out _);
            bodyLines = (int)Math.Max(1, endLine - startLine + 1);
        }

        return new FunctionModel(
            usr,
            prefix + spelling,
            prefix + displayName,
            classKey,
            isVirtual,
            isDefinition,
            ClangInterop.ToLocation(function.Location, text),
            isVirtual && function.CXXMethod_IsPureVirtual,
            bodyLines);
    }

    /// <summary>同じ関数の 2 つの情報のうち、良いほう（定義の場所を知っているほう）。</summary>
    public static FunctionModel Prefer(FunctionModel current, FunctionModel candidate) =>
        candidate.IsDefinition && !current.IsDefinition ? candidate : current;

    private static bool IsRecordKind(CXCursorKind kind) => kind is
        CXCursorKind.CXCursor_ClassDecl or
        CXCursorKind.CXCursor_StructDecl or
        CXCursorKind.CXCursor_UnionDecl or
        CXCursorKind.CXCursor_ClassTemplate or
        CXCursorKind.CXCursor_ClassTemplatePartialSpecialization;
}
