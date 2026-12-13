using Mitori.Protocol;

namespace Mitori.Analyzer.Smells;

/// <summary>
/// .cpp 1 つから読んだ、「delete し忘れ」と「コードが読むファイル」を調べる材料（索引に保存する）。
/// new した所・delete した所・ポインタを別の変数へ渡した所・持ち主を渡す関数・ファイル名らしい文字列を控える。
/// </summary>
/// <remarks>
/// 変数はキーで区別する。キーは "M:"（メンバ変数）・"G:"（グローバル・static）・"L:"（ローカル変数）・"P:"（引数）に USR を続けたもの。
/// USR はプロジェクト全体で同じものを指すので、別の .cpp の delete とも突き合わせられる。
/// </remarks>
internal sealed class OwnershipFacts
{
    public List<OwnAlloc> Allocs { get; init; } = new();
    public List<OwnRelease> Releases { get; init; } = new();
    public List<OwnFlow> Flows { get; init; } = new();

    /// <summary>持ち主を渡す関数（return new …; か、new したローカル変数を return している）の USR。</summary>
    public List<string> Factories { get; init; } = new();

    /// <summary>ほかの関数の戻り値をそのまま return している関数（呼んだ関数が持ち主を渡すなら、この関数もそう）。</summary>
    public List<FactoryVia> FactoryVias { get; init; } = new();

    /// <summary>定義がこの .cpp にある、static で名前が Create で始まる関数の USR（ライブラリの Create… の推定から外す）。</summary>
    public List<string> DefinedCreates { get; init; } = new();

    /// <summary>ファイル名らしい文字列（"resources/uvChecker.png" など）。</summary>
    public List<PathLiteral> Literals { get; init; } = new();

    /// <summary>ファイル名らしくない短い文字列（"player"・"uvChecker" など）。名前を組み立てて読む素材を「使っていない」と言わないために使う。</summary>
    public List<string> Words { get; init; } = new();

    /// <summary>角度を受け取る引数に、度らしい値（名前が deg・90.0f など）を渡している所。</summary>
    public List<AngleUse> Angles { get; init; } = new();

    /// <summary>対で呼ぶ関数（ImGui::Begin と End・Map と Unmap など）の、関数の中で分かる呼び忘れ。</summary>
    public List<PairIssue> PairIssues { get; init; } = new();

    /// <summary>対で呼ぶ関数を、関数ごとに何回呼んだか（Begin と End を別の関数に分けていないかを、全体で確かめるため）。</summary>
    public List<PairUse> PairUses { get; init; } = new();

    /// <summary>D3D12 のリソースを作った所（CreateCommittedResource など・リソースを返す関数の戻り値を受けた所）。</summary>
    public List<ResourceCreate> Resources { get; init; } = new();

    /// <summary>SetName などで名前を付けた変数のキー。</summary>
    public List<string> NamedKeys { get; init; } = new();

    /// <summary>作ったリソースを入れたローカル変数から、ほかの変数への代入。</summary>
    public List<OwnFlow> ResourceFlows { get; init; } = new();

    /// <summary>作ったリソースを入れたローカル変数を return している関数の USR（CreateBufferResource など）。</summary>
    public List<string> ResourceFactories { get; init; } = new();

    /// <summary>assert の中で、関数を呼んだり代入したりしている所（Release では assert ごと消える）。</summary>
    public List<AssertSideEffect> Asserts { get; init; } = new();

    /// <summary>「一覧」タブの材料（キー操作・当たり判定・ImGui・調整値・シーン）。</summary>
    public List<ListFact> Lists { get; init; } = new();

    /// <summary>#ifdef _DEBUG の中でだけ作るのに、外で使っている変数。</summary>
    public List<DebugOnlyInit> DebugOnly { get; init; } = new();

    /// <summary>関数の定義の範囲（「変更の図」で、変えた行がどの関数かを決める）。</summary>
    public List<FunctionSpan> Functions { get; init; } = new();

    public bool IsEmpty => Allocs.Count == 0 && Releases.Count == 0 && Flows.Count == 0 && Factories.Count == 0
        && FactoryVias.Count == 0 && DefinedCreates.Count == 0 && Literals.Count == 0 && Words.Count == 0 && Angles.Count == 0
        && PairIssues.Count == 0 && PairUses.Count == 0 && Resources.Count == 0 && NamedKeys.Count == 0 && Asserts.Count == 0 && Lists.Count == 0 && DebugOnly.Count == 0 && Functions.Count == 0;
}

