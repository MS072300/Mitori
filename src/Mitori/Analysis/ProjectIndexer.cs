using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EnvDTE;
using EnvDTE80;
using Mitori.Debugging;
using Mitori.Protocol.Indexing;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using Task = System.Threading.Tasks.Task;
using static Mitori.Localization.Text;

namespace Mitori.Analysis
{
    /// <summary>
    /// プロジェクト全体の索引を、いつ作るか（作り直すか）を決めて、解析サーバーに頼む。
    /// </summary>
    /// <remarks>
    /// ・ソリューションを開いたとき、プロジェクトやファイルが増減したとき: .cpp の一覧と設定を集め直して送る。
    /// ・ファイルを保存したとき: 同じ一覧を送り直す（変わったファイルだけ、解析サーバーが解析し直す）。
    /// ・デバッグ中（ゲームの実行中）は止める。デバッグを終えたら再開する。
    /// 解析は解析サーバーの中で 1 ファイルずつ進むので、ここでは待たない。
    /// </remarks>
    internal sealed class ProjectIndexer : IDisposable
    {
        private static readonly TimeSpan CollectDelay = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

        private readonly MitoriPackage package;
        private readonly DTE2 dte;
        private readonly DebuggerEventHub debugger;

        // DTE のイベントオブジェクトは、参照を持っていないとガベージコレクションで消え、イベントが届かなくなる。
        private readonly SolutionEvents solutionEvents;
        private readonly DocumentEvents documentEvents;
        private readonly ProjectItemsEvents projectItemsEvents;

        private readonly CancellationTokenSource disposal = new CancellationTokenSource();
        private List<IndexFile>? files;
        private string? solutionPath;
        private int collectGeneration;
        private int sendGeneration;
        private bool debugging;
        private bool polling;

        public ProjectIndexer(MitoriPackage package, DTE2 dte, DebuggerEventHub debugger)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            this.package = package;
            this.dte = dte;
            this.debugger = debugger;

            solutionEvents = dte.Events.SolutionEvents;
            solutionEvents.Opened += OnSolutionOpened;
            solutionEvents.AfterClosing += OnSolutionClosed;
            solutionEvents.ProjectAdded += OnProjectChanged;
            solutionEvents.ProjectRemoved += OnProjectChanged;

            documentEvents = dte.Events.DocumentEvents;
            documentEvents.DocumentSaved += OnDocumentSaved;

            projectItemsEvents = ((Events2)dte.Events).ProjectItemsEvents;
            projectItemsEvents.ItemAdded += OnProjectItemChanged;
            projectItemsEvents.ItemRemoved += OnProjectItemChanged;
            projectItemsEvents.ItemRenamed += OnProjectItemRenamed;

            debugger.Resumed += OnDebuggingStarted;
            debugger.BreakEntered += OnDebuggingStarted;
            debugger.DebuggingEnded += OnDebuggingEnded;
        }

        /// <summary>最後に聞いた索引の状態。まだ聞いていなければ null。</summary>
        public IndexStatus? Status { get; private set; }

        /// <summary>Status が変わった（UI スレッドで発生する）。</summary>
        public event EventHandler? StatusChanged;

