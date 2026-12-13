using System.Collections.Generic;
using static Mitori.Localization.Text;

namespace Mitori.Protocol.Smells
{
    /// <summary>
    /// 「気になる所」を調べる依頼。動くけれど、あまりよろしくない所（delete し忘れ・ファイル名・コードや .mtl が読むファイル・ゴミ）を探す。
    /// delete し忘れは索引で、ほかはプロジェクトのフォルダのファイルを見て調べる。
    /// </summary>
    public sealed class SmellRequest
    {
        /// <summary>調べるプロジェクト（.vcxproj ごと）。空なら、索引の .cpp だけで delete し忘れを調べる。</summary>
        public List<SmellProject> Projects { get; set; } = new List<SmellProject>();
    }

    /// <summary>プロジェクト 1 つ。パスは VS がマクロを展開した値（空なら .vcxproj を読んで決める）。</summary>
    public sealed class SmellProject
    {
        /// <summary>.vcxproj のパス。</summary>
        public string ProjectFile { get; set; } = "";

        /// <summary>中間ファイルの出力先（$(IntDir)）。</summary>
        public string IntermediateDirectory { get; set; } = "";

        /// <summary>出力先（$(OutDir)）。</summary>
        public string OutputDirectory { get; set; } = "";

        /// <summary>デバッグのときの作業フォルダ（$(LocalDebuggerWorkingDirectory)）。コードの相対パスの起点。</summary>
        public string WorkingDirectory { get; set; } = "";
    }

    public sealed class SmellResult
    {
        public bool Succeeded { get; set; }
        public string? Message { get; set; }
        public string? Scope { get; set; }
        public double ElapsedMilliseconds { get; set; }

        /// <summary>× → ! → 参考 の順。</summary>
        public List<SmellFinding> Findings { get; set; } = new List<SmellFinding>();
    }

    public enum SmellLevel
    {
        /// <summary>参考: 困らないが、避けたほうがよい。</summary>
        Info,

        /// <summary>! 注意: 条件しだいで困る、または Mitori が確かめきれない。</summary>
        Warning,

        /// <summary>× 直す: このままだと困ることが起きる。</summary>
        Problem,
    }

    public static class SmellCategories
    {
        public const string Delete = "delete";
        public const string FileName = "ファイル名";
        public const string Reference = "読むファイル";
        public const string Junk = "ゴミ";

        /// <summary>度とラジアンの取り違え・対で呼ぶ関数の呼び忘れ。</summary>
        public const string Code = "コード";

        /// <summary>名前を付けていない D3D12 のリソース。</summary>
        public const string D3d12 = "D3D12";

        /// <summary>エラーは出ないのに絵がおかしい（バリア・定数バッファの上書き・デスクリプタ・深度・行列の向き）。</summary>
        public const string Draw = "描画";

        /// <summary>memcpy・memset の大きさの間違い・Map した先からのはみ出し・GPU が使っている間に消す。</summary>
        public const string Memory = "メモリ";

        /// <summary>HTTP・HTTPS の通信（メインのスレッドで待つ・証明書を確かめない・http://・閉じ忘れ・API キーの書き込み）。</summary>
        public const string Network = "通信";

        /// <summary>clone した直後の状態で動くか（git add していないファイル・.vcxproj の絶対パスなど）。</summary>
        public const string Submit = "提出";

        /// <summary>
        /// 画面に出す名前（今の言葉）。種類そのもの（上の const）はデータの鍵なので訳さない
        /// （「この件は出さない」の記録・絞り込みのチェックと比べるため）。
        /// </summary>
        public static string DisplayName(string category) => category switch
        {
            FileName => L("ファイル名"),
            Reference => L("読むファイル"),
            Junk => L("ゴミ"),
            Code => L("コード"),
            Draw => L("描画"),
            Memory => L("メモリ"),
            Network => L("通信"),
            Submit => L("提出"),
            _ => category,
        };
    }

    public sealed class SmellFinding
    {
        public SmellLevel Level { get; set; }

        /// <summary>SmellCategories のどれか。</summary>
        public string Category { get; set; } = "";

        /// <summary>中身（短く。"audio = new Audio(); の delete が無い" など）。</summary>
        public string Title { get; set; } = "";

        /// <summary>なぜよろしくないか。</summary>
        public string Reason { get; set; } = "";

        /// <summary>コードの場所（コードの指摘のとき）。</summary>
        public SourceLocation? Location { get; set; }

        /// <summary>ファイル・フォルダのパス（ファイルの指摘のとき）。</summary>
        public string? Path { get; set; }

        /// <summary>「この件は出さない」で覚えるためのキー（場所の行がずれても変わらないもの）。</summary>
        public string Key { get; set; } = "";

        /// <summary>Mitori の推定を含む（ライブラリの Create… を持ち主を渡す関数とみなした、など）。</summary>
        public bool IsGuess { get; set; }

        /// <summary>根拠（new と delete の所、読んでいる所、除外した .gitignore の行など）。</summary>
        public List<SmellEvidence> Evidence { get; set; } = new List<SmellEvidence>();
    }

    public sealed class SmellEvidence
    {
        /// <summary>"new"・"delete"・"渡す"・"読む"・".gitignore" など。</summary>
        public string Kind { get; set; } = "";

        public string Text { get; set; } = "";
        public SourceLocation? Location { get; set; }
        public string? Path { get; set; }
    }

    /// <summary>提出用の zip を作る。</summary>
    public sealed class SubmissionZipRequest
    {
        /// <summary>入れるプロジェクト（出力先を除くため）。</summary>
        public List<SmellProject> Projects { get; set; } = new List<SmellProject>();

        /// <summary>.sln のパス。</summary>
        public string SolutionFile { get; set; } = "";

        /// <summary>作る zip のパス。</summary>
        public string OutputPath { get; set; } = "";
    }

    public sealed class SubmissionZipResult
    {
        public bool Succeeded { get; set; }
        public string? Message { get; set; }

        /// <summary>zip に入れたフォルダ（git のリポジトリの一番上か、.sln のフォルダ）。</summary>
        public string Root { get; set; } = "";

        public int FileCount { get; set; }
        public long Bytes { get; set; }

        /// <summary>入れなかったもの（"x64\\Debug（ビルドの出力）  120 個" など）。</summary>
        public List<string> Skipped { get; set; } = new List<string>();

        /// <summary>.vcxproj が読むのに、zip の外にあるフォルダ（インクルード・ライブラリ）。</summary>
        public List<string> Outside { get; set; } = new List<string>();
    }
}
