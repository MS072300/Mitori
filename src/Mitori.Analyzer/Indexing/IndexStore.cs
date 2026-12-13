using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static Mitori.Localization.Text;

namespace Mitori.Analyzer.Indexing;

/// <summary>
/// 索引をディスクに保存・読み込みする。場所は %LOCALAPPDATA%\Mitori\Index\（ソリューションごとに 1 ファイル、gzip 圧縮の JSON）。
/// </summary>
/// <remarks>
/// ソリューションのフォルダには書かない（git に入ったり、ほかの PC と混ざったりしないように）。
/// 形式を変えたら FormatVersion を上げる。古い形式のファイルは読まずに作り直す。
/// </remarks>
internal static class IndexStore
{
    // 2: 関数の一覧（呼び出しグラフ用）と、仮想関数の USR を足した。
    // 3: 関数の行数（細かい関数を省くため）を足した。
    // 4: クラスの大きさ、継承・メンバ変数の場所（クラス図の詳細欄と線の説明）、#include を足した。
    // 5: メンバ変数の持ち方（コンポジション・集約・関連）を分けた。
    // 6: 数値だけでできた構造体の並び（シェーダーのバッファと比べる）を足した。
    // 7: D3D12 のパイプラインの設定（ルートシグネチャ・入力レイアウト・PSO・シェーダーのコンパイル）を足した。
    // 8: 描画の関数で渡すルートパラメータ（SetGraphicsRoot〜）・Map の型・SetGraphicsRootSignature を足した。
    // 9: 毎フレームの重い処理を探す材料（呼び出しの条件・ループ、重い処理、メインループ）を足した。
    // 10: delete し忘れとコードが読むファイルを調べる材料（new・delete・ポインタの行き先・ファイル名らしい文字列）を足した。
    private const int FormatVersion = 21;

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = false,
    };

    /// <summary>保存先を変えたいとき（テストなど）用。</summary>
    public const string DirectoryEnvironmentVariable = "MITORI_INDEX_DIR";

    public static string Directory =>
        Environment.GetEnvironmentVariable(DirectoryEnvironmentVariable) is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Mitori", "Index");

    public static string PathFor(string solutionPath)
    {
        var name = Path.GetFileNameWithoutExtension(solutionPath);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(solutionPath.ToLowerInvariant())))[..16];
        return Path.Combine(Directory, $"{name}-{hash}.json.gz");
    }

    public static List<FileEntry> Load(string solutionPath)
    {
        var path = PathFor(solutionPath);
        if (!File.Exists(path))
        {
            return new List<FileEntry>();
        }

        try
        {
            using var file = File.OpenRead(path);
            using var gzip = new GZipStream(file, CompressionMode.Decompress);
            var stored = JsonSerializer.Deserialize<StoredIndex>(gzip, Options);
            // 索引には文（「押した瞬間」など）も入っているので、言葉が変わったら作り直す。
            if (stored is null || stored.Version != FormatVersion || stored.Language != Mitori.Localization.Text.Language)
            {
                return new List<FileEntry>();
            }

            // JSON から作った辞書は大文字小文字を区別するので、区別しないものに作り直す（Windows のパスは区別しない）。
            return stored.Entries
                .Select(e => new FileEntry
                {
                    FilePath = e.FilePath,
                    ArgumentsHash = e.ArgumentsHash,
                    Dependencies = new Dictionary<string, long>(e.Dependencies, StringComparer.OrdinalIgnoreCase),
                    OwnedFiles = e.OwnedFiles,
                    References = e.References,
                    Classes = e.Classes,
                    Functions = e.Functions,
                    Includes = e.Includes,
                    Pipeline = e.Pipeline,
                    Frame = e.Frame,
                    Ownership = e.Ownership,
                    Pitfalls = e.Pitfalls,
                    Failed = e.Failed,
                    ErrorCount = e.ErrorCount,
                })
                .ToList();
        }
        catch (Exception e) when (e is IOException or JsonException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
        {
            Console.Error.WriteLine(F($"保存してあった索引を読めないので、作り直します: {e.Message}"));
            return new List<FileEntry>();
        }
    }

    public static void Save(string solutionPath, List<FileEntry> entries)
    {
        var path = PathFor(solutionPath);
        System.IO.Directory.CreateDirectory(Directory);

        // 書いている途中で落ちても壊れたファイルが残らないよう、別名で書いてから置き換える。
        var temporary = path + ".tmp";
        using (var file = File.Create(temporary))
        using (var gzip = new GZipStream(file, CompressionLevel.Fastest))
        {
            JsonSerializer.Serialize(gzip, new StoredIndex { Version = FormatVersion, Language = Mitori.Localization.Text.Language, Entries = entries }, Options);
        }

        File.Move(temporary, path, overwrite: true);
    }

    private sealed class StoredIndex
    {
        public int Version { get; set; }
        public string Language { get; set; } = "";
        public List<FileEntry> Entries { get; set; } = new();
    }
}
