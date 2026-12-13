using Mitori.Analyzer.Calls;
using Mitori.Analyzer.Clang;
using Mitori.Analyzer.Classes;
using Mitori.Analyzer.Diagrams;
using Mitori.Analyzer.Indexing;
using Mitori.Analyzer.Parsing;
using Mitori.Analyzer.References;
using Mitori.Protocol;
using Mitori.Protocol.Classes;
using Mitori.Protocol.Graphs;
using Mitori.Protocol.Indexing;

namespace Mitori.Analyzer;

/// <summary>
/// IAnalyzerService の実装。JSON-RPC 経由で VS 拡張機能から呼ばれる。
/// </summary>
internal sealed class AnalyzerService : IAnalyzerService, IDisposable
{
    // libclang の解析は CPU もメモリも重く、構文木のキャッシュもスレッド安全ではないので、同時には 1 つだけ走らせる。
    // プロジェクトの索引作りも、この門を 1 ファイルずつ通る（ユーザーの操作が長く待たされないように）。
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly string? resourceDirectory;
    private readonly TranslationUnitCache cache;
    private readonly ProjectIndex project;

    /// <summary>コマンドラインで試すとき（Program.cs）に、索引の材料をそのまま見るため。</summary>
    internal ProjectIndex Project => project;

    public AnalyzerService()
    {
        resourceDirectory = ClangEnvironment.FindResourceDirectory();
        cache = new TranslationUnitCache(resourceDirectory);
        project = new ProjectIndex(resourceDirectory, work => RunExclusiveAsync(() => { work(); return true; }, CancellationToken.None));
    }

