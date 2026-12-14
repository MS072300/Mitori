using Mitori.Protocol.Gpu;

namespace Mitori.Tests;

/// <summary>
/// 「GPU」タブ（シェーダーのバッファと C++ の構造体の比較）。
/// 材料は Fixtures/Gpu の Layouts.cpp（C++）と Light.hlsl（シェーダー）。
/// </summary>
public sealed class GpuLayoutTests : IClassFixture<GpuFolder>
{
    private readonly GpuFolder folder;

    public GpuLayoutTests(GpuFolder folder) => this.folder = folder;

    [Fact]
    public async Task VectorMatchesArrayOfSameSize()
    {
        // HLSL の float3 padding と C++ の float padding[3]。名前の似た cameraPadding と取り違えて「ずれ」にしないこと。
        var buffer = await Buffer("gSceneLight");

        Assert.EndsWith("SceneLightData", buffer.CppName);
        Assert.Equal(0, buffer.ProblemCount);
        Assert.NotEqual(GpuMatchState.Mismatch, buffer.State);
        var padding = Assert.Single(buffer.Rows, r => r.Hlsl.EndsWith("sun.padding", StringComparison.Ordinal));
        Assert.Equal(GpuRowState.Match, padding.State);
        Assert.Equal(36, padding.Offset);
    }

    [Theory]
    [InlineData("ambient.color", 48)]
    [InlineData("ambient.intensity", 60)]
    public async Task MembersOfCollapsedStructMatch(string member, long offset)
    {
        // C++ の AmbientData（Vector3 + float）は 1 つのメンバ ambient にまとめてある。HLSL の ambient.color を sun.color と取り違えたり、
        // ambient.intensity を「C++ では ambient の途中」にしたりしないこと。
        var buffer = await Buffer("gSceneLight");

        var row = Assert.Single(buffer.Rows, r => r.Hlsl.EndsWith(member, StringComparison.Ordinal));
        Assert.Equal(GpuRowState.Match, row.State);
        Assert.Equal(offset, row.Offset);
    }

    [Fact]
    public async Task FindsFloat3AfterFloat3()
    {
        // HLSL は 2 つ目の float3 を 16 バイト目に送るが、C++ は 12 バイト目。本当のずれは今までどおり見つける。
        var buffer = await Buffer("Wind");

        Assert.Equal(GpuMatchState.Mismatch, buffer.State);
        var origin = Assert.Single(buffer.Rows, r => r.Hlsl.EndsWith("windOrigin", StringComparison.Ordinal));
        Assert.Equal(GpuRowState.Shifted, origin.State);
        Assert.Equal(16, origin.Offset);
        Assert.Equal(12, origin.CppOffset);
    }

    private async Task<GpuBufferInfo> Buffer(string name)
    {
        var result = await folder.CompareGpuLayoutsAsync();
        Assert.True(result.Succeeded, result.Message);
        return Assert.Single(result.Buffers, b => b.Title.Contains(name, StringComparison.Ordinal));
    }
}