/// <summary>
/// 「一覧」タブの 1 行の材料。Kind ごとに A〜D の意味が違う。
/// input: A キー・B 呼んだ関数・C 押し方・D クラス。collision: A・B 当たる 2 つ・C 呼んだ関数・D 引数。
/// imgui: A ウィンドウ・B 部品・C ラベル・D 変える変数（Key はそのキー）。tuning: A 名前・B 値・C 種類・D クラス（Key は変数のキー）。
/// scene-new: A 元のシーン・B 先のシーン・C どうやって。scene-enum: A enum の USR・B enum の名前・C ファイル。
/// </summary>
internal sealed class ListFact
{
    public string Kind { get; init; } = "";
    public string A { get; init; } = "";
    public string B { get; init; } = "";
    public string C { get; init; } = "";
    public string D { get; init; } = "";
    public string Key { get; init; } = "";
    public string FunctionName { get; init; } = "";
    public SourceLocation? Location { get; init; }
    public string Text { get; init; } = "";
}

/// <summary>関数の定義が、どのファイルの何行目から何行目か。</summary>
internal sealed class FunctionSpan
{
    public string Usr { get; init; } = "";
    public string Name { get; init; } = "";
    public string FilePath { get; init; } = "";
    public int StartLine { get; init; }
    public int EndLine { get; init; }
}

/// <summary>#ifdef _DEBUG の中でだけ作る（代入する・Initialize を呼ぶ）のに、外で使っている変数。</summary>
internal sealed class DebugOnlyInit
{
    public string Key { get; init; } = "";
    public string Name { get; init; } = "";
    public string TypeText { get; init; } = "";

    /// <summary>#ifdef _DEBUG の中で作っている所。</summary>
    public SourceLocation? WriteLocation { get; init; }
    public string WriteText { get; init; } = "";

    /// <summary>#ifdef _DEBUG の外で使っている所。</summary>
    public SourceLocation? Location { get; init; }
    public string Text { get; init; } = "";
    public string FunctionName { get; init; } = "";
}

/// <summary>assert の中の、Release では消える処理。</summary>
internal sealed class AssertSideEffect
{
    /// <summary>"call"（関数の呼び出し）・"assign"（代入・++ など）。</summary>
    public string Kind { get; init; } = "";

    /// <summary>呼んだ関数の名前か、代入の式。</summary>
    public string What { get; init; } = "";

    /// <summary>assert の中身。</summary>
    public string Condition { get; init; } = "";

    public string FunctionName { get; init; } = "";
    public SourceLocation? Location { get; init; }
    public string Text { get; init; } = "";
}

/// <summary>角度の引数に、度らしい値を渡している所。</summary>
internal sealed class AngleUse
{
    /// <summary>呼んだ関数（"XMMatrixRotationY" など）。</summary>
    public string Callee { get; init; } = "";

    /// <summary>受け取る引数の名前（分かれば）。</summary>
    public string Parameter { get; init; } = "";

    /// <summary>渡した式。</summary>
    public string Argument { get; init; } = "";

    /// <summary>"name"（変数の名前が deg など）・"number"（90.0f など）・"radian-to-degree"（度の引数にラジアンらしい名前）。</summary>
    public string Why { get; init; } = "";

    public string FunctionName { get; init; } = "";
    public SourceLocation? Location { get; init; }
    public string Text { get; init; } = "";
}

/// <summary>対で呼ぶ関数の呼び忘れ 1 つ。</summary>
internal sealed class PairIssue
{
    /// <summary>始める関数の名前（"ImGui::Begin" など）。</summary>
    public string Begin { get; init; } = "";

    /// <summary>終える関数の名前（"ImGui::End" など）。</summary>
    public string End { get; init; } = "";

    /// <summary>"return"（間で return している）・"conditional-end"（Begin が true のときだけ End）・"unchecked-begin"（戻り値を見ずに End）。</summary>
    public string Kind { get; init; } = "";

    public string Function { get; init; } = "";
    public string FunctionName { get; init; } = "";

    /// <summary>問題の場所（return の場所など）。</summary>
    public SourceLocation? Location { get; init; }
    public string Text { get; init; } = "";

    /// <summary>始めた所。</summary>
    public SourceLocation? BeginLocation { get; init; }
    public string BeginText { get; init; } = "";
}

/// <summary>対で呼ぶ関数を、1 つの関数の中で何回呼んだか。</summary>
internal sealed class PairUse
{
    public string Begin { get; init; } = "";
    public string End { get; init; } = "";
    public string Function { get; init; } = "";
    public string FunctionName { get; init; } = "";

    /// <summary>始めた回数・終えた回数（PopStyleVar(2) は 2 回）。数えられなければ -1。</summary>
    public int Begins { get; init; }
    public int Ends { get; init; }

