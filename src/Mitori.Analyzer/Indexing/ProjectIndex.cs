using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ClangSharp.Interop;
using Mitori.Analyzer.Calls;
using Mitori.Analyzer.Clang;
using Mitori.Analyzer.Diagrams;
using Mitori.Analyzer.Gpu;
using Mitori.Analyzer.Includes;
using Mitori.Analyzer.Parsing;
using Mitori.Analyzer.Performance;
using Mitori.Analyzer.References;
using Mitori.Protocol;
using Mitori.Protocol.Indexing;
using Mitori.Protocol.Symbols;
using static Mitori.Localization.Text;

namespace Mitori.Analyzer.Indexing;

/// <summary>
/// プロジェクト全体の索引。ソリューションの .cpp を裏で 1 つずつ解析し、
/// 「どのシンボルがどこで使われているか」と「どんなクラスがあるか」を控えておく。
/// </summary>
/// <remarks>
/// ゲームを重くしないための決まり:
/// ・解析は 1 ファイルずつ、ほかの解析（追跡など）と順番に行う。ユーザーの操作は、長くても 1 ファイル分待つだけ。
/// ・解析するスレッドの優先度を下げる。
/// ・VS からの指示で止まる（デバッグ中）。
/// ・構文木は 1 ファイル解析したらすぐ捨てる（控えるのは参照とクラスの一覧だけ）。
/// ・ディスクに保存しておき、次回は変わったファイルだけ解析し直す。
///
/// ヘッダの受け持ち:
/// Player.h を 20 個の .cpp が #include していても、Player.h の中の参照を 20 回控えないよう、
/// 最初に Player.h を読んだ .cpp だけが受け持つ（ほかの .cpp は Player.h の中をたどらない）。
/// </remarks>
internal sealed class ProjectIndex : IDisposable
{
    private const int SaveEveryFiles = 10;

    private const CXTranslationUnit_Flags ParseFlags =
        CXTranslationUnit_Flags.CXTranslationUnit_DetailedPreprocessingRecord
        | CXTranslationUnit_Flags.CXTranslationUnit_KeepGoing
        | CXTranslationUnit_Flags.CXTranslationUnit_IgnoreNonErrorsFromIncludedFiles;

    private readonly object sync = new();
    private readonly string? resourceDirectory;
    private readonly Func<Action, Task> runExclusive;
    private readonly SemaphoreSlim wake = new(0);
    private readonly CancellationTokenSource stop = new();

    // 以下は sync で守る。
    private readonly Dictionary<string, IndexFile> targets = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> argumentHashes = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, FileEntry> entries = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string> owners = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> forceStale = new(StringComparer.OrdinalIgnoreCase);
    private string? solutionPath;
    private string? loadedSolution;
    private bool paused;
    private string? currentFile;
    private int remaining;
    private bool dirty;
    private Task? worker;

    // 問い合わせ用にまとめ直したもの。索引が変わったら捨てて、次の問い合わせで作り直す。
    private Dictionary<string, List<SymbolReference>>? referencesByUsr;
    private List<ClassModel>? classes;
    private CallData? calls;
    private List<IncludeEdge>? includes;

    /// <param name="runExclusive">libclang を使う処理を、ほかの解析と順番に走らせる（AnalyzerService の門番）。</param>
    public ProjectIndex(string? resourceDirectory, Func<Action, Task> runExclusive)
    {
        this.resourceDirectory = resourceDirectory;
        this.runExclusive = runExclusive;
    }

    public IndexStatus Update(ProjectIndexRequest request)
    {
        lock (sync)
        {
            solutionPath = request.SolutionPath;
            targets.Clear();
            argumentHashes.Clear();
            foreach (var file in request.Files)
            {
                var path = ClangInterop.NormalizePath(file.FilePath);
                targets[path] = file;
                argumentHashes[path] = Hash(JsonSerializer.Serialize(file.Arguments));
            }

            // 一覧から消えた .cpp の分は捨てる。受け持っていたヘッダは、ほかの .cpp に受け持ち直してもらう。
            foreach (var removed in entries.Keys.Where(path => !targets.ContainsKey(path)).ToList())
            {
                ReleaseOwnership(entries[removed], keep: null);
                entries.Remove(removed);
                Invalidate();
            }

            EnsureWorker();
        }

        wake.Release();
        return GetStatus();
    }

