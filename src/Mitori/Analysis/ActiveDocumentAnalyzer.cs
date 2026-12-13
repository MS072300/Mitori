using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EnvDTE;
using EnvDTE80;
using Mitori.Protocol;
using Mitori.Protocol.Classes;
using Mitori.Protocol.Graphs;
using Mitori.Protocol.Metrics;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Threading;
using static Mitori.Localization.Text;

namespace Mitori.Analysis
{
    /// <summary>解析を依頼した時点の、開いているファイルの状態。</summary>
    internal sealed class DocumentSnapshot
    {
        public DocumentSnapshot(string filePath, SourceLocation? caret, string configurationLabel, ParseRequest request)
        {
            FilePath = filePath;
            Caret = caret;
            ConfigurationLabel = configurationLabel;
            Request = request;
        }

        public string FilePath { get; }

        /// <summary>カーソル位置。列は文字単位（VS のエディタの表示と同じ）。</summary>
        public SourceLocation? Caret { get; }

        public string ConfigurationLabel { get; }
        public ParseRequest Request { get; }
    }

    /// <summary>ファイル解析 1 回分の結果。</summary>
    internal sealed class AnalysisOutcome
    {
        public AnalysisOutcome(DocumentSnapshot snapshot, ParseResult result)
        {
            Snapshot = snapshot;
            Result = result;
        }

        public DocumentSnapshot Snapshot { get; }
        public ParseResult Result { get; }
    }

    /// <summary>追跡 1 回分の結果。</summary>
    internal sealed class TrackingOutcome
    {
        public TrackingOutcome(DocumentSnapshot snapshot, FindReferencesResult result)
        {
            Snapshot = snapshot;
            Result = result;
        }

        public DocumentSnapshot Snapshot { get; }
        public FindReferencesResult Result { get; }
    }

    /// <summary>
    /// エディタで開いているファイルを解析サーバーに送って、解析・追跡する。
    /// VS の API（UI スレッド専用）で情報を集める → 裏のスレッドで解析を待つ → 結果を返す、の順に動く。
    /// </summary>
    internal sealed class ActiveDocumentAnalyzer
    {
        private readonly MitoriPackage package;

        public ActiveDocumentAnalyzer(MitoriPackage package)
        {
            this.package = package;
        }

        public async Task<AnalysisOutcome> AnalyzeAsync(CancellationToken cancellationToken)
        {
            var snapshot = await CaptureAsync(cancellationToken);

            // UI を止めないよう、裏のスレッドで解析サーバーの返事を待つ。
            await TaskScheduler.Default;
            var service = await package.Analyzer.GetServiceAsync(cancellationToken);
            var result = await service.ParseFileAsync(snapshot.Request, cancellationToken);

            WriteAnalysisToOutput(snapshot, result);
            return new AnalysisOutcome(snapshot, result);
        }

        public async Task<TrackingOutcome> TrackAtCaretAsync(CancellationToken cancellationToken)
        {
            var snapshot = await CaptureAsync(cancellationToken);
            var caret = snapshot.Caret
                ?? throw new InvalidOperationException(L("カーソル位置を取得できません。コードのエディタでカーソルを置いてください。"));

            await TaskScheduler.Default;
            var service = await package.Analyzer.GetServiceAsync(cancellationToken);
            var result = await service.FindReferencesAsync(
                new FindReferencesRequest { Parse = snapshot.Request, Line = caret.Line, Column = caret.Column },
                cancellationToken);

            WriteTrackingToOutput(snapshot, result);
            return new TrackingOutcome(snapshot, result);
        }

        /// <summary>カーソル位置のクラスを中心にしたクラス図。options の範囲指定（段数など）を使う。</summary>
        public async Task<ClassDiagramResult> ClassDiagramAtCaretAsync(ClassDiagramRequest options, CancellationToken cancellationToken)
        {
            var snapshot = await CaptureAsync(cancellationToken);
            var caret = snapshot.Caret
                ?? throw new InvalidOperationException(L("カーソル位置を取得できません。コードのエディタでカーソルを置いてください。"));

            options.Parse = snapshot.Request;
            options.Line = caret.Line;
            options.Column = caret.Column;

            await TaskScheduler.Default;
            var service = await package.Analyzer.GetServiceAsync(cancellationToken);
            var result = await service.GetClassDiagramAsync(options, cancellationToken);

            package.Output.WriteLine("");
            package.Output.WriteLine(F($"=== クラス図: {snapshot.Caret}"));
            WriteCommonHeader(snapshot, null);
            package.Output.WriteLine(result.Succeeded && result.Graph is { } graph
                ? F($"結果: クラス {graph.Nodes.Count} / 線 {graph.Edges.Count}{(result.Truncated ? L("（上限で打ち切り）") : "")} / 解析エラー {result.ParseErrorCount} / {result.ElapsedMilliseconds:F0} ms")
                : F($"見つかりません: {result.Message}"));
            return result;
        }

