using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Win32;

namespace Mitori.Analysis
{
    /// <summary>
    /// 解析サーバー（Mitori.Analyzer.exe）を動かす .NET 10 のランタイムがあるか。
    /// </summary>
    /// <remarks>
    /// ふつうの版の解析サーバーは、使う人の PC の .NET 10 で動く。無いと、ボタンを押して初めて失敗が分かる。
    /// そこでウィンドウを開いた時点で、exe の入口（apphost）と同じ順でランタイムを探し、無ければ知らせる。
    /// 探す順: 解析サーバーの横（ランタイム入りの版）→ 環境変数 DOTNET_ROOT_X64・DOTNET_ROOT →
    /// レジストリに登録された入れ先 → 既定の入れ先（Program Files\dotnet）。
    /// 見るのは shared\Microsoft.NETCore.App\10.* のフォルダがあるかだけ（10 より新しい版では動かないため 10 に限る）。
    /// </remarks>
    internal static class DotnetRuntime
    {
        private const string RequiredMajor = "10.";

        /// <summary>解析サーバーが動くランタイムが見つかるか。</summary>
        public static bool IsAvailableFor(string analyzerExecutable)
        {
            try
            {
                var folder = Path.GetDirectoryName(analyzerExecutable);
                if (folder is not null && File.Exists(Path.Combine(folder, "hostfxr.dll")))
                {
                    return true; // ランタイム入りの版。
                }

                return InstallLocations().Any(HasRuntime);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
            {
                // 調べられないときは「ある」とみなす（間違って知らせるより、押したときの説明に任せる）。
                return true;
            }
        }

        private static IEnumerable<string> InstallLocations()
        {
            foreach (var name in new[] { "DOTNET_ROOT_X64", "DOTNET_ROOT" })
            {
                var value = Environment.GetEnvironmentVariable(name);
                if (!string.IsNullOrEmpty(value))
                {
                    yield return value!;
                }
            }

            // 入れ先の登録は 32 ビット側のレジストリにある（64 ビットの .NET でも）。
            using (var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32))
            using (var key = root.OpenSubKey(@"SOFTWARE\dotnet\Setup\InstalledVersions\x64"))
            {
                if (key?.GetValue("InstallLocation") is string registered && registered.Length > 0)
                {
                    yield return registered;
                }
            }

            var programFiles = Environment.GetEnvironmentVariable("ProgramW6432");
            if (string.IsNullOrEmpty(programFiles))
            {
                programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            }

            yield return Path.Combine(programFiles, "dotnet");
        }

        private static bool HasRuntime(string installLocation)
        {
            var shared = Path.Combine(installLocation, "shared", "Microsoft.NETCore.App");
            return Directory.Exists(shared)
                && Directory.EnumerateDirectories(shared).Any(d => Path.GetFileName(d).StartsWith(RequiredMajor, StringComparison.Ordinal));
        }
    }
}
