using System;
using System.Runtime.InteropServices;
using System.Threading;
using Mitori.Analysis;
using Mitori.Debugging;
using Mitori.Infrastructure;
using Mitori.ToolWindows;
using Mitori.ValueHistory;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Task = System.Threading.Tasks.Task;
using static Mitori.Localization.Text;

namespace Mitori
{
    /// <summary>
    /// 拡張機能の入口。VS が読み込むと InitializeAsync が呼ばれる。
    /// ここでは「部品を作ってつなぐ」だけにして、処理そのものは各クラスに置く。
    /// </summary>
    [PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
    [Guid(PackageGuids.PackageString)]
    [ProvideMenuResource("Menus.ctmenu", 1)]
    // ソリューションエクスプローラーと同じ場所にタブとして出す。
    [ProvideToolWindow(typeof(MitoriToolWindow), Style = VsDockStyle.Tabbed, Window = "3ae79031-e1bc-11d0-8f78-00a0c9110057")]
    // デバッガのイベントを最初から受け取りたいので、ソリューションを開いた時点で（裏で）読み込む。
    [ProvideAutoLoad(VSConstants.UICONTEXT.SolutionExistsAndFullyLoaded_string, PackageAutoLoadFlags.BackgroundLoad)]
    // ツール > オプション > Mitori > 全般（言葉）。
    [ProvideOptionPage(typeof(MitoriOptions), "Mitori", "General", 0, 0, true)]
    public sealed class MitoriPackage : AsyncPackage
    {
        internal MitoriOutputPane Output { get; private set; } = null!;

        internal AnalyzerClient Analyzer { get; private set; } = null!;

        internal DebuggerEventHub Debugger { get; private set; } = null!;

        internal ValueHistoryLog History { get; private set; } = null!;

        /// <summary>変更箇所の記録（トレースポイント）。</summary>
        internal TracepointRecorder Tracepoints { get; private set; } = null!;

        /// <summary>止まるたびの記録（監視リスト）。</summary>
        internal WatchRecorder Watches { get; private set; } = null!;

        /// <summary>条件チェック（止まるたびに条件を評価する）。</summary>
        internal ConditionChecker Conditions { get; private set; } = null!;

        /// <summary>プロジェクト全体の索引を、いつ作るか決める。</summary>
        internal ProjectIndexer Indexer { get; private set; } = null!;

        protected override async Task InitializeAsync(CancellationToken cancellationToken, IProgress<ServiceProgressData> progress)
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);

            // 言葉はいちばん先に決める（この後に作る画面・出力・解析サーバーがみな使う）。
            var options = (MitoriOptions)GetDialogPage(typeof(MitoriOptions));
            Language = options.LanguageCode ?? Detect(null);

            Output = await MitoriOutputPane.CreateAsync(this);
            Analyzer = new AnalyzerClient(AnalyzerClient.DefaultExecutablePath, Output);
            Debugger = await DebuggerEventHub.CreateAsync(this);

            // 値の履歴。どちらの記録も、ユーザーが始めるまでは何もしない。
            History = new ValueHistoryLog();
            History.NoteAdded += message => Output.WriteLine(F($"[履歴] {message}"));
            Tracepoints = new TracepointRecorder(Debugger, History);
            Tracepoints.CleanupLeftovers();
            Watches = new WatchRecorder(Debugger, History, Tracepoints);
            Conditions = new ConditionChecker(Debugger, History);

            // プロジェクト全体の索引。解析サーバーの中で 1 ファイルずつ、優先度を下げて作る。デバッグ中は止める。
            Indexer = new ProjectIndexer(this, Debugger.Dte, Debugger);
            Indexer.Start();

            await ShowToolWindowCommand.InitializeAsync(this);
            await TrackSymbolCommand.InitializeAsync(this);
            await ShowClassDiagramCommand.InitializeAsync(this);
            await ShowCallGraphCommand.InitializeAsync(this);
            await ShowFlowchartCommand.InitializeAsync(this);
            await ShowIncludeGraphCommand.InitializeAsync(this);
            await InspectClassCommand.InitializeAsync(this);
        }

        public override IVsAsyncToolWindowFactory GetAsyncToolWindowFactory(Guid toolWindowType) =>
            toolWindowType == typeof(MitoriToolWindow).GUID ? this : null!;

        protected override string GetToolWindowTitle(Type toolWindowType, int id) =>
            toolWindowType == typeof(MitoriToolWindow) ? "Mitori" : base.GetToolWindowTitle(toolWindowType, id);

        /// <summary>ここで返したものが MitoriToolWindow のコンストラクタに渡される。</summary>
        protected override System.Threading.Tasks.Task<object> InitializeToolWindowAsync(Type toolWindowType, int id, CancellationToken cancellationToken) =>
            System.Threading.Tasks.Task.FromResult<object>(this);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Analyzer?.Dispose();

                // DTE のイベント解除は UI スレッドでしかできない。VS の終了時は通常 UI スレッドで呼ばれる。
                if (ThreadHelper.CheckAccess())
                {
#pragma warning disable VSTHRD010 // 直前の CheckAccess で UI スレッドであることを確認済み
                    // トレースポイントはソリューションに保存されるので、残さないように消してから終わる。
                    Indexer?.Dispose();
                    Watches?.Dispose();
                    Conditions?.Dispose();
                    Tracepoints?.Dispose();
                    Debugger?.Dispose();
#pragma warning restore VSTHRD010
                }
            }

            base.Dispose(disposing);
        }
    }
}