        /// <summary>カーソル位置の関数を中心にした呼び出しグラフ。options の範囲指定（段数など）を使う。</summary>
        public async Task<CallGraphResult> CallGraphAtCaretAsync(CallGraphRequest options, CancellationToken cancellationToken)
        {
            var snapshot = await CaptureAsync(cancellationToken);
            var caret = snapshot.Caret
                ?? throw new InvalidOperationException(L("カーソル位置を取得できません。コードのエディタでカーソルを置いてください。"));

            options.Parse = snapshot.Request;
            options.Line = caret.Line;
            options.Column = caret.Column;

            await TaskScheduler.Default;
            var service = await package.Analyzer.GetServiceAsync(cancellationToken);
            var result = await service.GetCallGraphAsync(options, cancellationToken);

            package.Output.WriteLine("");
            package.Output.WriteLine(F($"=== 呼び出しグラフ: {snapshot.Caret}"));
            WriteCommonHeader(snapshot, null);
            package.Output.WriteLine(result.Succeeded && result.Graph is { } graph
                ? F($"結果: 関数 {graph.Nodes.Count} / 線 {graph.Edges.Count}{(result.Truncated ? L("（上限で打ち切り）") : "")} / 解析エラー {result.ParseErrorCount} / {result.ElapsedMilliseconds:F0} ms")
                : F($"見つかりません: {result.Message}"));
            return result;
        }

        /// <summary>カーソル位置の関数のシーケンス図。</summary>
        public async Task<SequenceDiagramResult> SequenceDiagramAtCaretAsync(SequenceDiagramRequest options, CancellationToken cancellationToken)
        {
            var snapshot = await CaptureAsync(cancellationToken);
            var caret = snapshot.Caret
                ?? throw new InvalidOperationException(L("カーソル位置を取得できません。コードのエディタでカーソルを置いてください。"));

            options.Parse = snapshot.Request;
            options.Line = caret.Line;
            options.Column = caret.Column;

            await TaskScheduler.Default;
            var service = await package.Analyzer.GetServiceAsync(cancellationToken);
            var result = await service.GetSequenceDiagramAsync(options, cancellationToken);

            package.Output.WriteLine("");
            package.Output.WriteLine(F($"=== シーケンス図: {snapshot.Caret}"));
            WriteCommonHeader(snapshot, null);
            package.Output.WriteLine(result.Succeeded
                ? F($"結果: オブジェクト {result.Lifelines.Count} / 矢印 {result.Messages.Count}{(result.Truncated ? L("（上限で打ち切り）") : "")} / 解析エラー {result.ParseErrorCount} / {result.ElapsedMilliseconds:F0} ms")
                : F($"描けません: {result.Message}"));
            return result;
        }

        /// <summary>カーソル位置の関数のフローチャートと、そのファイルの関数の複雑度の一覧。</summary>
        public async Task<(FlowchartResult Flowchart, FunctionMetricsResult Metrics)> FlowchartAtCaretAsync(FlowchartRequest options, CancellationToken cancellationToken)
        {
            var snapshot = await CaptureAsync(cancellationToken);
            var caret = snapshot.Caret
                ?? throw new InvalidOperationException(L("カーソル位置を取得できません。コードのエディタでカーソルを置いてください。"));

            options.Parse = snapshot.Request;
            options.Line = caret.Line;
            options.Column = caret.Column;

            await TaskScheduler.Default;
            var service = await package.Analyzer.GetServiceAsync(cancellationToken);
            var result = await service.GetFlowchartAsync(options, cancellationToken);
            var metrics = await service.GetFunctionMetricsAsync(new FunctionMetricsRequest { Parse = snapshot.Request }, cancellationToken);

            package.Output.WriteLine("");
            package.Output.WriteLine(F($"=== フローチャート: {snapshot.Caret}"));
            WriteCommonHeader(snapshot, null);
            package.Output.WriteLine(result.Succeeded && result.Graph is { } graph
                ? F($"結果: 箱 {graph.Nodes.Count} / 線 {graph.Edges.Count} / 複雑度 {result.Metrics?.Complexity} / 解析エラー {result.ParseErrorCount} / {result.ElapsedMilliseconds:F0} ms")
                : F($"描けません: {result.Message}"));
            return (result, metrics);
        }

