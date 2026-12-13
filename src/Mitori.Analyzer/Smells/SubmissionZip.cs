using System.IO.Compression;
using System.Text.RegularExpressions;
using Mitori.Protocol.Smells;
using static Mitori.Localization.Text;

namespace Mitori.Analyzer.Smells;

/// <summary>
/// 提出用の zip を作る。git のリポジトリなら、git に入っているファイルと、まだ add していないが除外もしていないファイル。
/// git でなければ、.sln のフォルダの下を全部。どちらも、ビルドの出力・.vs・.git・ゴミ（Thumbs.db・*.user・*.dmp など）は入れない。
/// </summary>
internal static class SubmissionZip
{
    private static readonly HashSet<string> JunkExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".user", ".suo", ".sdf", ".opensdf", ".db", ".ipch", ".aps", ".ncb", ".dmp", ".log", ".tlog", ".pdb", ".ilk", ".idb", ".iobj", ".ipdb", ".pch", ".tmp",
    };

    private static readonly Regex BrokenMacro = new(@"\$\(|\((SolutionDir|ProjectDir|ProjectName|Configuration|Platform|OutDir|IntDir)\)|%\w+%", RegexOptions.IgnoreCase);

    public static SubmissionZipResult Create(SubmissionZipRequest request, CancellationToken cancellationToken)
    {
        var folders = request.Projects.Where(p => File.Exists(p.ProjectFile)).Select(p => new ProjectFolder(p)).ToList();
        if (folders.Count == 0)
        {
            return new SubmissionZipResult { Message = L("プロジェクトが見つかりません。") };
        }

        var solutionDirectory = File.Exists(request.SolutionFile) ? Path.GetDirectoryName(Path.GetFullPath(request.SolutionFile))! : folders[0].SolutionDirectory.TrimEnd('\\');
        var git = GitRepository.Find(solutionDirectory);

        // git のリポジトリが .sln のフォルダより上にあれば、リポジトリ全体（エンジン・外部ライブラリも入っていることが多い）。
        var root = git is not null && solutionDirectory.StartsWith(git.Root, StringComparison.OrdinalIgnoreCase) ? git.Root.TrimEnd('\\') : solutionDirectory;
        var skipped = new Dictionary<string, int>(StringComparer.Ordinal);
        void Skip(string reason) => skipped[reason] = skipped.GetValueOrDefault(reason) + 1;

        var files = new List<string>();
        if (git is not null)
        {
            var output = git.Git("ls-files -z -c -o --exclude-standard -- \"" + root + "\"") ?? "";
            foreach (var item in output.Split('\0', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal))
            {
                files.Add(Path.GetFullPath(Path.Combine(git.Root, item.Replace('/', '\\'))));
            }

            var ignored = git.Git("ls-files -z -o -i --exclude-standard --directory -- \"" + root + "\"") ?? "";
            var ignoredCount = ignored.Split('\0', StringSplitOptions.RemoveEmptyEntries).Length;
            if (ignoredCount > 0)
            {
                skipped[L("git で除外しているもの（.gitignore）")] = ignoredCount;
            }
        }
        else
        {
            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var current = pending.Pop();
                try
                {
                    foreach (var directory in Directory.EnumerateDirectories(current))
                    {
                        var name = Path.GetFileName(directory);
                        if (name is ".git" or ".vs" or ".vscode" or ".idea")
                        {
                            Skip(name);
                            continue;
                        }

                        if (folders.Any(f => f.IsBuildOutput(directory)))
                        {
                            Skip(F($"ビルドの出力: {Path.GetRelativePath(root, directory)}"));
                            continue;
                        }

                        if (BrokenMacro.IsMatch(name))
                        {
                            Skip(F($"壊れたマクロの跡のフォルダ: {Path.GetRelativePath(root, directory)}"));
                            continue;
                        }

                        pending.Push(directory);
                    }

                    files.AddRange(Directory.EnumerateFiles(current));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                }
            }
        }

        var picked = new List<string>();
        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            var relative = Path.GetRelativePath(root, file);
            if (!File.Exists(file))
            {
                continue; // 消したがコミットしていない
            }

            if (relative.StartsWith(".vs\\", StringComparison.OrdinalIgnoreCase) || relative.Contains("\\.vs\\", StringComparison.OrdinalIgnoreCase))
            {
                Skip(".vs");
                continue;
            }

            if (folders.Any(f => f.IsBuildOutput(Path.GetDirectoryName(file)!)))
            {
                Skip(L("ビルドの出力"));
                continue;
            }

            if (JunkExtensions.Contains(Path.GetExtension(name)) || name.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase)
                || name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".VC.db", StringComparison.OrdinalIgnoreCase))
            {
                Skip(F($"ゴミ（{Path.GetExtension(name).ToLowerInvariant()}）"));
                continue;
            }

            if (Path.GetFullPath(request.OutputPath).Equals(file, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            picked.Add(file);
        }

        // .vcxproj が読むのに zip の外にあるフォルダ（$(SolutionDir)..\External など）。
        var outside = new List<string>();
        foreach (var folder in folders)
        {
            try
            {
                var text = File.ReadAllText(folder.ProjectFile);
                foreach (Match match in Regex.Matches(text, @"<(AdditionalIncludeDirectories|AdditionalLibraryDirectories|IncludePath|LibraryPath)>([^<]*)<"))
                {
                    foreach (var item in match.Groups[2].Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        var expanded = item.Replace("$(SolutionDir)", solutionDirectory + "\\", StringComparison.OrdinalIgnoreCase)
                            .Replace("$(ProjectDir)", folder.Directory + "\\", StringComparison.OrdinalIgnoreCase);
                        if (expanded.Contains("$(", StringComparison.Ordinal) || expanded.Contains('%') || !Path.IsPathRooted(expanded) && !expanded.StartsWith("..", StringComparison.Ordinal))
                        {
                            continue;
                        }

                        var full = Path.GetFullPath(Path.IsPathRooted(expanded) ? expanded : Path.Combine(folder.Directory, expanded)).TrimEnd('\\');
                        if (Directory.Exists(full) && !(full + "\\").StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase) && !outside.Contains(full, StringComparer.OrdinalIgnoreCase))
                        {
                            outside.Add(full);
                        }
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            {
            }
        }

        long bytes = 0;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(request.OutputPath))!);
            var temporary = request.OutputPath + ".tmp";
            using (var stream = File.Create(temporary))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                var top = Path.GetFileName(root);
                foreach (var file in picked)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var entryName = (top + "\\" + Path.GetRelativePath(root, file)).Replace('\\', '/');
                    zip.CreateEntryFromFile(file, entryName, CompressionLevel.Optimal);
                    bytes += new FileInfo(file).Length;
                }
            }

            File.Move(temporary, request.OutputPath, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new SubmissionZipResult { Message = F($"zip を作れませんでした: {e.Message}"), Root = root };
        }

        return new SubmissionZipResult
        {
            Succeeded = true,
            Root = root,
            FileCount = picked.Count,
            Bytes = bytes,
            Skipped = skipped.OrderByDescending(s => s.Value).Select(s => F($"{s.Key}  {s.Value} 個")).ToList(),
            Outside = outside,
            Message = F($"{picked.Count} ファイル（元の大きさ {bytes / 1024.0 / 1024.0:F1} MB）を {Path.GetFileName(request.OutputPath)} に入れました{((git is not null ? L("（git に入っているものと、add していないが除外もしていないもの）") : ""))}{((outside.Count > 0 ? F($"。.vcxproj が読む {outside.Count} フォルダが zip の外にあります（出力ウィンドウ）") : "。"))}"),
        };
    }
}
