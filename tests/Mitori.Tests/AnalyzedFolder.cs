using Mitori.Analyzer;
using Mitori.Protocol;
using Mitori.Protocol.Gpu;
using Mitori.Protocol.Graphs;
using Mitori.Protocol.Indexing;
using Mitori.Protocol.Smells;

namespace Mitori.Tests;

/// <summary>
/// Fixtures の下のフォルダを 1 つ、本当に libclang で索引にして、気になる所を調べる。
/// xUnit の IClassFixture として使う（テストのクラスごとに 1 回だけ解析する）。
/// </summary>
public abstract class AnalyzedFolder : IAsyncLifetime
{
    private readonly string folderName;
    private AnalyzerService? service;

    protected AnalyzedFolder(string folderName) => this.folderName = folderName;

    public string Folder => Path.Combine(AppContext.BaseDirectory, "Fixtures", folderName);

    public SmellResult Smells { get; private set; } = new();

    public IndexStatus Status { get; private set; } = new();

    public async Task InitializeAsync()
    {
        TestIndexDirectory.Use();
        service = new AnalyzerService();

        var arguments = new CompileArguments { AdditionalArguments = { "/std:c++20", "/DUNICODE", "/D_UNICODE" } };
        var files = Directory.EnumerateFiles(Folder, "*.cpp", SearchOption.AllDirectories)
            .Select(f => new IndexFile { FilePath = f, Arguments = arguments })
            .ToList();
        var status = await service.UpdateProjectIndexAsync(
            new ProjectIndexRequest { SolutionPath = Path.Combine(Folder, folderName + ".sln"), Files = files },
            CancellationToken.None);

        var deadline = DateTime.UtcNow.AddMinutes(2);
        while ((status.IndexedFiles + status.FailedFiles < status.TotalFiles || status.IsRunning) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(100);
            status = await service.GetIndexStatusAsync(CancellationToken.None);
        }

        Status = status;
        Smells = await service.CheckSmellsAsync(new SmellRequest(), CancellationToken.None);
    }

    /// <summary>「GPU」タブと同じ比較（フォルダの下の .hlsl と、索引の C++ の構造体）。</summary>
    public Task<GpuLayoutResult> CompareGpuLayoutsAsync() =>
        service!.GetGpuLayoutsAsync(new GpuLayoutRequest(), CancellationToken.None);

    /// <summary>「フォルダの依存」（.sln のフォルダ = Fixtures の下のこのフォルダから数えて depth 段）。</summary>
    public Task<FolderGraphResult> BuildFolderGraphAsync(int depth) =>
        service!.GetFolderGraphAsync(new FolderGraphRequest { Depth = depth }, CancellationToken.None);

    public Task DisposeAsync()
    {
        service?.Dispose();
        return Task.CompletedTask;
    }
}

/// <summary>シェーダーのバッファと C++ の構造体（Fixtures/Gpu）。</summary>
public sealed class GpuFolder : AnalyzedFolder
{
    public GpuFolder() : base("Gpu")
    {
    }
}

/// <summary>include と src に分けたエンジンと、src だけのツール（Fixtures/Folders）。</summary>
public sealed class FoldersFolder : AnalyzedFolder
{
    public FoldersFolder() : base("Folders")
    {
    }
}

/// <summary>わざと間違えたコード（Fixtures/Pitfalls）。</summary>
public sealed class PitfallsFolder : AnalyzedFolder
{
    public PitfallsFolder() : base("Pitfalls")
    {
    }
}

/// <summary>正しく書いたコード（Fixtures/Clean）。</summary>
public sealed class CleanFolder : AnalyzedFolder
{
    public CleanFolder() : base("Clean")
    {
    }
}

/// <summary>
/// 索引の保存先を、テストの間だけ一時フォルダにする（%LOCALAPPDATA%\Mitori には書かない）。
/// 環境変数はプロセスで 1 つなので、テスト全体で 1 つのフォルダを使い、終わったら消す。
/// </summary>
internal static class TestIndexDirectory
{
    private static readonly Lazy<string> Path_ = new(() =>
    {
        var path = Path.Combine(Path.GetTempPath(), "Mitori.Tests", Environment.ProcessId.ToString());
        Environment.SetEnvironmentVariable("MITORI_INDEX_DIR", path);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try
            {
                Directory.Delete(path, recursive: true);
            }
            catch (IOException)
            {
            }
        };
        return path;
    });

    public static void Use() => _ = Path_.Value;
}