        /// <summary>カーソル位置の enum（決まらなければ、今のファイルでいちばん遷移の多い enum）の状態遷移図。</summary>
        public async Task<StateMachineResult> StateMachineAtCaretAsync(StateMachineRequest options, CancellationToken cancellationToken)
        {
            var snapshot = await CaptureAsync(cancellationToken);
            options.Parse = snapshot.Request;
            options.Line = snapshot.Caret?.Line ?? 0;
            options.Column = snapshot.Caret?.Column ?? 0;

            await TaskScheduler.Default;
            var service = await package.Analyzer.GetServiceAsync(cancellationToken);
            var result = await service.GetStateMachineAsync(options, cancellationToken);

            package.Output.WriteLine("");
            package.Output.WriteLine(F($"=== 状態遷移図: {snapshot.FilePath}"));
            WriteCommonHeader(snapshot, null);
            package.Output.WriteLine(result.Succeeded && result.Graph is { } graph
                ? F($"結果: {result.EnumName} / 箱 {graph.Nodes.Count} / 遷移 {graph.Edges.Count} / 気になる所 {result.Findings.Count} / 解析エラー {result.ParseErrorCount} / {result.ElapsedMilliseconds:F0} ms")
                : F($"描けません: {result.Message}"));
            return result;
        }

        /// <summary>今のファイルの #include グラフ。options の範囲指定（段数など）を使う。</summary>
        public async Task<IncludeGraphResult> IncludeGraphAsync(IncludeGraphRequest options, CancellationToken cancellationToken)
        {
            var snapshot = await CaptureAsync(cancellationToken);
            options.Parse = snapshot.Request;

            await TaskScheduler.Default;
            var service = await package.Analyzer.GetServiceAsync(cancellationToken);
            var result = await service.GetIncludeGraphAsync(options, cancellationToken);

            package.Output.WriteLine("");
            package.Output.WriteLine(F($"=== #include グラフ: {snapshot.FilePath}"));
            WriteCommonHeader(snapshot, null);
            package.Output.WriteLine(result.Succeeded && result.Graph is { } graph
                ? F($"結果: ファイル {graph.Nodes.Count} / 線 {graph.Edges.Count}{(result.Truncated ? L("（上限で打ち切り）") : "")} / 読むファイル {result.TotalFiles}（システムヘッダ以外 {result.UserFiles}）/ {result.ElapsedMilliseconds:F0} ms")
                : F($"作れません: {result.Message}"));
            return result;
        }

        /// <summary>カーソル位置のクラスの、仮想関数とメモリ配置。注意は出力ウィンドウにも「ファイル(行,列): warning:」の形で出す。</summary>
        public async Task<ClassInspectionResult> InspectClassAtCaretAsync(CancellationToken cancellationToken)
        {
            var snapshot = await CaptureAsync(cancellationToken);
            var caret = snapshot.Caret
                ?? throw new InvalidOperationException(L("カーソル位置を取得できません。コードのエディタでカーソルを置いてください。"));

            await TaskScheduler.Default;
            var service = await package.Analyzer.GetServiceAsync(cancellationToken);
            var result = await service.InspectClassAsync(
                new ClassInspectionRequest { Parse = snapshot.Request, Line = caret.Line, Column = caret.Column },
                cancellationToken);

            var output = package.Output;
            output.WriteLine("");
            output.WriteLine(F($"=== 仮想関数・配置: {snapshot.Caret}"));
            WriteCommonHeader(snapshot, null);
            if (!result.Succeeded)
            {
                output.WriteLine(F($"見つかりません: {result.Message}"));
                return result;
            }

            foreach (var warning in result.Warnings)
            {
                output.WriteLine($"{warning.Location?.ToString() ?? "Mitori"}: warning: {warning.Message}");
            }

            output.WriteLine(F($"結果: {result.ClassName} / 仮想関数 {result.VirtualFunctions.Count}{((result.Layout is { } layout ? F($" / sizeof {layout.Size} / 隙間 {layout.PaddingBytes}") : L(" / 配置なし")))} / 注意 {result.Warnings.Count} / 解析エラー {result.ParseErrorCount} / {result.ElapsedMilliseconds:F0} ms"));
            return result;
        }

        /// <summary>
        /// デバッガで止まった場所の関数のフローチャート（「フロー」タブで止まった場所を追うとき）。
        /// 止まったファイルは VS が開くので、開いているドキュメントから探す（未保存の変更とプロジェクト設定を使うため）。
        /// </summary>
        public async Task<(FlowchartResult Flowchart, FunctionMetricsResult Metrics)> FlowchartAtLocationAsync(FlowchartRequest options, SourceLocation location, CancellationToken cancellationToken)
        {
            var snapshot = await CaptureAsync(cancellationToken, location.FilePath);
            options.Parse = snapshot.Request;
            options.Line = location.Line;
            options.Column = Math.Max(1, location.Column);

            await TaskScheduler.Default;
            var service = await package.Analyzer.GetServiceAsync(cancellationToken);
            var result = await service.GetFlowchartAsync(options, cancellationToken);
            var metrics = await service.GetFunctionMetricsAsync(new FunctionMetricsRequest { Parse = snapshot.Request }, cancellationToken);
            return (result, metrics);
        }