    public Task<AnalyzerInfo> GetInfoAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new AnalyzerInfo
        {
            ClangVersion = ClangEnvironment.Version,
            ResourceDirectory = resourceDirectory,
            ProcessId = Environment.ProcessId,
        });

    public Task<ParseResult> ParseFileAsync(ParseRequest request, CancellationToken cancellationToken) =>
        RunExclusiveAsync(() => TranslationUnitParser.Parse(cache, request, resourceDirectory, cancellationToken), cancellationToken);

    public Task<FindReferencesResult> FindReferencesAsync(FindReferencesRequest request, CancellationToken cancellationToken) =>
        RunExclusiveAsync(() => ReferenceFinder.Find(cache, project, request, cancellationToken), cancellationToken);

    public Task<ClassDiagramResult> GetClassDiagramAsync(ClassDiagramRequest request, CancellationToken cancellationToken) =>
        RunExclusiveAsync(() => ClassDiagramBuilder.Build(cache, project, request, cancellationToken), cancellationToken);

    public Task<ClassInspectionResult> InspectClassAsync(ClassInspectionRequest request, CancellationToken cancellationToken) =>
        RunExclusiveAsync(() => ClassInspector.Inspect(cache, project, request, cancellationToken), cancellationToken);

    public Task<FlowchartResult> GetFlowchartAsync(FlowchartRequest request, CancellationToken cancellationToken) =>
        RunExclusiveAsync(() => Flow.FlowchartBuilder.Build(cache, request, cancellationToken), cancellationToken);

    public Task<Mitori.Protocol.Metrics.FunctionMetricsResult> GetFunctionMetricsAsync(Mitori.Protocol.Metrics.FunctionMetricsRequest request, CancellationToken cancellationToken) =>
        RunExclusiveAsync(() => Flow.FunctionMetricsCalculator.Build(cache, request, cancellationToken), cancellationToken);

    public Task<IncludeGraphResult> GetIncludeGraphAsync(IncludeGraphRequest request, CancellationToken cancellationToken) =>
        RunExclusiveAsync(() => Includes.IncludeGraphBuilder.Build(cache, project, request, cancellationToken), cancellationToken);

    public Task<ClassDetailsResult> GetClassDetailsAsync(ClassDetailsRequest request, CancellationToken cancellationToken) =>
        RunExclusiveAsync(() => ClassDetailsBuilder.Build(cache, project, request, cancellationToken), cancellationToken);

    public Task<CallGraphResult> GetCallGraphAsync(CallGraphRequest request, CancellationToken cancellationToken) =>
        RunExclusiveAsync(() => CallGraphBuilder.Build(cache, project, request, cancellationToken), cancellationToken);

    public Task<StateMachineResult> GetStateMachineAsync(StateMachineRequest request, CancellationToken cancellationToken) =>
        RunExclusiveAsync(() => StateMachines.StateMachineBuilder.Build(cache, project, request, cancellationToken), cancellationToken);

    // シェーダーはテキストを読むだけで、C++ は索引を使う（clang で解析し直さない）。
    public Task<Mitori.Protocol.Gpu.GpuLayoutResult> GetGpuLayoutsAsync(Mitori.Protocol.Gpu.GpuLayoutRequest request, CancellationToken cancellationToken) =>
        Task.Run(() => Gpu.GpuLayoutComparer.Run(project, request, cancellationToken), cancellationToken);

    public Task<Mitori.Protocol.Com.ComHoldersResult> GetComHoldersAsync(Mitori.Protocol.Com.ComHoldersRequest request, CancellationToken cancellationToken) =>
        Task.Run(() => Com.ComHolderFinder.Find(project, cancellationToken), cancellationToken);

    public Task<Mitori.Protocol.Gpu.PipelineCheckResult> CheckPipelinesAsync(Mitori.Protocol.Gpu.PipelineCheckRequest request, CancellationToken cancellationToken) =>
        Task.Run(() => Gpu.PipelineChecker.Run(project, cancellationToken), cancellationToken);

    public Task<Mitori.Protocol.Performance.FrameCostResult> CheckFrameCostAsync(Mitori.Protocol.Performance.FrameCostRequest request, CancellationToken cancellationToken) =>
        Task.Run(() => Performance.FrameCostChecker.Run(project, cancellationToken), cancellationToken);

    // delete し忘れは索引、ほかはファイルを見るだけ（clang で解析し直さない）。
    public Task<Mitori.Protocol.Smells.SmellResult> CheckSmellsAsync(Mitori.Protocol.Smells.SmellRequest request, CancellationToken cancellationToken) =>
        Task.Run(() => Smells.SmellChecker.Run(project, request, cancellationToken), cancellationToken);

    public Task<Mitori.Protocol.Smells.SubmissionZipResult> CreateSubmissionZipAsync(Mitori.Protocol.Smells.SubmissionZipRequest request, CancellationToken cancellationToken) =>
        Task.Run(() => Smells.SubmissionZip.Create(request, cancellationToken), cancellationToken);

    public Task<Mitori.Protocol.Smells.ProjectListResult> GetProjectListsAsync(Mitori.Protocol.Smells.ProjectListRequest request, CancellationToken cancellationToken) =>
        Task.Run(() => Smells.ProjectLists.Build(project, cancellationToken), cancellationToken);

    public Task<ChangeGraphResult> GetChangeGraphAsync(ChangeGraphRequest request, CancellationToken cancellationToken) =>
        Task.Run(() => Calls.ChangeGraphBuilder.Build(project, request, cancellationToken), cancellationToken);

    public Task<SequenceDiagramResult> GetSequenceDiagramAsync(SequenceDiagramRequest request, CancellationToken cancellationToken) =>
        RunExclusiveAsync(() => Calls.SequenceDiagramBuilder.Build(cache, project, request, cancellationToken), cancellationToken);

    public Task<StructureChartResult> GetStructureChartAsync(StructureChartRequest request, CancellationToken cancellationToken) =>
        Task.Run(() => Calls.StructureChartBuilder.Build(project, request, cancellationToken), cancellationToken);

    public Task<FolderGraphResult> GetFolderGraphAsync(FolderGraphRequest request, CancellationToken cancellationToken) =>
        Task.Run(() => Includes.FolderGraphBuilder.Build(project, request, cancellationToken), cancellationToken);

    public Task<Mitori.Protocol.Numbers.NanSourceResult> FindNanSourcesAsync(Mitori.Protocol.Numbers.NanSourceRequest request, CancellationToken cancellationToken) =>
        Task.Run(() => Numbers.NanSourceFinder.Find(project, request, cancellationToken), cancellationToken);

    // 索引の状態を聞くだけなら門を通らない（索引作りの最中でもすぐ返す）。
    public Task<IndexStatus> UpdateProjectIndexAsync(ProjectIndexRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(project.Update(request));

    public Task<IndexStatus> GetIndexStatusAsync(CancellationToken cancellationToken) =>
        Task.FromResult(project.GetStatus());

    public Task<IndexStatus> SetIndexingPausedAsync(bool paused, CancellationToken cancellationToken) =>
        Task.FromResult(project.SetPaused(paused));

    public void Dispose()
    {
        project.Dispose();
        cache.Dispose();
        gate.Dispose();
    }

    private async Task<T> RunExclusiveAsync<T>(Func<T> work, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // RPC の受信処理を止めないよう、解析はスレッドプールで行う。
            return await Task.Run(work, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }
}
