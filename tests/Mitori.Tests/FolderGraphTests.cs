using Mitori.Protocol.Graphs;

namespace Mitori.Tests;

/// <summary>
/// 「フォルダの依存」。材料は Fixtures/Folders。
/// Engine はヘッダを include、ソースを src に分けている。Tools は src だけ。
/// </summary>
public sealed class FolderGraphTests : IClassFixture<FoldersFolder>
{
    private readonly FoldersFolder folder;

    public FolderGraphTests(FoldersFolder folder) => this.folder = folder;

    [Fact]
    public async Task MergesIncludeAndSource()
    {
        // Engine/include/math と Engine/src/math は、同じまとまり Engine/math になる。
        var graph = await Graph();

        Assert.Equal(new[] { "Engine/core", "Engine/math", "Game", "Tools/src" }, graph.Nodes.Select(n => n.Id).OrderBy(id => id, StringComparer.Ordinal));
    }

    [Fact]
    public async Task DropsSourceToOwnHeaderLines()
    {
        // 「.cpp が自分のヘッダを読む」（src/math → include/math）は、同じまとまりの中なので線にしない。残るのは本当の依存だけ。
        var graph = await Graph();

        Assert.Equal(
            new[] { "Engine/core → Engine/math", "Game → Engine/core", "Tools/src → Engine/math" },
            graph.Edges.Select(e => $"{e.SourceId} → {e.TargetId}").OrderBy(e => e, StringComparer.Ordinal));
    }

    [Fact]
    public async Task KeepsSourceOnlyFolder()
    {
        // Tools には include が無いので、src を外さない（無いフォルダ名 "Tools" にしない）。
        var graph = await Graph();

        Assert.Contains(graph.Nodes, n => n.Id == "Tools/src");
        Assert.DoesNotContain(graph.Nodes, n => n.Id == "Tools");
    }

    private async Task<Graph> Graph()
    {
        var result = await folder.BuildFolderGraphAsync(depth: 2);
        Assert.True(result.Succeeded, result.Message);
        return Assert.IsType<Graph>(result.Graph);
    }
}