    public IndexStatus SetPaused(bool value)
    {
        lock (sync)
        {
            paused = value;
        }

        if (!value)
        {
            wake.Release();
        }

        return GetStatus();
    }

    public IndexStatus GetStatus()
    {
        lock (sync)
        {
            var failed = targets.Keys.Count(path => entries.TryGetValue(path, out var e) && e.Failed);
            return new IndexStatus
            {
                TotalFiles = targets.Count,
                IndexedFiles = Math.Max(0, targets.Keys.Count(entries.ContainsKey) - failed - remaining),
                FailedFiles = failed,
                CurrentFile = currentFile,
                IsRunning = currentFile is not null,
                IsPaused = paused,
                ClassCount = BuildClasses().Count,
                ReferenceCount = entries.Values.Sum(e => e.References.Count),
            };
        }
    }

    /// <summary>索引の、そのシンボルへの参照すべて（ほかのファイルの分）。</summary>
    public IReadOnlyList<SymbolReference> ReferencesTo(string usr)
    {
        lock (sync)
        {
            if (referencesByUsr is null)
            {
                referencesByUsr = new Dictionary<string, List<SymbolReference>>(StringComparer.Ordinal);
                foreach (var entry in LiveEntries())
                {
                    foreach (var reference in entry.References)
                    {
                        if (!referencesByUsr.TryGetValue(reference.Usr, out var list))
                        {
                            referencesByUsr[reference.Usr] = list = new List<SymbolReference>();
                        }

                        list.Add(reference);
                    }
                }
            }

            return referencesByUsr.TryGetValue(usr, out var found) ? found : Array.Empty<SymbolReference>();
        }
    }

    /// <summary>索引の参照すべてを順に渡す（依存の線を作るため）。ロックを持ったまま呼ぶので、action は軽くする。</summary>
    public void ForEachReference(Action<SymbolReference> action)
    {
        lock (sync)
        {
            foreach (var entry in LiveEntries())
            {
                foreach (var reference in entry.References)
                {
                    action(reference);
                }
            }
        }
    }

    /// <summary>索引のクラスすべて。</summary>
    /// <summary>索引の対象のソリューション（.sln のパス）。まだ受け取っていなければ null。</summary>
    public string? SolutionPath
    {
        get
        {
            lock (sync)
            {
                return solutionPath;
            }
        }
    }

    public IReadOnlyList<ClassModel> Classes
    {
        get
        {
            lock (sync)
            {
                return BuildClasses();
            }
        }
    }

    /// <summary>索引のパイプラインの材料（.cpp ごと）。</summary>
    public IReadOnlyList<PipelineFacts> PipelineFacts
    {
        get
        {
            lock (sync)
            {
                return LiveEntries().Select(e => e.Pipeline).OfType<PipelineFacts>().ToList();
            }
        }
    }

    /// <summary>索引の、毎フレームの重い処理を探す材料（.cpp ごと）。</summary>
    public IReadOnlyList<FrameFacts> FrameFacts
    {
        get
        {
            lock (sync)
            {
                return LiveEntries().Select(e => e.Frame).OfType<FrameFacts>().ToList();
            }
        }
    }

    /// <summary>索引の、delete し忘れとコードが読むファイルを調べる材料（.cpp ごと）。</summary>
    public IReadOnlyList<Smells.OwnershipFacts> OwnershipFacts
    {
        get
        {
            lock (sync)
            {
                return LiveEntries().Select(e => e.Ownership).OfType<Smells.OwnershipFacts>().ToList();
            }
        }
    }

    /// <summary>索引の、「エラーは出ないけど動きがおかしい」を探す材料（.cpp ごと）。</summary>
    public IReadOnlyList<Smells.PitfallFacts> PitfallFacts
    {
        get
        {
            lock (sync)
            {
                return LiveEntries().Select(e => e.Pitfalls).OfType<Smells.PitfallFacts>().ToList();
            }
        }
    }

