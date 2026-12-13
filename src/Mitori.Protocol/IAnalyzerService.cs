using System.Threading;
using System.Threading.Tasks;

namespace Mitori.Protocol
{
    /// <summary>
    /// 解析サーバーが公開する機能。VS 側は StreamJsonRpc でこのインターフェイスのプロキシを作って呼ぶ。
    /// 機能を足すときは、ここにメソッドを追加し、解析サーバー側の AnalyzerService に実装する。
    /// </summary>
    public interface IAnalyzerService
    {
        Task<AnalyzerInfo> GetInfoAsync(CancellationToken cancellationToken);

        Task<ParseResult> ParseFileAsync(ParseRequest request, CancellationToken cancellationToken);

        // 以下の範囲は「そのファイルと、#include しているヘッダ」（今のエディタの中身で解析）に、
        // プロジェクト全体の索引（ほかのファイル）を足したもの。システムヘッダは除く。

        /// <summary>カーソル位置のシンボルが使われている場所を、読み取り・書き込み・呼び出しなどに分けて返す。</summary>
        Task<FindReferencesResult> FindReferencesAsync(FindReferencesRequest request, CancellationToken cancellationToken);

        /// <summary>カーソル位置のクラスを中心にしたクラス図を返す。</summary>
        Task<Graphs.ClassDiagramResult> GetClassDiagramAsync(Graphs.ClassDiagramRequest request, CancellationToken cancellationToken);

        /// <summary>カーソル位置の関数のフローチャートを返す（今のファイルだけで分かる）。</summary>
        Task<Graphs.FlowchartResult> GetFlowchartAsync(Graphs.FlowchartRequest request, CancellationToken cancellationToken);

        /// <summary>今のファイルで定義している関数の複雑さ（循環的複雑度・入れ子の深さ・行数）を返す。</summary>
        Task<Metrics.FunctionMetricsResult> GetFunctionMetricsAsync(Metrics.FunctionMetricsRequest request, CancellationToken cancellationToken);

        /// <summary>今のファイルの #include グラフを返す。下（#include している先）は今の解析、上（#include している元）は索引から。</summary>
        Task<Graphs.IncludeGraphResult> GetIncludeGraphAsync(Graphs.IncludeGraphRequest request, CancellationToken cancellationToken);

        /// <summary>クラス図で選んだクラスの詳細（メンバ全部、どのクラスが持っているか、どこで作り・使っているか）を返す。</summary>
        Task<Classes.ClassDetailsResult> GetClassDetailsAsync(Classes.ClassDetailsRequest request, CancellationToken cancellationToken);

        /// <summary>カーソル位置のクラスの、仮想関数（どれを上書きしているか・派生でどこが上書きしているか）とメモリ配置を返す。</summary>
        Task<Classes.ClassInspectionResult> InspectClassAsync(Classes.ClassInspectionRequest request, CancellationToken cancellationToken);

        /// <summary>カーソル位置の関数を中心にした呼び出しグラフ（呼ぶ側と呼ばれる側）を返す。</summary>
        Task<Graphs.CallGraphResult> GetCallGraphAsync(Graphs.CallGraphRequest request, CancellationToken cancellationToken);

        /// <summary>状態を表す enum の状態遷移図（switch の case と、状態の変数への代入から作る）を返す。</summary>
        Task<Graphs.StateMachineResult> GetStateMachineAsync(Graphs.StateMachineRequest request, CancellationToken cancellationToken);

        /// <summary>シェーダーの cbuffer・StructuredBuffer の並びを、C++ の構造体と比べる。</summary>
        Task<Gpu.GpuLayoutResult> GetGpuLayoutsAsync(Gpu.GpuLayoutRequest request, CancellationToken cancellationToken);

        /// <summary>COM オブジェクトを持つメンバ変数と、その持ち方（ComPtr・生ポインタで持つ・借りる）。</summary>
        Task<Com.ComHoldersResult> GetComHoldersAsync(Com.ComHoldersRequest request, CancellationToken cancellationToken);

        /// <summary>パイプラインごとに、ルートシグネチャ・入力レイアウト・レンダーターゲットとシェーダーを突き合わせる。</summary>
        Task<Gpu.PipelineCheckResult> CheckPipelinesAsync(Gpu.PipelineCheckRequest request, CancellationToken cancellationToken);

        /// <summary>メインループから毎フレーム呼ばれる関数の中の、重い処理（GPU のリソースを作る・ファイルを読む・new など）を探す。</summary>
        Task<Performance.FrameCostResult> CheckFrameCostAsync(Performance.FrameCostRequest request, CancellationToken cancellationToken);

        /// <summary>動くけれど、あまりよろしくない所（delete し忘れ・ファイル名・コードや .mtl が読むファイル・ゴミ）を探す。</summary>
        Task<Smells.SmellResult> CheckSmellsAsync(Smells.SmellRequest request, CancellationToken cancellationToken);

        /// <summary>提出用の zip を作る（ビルドの出力・.vs・git で除外したもの・ゴミを除く）。</summary>
        Task<Smells.SubmissionZipResult> CreateSubmissionZipAsync(Smells.SubmissionZipRequest request, CancellationToken cancellationToken);

        /// <summary>「一覧」タブ: キー操作・当たり判定・ImGui・調整値・シーンの切り替え（索引から）。</summary>
        Task<Smells.ProjectListResult> GetProjectListsAsync(Smells.ProjectListRequest request, CancellationToken cancellationToken);

        /// <summary>「変更の図」: git の差分で変えた関数と、まわりの呼び出し（索引から）。</summary>
        Task<Graphs.ChangeGraphResult> GetChangeGraphAsync(Graphs.ChangeGraphRequest request, CancellationToken cancellationToken);

        /// <summary>「NaN の出どころ」: NaN になった変数に値を入れている所と、NaN を作りうる計算（索引とファイルの文字から）。</summary>
        /// <summary>カーソル位置の関数のシーケンス図。</summary>
        Task<Graphs.SequenceDiagramResult> GetSequenceDiagramAsync(Graphs.SequenceDiagramRequest request, CancellationToken cancellationToken);

        /// <summary>main（WinMain）から下へ、プログラム全体の構造図。索引だけで作る。</summary>
        Task<Graphs.StructureChartResult> GetStructureChartAsync(Graphs.StructureChartRequest request, CancellationToken cancellationToken);

        /// <summary>#include をフォルダ単位にまとめた依存図。索引だけで作る。</summary>
        Task<Graphs.FolderGraphResult> GetFolderGraphAsync(Graphs.FolderGraphRequest request, CancellationToken cancellationToken);

        Task<Numbers.NanSourceResult> FindNanSourcesAsync(Numbers.NanSourceRequest request, CancellationToken cancellationToken);

        /// <summary>
        /// プロジェクト全体の索引の対象を渡す。すぐに戻り、索引作りは裏で 1 ファイルずつ進む。
        /// 索引ができた分は、追跡・クラス図・仮想関数の結果に「ほかのファイル」として足される。
        /// </summary>
        Task<Indexing.IndexStatus> UpdateProjectIndexAsync(Indexing.ProjectIndexRequest request, CancellationToken cancellationToken);

        Task<Indexing.IndexStatus> GetIndexStatusAsync(CancellationToken cancellationToken);

        /// <summary>索引作りを一時停止・再開する。デバッグ中（ゲームの実行中）は止めて、ゲームを重くしない。</summary>
        Task<Indexing.IndexStatus> SetIndexingPausedAsync(bool paused, CancellationToken cancellationToken);
    }
}
