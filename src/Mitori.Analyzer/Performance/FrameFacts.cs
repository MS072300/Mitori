using Mitori.Protocol;

namespace Mitori.Analyzer.Performance;

/// <summary>
/// .cpp 1 つから読んだ、「毎フレームの重い処理」を探す材料（索引に保存する）。
/// 関数の中の呼び出しを、条件（if・switch・?:・&amp;&amp;・||）の中か・ループの中か付きで控え、
/// 重い処理（GPU のリソースを作る・シェーダーのコンパイル・ファイルを読む・new など）の場所と、
/// メインループ（PeekMessage・ProcessMessage を呼ぶループなど）を控える。
/// </summary>
internal sealed class FrameFacts
{
    public List<FrameCallSite> Calls { get; init; } = new();
    public List<FrameOp> Ops { get; init; } = new();
    public List<GameLoopFact> Loops { get; init; } = new();

    public bool IsEmpty => Calls.Count == 0 && Ops.Count == 0 && Loops.Count == 0;
}

/// <summary>関数の中の、ユーザーの関数（システムヘッダ以外）の呼び出し 1 つ。</summary>
internal sealed class FrameCallSite
{
    public string Caller { get; init; } = "";
    public string Callee { get; init; } = "";
    public SourceLocation? Location { get; init; }

    /// <summary>if・switch・?: などの中（毎回は通らないかもしれない）。メインループの中なら、ループの中から数える。</summary>
    public bool Conditional { get; init; }

    /// <summary>（メインループ以外の）ループの中。1 回の呼び出しで何回も呼ぶ。</summary>
    public bool InLoop { get; init; }

    /// <summary>メインループの中なら、そのループのキー（GameLoopFact.Key）。</summary>
    public string? GameLoop { get; init; }
}

/// <summary>重い処理 1 つ（CreateCommittedResource・new・LoadFromWICFile など）。</summary>
internal sealed class FrameOp
{
    public string Function { get; init; } = "";

    /// <summary>"gpu"・"shader"・"file"・"os"・"alloc"・"log"。</summary>
    public string Kind { get; init; } = "";

    /// <summary>呼んでいる関数の名前（"CreateCommittedResource"・"new"）。</summary>
    public string Name { get; init; } = "";

    /// <summary>その行の書き出し。</summary>
    public string Text { get; init; } = "";

    public SourceLocation? Location { get; init; }
    public bool Conditional { get; init; }
    public bool InLoop { get; init; }
    public string? GameLoop { get; init; }
}

/// <summary>メインループ（毎フレーム回るループ）1 つ。</summary>
internal sealed class GameLoopFact
{
    /// <summary>"ファイル:行"。</summary>
    public string Key { get; init; } = "";
    public string Function { get; init; } = "";
    public string FunctionName { get; init; } = "";
    public SourceLocation? Location { get; init; }

    /// <summary>メインループとみなした理由（"PeekMessage を呼んでいる" など）。</summary>
    public string Reason { get; init; } = "";
}