    /// <summary>索引の #include（同じ #include を何回も数えないよう、重ねたものは 1 つにする）。</summary>
    public IReadOnlyList<IncludeEdge> Includes
    {
        get
        {
            lock (sync)
            {
                return includes ??= LiveEntries().SelectMany(e => e.Includes).Distinct().ToList();
            }
        }
    }

    /// <summary>索引の呼び出し（Call の参照のうち、どの関数の中かが分かるもの）と、関数の名前と場所。</summary>
    public CallData Calls
    {
        get
        {
            lock (sync)
            {
                if (calls is null)
                {
                    var live = LiveEntries().ToList();
                    var functions = new Dictionary<string, FunctionModel>(StringComparer.Ordinal);
                    foreach (var function in live.SelectMany(e => e.Functions))
                    {
                        functions[function.Usr] = functions.TryGetValue(function.Usr, out var current)
                            ? FunctionModel.Prefer(current, function)
                            : function;
                    }

                    calls = new CallData(
                        live.SelectMany(e => e.References).Where(r => r.Kind == ReferenceKind.Call && r.ContainerUsr is not null).ToList(),
                        functions);
                }

                return calls;
            }
        }
    }

    /// <summary>結果に添える「どこまで探したか」の説明。</summary>
    public string DescribeScope()
    {
        var status = GetStatus();
        if (status.TotalFiles == 0)
        {
            return L("範囲: このファイルと、#include しているヘッダ（プロジェクト全体の索引はまだありません）");
        }

        var progress = status.IndexedFiles >= status.TotalFiles - status.FailedFiles
            ? F($"索引 {status.IndexedFiles} / {status.TotalFiles} ファイル")
            : F($"索引作成中 {status.IndexedFiles} / {status.TotalFiles} ファイル{(status.IsPaused ? L("・一時停止中") : "")}");
        return F($"範囲: プロジェクト全体（{progress}）");
    }

    public void Dispose()
    {
        stop.Cancel();
        try
        {
            worker?.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
        }

        SaveIfDirty();
        stop.Dispose();
        wake.Dispose();
    }

    private void EnsureWorker()
    {
        if (worker is null || worker.IsCompleted)
        {
            worker = Task.Run(RunAsync);
        }
    }

    private async Task RunAsync()
    {
        var sinceSave = 0;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await wake.WaitAsync(stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            LoadIfNeeded();

            // 今の一覧のうち、解析し直しが要るものを順に。途中で一覧が変わっても、1 つずつ確かめ直すので問題ない。
            List<string> pending;
            lock (sync)
            {
                pending = targets.Keys.Where(path => !IsFresh(path)).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
                remaining = pending.Count;
            }

            foreach (var path in pending)
            {
                IndexFile? file;
                lock (sync)
                {
                    if (paused || stop.IsCancellationRequested)
                    {
                        break;
                    }

                    if (!targets.TryGetValue(path, out file) || IsFresh(path))
                    {
                        remaining = Math.Max(0, remaining - 1);
                        continue;
                    }

                    currentFile = path;
                }

                try
                {
                    await runExclusive(() => IndexOne(path, file)).ConfigureAwait(false);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    Console.Error.WriteLine(F($"索引: {path} の解析に失敗: {e.Message}"));
                    StoreFailure(path, file);
                }
                finally
                {
                    lock (sync)
                    {
                        currentFile = null;
                        remaining = Math.Max(0, remaining - 1);
                    }
                }

                if (++sinceSave >= SaveEveryFiles)
                {
                    sinceSave = 0;
                    SaveIfDirty();
                }
            }

            lock (sync)
            {
                remaining = 0;
            }

            SaveIfDirty();
        }
    }