    /// <summary>関数を抜けるとき、始めたまま終えていない回数（上から順に数えたもの）。</summary>
    public int Open { get; init; }

    /// <summary>最初に始めた所。</summary>
    public SourceLocation? Location { get; init; }
    public string Text { get; init; } = "";
}

/// <summary>D3D12 のリソースを作った所。</summary>
internal sealed class ResourceCreate
{
    /// <summary>入れた変数のキー。</summary>
    public string Key { get; init; } = "";
    public string Name { get; init; } = "";

    /// <summary>"create"（CreateCommittedResource など）・"call"（リソースを返す関数の戻り値）。</summary>
    public string Kind { get; init; } = "";

    /// <summary>"call" のとき、呼んだ関数の USR と名前。</summary>
    public string? CalleeUsr { get; init; }
    public string Callee { get; init; } = "";

    public string Function { get; init; } = "";
    public string FunctionName { get; init; } = "";
    public SourceLocation? Location { get; init; }
    public string Text { get; init; } = "";
}

/// <summary>持ち主を作る式 1 つ（new か、持ち主を渡すかもしれない関数の呼び出し）。</summary>
internal sealed class OwnAlloc
{
    /// <summary>受け取った変数のキー（Target が "arg"・"none" なら空）。</summary>
    public string Key { get; init; } = "";

    /// <summary>受け取った変数の名前（"audio"・"enemies_"）。</summary>
    public string Name { get; init; } = "";

    /// <summary>"member"・"global"・"local"・"param"・"container"（コンテナに入れた）・"arg"（関数に直接渡した）・"none"（受け取っていない）。</summary>
    public string Target { get; init; } = "";

    /// <summary>new T[n]。</summary>
    public bool IsArray { get; init; }

    /// <summary>"new" か "call"（関数の戻り値）。</summary>
    public string Kind { get; init; } = "new";

    /// <summary>Kind が "call" のとき、呼んだ関数の USR と名前。Target が "arg" のときは渡した先の関数の名前。</summary>
    public string? CalleeUsr { get; init; }

    public string? CalleeName { get; init; }

    /// <summary>呼んだ関数が static・名前が Create で始まる・自分のクラスの生ポインタを返す（ライブラリなら持ち主を渡すと推定する）。</summary>
    public bool LooksLikeFactory { get; init; }

    public string Function { get; init; } = "";
    public string FunctionName { get; init; } = "";
    public SourceLocation? Location { get; init; }
    public string Text { get; init; } = "";
}

/// <summary>delete した所 1 つ（delete x・delete[] x・SafeDelete(x) など）。</summary>
internal sealed class OwnRelease
{
    public string Key { get; init; } = "";
    public bool IsArray { get; init; }

    /// <summary>"delete" か "call"（名前に Delete・Destroy・Release などを含む関数に渡した）。</summary>
    public string Kind { get; init; } = "delete";

    public string FunctionName { get; init; } = "";
    public SourceLocation? Location { get; init; }
    public string Text { get; init; } = "";
}

/// <summary>ポインタが別の所へ移った所 1 つ。</summary>
internal sealed class OwnFlow
{
    public string From { get; init; } = "";

    /// <summary>移った先の変数のキー（Kind が "assign"・"container"・"alias" のとき）。</summary>
    public string? To { get; init; }

    /// <summary>
    /// "assign"（別の変数に代入）・"container"（コンテナに入れた）・"alias"（範囲 for でコンテナの中身を受けた。From がコンテナ）・
    /// "return"（return した）・"smart"（unique_ptr などに渡した）・"arg"（関数の引数に渡した）。
    /// </summary>
    public string Kind { get; init; } = "";

    public string? CalleeName { get; init; }
    public string FunctionName { get; init; } = "";
    public SourceLocation? Location { get; init; }
    public string Text { get; init; } = "";
}

internal sealed class FactoryVia
{
    public string Function { get; init; } = "";
    public string Callee { get; init; } = "";
}

/// <summary>ファイル名らしい文字列 1 つ。</summary>
internal sealed class PathLiteral
{
    /// <summary>引用符と接頭辞を除き、\\ などを戻した中身。</summary>
    public string Value { get; init; } = "";

    /// <summary>""・"L"・"u8"・"u"・"U"。</summary>
    public string Prefix { get; init; } = "";

    public SourceLocation? Location { get; init; }

    /// <summary>同じ呼び出しの引数のとき、その呼び出しを表す文字列（"ファイル:行:列"）。呼び出しの引数でなければ null。</summary>
    public string? Group { get; init; }

    public int Index { get; init; }
}
