using Mitori.Protocol;

namespace Mitori.Analyzer.Smells;

/// <summary>
/// .cpp 1 つから読んだ、「エラーは出ないけど動きがおかしい」を探す材料（索引に保存する）。
/// D3D12（バリア・定数バッファ・デスクリプタ・深度・行列）・memcpy などのメモリ操作・通信の関数の呼び出しと、
/// その前後の代入・変数を、関数の中の順番（Order）付きで控える。判定は PitfallChecker が索引の全部の材料を合わせて行う。
/// </summary>
/// <remarks>
/// 関数をまたぐ流れ（どの関数がどの順に呼ばれるか）は追わない。1 つの関数の中の順番と、プロジェクト全体に「あるか・無いか」で判定する。
/// 判定を変えても索引を作り直さずに済むよう、ここでは「何が書いてあるか」だけを控え、良し悪しは決めない。
/// </remarks>
internal sealed class PitfallFacts
{
    public List<PitCall> Calls { get; init; } = new();
    public List<PitAssign> Assigns { get; init; } = new();
    public List<PitVar> Vars { get; init; } = new();

    /// <summary>気になる文字列（"-Zpr"・URL・API キーらしい文字列）。</summary>
    public List<PitLiteral> Literals { get; init; } = new();

    public bool IsEmpty => Calls.Count == 0 && Assigns.Count == 0 && Vars.Count == 0 && Literals.Count == 0;
}

/// <summary>関数の中の 1 つの出来事に共通のもの。</summary>
internal abstract class PitEvent
{
    /// <summary>書いてある関数の USR（グローバルなら空）。</summary>
    public string Function { get; init; } = "";

    /// <summary>関数の名前（"GameScene::Draw"）。</summary>
    public string FunctionName { get; init; } = "";

    /// <summary>関数の中の順番（呼び出し・代入・変数で共通の通し番号）。</summary>
    public int Order { get; init; }

    /// <summary>いちばん内側のループ（"ファイル:行"）。ループの外なら null。</summary>
    public string? Loop { get; init; }

    /// <summary>if・switch・?: の中か。</summary>
    public bool Conditional { get; init; }

    /// <summary>std::thread・std::async・CreateThread に渡したラムダの中か。</summary>
    public bool InThread { get; init; }

    public SourceLocation? Location { get; init; }

    /// <summary>その行の文字（短くしたもの）。</summary>
    public string Text { get; init; } = "";
}

/// <summary>関数の呼び出し。</summary>
internal sealed class PitCall : PitEvent
{
    /// <summary>呼んだ関数の名前（"ResourceBarrier"・"memcpy"）。</summary>
    public string Name { get; init; } = "";

    /// <summary>呼んだ関数のクラス・名前空間（"ID3D12GraphicsCommandList"・"CD3DX12_RESOURCE_BARRIER"・"std"）。</summary>
    public string Parent { get; init; } = "";

    /// <summary>メンバ関数なら、-> や . の前の式（"commandList_"・"device->"）。</summary>
    public string Receiver { get; init; } = "";

    /// <summary>引数の文字（短くしたもの）。</summary>
    public List<string> Args { get; init; } = new();

    /// <summary>引数を clang が計算した値（数にできなければ null）。sizeof・constexpr・マクロ・float の定数。</summary>
    public List<string?> Values { get; init; } = new();

    /// <summary>
    /// 呼び出しの種類ごとの補足（"キー=値" を ; でつなぐ）。
    /// memcpy など: sizeofptr=1（sizeof にポインタを渡している）・dst=型:大きさ・src=型:大きさ・nonpod=型。
    /// Map: target=変数・type=型・size=大きさ。
    /// </summary>
    public string Extra { get; init; } = "";

    /// <summary>ユーザーが定義した関数か（D3D12 などの API ではない）。</summary>
    public bool User { get; init; }

    /// <summary>ユーザーが定義した関数なら、その USR。</summary>
    public string Callee { get; init; } = "";
}

/// <summary>代入（= += など）と return。</summary>
internal sealed class PitAssign : PitEvent
{
    /// <summary>左辺の文字（"barrier.Transition.StateBefore"・"wvpData_->WVP"）。return なら空。</summary>
    public string Lhs { get; init; } = "";

    /// <summary>右辺の文字（return なら返している式）。</summary>
    public string Rhs { get; init; } = "";

    /// <summary>"=" "+=" "return" など。</summary>
    public string Op { get; init; } = "";

    /// <summary>左辺の元の変数の名前（"barrier"・"wvpData_"）。</summary>
    public string Root { get; init; } = "";

    /// <summary>元の変数の型（"D3D12_RESOURCE_BARRIER"・"TransformationMatrix *"）。</summary>
    public string RootType { get; init; } = "";

    /// <summary>左辺の型（"Matrix4x4"・"DirectX::XMMATRIX"）。</summary>
    public string LhsType { get; init; } = "";

    /// <summary>右辺を clang が計算した値（数にできなければ null）。</summary>
    public string? Value { get; init; }
}

/// <summary>変数の宣言（ローカル変数と、D3D12 の型のメンバ変数）。</summary>
internal sealed class PitVar : PitEvent
{
    public string Name { get; init; } = "";
    public string Type { get; init; } = "";

    /// <summary>初期化の式（無ければ空）。</summary>
    public string Init { get; init; } = "";

    /// <summary>ローカル変数か（false ならメンバ変数・グローバル変数）。</summary>
    public bool IsLocal { get; init; }
}

/// <summary>気になる文字列。</summary>
internal sealed class PitLiteral : PitEvent
{
    /// <summary>"zpr"（行列を行優先で詰めるコンパイルの指定）・"zpc"・"url"・"secret"（API キーらしい）。</summary>
    public string Kind { get; init; } = "";

    public string Value { get; init; } = "";

    /// <summary>入れている変数の名前（分かれば）。</summary>
    public string Variable { get; init; } = "";
}