    /// <summary>1 ファイル解析して、索引に入れる。runExclusive の中（ほかの解析と同時には走らない）で呼ばれる。</summary>
    private void IndexOne(string path, IndexFile file)
    {
        var thread = Thread.CurrentThread;
        var priority = thread.Priority;
        thread.Priority = ThreadPriority.BelowNormal;
        var stopwatch = Stopwatch.StartNew();

        try
        {
            var arguments = ClangArgumentBuilder.Build(path, file.Arguments, resourceDirectory);
            using var index = CXIndex.Create(excludeDeclarationsFromPch: false, displayDiagnostics: false);
            var error = CXTranslationUnit.TryParseFullArgv(
                index, path, arguments.ToArray(), Array.Empty<CXUnsavedFile>(), ParseFlags, out var translationUnit);
            if (error != CXErrorCode.CXError_Success || translationUnit.Handle == IntPtr.Zero)
            {
                StoreFailure(path, file);
                return;
            }

            try
            {
                var text = new SourceTextCache(path, null);
                var owned = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { path };

                var collector = ReferenceCollector.ForAllSymbols(text, candidate => Claim(path, candidate, owned), stop.Token);
                collector.Run(translationUnit);

                var classModels = ClassIndex.Build(translationUnit, text, stop.Token).Classes.Values
                    .Where(c => c.Location is { } location && owned.Contains(location.FilePath))
                    .Select(c => c.ToExternal())
                    .ToList();

                var dependencies = ClangInterop.GetUserInclusions(translationUnit);
                dependencies.Add(path);

                var entry = new FileEntry
                {
                    FilePath = path,
                    ArgumentsHash = argumentHashes.GetValueOrDefault(path, ""),
                    Dependencies = dependencies.Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(d => d, LastWrite, StringComparer.OrdinalIgnoreCase),
                    OwnedFiles = owned.ToList(),
                    References = collector.AllResults.ToList(),
                    Classes = classModels,
                    // ほかの .cpp が受け持つヘッダの関数でも、ここで呼んでいれば名前は控える（定義の場所はそちらの索引が持つ）。
                    Functions = collector.Functions.ToList(),

                    // #include は、読んだファイル全部の分を控える（#include しか書いていないヘッダは、どの .cpp も受け持たないことがあるため）。
                    // 同じヘッダの #include は .cpp ごとに重なるが、使うときに 1 つにまとめる。
                    Includes = IncludeScanner.Scan(translationUnit),
                    ErrorCount = TranslationUnitParser.CountErrors(translationUnit),
                    Pipeline = ExtractPipeline(translationUnit, text, owned, path),
                    Frame = ExtractFrame(translationUnit, text, owned, path),
                    Ownership = ExtractOwnership(translationUnit, text, owned, path),
                    Pitfalls = ExtractPitfalls(translationUnit, text, owned, path),
                };

                lock (sync)
                {
                    if (entries.TryGetValue(path, out var previous))
                    {
                        ReleaseOwnership(previous, keep: owned);
                    }

                    entries[path] = entry;
                    forceStale.Remove(path);
                    Invalidate();
                }

                Console.Error.WriteLine(
                    F($"索引: {Path.GetFileName(path)} 参照 {entry.References.Count} / クラス {classModels.Count} / エラー {entry.ErrorCount} / {stopwatch.ElapsedMilliseconds} ms"));
            }
            finally
            {
                translationUnit.Dispose();
            }
        }
        finally
        {
            thread.Priority = priority;
        }
    }

    /// <summary>D3D12 のパイプラインの設定を読む。読み方の不具合で索引ごと失敗しないよう、失敗はその .cpp の分を諦めるだけにする。</summary>
    private PipelineFacts? ExtractPipeline(CXTranslationUnit translationUnit, SourceTextCache text, HashSet<string> owned, string path)
    {
        try
        {
            return PipelineExtractor.Extract(translationUnit, text, owned, stop.Token);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Console.Error.WriteLine(F($"パイプラインの設定を読めませんでした: {Path.GetFileName(path)}: {e.Message}"));
            return null;
        }
    }

    /// <summary>毎フレームの重い処理を探す材料を読む。失敗はその .cpp の分を諦めるだけにする。</summary>
    private FrameFacts? ExtractFrame(CXTranslationUnit translationUnit, SourceTextCache text, HashSet<string> owned, string path)
    {
        try
        {
            return FrameCostExtractor.Extract(translationUnit, text, owned, stop.Token);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Console.Error.WriteLine(F($"関数の中身（毎フレームの重い処理）を読めませんでした: {Path.GetFileName(path)}: {e.Message}"));
            return null;
        }
    }