        /// <summary>UI スレッドで、開いているファイル・カーソル位置・プロジェクト設定を集める。</summary>
        /// <param name="filePath">指定したら、アクティブなドキュメントではなく、そのパスの開いているドキュメントを使う。</param>
        private async Task<DocumentSnapshot> CaptureAsync(CancellationToken cancellationToken, string? filePath = null)
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);

            var dte = await package.GetServiceAsync(typeof(SDTE)) as DTE2
                ?? throw new InvalidOperationException(L("DTE を取得できませんでした。"));
            var document = filePath is null
                ? dte.ActiveDocument ?? throw new InvalidOperationException(L("エディタでファイルが開かれていません。"))
                : FindOpenDocument(dte, filePath) ?? throw new InvalidOperationException(F($"{System.IO.Path.GetFileName(filePath)} が開かれていません。"));

            var path = document.FullName;
            var arguments = CompileArgumentsProvider.TryCreate(dte, document, out var label)
                ?? new CompileArguments();

            var request = new ParseRequest
            {
                FilePath = path,
                // 未保存の変更があれば、ディスクではなくエディタの内容を解析させる。
                UnsavedContent = document.Saved ? null : GetText(document),
                Arguments = arguments,
            };

            return new DocumentSnapshot(path, GetCaret(document), label, request);
        }

        private static Document? FindOpenDocument(DTE2 dte, string filePath)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            foreach (Document document in dte.Documents)
            {
                if (string.Equals(document.FullName, filePath, StringComparison.OrdinalIgnoreCase))
                {
                    return document;
                }
            }

            return null;
        }

        private void WriteAnalysisToOutput(DocumentSnapshot snapshot, ParseResult result)
        {
            var output = package.Output;
            output.WriteLine("");
            output.WriteLine(F($"=== 解析: {snapshot.FilePath}"));
            WriteCommonHeader(snapshot, result.ClangArguments);

            if (!result.Succeeded)
            {
                output.WriteLine(F($"失敗: {result.FailureMessage}"));
                return;
            }

            // "ファイル(行,列): error: 内容" の形式。出力ウィンドウでダブルクリックすると該当箇所へ飛べる。
            foreach (var d in result.Diagnostics)
            {
                output.WriteLine($"{d.Location?.ToString() ?? "Mitori"}: {d.Severity.ToString().ToLowerInvariant()}: {d.Message}");
            }

            var errors = result.Diagnostics.Count(d => d.Severity >= DiagnosticSeverity.Error);
            output.WriteLine(F($"結果: エラー {errors} / 診断 {result.Diagnostics.Count} / 宣言 {result.Declarations.Count} / {result.ElapsedMilliseconds:F0} ms"));
        }

        private void WriteTrackingToOutput(DocumentSnapshot snapshot, FindReferencesResult result)
        {
            var output = package.Output;
            output.WriteLine("");
            output.WriteLine(F($"=== 追跡: {snapshot.Caret}"));
            WriteCommonHeader(snapshot, null);

            if (!result.Succeeded || result.Target is null)
            {
                output.WriteLine(F($"見つかりません: {result.Message}"));
                return;
            }

            output.WriteLine(F($"対象: {result.Target.QualifiedName} ({result.Target.Kind})"));
            foreach (var r in result.References)
            {
                output.WriteLine($"{r.Location}: {ReferenceKindText.Get(r.Kind)}: {r.LineText}");
            }

            output.WriteLine(F($"結果: 参照 {result.References.Count} 件 / 解析エラー {result.ParseErrorCount} / {result.ElapsedMilliseconds:F0} ms"));
        }

        private void WriteCommonHeader(DocumentSnapshot snapshot, System.Collections.Generic.IEnumerable<string>? clangArguments)
        {
            package.Output.WriteLine(F($"構成: {snapshot.ConfigurationLabel}"));
            if (clangArguments is not null)
            {
                package.Output.WriteLine(F($"引数: {string.Join(" ", clangArguments.Select(Quote))}"));
            }
        }

        private static string Quote(string argument) =>
            argument.IndexOf(' ') >= 0 ? "\"" + argument + "\"" : argument;

        private static SourceLocation? GetCaret(Document document)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!(document.Selection is TextSelection selection))
            {
                return null;
            }

            var point = selection.ActivePoint;
            return new SourceLocation { FilePath = document.FullName, Line = point.Line, Column = point.LineCharOffset };
        }

        private static string? GetText(Document document)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!(document.Object("TextDocument") is TextDocument text))
            {
                return null;
            }

            return text.StartPoint.CreateEditPoint().GetText(text.EndPoint);
        }
    }
}
