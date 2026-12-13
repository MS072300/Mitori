using Mitori.Protocol.Smells;

namespace Mitori.Tests;

/// <summary>
/// 気になる所の「描画・メモリ・通信」（PitfallChecker）。
/// Fixtures/Pitfalls/Bugs.cpp に、見つけてほしい間違いを 1 つずつわざと書いてある。行番号はそのファイルの行。
/// 文言は言葉の切り替えで変わるので、種類・印・行で確かめる。
/// </summary>
public sealed class PitfallCheckerTests : IClassFixture<PitfallsFolder>
{
    private readonly PitfallsFolder folder;

    public PitfallCheckerTests(PitfallsFolder folder) => this.folder = folder;

    [Fact]
    public void IndexesWithoutErrors()
    {
        Assert.Equal(0, folder.Status.FailedFiles);
        Assert.True(folder.Status.IndexedFiles > 0);
    }

    [Theory]
    [InlineData(36)]  // h.ptr += 32
    [InlineData(45)]  // ループの中で同じ定数バッファを書き換えて描く
    [InlineData(75)]  // バリアの StateBefore が前の StateAfter と違う・PRESENT に戻さない
    [InlineData(89)]  // 深度を 0 でクリアして LESS
    [InlineData(90)]  // 深度テストを使うのに DSV が nullptr
    [InlineData(91)]  // SetDescriptorHeaps が無い
    [InlineData(92)]  // 描いた絵を PIXEL_SHADER_RESOURCE に変えずに SRV
    [InlineData(106)] // GPU を待つ所が無い
    [InlineData(108)] // Execute の後に待たずに Reset
    public void FindsDrawingProblems(int line) =>
        AssertFound(SmellCategories.Draw, SmellLevel.Problem, line);

    [Fact]
    public void FindsMissingViewportAndScissor() =>
        Assert.Equal(2, Findings(SmellCategories.Draw, SmellLevel.Problem).Count(f => f.Location?.Line == 47));

    [Theory]
    [InlineData(45)]  // 行列の向き（推定）
    [InlineData(81)]  // RENDER_TARGET から戻さない
    [InlineData(100)] // 同じデスクリプタの番号に 2 回
    public void WarnsAboutDrawing(int line) =>
        AssertFound(SmellCategories.Draw, SmellLevel.Warning, line);

    [Fact]
    public void MatrixLayoutIsMarkedAsGuess() =>
        Assert.Contains(Findings(SmellCategories.Draw, SmellLevel.Warning), f => f.Location?.Line == 45 && f.IsGuess);

    [Theory]
    [InlineData(56)]  // vertexData[3]（3 個分のバッファ）
    [InlineData(58)]  // memcpy に要素の数
    [InlineData(61)]  // sizeof(ポインタ)
    [InlineData(121)] // 中間バッファを待たずに解放
    [InlineData(125)] // 中間バッファを返す関数の戻り値を捨てる
    public void FindsMemoryProblems(int line) =>
        AssertFound(SmellCategories.Memory, SmellLevel.Problem, line);

    [Fact]
    public void WarnsAboutMemsetOnNonPod() =>
        AssertFound(SmellCategories.Memory, SmellLevel.Warning, 63);

    [Theory]
    [InlineData(30)]  // API キー
    [InlineData(129)] // WinHttpOpen を閉じない
    [InlineData(132)] // 証明書の確認を切る
    public void FindsNetworkProblems(int line) =>
        AssertFound(SmellCategories.Network, SmellLevel.Problem, line);

    [Theory]
    [InlineData(134)] // 毎フレームの Update から通信を待つ
    [InlineData(136)] // http://
    public void WarnsAboutNetwork(int line) =>
        AssertFound(SmellCategories.Network, SmellLevel.Warning, line);

    [Fact]
    public void DoesNotShowTheSecretItself()
    {
        var secret = Assert.Single(Findings(SmellCategories.Network, SmellLevel.Problem), f => f.Location?.Line == 30);
        var everything = string.Join("\n", new[] { secret.Title, secret.Reason }.Concat(secret.Evidence.Select(e => e.Text)));
        Assert.DoesNotContain("abcdefghijklmnop", everything);
    }

    [Fact]
    public void FindsNothingUnexpected()
    {
        var expected = new[] { SmellCategories.Draw, SmellCategories.Memory, SmellCategories.Network };
        var counts = folder.Smells.Findings
            .Where(f => expected.Contains(f.Category))
            .GroupBy(f => f.Level)
            .ToDictionary(g => g.Key, g => g.Count());

        // 増えたら誤検出、減ったら見落とし。どちらも、上のテストと Bugs.cpp を見直す。
        Assert.Equal(20, counts.GetValueOrDefault(SmellLevel.Problem));
        Assert.Equal(6, counts.GetValueOrDefault(SmellLevel.Warning));
    }

    private IEnumerable<SmellFinding> Findings(string category, SmellLevel level) =>
        folder.Smells.Findings.Where(f => f.Category == category && f.Level == level);

    private void AssertFound(string category, SmellLevel level, int line)
    {
        var all = Findings(category, level).ToList();
        Assert.True(
            all.Any(f => f.Location?.Line == line),
            $"{category} {level} が {line} 行目に無い。出たもの: " + string.Join(" / ", all.Select(f => $"{f.Location?.Line}: {f.Title}")));
    }
}

/// <summary>正しく書いたコード（Fixtures/Clean/Clean.cpp）では、描画・メモリ・通信が 1 件も出ないこと。</summary>
public sealed class PitfallFalsePositiveTests : IClassFixture<CleanFolder>
{
    private readonly CleanFolder folder;

    public PitfallFalsePositiveTests(CleanFolder folder) => this.folder = folder;

    [Theory]
    [InlineData(SmellCategories.Draw)]
    [InlineData(SmellCategories.Memory)]
    [InlineData(SmellCategories.Network)]
    public void FindsNothing(string category)
    {
        var found = folder.Smells.Findings.Where(f => f.Category == category).ToList();
        Assert.True(found.Count == 0, "誤検出: " + string.Join(" / ", found.Select(f => $"{f.Location?.Line}: {f.Title}")));
    }
}