    /// <summary>delete し忘れとコードが読むファイルを調べる材料を読む。失敗はその .cpp の分を諦めるだけにする。</summary>
    private Smells.OwnershipFacts? ExtractOwnership(CXTranslationUnit translationUnit, SourceTextCache text, HashSet<string> owned, string path)
    {
        try
        {
            return Smells.OwnershipExtractor.Extract(translationUnit, text, owned, stop.Token);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Console.Error.WriteLine(F($"new・delete を読めませんでした: {Path.GetFileName(path)}: {e.Message}"));
            return null;
        }
    }

    /// <summary>「エラーは出ないけど動きがおかしい」を探す材料を読む。失敗はその .cpp の分を諦めるだけにする。</summary>
    private Smells.PitfallFacts? ExtractPitfalls(CXTranslationUnit translationUnit, SourceTextCache text, HashSet<string> owned, string path)
    {
        try
        {
            return Smells.PitfallExtractor.Extract(translationUnit, text, owned, stop.Token);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Console.Error.WriteLine(F($"D3D12・memcpy・通信の呼び出しを読めませんでした: {Path.GetFileName(path)}: {e.Message}"));
            return null;
        }
    }

    /// <summary>
    /// ヘッダの受け持ちを決める。まだ誰も受け持っていないか、自分が受け持っているなら、自分がたどる。
    /// 受け持っていた .cpp が一覧から消えていたら、引き継ぐ。
    /// </summary>
    private bool Claim(string mainFile, string candidate, HashSet<string> owned)
    {
        if (owned.Contains(candidate))
        {
            return true;
        }

        lock (sync)
        {
            if (owners.TryGetValue(candidate, out var owner)
                && !string.Equals(owner, mainFile, StringComparison.OrdinalIgnoreCase)
                && targets.ContainsKey(owner)
                && entries.TryGetValue(owner, out var ownerEntry)
                && !ownerEntry.Failed)
            {
                return false;
            }

            owners[candidate] = mainFile;
        }

        owned.Add(candidate);
        return true;
    }

    /// <summary>
    /// entry が受け持っていたヘッダ（keep に無いもの）を手放す。
    /// そのヘッダを #include している .cpp は、ヘッダの中をたどっていないので、解析し直して受け持ってもらう。
    /// </summary>
    private void ReleaseOwnership(FileEntry entry, HashSet<string>? keep)
    {
        foreach (var file in entry.OwnedFiles)
        {
            if (keep is not null && keep.Contains(file))
            {
                continue;
            }

            if (owners.TryGetValue(file, out var owner) && string.Equals(owner, entry.FilePath, StringComparison.OrdinalIgnoreCase))
            {
                owners.Remove(file);
                foreach (var other in entries.Values.Where(e => e.Dependencies.ContainsKey(file) && e != entry))
                {
                    forceStale.Add(other.FilePath);
                }
            }
        }
    }