        /// <summary>パッケージの読み込み時。ソリューションがもう開いていれば、索引作りを始める。</summary>
        public void Start()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (dte.Solution?.IsOpen == true)
            {
                ScheduleCollect();
            }
        }

        /// <summary>「索引を作り直す」ボタン。.cpp の一覧と設定を集め直して送る（構成を切り替えたあとなど）。</summary>
        public void Rebuild()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            ScheduleCollect(TimeSpan.Zero);
        }

        public void Dispose()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            disposal.Cancel();
            solutionEvents.Opened -= OnSolutionOpened;
            solutionEvents.AfterClosing -= OnSolutionClosed;
            solutionEvents.ProjectAdded -= OnProjectChanged;
            solutionEvents.ProjectRemoved -= OnProjectChanged;
            documentEvents.DocumentSaved -= OnDocumentSaved;
            projectItemsEvents.ItemAdded -= OnProjectItemChanged;
            projectItemsEvents.ItemRemoved -= OnProjectItemChanged;
            projectItemsEvents.ItemRenamed -= OnProjectItemRenamed;
            debugger.Resumed -= OnDebuggingStarted;
            debugger.BreakEntered -= OnDebuggingStarted;
            debugger.DebuggingEnded -= OnDebuggingEnded;
            disposal.Dispose();
        }

        // ---- イベント ----

        private void OnSolutionOpened() => ScheduleCollect();

        private void OnSolutionClosed()
        {
            files = null;
            solutionPath = null;
            collectGeneration++;
            sendGeneration++;
        }

        private void OnProjectChanged(Project project) => ScheduleCollect();

        private void OnProjectItemChanged(ProjectItem item) => ScheduleCollect();

        private void OnProjectItemRenamed(ProjectItem item, string oldName) => ScheduleCollect();

        private void OnDocumentSaved(Document document)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (files is not null && IsCppFile(document.FullName))
            {
                ScheduleSend();
            }
        }

        private void OnDebuggingStarted(object sender, EventArgs e)
        {
            if (!debugging)
            {
                debugging = true;
                SetPaused(true);
            }
        }

        private void OnDebuggingEnded(object sender, EventArgs e)
        {
            debugging = false;
            SetPaused(false);
        }

        // ---- 一覧を集める・送る ----

        /// <summary>少し待ってから一覧を集める。続けてイベントが来たら（ファイルをまとめて追加したなど）、最後の 1 回だけ集める。</summary>
        private void ScheduleCollect(TimeSpan? delay = null)
        {
            var generation = ++collectGeneration;
            package.JoinableTaskFactory.RunAsync(async () =>
            {
                await Task.Delay(delay ?? CollectDelay, disposal.Token).ConfigureAwait(false);
                if (generation != collectGeneration)
                {
                    return;
                }

                await CollectAndSendAsync(generation);
            }).FileAndForget("Mitori/IndexCollect");
        }

        private void ScheduleSend()
        {
            var generation = ++sendGeneration;
            package.JoinableTaskFactory.RunAsync(async () =>
            {
                await Task.Delay(CollectDelay, disposal.Token).ConfigureAwait(false);
                if (generation == sendGeneration)
                {
                    await SendAsync();
                }
            }).FileAndForget("Mitori/IndexSend");
        }

        private async Task CollectAndSendAsync(int generation)
        {
            // 優先度を下げて UI スレッドで集める（VS の設定を読む API は UI スレッド専用）。
            await package.JoinableTaskFactory.SwitchToMainThreadAsync(disposal.Token);
            if (dte.Solution?.IsOpen != true)
            {
                return;
            }

            var path = dte.Solution.FullName;
            var collected = await CompileArgumentsProvider.CollectSolutionFilesAsync(dte, package.JoinableTaskFactory);
            await package.JoinableTaskFactory.SwitchToMainThreadAsync(disposal.Token);

            if (generation != collectGeneration)
            {
                return;
            }

            files = collected;
            solutionPath = path;
            package.Output.WriteLine(F($"[索引] {collected.Count} 個の .cpp を対象にします（{System.IO.Path.GetFileName(path)}）"));
            await SendAsync();
        }

        private async Task SendAsync()
        {
            if (files is not { } list || solutionPath is not { } path)
            {
                return;
            }

            await TaskScheduler.Default;
            var service = await package.Analyzer.GetServiceAsync(disposal.Token);
            var status = await service.UpdateProjectIndexAsync(new ProjectIndexRequest { SolutionPath = path, Files = list }, disposal.Token);

            // デバッグ中に一覧を送り直したときも、止めたままにする。
            if (debugging)
            {
                status = await service.SetIndexingPausedAsync(true, disposal.Token);
            }

            await PublishAsync(status);
            EnsurePolling();
        }

        private void SetPaused(bool paused)
        {
            package.JoinableTaskFactory.RunAsync(async () =>
            {
                if (files is null)
                {
                    return;
                }

                await TaskScheduler.Default;
                var service = await package.Analyzer.GetServiceAsync(disposal.Token);
                await PublishAsync(await service.SetIndexingPausedAsync(paused, disposal.Token));
                EnsurePolling();
            }).FileAndForget("Mitori/IndexPause");
        }

        /// <summary>索引作りが終わるまで、状態を 2 秒ごとに聞いて表示を更新する。</summary>
        private void EnsurePolling()
        {
            if (polling)
            {
                return;
            }

            polling = true;
            package.JoinableTaskFactory.RunAsync(async () =>
            {
                try
                {
                    while (!disposal.IsCancellationRequested && files is not null)
                    {
                        await Task.Delay(PollInterval, disposal.Token).ConfigureAwait(false);
                        var service = await package.Analyzer.GetServiceAsync(disposal.Token);
                        var status = await service.GetIndexStatusAsync(disposal.Token);

                        // 解析サーバーが落ちて起動し直すと、一覧を忘れている。送り直す。
                        if (status.TotalFiles == 0 && files is { Count: > 0 })
                        {
                            await SendAsync();
                            continue;
                        }

                        await PublishAsync(status);
                        var done = status.IndexedFiles + status.FailedFiles >= status.TotalFiles && !status.IsRunning;
                        if (done || status.IsPaused)
                        {
                            break;
                        }
                    }
                }
                finally
                {
                    polling = false;
                }
            }).FileAndForget("Mitori/IndexPoll");
        }

        private async Task PublishAsync(IndexStatus status)
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync(disposal.Token);
            Status = status;
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }

        private static bool IsCppFile(string path)
        {
            var extension = System.IO.Path.GetExtension(path)?.ToLowerInvariant();
            return extension is ".cpp" or ".cc" or ".cxx" or ".c" or ".h" or ".hpp" or ".hh" or ".hxx" or ".inl";
        }

        /// <summary>ツールウィンドウに出す一行。</summary>
        public static string Describe(IndexStatus? status)
        {
            if (status is null || status.TotalFiles == 0)
            {
                return L("索引: まだありません（ソリューションを開くと、裏で作り始めます）");
            }

            var done = status.IndexedFiles + status.FailedFiles >= status.TotalFiles && !status.IsRunning;
            var failed = status.FailedFiles > 0 ? F($"、失敗 {status.FailedFiles}") : "";
            if (status.IsPaused && !done)
            {
                return F($"索引: {status.IndexedFiles} / {status.TotalFiles} ファイルで一時停止中（デバッグ中はゲームを重くしないよう止めています）{failed}");
            }

            if (!done)
            {
                var current = status.CurrentFile is { } file ? F($"（{System.IO.Path.GetFileName(file)} を解析中）") : "";
                return F($"索引: 作成中 {status.IndexedFiles} / {status.TotalFiles} ファイル{current}{failed}");
            }

            return F($"索引: プロジェクト全体 {status.IndexedFiles} ファイル（クラス {status.ClassCount}{failed}）");
        }
    }
}
