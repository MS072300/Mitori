using System.Text.RegularExpressions;
using ClangSharp.Interop;

namespace Mitori.Analyzer.Clang;

/// <summary>
/// libclang 自体の情報と、clang の組み込みヘッダ (resource-dir) の場所。
/// </summary>
/// <remarks>
/// NuGet の libclang には libclang.dll しか入っておらず、stddef.h や intrin.h などの
/// clang 組み込みヘッダが無い。MSVC のヘッダはこれらを include するので、無いと解析が壊れる。
/// そこで、exe の隣の clang\&lt;メジャー&gt; に同梱したヘッダ（third_party/clang）を使う。
/// 無ければ、インストール済みの LLVM などから同じメジャーバージョンのヘッダを借りる。
/// </remarks>
internal static partial class ClangEnvironment
{
    /// <summary>環境変数で場所を直接指定したいとき用。</summary>
    public const string ResourceDirEnvironmentVariable = "MITORI_CLANG_RESOURCE_DIR";

    public static string Version { get; } = ReadVersion();

    public static int? MajorVersion { get; } = ParseMajorVersion(Version);

    public static string? FindResourceDirectory()
    {
        var fromEnv = Environment.GetEnvironmentVariable(ResourceDirEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(fromEnv))
        {
            return IsResourceDirectory(fromEnv) ? Path.GetFullPath(fromEnv) : null;
        }

        if (MajorVersion is not int major)
        {
            return null;
        }

        return EnumerateCandidates(major.ToString()).FirstOrDefault(IsResourceDirectory);
    }

    private static IEnumerable<string> EnumerateCandidates(string major)
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

        // 同梱したもの（third_party/clang から出力にコピーされる）
        yield return Path.Combine(AppContext.BaseDirectory, "clang", major);

        // 公式の LLVM インストーラ（winget install LLVM.LLVM など）
        yield return Path.Combine(programFiles, "LLVM", "lib", "clang", major);

        // Visual Studio の「C++ Clang ツール」コンポーネント
        var vsRoot = Path.Combine(programFiles, "Microsoft Visual Studio");
        if (!Directory.Exists(vsRoot))
        {
            yield break;
        }

        foreach (var version in Directory.EnumerateDirectories(vsRoot))
        {
            foreach (var edition in Directory.EnumerateDirectories(version))
            {
                yield return Path.Combine(edition, "VC", "Tools", "Llvm", "x64", "lib", "clang", major);
            }
        }
    }

    private static bool IsResourceDirectory(string path) =>
        File.Exists(Path.Combine(path, "include", "stddef.h"));

    private static string ReadVersion()
    {
        using var version = clang.getClangVersion();
        return version.ToString();
    }

    private static int? ParseMajorVersion(string version)
    {
        var match = VersionPattern().Match(version);
        return match.Success ? int.Parse(match.Groups[1].Value) : null;
    }

    [GeneratedRegex(@"version (\d+)\.")]
    private static partial Regex VersionPattern();
}