    private void StoreFailure(string path, IndexFile file)
    {
        lock (sync)
        {
            if (entries.TryGetValue(path, out var previous))
            {
                ReleaseOwnership(previous, keep: null);
            }

            entries[path] = new FileEntry
            {
                FilePath = path,
                ArgumentsHash = argumentHashes.GetValueOrDefault(path, ""),
                Dependencies = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase) { [path] = LastWrite(path) },
                Failed = true,
            };
            forceStale.Remove(path);
            Invalidate();
        }
    }

    /// <summary>
    /// 索引が今のファイルの中身と合っているか。設定が同じで、.cpp と #include しているヘッダがどれも変わっていなければ合っている。
    /// 解析に失敗したファイルも、変わるまではやり直さない（何度やっても失敗するため）。
    /// </summary>
    private bool IsFresh(string path)
    {
        if (forceStale.Contains(path) || !entries.TryGetValue(path, out var entry))
        {
            return false;
        }

        if (entry.ArgumentsHash != argumentHashes.GetValueOrDefault(path, ""))
        {
            return false;
        }

        foreach (var (dependency, time) in entry.Dependencies)
        {
            if (LastWrite(dependency) != time)
            {
                return false;
            }
        }

        return true;
    }

    private IEnumerable<FileEntry> LiveEntries() =>
        entries.Values.Where(e => !e.Failed && targets.ContainsKey(e.FilePath));

    private List<ClassModel> BuildClasses()
    {
        if (classes is null)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            classes = LiveEntries().SelectMany(e => e.Classes).Where(c => seen.Add(c.Key)).ToList();
        }

        return classes;
    }

    private void Invalidate()
    {
        referencesByUsr = null;
        classes = null;
        calls = null;
        includes = null;
        dirty = true;
    }

    private static long LastWrite(string path)
    {
        try
        {
            return File.Exists(path) ? File.GetLastWriteTimeUtc(path).Ticks : -1;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return -1;
        }
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];

    // ---- 保存と読み込み ----

    private void LoadIfNeeded()
    {
        string? solution;
        lock (sync)
        {
            solution = solutionPath;
            if (solution is null || string.Equals(solution, loadedSolution, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            loadedSolution = solution;
        }

        var loaded = IndexStore.Load(solution);
        lock (sync)
        {
            entries = new Dictionary<string, FileEntry>(StringComparer.OrdinalIgnoreCase);
            owners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in loaded.Where(e => targets.ContainsKey(e.FilePath)))
            {
                entries[entry.FilePath] = entry;
                foreach (var file in entry.OwnedFiles)
                {
                    owners.TryAdd(file, entry.FilePath);
                }
            }

            Invalidate();
            dirty = false;
        }

        if (loaded.Count > 0)
        {
            Console.Error.WriteLine(F($"索引: 保存してあった {loaded.Count} ファイル分を読み込みました"));
        }
    }

    private void SaveIfDirty()
    {
        string? solution;
        List<FileEntry> snapshot;
        lock (sync)
        {
            if (!dirty || loadedSolution is null)
            {
                return;
            }

            solution = loadedSolution;
            snapshot = entries.Values.ToList();
            dirty = false;
        }

        try
        {
            IndexStore.Save(solution, snapshot);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine(F($"索引を保存できませんでした: {e.Message}"));
        }
    }
}

/// <summary>呼び出しグラフ用にまとめた索引。Functions は USR → 関数（定義の場所を知っているものを優先）。</summary>
internal sealed record CallData(IReadOnlyList<SymbolReference> Calls, IReadOnlyDictionary<string, FunctionModel> Functions);

/// <summary>.cpp 1 つ分の索引。作ったあとは書き換えない（問い合わせと並んで読まれるため）。</summary>
internal sealed class FileEntry
{
    public string FilePath { get; init; } = "";

    /// <summary>コンパイル設定のハッシュ。設定が変わったら解析し直す。</summary>
    public string ArgumentsHash { get; init; } = "";

    /// <summary>この .cpp が読んだファイル（システムヘッダを除く）と、そのときの更新日時。</summary>
    public Dictionary<string, long> Dependencies { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>この .cpp が受け持ったファイル（自分自身と、最初に読んだヘッダ）。</summary>
    public List<string> OwnedFiles { get; init; } = new();

    public List<SymbolReference> References { get; init; } = new();
    public List<ClassModel> Classes { get; init; } = new();

    /// <summary>受け持ったファイルに出てきた関数（呼び出しグラフの箱の名前と場所）。</summary>
    public List<FunctionModel> Functions { get; init; } = new();

    /// <summary>この .cpp が読んだファイルに書いてある #include（#include グラフの「このファイルを #include しているファイル」）。</summary>
    public List<IncludeEdge> Includes { get; init; } = new();

    /// <summary>D3D12 のパイプラインの設定（無ければ null）。</summary>
    public PipelineFacts? Pipeline { get; init; }

    /// <summary>呼び出し（条件・ループの中か付き）・重い処理・メインループ（無ければ null）。</summary>
    public FrameFacts? Frame { get; init; }

    /// <summary>new・delete・ポインタの行き先・ファイル名らしい文字列（無ければ null）。</summary>
    public Smells.OwnershipFacts? Ownership { get; init; }

    /// <summary>D3D12・memcpy・通信の呼び出しと、その前後の代入・変数（無ければ null）。</summary>
    public Smells.PitfallFacts? Pitfalls { get; init; }

    public bool Failed { get; init; }
    public int ErrorCount { get; init; }
}
