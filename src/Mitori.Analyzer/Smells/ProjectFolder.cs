using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Mitori.Protocol.Smells;

namespace Mitori.Analyzer.Smells;

/// <summary>
/// 調べるプロジェクトのフォルダと、除くフォルダ（ビルドの出力先・外部のライブラリ・git で除外したもの）。
/// </summary>
/// <remarks>
/// ビルドの出力先は、フォルダ名（obj・x64）ではなく、.vcxproj の IntDir・OutDir を展開した実際のパスで決める。
/// 名前で決めると、モデルの置き場の resources/obj まで除いてしまう（Visual Studio の .gitignore の [Oo]bj/ と同じ間違い）。
/// 前のビルドの出力（設定を変える前の x64\Debug など）は、中に .pdb・.tlog などのビルドの印があるときだけ除く。
/// </remarks>
internal sealed class ProjectFolder
{
    private static readonly HashSet<string> ExternalFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "externals", "external", "thirdparty", "third_party", "3rdparty", "vendor", "imgui", "directxtex", "directxtk", "directxtk12", "jolt",
        "assimp", "imguizmo", "packages", "node_modules", "KamataEngine", "DirectXMesh",
    };

    private static readonly HashSet<string> BuildFolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "x64", "x86", "Win32", "ARM64", "Debug", "Release", "Development", "bin", "obj", "out", "build", "generated", "intermediate",
    };

    private static readonly string[] BuildMarks = { ".pdb", ".ilk", ".tlog", ".idb", ".iobj", ".ipdb", ".lastbuildstate", ".exe", ".pch", ".recipe" };

    public string ProjectFile { get; }
    public string Directory { get; }
    public string Name { get; }
    public string WorkingDirectory { get; }

    /// <summary>.sln のあるフォルダ（末尾に \）。見つからなければプロジェクトのフォルダ。</summary>
    public string SolutionDirectory { get; }
    public List<string> OutputDirectories { get; } = new();
    public GitRepository? Git { get; }

    private readonly Dictionary<string, bool> buildFolderCache = new(StringComparer.OrdinalIgnoreCase);

    public ProjectFolder(SmellProject project)
    {
        ProjectFile = Path.GetFullPath(project.ProjectFile);
        Directory = Path.GetDirectoryName(ProjectFile)!;
        Name = Path.GetFileNameWithoutExtension(ProjectFile);

        var settings = ReadSettings(ProjectFile);
        SolutionDirectory = settings.SolutionDirectory;
        string Pick(string given, string? read, string fallback) =>
            given.Length > 0 ? given : Expand(read is { Length: > 0 } ? read : fallback, settings.SolutionDirectory);

        WorkingDirectory = Full(Pick(project.WorkingDirectory, settings.WorkingDirectory, "$(ProjectDir)"));
        foreach (var output in new[]
                 {
                     Pick(project.IntermediateDirectory, settings.IntermediateDirectory, @"$(Platform)\$(Configuration)\"),
                     Pick(project.OutputDirectory, settings.OutputDirectory, @"$(SolutionDir)$(Platform)\$(Configuration)\"),
                 })
        {
            var full = Full(output);
            if (full.Length > 0 && !string.Equals(full.TrimEnd('\\'), Directory.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            {
                OutputDirectories.Add(full.TrimEnd('\\') + "\\");
            }
        }

        Git = GitRepository.Find(Directory);
    }

    /// <summary>プロジェクトのフォルダから見たパス（表示用）。</summary>
    public string Relative(string path)
    {
        var relative = Path.GetRelativePath(Directory, path);
        return relative.StartsWith("..", StringComparison.Ordinal) ? path : relative;
    }

    public bool Contains(string path) =>
        path.StartsWith(Directory.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    /// <summary>中を調べないフォルダか（.git・.vs・ビルドの出力先・外部のライブラリ）。git で除外したかは見ない。</summary>
    /// <summary>ビルドの出力（今の出力先・中間ディレクトリか、名前が x64・Debug などで中にビルドの印があるフォルダ）か。</summary>
    public bool IsBuildOutput(string path)
    {
        var withSlash = path.TrimEnd('\\') + "\\";
        return OutputDirectories.Any(o => withSlash.StartsWith(o, StringComparison.OrdinalIgnoreCase))
            || BuildFolderNames.Contains(Path.GetFileName(path.TrimEnd('\\'))) && LooksLikeBuildOutput(path);
    }

    public bool IsSkippedFolder(string path)
    {
        var name = Path.GetFileName(path.TrimEnd('\\'));
        if (name is ".git" or ".vs" or ".vscode" or ".idea" || ExternalFolders.Contains(name))
        {
            return true;
        }

        var withSlash = path.TrimEnd('\\') + "\\";
        if (OutputDirectories.Any(o => withSlash.StartsWith(o, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return BuildFolderNames.Contains(name) && LooksLikeBuildOutput(path);
    }

    private bool LooksLikeBuildOutput(string folder)
    {
        if (buildFolderCache.TryGetValue(folder, out var cached))
        {
            return cached;
        }

        var result = false;
        try
        {
            // 2 段下まで、ビルドの印（.pdb・.tlog など）があるか。
            var queue = new Queue<(string Path, int Depth)>();
            queue.Enqueue((folder, 0));
            var seen = 0;
            while (queue.Count > 0 && !result && seen < 400)
            {
                var (current, depth) = queue.Dequeue();
                foreach (var entry in System.IO.Directory.EnumerateFileSystemEntries(current))
                {
                    if (++seen > 400)
                    {
                        break;
                    }

                    if (BuildMarks.Any(m => entry.EndsWith(m, StringComparison.OrdinalIgnoreCase)))
                    {
                        result = true;
                        break;
                    }

                    if (depth < 2 && System.IO.Directory.Exists(entry))
                    {
                        queue.Enqueue((entry, depth + 1));
                    }
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }

        buildFolderCache[folder] = result;
        return result;
    }

    // ---- .vcxproj を読む（VS から値が来なかったとき。コマンドラインで試すとき） ----

    private sealed record Settings(string SolutionDirectory, string? IntermediateDirectory, string? OutputDirectory, string? WorkingDirectory);

    private string ProjectMacroDirectory => Directory.TrimEnd('\\') + "\\";

    private Settings ReadSettings(string projectFile)
    {
        var solution = FindSolutionDirectory(Directory);
        string? intDir = null, outDir = null, working = null;
        try
        {
            var document = XDocument.Load(projectFile);
            foreach (var group in document.Descendants().Where(e => e.Name.LocalName == "PropertyGroup"))
            {
                var condition = (string?)group.Attribute("Condition") ?? "";
                var matches = condition.Length == 0 || condition.Contains("Debug|x64", StringComparison.OrdinalIgnoreCase);
                foreach (var element in group.Elements())
                {
                    var value = element.Value.Trim();
                    switch (element.Name.LocalName)
                    {
                        case "IntDir" when matches || intDir is null:
                            intDir = value;
                            break;
                        case "OutDir" when matches || outDir is null:
                            outDir = value;
                            break;
                    }
                }
            }

            var user = projectFile + ".user";
            if (File.Exists(user))
            {
                working = XDocument.Load(user).Descendants().FirstOrDefault(e => e.Name.LocalName == "LocalDebuggerWorkingDirectory")?.Value.Trim();
            }
        }
        catch (Exception e) when (e is IOException or System.Xml.XmlException or UnauthorizedAccessException)
        {
        }

        return new Settings(solution, intDir, outDir, working);
    }

    private static string FindSolutionDirectory(string start)
    {
        var current = new DirectoryInfo(start);
        for (var i = 0; i < 4 && current is not null; i++, current = current.Parent)
        {
            try
            {
                if (current.EnumerateFiles("*.sln").Any() || current.EnumerateFiles("*.slnx").Any())
                {
                    return current.FullName.TrimEnd('\\') + "\\";
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }

        return start.TrimEnd('\\') + "\\";
    }

    private string Expand(string value, string solutionDirectory) => value
        .Replace("$(SolutionDir)", solutionDirectory, StringComparison.OrdinalIgnoreCase)
        .Replace("$(ProjectDir)", ProjectMacroDirectory, StringComparison.OrdinalIgnoreCase)
        .Replace("$(MSBuildProjectDirectory)", Directory, StringComparison.OrdinalIgnoreCase)
        .Replace("$(ProjectName)", Name, StringComparison.OrdinalIgnoreCase)
        .Replace("$(TargetName)", Name, StringComparison.OrdinalIgnoreCase)
        .Replace("$(Configuration)", "Debug", StringComparison.OrdinalIgnoreCase)
        .Replace("$(Platform)", "x64", StringComparison.OrdinalIgnoreCase)
        .Replace("$(PlatformTarget)", "x64", StringComparison.OrdinalIgnoreCase)
        .Replace("$(PlatformShortName)", "x64", StringComparison.OrdinalIgnoreCase);

    private string Full(string path)
    {
        if (path.Length == 0 || path.Contains("$(", StringComparison.Ordinal))
        {
            return "";
        }

        try
        {
            return Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(Directory, path));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return "";
        }
    }
}

/// <summary>git のリポジトリ。git.exe を呼んで、除外されたファイルを調べる。</summary>
internal sealed class GitRepository
{
    private readonly List<string> ignoredFolders = new();
    private HashSet<string>? tracked;
    private readonly HashSet<string> ignoredFiles = new(StringComparer.OrdinalIgnoreCase);
    private bool listed;

    private GitRepository(string root)
    {
        Root = root;
    }

    public string Root { get; }

    /// <summary>フォルダを含むリポジトリ（無いか git.exe が無ければ null）。</summary>
    public static GitRepository? Find(string folder)
    {
        for (var current = new DirectoryInfo(folder); current is not null; current = current.Parent)
        {
            var marker = Path.Combine(current.FullName, ".git");
            if (System.IO.Directory.Exists(marker) || File.Exists(marker))
            {
                return Run(current.FullName, "--version", null) is null ? null : new GitRepository(current.FullName);
            }
        }

        return null;
    }

    /// <summary>git で除外されていて、git に入っていないファイル・フォルダか（git ls-files で 1 回だけ一覧を取る）。</summary>
    public bool IsIgnored(string path, string scope)
    {
        if (!listed)
        {
            listed = true;
            var output = Run(Root, "ls-files -z -o -i --exclude-standard --directory -- \"" + scope.TrimEnd('\\') + "\"", null);
            foreach (var item in (output ?? "").Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                var full = Path.GetFullPath(Path.Combine(Root, item.Replace('/', '\\')));
                if (item.EndsWith('/'))
                {
                    ignoredFolders.Add(full.TrimEnd('\\') + "\\");
                }
                else
                {
                    ignoredFiles.Add(full);
                }
            }
        }

        var withSlash = path.TrimEnd('\\') + "\\";
        return ignoredFiles.Contains(path) || ignoredFolders.Any(f => withSlash.StartsWith(f, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>git に入っている（コミットか git add 済みの）ファイルか。</summary>
    public bool IsTracked(string path)
    {
        if (tracked is null)
        {
            tracked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in (Run(Root, "ls-files -z", null) ?? "").Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                tracked.Add(Path.GetFullPath(Path.Combine(Root, item.Replace('/', '\\'))));
            }
        }

        return tracked.Contains(Path.GetFullPath(path));
    }

    /// <summary>コミットしていない変更（"M"・"A"・"D"・"??" とパス）。</summary>
    public List<(string Status, string Path)> Changes(string scope)
    {
        var result = new List<(string, string)>();
        var output = Run(Root, "status --porcelain=v1 -z --untracked-files=normal -- \"" + scope.TrimEnd('\\') + "\"", null);
        var parts = (output ?? "").Split('\0');
        for (var i = 0; i < parts.Length; i++)
        {
            var item = parts[i];
            if (item.Length < 4)
            {
                continue;
            }

            var status = item[..2].Trim();
            result.Add((status, Path.GetFullPath(Path.Combine(Root, item[3..].Replace('/', '\\')))));
            if (item[0] is 'R' or 'C')
            {
                i++; // 名前を変えたものは、次に元の名前が来る。
            }
        }

        return result;
    }

    /// <summary>リモートがあれば、push していないコミットの数（上流のブランチが無ければ -1）。リモートが無ければ null。</summary>
    public int? UnpushedCount()
    {
        if (string.IsNullOrWhiteSpace(Run(Root, "remote", null)))
        {
            return null;
        }

        var output = Run(Root, "rev-list --count @{u}..HEAD", null);
        return int.TryParse(output?.Trim(), out var count) ? count : -1;
    }

    /// <summary>git を呼ぶ（失敗したら null）。</summary>
    public string? Git(string arguments, string? input = null) => Run(Root, arguments, input);

    /// <summary>除外されているファイルごとに、除外した規則（".gitignore:31: [Oo]bj/"）。除外されていないものは入らない。</summary>
    public Dictionary<string, string> IgnoreRules(IEnumerable<string> paths)
    {
        var list = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (list.Count == 0)
        {
            return result;
        }

        var output = Run(Root, "check-ignore -v -z --stdin", string.Join("\0", list) + "\0");
        if (output is null)
        {
            return result;
        }

        // -z: 「規則のファイル\0行\0規則\0パス\0」の繰り返し。
        var parts = output.Split('\0');
        for (var i = 0; i + 3 < parts.Length; i += 4)
        {
            if (parts[0 + i].Length == 0)
            {
                continue;
            }

            var source = Path.GetRelativePath(Root, Path.GetFullPath(Path.Combine(Root, parts[i].Replace('/', '\\'))));
            var path = Path.GetFullPath(Path.IsPathRooted(parts[i + 3]) ? parts[i + 3] : Path.Combine(Root, parts[i + 3].Replace('/', '\\')));
            result[path] = $"{source}:{parts[i + 1]}: {parts[i + 2]}";
        }

        return result;
    }

    private static string? Run(string directory, string arguments, string? input)
    {
        try
        {
            var start = new ProcessStartInfo("git", "-C \"" + directory + "\" -c core.quotepath=off " + arguments)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = input is not null,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
            };

            if (input is not null)
            {
                start.StandardInputEncoding = new UTF8Encoding(false);
            }

            using var process = Process.Start(start);
            if (process is null)
            {
                return null;
            }

            if (input is not null)
            {
                process.StandardInput.Write(input);
                process.StandardInput.Close();
            }

            var output = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(15000))
            {
                process.Kill(entireProcessTree: true);
                return null;
            }

            // check-ignore は、除外されたものが 1 つも無いと 1 で終わる。
            return process.ExitCode is 0 or 1 ? output.Result : null;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return null;
        }
    }
}
