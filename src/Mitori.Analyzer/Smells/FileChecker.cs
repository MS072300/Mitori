using System.Text.RegularExpressions;
using Mitori.Protocol;
using Mitori.Protocol.Smells;

namespace Mitori.Analyzer.Smells;

/// <summary>
/// プロジェクトのフォルダのファイルを見て、ファイル名（B）・コードや .mtl が読むファイル（C）・ゴミ（D）の気になる所を探す。
/// </summary>
internal sealed partial class FileChecker
{
    private const int MaxEntries = 30000;
    private const int MaxEvidence = 40;

    // ゲームが読む素材（無ければ読み込みに失敗する）。.txt・.json などは、ゲームが書き出すファイルのこともあるので「無い」とは言わない。
    private static readonly Regex LoadedAsset = new(
        @"\.(png|jpe?g|bmp|tga|dds|hdr|exr|gif|obj|mtl|gltf|glb|fbx|wav|mp3|ogg|flac|hlsl|hlsli|fx|cso|ttf|otf)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex HasExtension = new(@"\.[A-Za-z0-9]{1,6}$", RegexOptions.Compiled);
    private static readonly Regex AbsolutePath = new(@"^([A-Za-z]:[\\/]|\\\\|/Users/|/home/)", RegexOptions.Compiled);
    private static readonly Regex BrokenMacro = new(@"\$\(|\((SolutionDir|ProjectDir|ProjectName|Configuration|Platform|OutDir|IntDir|TargetName|SolutionName)\)|%\w+%", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex Symbols = new(@"[&%()#;!'^,]", RegexOptions.Compiled);
    private static readonly Regex HlslInclude = new(@"^\s*#\s*include\s*""([^""]+)""", RegexOptions.Compiled | RegexOptions.Multiline);

    private static readonly HashSet<string> AuthoringExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".blend", ".blend1", ".blend2", ".psd", ".clip", ".xcf", ".kra", ".max", ".ma", ".mb", ".spp", ".sai", ".sai2", ".mdp", ".aseprite", ".ase",
    };

    private static readonly HashSet<string> MtlMapKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "map_Kd", "map_Ka", "map_Ks", "map_Ns", "map_d", "map_bump", "bump", "disp", "decal", "refl", "norm", "map_Pr", "map_Pm", "map_Ps", "map_Ke", "map_Bump",
    };

    private readonly ProjectFolder folder;
    private readonly IReadOnlyList<PathLiteral> literals;
    private readonly Vocabulary vocabulary;
    private readonly CancellationToken cancellationToken;
    private readonly List<SmellFinding> findings = new();

    // 範囲の中のファイル・フォルダ（除くフォルダの中は入らない）。
    private readonly List<string> files = new();
    private readonly List<string> folders = new();
    private readonly List<string> brokenFolders = new();
    private readonly Dictionary<string, List<string>> filesByName = new(StringComparer.OrdinalIgnoreCase);

    // 読まれるファイルと、読んでいる所。
    private readonly Dictionary<string, List<SmellEvidence>> referenced = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> referencedFolders = new(StringComparer.OrdinalIgnoreCase);

    // コードの文字列がフォルダそのものを指しているもの（フォルダの中を全部読むとみなす）。
    private readonly HashSet<string> referencedDirectories = new(StringComparer.OrdinalIgnoreCase);
    private readonly IReadOnlyCollection<string> words;
    private bool truncated;

    private FileChecker(ProjectFolder folder, IReadOnlyList<PathLiteral> literals, IReadOnlyCollection<string> words, Vocabulary vocabulary, CancellationToken cancellationToken)
    {
        this.folder = folder;
        this.literals = literals;
        this.words = words;
        this.vocabulary = vocabulary;
        this.cancellationToken = cancellationToken;
    }

    public static List<SmellFinding> Check(ProjectFolder folder, IReadOnlyList<PathLiteral> literals, IReadOnlyCollection<string> words, Vocabulary vocabulary, CancellationToken cancellationToken)
    {
        var checker = new FileChecker(folder, literals, words, vocabulary, cancellationToken);
        checker.Enumerate();
        checker.CheckCodeReferences();
        checker.CheckModelFiles();
        checker.CheckShaderIncludes();
        checker.CheckIgnoredReferences();
        checker.CheckNames();
        checker.CheckJunk();
        checker.CheckUnusedAssets();
        checker.CheckHeavyAssets();
        checker.CheckSubmission();
        if (checker.truncated)
        {
            checker.findings.Add(new SmellFinding
            {
                Level = SmellLevel.Info,
                Category = SmellCategories.Junk,
                Title = $"ファイルが多すぎるので、{MaxEntries} 個までしか見ていない",
                Reason = "プロジェクトのフォルダに、ビルドの出力や外部のライブラリ以外のファイルがとても多い。",
                Path = folder.Directory,
                Key = "junk|too-many",
            });
        }

        return checker.findings;
    }

    // ---- フォルダを読む ----

    private void Enumerate()
    {
        var pending = new Stack<string>();
        pending.Push(folder.Directory);
        var count = 0;
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = pending.Pop();
            List<FileSystemInfo> entries;
            try
            {
                // 名前の最後が空白・ピリオドのフォルダ（壊れたマクロの跡に多い）は、パスの文字列からは開けないので、\\?\ を付けて読む。
                entries = new DirectoryInfo(LongPath(current)).EnumerateFileSystemInfos().ToList();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var info in entries)
            {
                if (++count > MaxEntries)
                {
                    truncated = true;
                    return;
                }

                var entry = ShortPath(info.FullName);
                if (info is DirectoryInfo)
                {
                    if (BrokenMacro.IsMatch(Path.GetFileName(entry)))
                    {
                        brokenFolders.Add(entry);
                        continue;
                    }

                    if (folder.IsSkippedFolder(entry))
                    {
                        continue;
                    }

                    folders.Add(entry);
                    pending.Push(entry);
                }
                else
                {
                    files.Add(entry);
                    var name = Path.GetFileName(entry);
                    if (!filesByName.TryGetValue(name, out var list))
                    {
                        filesByName[name] = list = new List<string>();
                    }

                    list.Add(entry);
                }
            }
        }
    }

    private bool IsIgnored(string path) => folder.Git?.IsIgnored(path, folder.Directory) == true;

    // ---- C: コードが読むファイル ----

    private void CheckCodeReferences()
    {
        var mine = literals.Where(l => l.Location is { } at && folder.Contains(at.FilePath)).ToList();
        var joined = new HashSet<PathLiteral>();

        // 同じ呼び出しの引数どうしをつないで試す（LoadObjFile("resources/obj", "multiMesh.obj")）。
        foreach (var group in mine.Where(l => l.Group is not null).GroupBy(l => l.Group!))
        {
            var items = group.OrderBy(l => l.Index).ToList();
            for (var i = 0; i < items.Count; i++)
            {
                for (var j = i + 1; j < items.Count; j++)
                {
                    if (HasExtension.IsMatch(items[i].Value) || !HasExtension.IsMatch(items[j].Value))
                    {
                        continue;
                    }

                    var combined = items[i].Value.TrimEnd('/', '\\') + "/" + items[j].Value.TrimStart('/', '\\');
                    if (Resolve(combined, items[j].Location!) is { } path)
                    {
                        AddReference(path, items[j].Location!, combined);
                        CheckCase(combined, path, items[j].Location!);
                        joined.Add(items[i]);
                        joined.Add(items[j]);
                    }
                }
            }
        }

        var absolute = new List<PathLiteral>();
        var missing = new List<PathLiteral>();
        foreach (var literal in mine.Where(l => !joined.Contains(l)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var at = literal.Location!;
            if (AbsolutePath.IsMatch(literal.Value))
            {
                if (LoadedAsset.IsMatch(literal.Value) || File.Exists(literal.Value) || Directory.Exists(literal.Value))
                {
                    absolute.Add(literal);
                }

                continue;
            }

            if (Resolve(literal.Value, at) is { } path)
            {
                AddReference(path, at, literal.Value);
                CheckCase(literal.Value, path, at);
                continue;
            }

            if (!LoadedAsset.IsMatch(literal.Value))
            {
                continue;
            }

            // フォルダと組み立てて読む名前（"uvChecker.png" など）は、プロジェクトのどこかに同じ名前があれば、それを読むとみなす。
            var name = Path.GetFileName(literal.Value.Replace('/', '\\'));
            if (filesByName.TryGetValue(name, out var sameName) || FindByName(name) is { } found && (sameName = new List<string> { found }) is not null)
            {
                if (sameName.Count == 1)
                {
                    AddReference(sameName[0], at, literal.Value);
                }

                continue;
            }

            missing.Add(literal);
        }

        foreach (var literal in absolute)
        {
            findings.Add(new SmellFinding
            {
                Level = SmellLevel.Problem,
                Category = SmellCategories.Reference,
                Title = $"絶対パスで読んでいる: {literal.Value}",
                Reason = "C:\\ などから始まるパスは、自分の PC のフォルダの場所に固定される。別の PC（提出先・チームの人）ではフォルダの場所が違うので読めない。"
                    + "プロジェクトのフォルダ（作業フォルダ）からの相対パスにする。",
                Location = literal.Location,
                Key = "ref|absolute|" + literal.Value,
                Evidence = { new SmellEvidence { Kind = "読む", Text = LiteralText(literal), Location = literal.Location } },
            });
        }

        foreach (var literal in missing)
        {
            findings.Add(new SmellFinding
            {
                Level = SmellLevel.Problem,
                Category = SmellCategories.Reference,
                Title = $"読むファイルが無い: {literal.Value}",
                Reason = $"作業フォルダ（{folder.Relative(folder.WorkingDirectory)}）からも、プロジェクトのフォルダからも見つからず、同じ名前のファイルもプロジェクトに無い。"
                    + "実行すると読み込みに失敗する。名前の打ち間違い・フォルダの違い・ファイルの入れ忘れを確かめる。",
                Location = literal.Location,
                Key = "ref|missing|" + literal.Value,
                Evidence = { new SmellEvidence { Kind = "読む", Text = LiteralText(literal), Location = literal.Location } },
            });
        }
    }

    /// <summary>作業フォルダ・プロジェクトのフォルダ・書いてあるファイルのフォルダの順に探す。</summary>
    private string? Resolve(string value, SourceLocation at)
    {
        var relative = value.Replace('/', '\\').TrimStart('\\');
        if (relative.StartsWith(".\\", StringComparison.Ordinal))
        {
            relative = relative[2..];
        }

        foreach (var root in new[] { folder.WorkingDirectory, folder.Directory, Path.GetDirectoryName(at.FilePath) ?? "" }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (root.Length == 0)
            {
                continue;
            }

            try
            {
                var path = Path.GetFullPath(Path.Combine(root, relative));
                if (File.Exists(path))
                {
                    return path;
                }

                if (Directory.Exists(path))
                {
                    referencedFolders.Add(path.TrimEnd('\\'));
                    referencedDirectories.Add(path.TrimEnd('\\'));
                    return null;
                }
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
            {
            }
        }

        return null;
    }

    private string? FindByName(string name)
    {
        // 除いたフォルダ（git で除外したフォルダ以外）も含めて、作業フォルダの下を浅く探す。
        try
        {
            return Directory.EnumerateFiles(folder.WorkingDirectory, name, new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 6, IgnoreInaccessible = true })
                .FirstOrDefault(p => !p.Contains("\\.git\\", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private void AddReference(string path, SourceLocation? at, string text, string? path2 = null)
    {
        if (!referenced.TryGetValue(path, out var list))
        {
            referenced[path] = list = new List<SmellEvidence>();
        }

        if (list.Count < 6)
        {
            list.Add(new SmellEvidence { Kind = "読む", Text = text, Location = at, Path = path2 });
        }

        if (Path.GetDirectoryName(path) is { } directory)
        {
            referencedFolders.Add(directory);
        }
    }

    /// <summary>書いた名前と、ディスクの名前の大文字小文字が違うか。</summary>
    private void CheckCase(string written, string path, SourceLocation? at, string? writtenIn = null)
    {
        var writtenParts = written.Replace('/', '\\').Split('\\', StringSplitOptions.RemoveEmptyEntries).Where(p => p != ".").ToList();
        var actual = new List<string>();
        var current = path;
        for (var i = 0; i < writtenParts.Count && current is not null; i++)
        {
            var name = Path.GetFileName(current);
            var parent = Path.GetDirectoryName(current);
            if (parent is null)
            {
                break;
            }

            var onDisk = Directory.EnumerateFileSystemEntries(parent, name).Select(Path.GetFileName).FirstOrDefault() ?? name;
            actual.Insert(0, onDisk!);
            current = parent;
        }

        var tail = writtenParts.Skip(Math.Max(0, writtenParts.Count - actual.Count)).ToList();
        for (var i = 0; i < Math.Min(tail.Count, actual.Count); i++)
        {
            if (tail[i] == ".." || string.Equals(tail[i], actual[i], StringComparison.Ordinal) || !string.Equals(tail[i], actual[i], StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            findings.Add(new SmellFinding
            {
                Level = SmellLevel.Info,
                Category = SmellCategories.Reference,
                Title = $"大文字小文字だけ違う名前で読んでいる: {tail[i]}（ファイルは {actual[i]}）",
                Reason = "Windows は大文字小文字を区別しないので動く。git や Windows 以外では別の名前として扱われ、見つからないことがある。",
                Location = at,
                Path = writtenIn ?? path,
                Key = "ref|case|" + path,
                Evidence = { new SmellEvidence { Kind = "読む", Text = written, Location = at, Path = writtenIn } },
            });
            return;
        }
    }

    // ---- C: .obj・.mtl ----

    private void CheckModelFiles()
    {
        var models = files.Concat(referenced.Keys).Where(f => f.EndsWith(".obj", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".mtl", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        // 読んだ .obj の mtllib から、.mtl も読む（.mtl が除いたフォルダにあっても）。
        for (var i = 0; i < models.Count && i < 2000; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var model = models[i];
            if (model.EndsWith(".obj", StringComparison.OrdinalIgnoreCase) && LooksLikeBuildObject(model))
            {
                continue;
            }

            string[] lines;
            try
            {
                lines = ReadHead(model);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            for (var n = 0; n < lines.Length; n++)
            {
                var line = lines[n].Trim();
                string? target = null;
                if (line.StartsWith("mtllib ", StringComparison.Ordinal))
                {
                    target = line[7..].Trim();
                }
                else if (model.EndsWith(".mtl", StringComparison.OrdinalIgnoreCase) && line.Split(' ', 2) is { Length: 2 } parts && MtlMapKeys.Contains(parts[0]))
                {
                    target = MapFileName(parts[1]);
                }

                if (string.IsNullOrEmpty(target))
                {
                    continue;
                }

                var at = new SourceLocation { FilePath = model, Line = n + 1, Column = 1 };
                CheckModelReference(model, target!, at, lines[n].Trim());
                if (target!.EndsWith(".mtl", StringComparison.OrdinalIgnoreCase) && Path.GetDirectoryName(model) is { } dir)
                {
                    var mtl = Path.GetFullPath(Path.Combine(dir, target.Replace('/', '\\')));
                    if (File.Exists(mtl) && !models.Contains(mtl, StringComparer.OrdinalIgnoreCase))
                    {
                        models.Add(mtl);
                    }
                }
            }
        }
    }

    /// <summary>.mtl の map_Kd などの値から、オプション（-bm 1 など）を除いたファイル名。</summary>
    private static string MapFileName(string value)
    {
        var tokens = value.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        var i = 0;
        while (i < tokens.Count && tokens[i].StartsWith('-'))
        {
            var arguments = tokens[i].ToLowerInvariant() switch
            {
                "-o" or "-s" or "-t" => 3,
                "-mm" => 2,
                _ => 1,
            };

            i++;
            for (var k = 0; k < arguments && i < tokens.Count && !tokens[i].StartsWith('-') && (double.TryParse(tokens[i], out _) || tokens[i] is "on" or "off" or "l" or "r" or "g" or "b" or "m" or "z"); k++)
            {
                i++;
            }
        }

        return string.Join(' ', tokens.Skip(i));
    }

    private void CheckModelReference(string model, string target, SourceLocation at, string lineText)
    {
        var kind = model.EndsWith(".obj", StringComparison.OrdinalIgnoreCase) ? ".obj" : ".mtl";
        var keyBase = $"ref|model|{folder.Relative(model)}|{target}";
        if (AbsolutePath.IsMatch(target))
        {
            findings.Add(ModelFinding(SmellLevel.Problem, $"{kind} の中に絶対パス: {target}", at, keyBase + "|abs", lineText,
                "モデルを作った PC のフォルダの場所に固定されている。別の PC では読めない。Blender などで書き出すときに「相対パス」にするか、ファイル名だけに直す。"));
            return;
        }

        if (target.Contains(' '))
        {
            findings.Add(ModelFinding(SmellLevel.Warning, $"{kind} の中のパスに空白: {target}", at, keyBase + "|space", lineText,
                "読み込みを s >> fileName のように書いていると、空白で切れて別の名前になる。ファイル名から空白を除く（_ にする）のが確実。"));
        }

        if (target.Contains('\\'))
        {
            findings.Add(ModelFinding(SmellLevel.Info, $"{kind} の中で \\ を区切りに使っている: {target}", at, keyBase + "|backslash", lineText,
                "Windows 以外のツールや、/ だけを区切りとみなす読み込みでは通らない。/ にしておくと安全。"));
        }

        var directory = Path.GetDirectoryName(model)!;
        string path;
        try
        {
            path = Path.GetFullPath(Path.Combine(directory, target.Replace('/', '\\')));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return;
        }

        if (File.Exists(path))
        {
            AddReference(path, at, lineText, model);
            CheckCase(target, path, at, model);
            return;
        }

        findings.Add(ModelFinding(SmellLevel.Problem, $"{kind} が読むファイルが無い: {target}", at, keyBase + "|missing", lineText,
            $"{Path.GetFileName(model)} と同じフォルダに {target} が無い。モデルを読むと、テクスチャ（か .mtl）の読み込みに失敗する。"));
    }

    private SmellFinding ModelFinding(SmellLevel level, string title, SourceLocation at, string key, string lineText, string reason) => new()
    {
        Level = level,
        Category = SmellCategories.Reference,
        Title = title,
        Reason = reason,
        Location = at,
        Path = at.FilePath,
        Key = key,
        Evidence = { new SmellEvidence { Kind = "書いてある所", Text = lineText, Location = at, Path = at.FilePath } },
    };

    /// <summary>コンパイラが作る .obj（バイナリ）か。Wavefront の .obj はテキスト。</summary>
    private static bool LooksLikeBuildObject(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var buffer = new byte[256];
            var read = stream.Read(buffer, 0, buffer.Length);
            return buffer.Take(read).Any(b => b == 0);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static string[] ReadHead(string path)
    {
        // .obj は大きいことがあるので、先頭と mtllib の行だけ読めればよい（頂点の行は読み飛ばす）。
        var lines = new List<string>();
        foreach (var line in File.ReadLines(path))
        {
            if (lines.Count > 200000)
            {
                break;
            }

            lines.Add(line.Length > 0 && line[0] is 'v' or 'f' && path.EndsWith(".obj", StringComparison.OrdinalIgnoreCase) ? "" : line);
        }

        return lines.ToArray();
    }

    // ---- C: .hlsl の #include ----

    private void CheckShaderIncludes()
    {
        var shaders = files.Concat(referenced.Keys)
            .Where(f => f.EndsWith(".hlsl", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".hlsli", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".fx", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var shader in shaders)
        {
            string content;
            try
            {
                content = File.ReadAllText(shader);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (Match match in HlslInclude.Matches(content))
            {
                var name = match.Groups[1].Value;
                var line = content.Take(match.Index).Count(c => c == '\n') + 1;
                var at = new SourceLocation { FilePath = shader, Line = line, Column = 1 };
                var path = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(shader)!, name.Replace('/', '\\')));
                if (File.Exists(path))
                {
                    AddReference(path, at, match.Value.Trim(), shader);
                    CheckCase(name, path, at, shader);
                }
                else if (!filesByName.ContainsKey(Path.GetFileName(path)))
                {
                    findings.Add(ModelFinding(SmellLevel.Warning, $"シェーダーが #include するファイルが無い: {name}", at, $"ref|hlsl|{folder.Relative(shader)}|{name}", match.Value.Trim(),
                        "同じフォルダにも、プロジェクトのどこにも同じ名前のファイルが無い。シェーダーのコンパイルに失敗する（インクルードのフォルダを別に指定していれば問題ない）。"));
                }
            }
        }
    }

    // ---- C: .gitignore で除外された、読むファイル ----

    private void CheckIgnoredReferences()
    {
        if (folder.Git is not { } git || referenced.Count == 0)
        {
            return;
        }

        var rules = git.IgnoreRules(referenced.Keys);
        foreach (var group in rules.GroupBy(r => r.Value))
        {
            var paths = group.Select(g => g.Key).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
            var finding = new SmellFinding
            {
                Level = SmellLevel.Problem,
                Category = SmellCategories.Reference,
                Title = $"読むファイルが .gitignore で除外されている（{paths.Count} 個・{group.Key}）",
                Reason = "git に入っていないので、clone した PC（提出先・チームの人）にはこのファイルが無く、読み込みに失敗する。"
                    + "規則が広すぎないか確かめる（Visual Studio の .gitignore の [Oo]bj/ は、ビルドの obj フォルダのつもりで、モデルの obj フォルダまで除外する）。"
                    + "直すなら、規則を /obj/ や x64/ のように狭めるか、!resources/obj/ で除外を取り消して git add する。",
                Path = paths[0],
                Location = paths.SelectMany(p => referenced[p]).FirstOrDefault(e => e.Location is { } at && !IsModelOrShader(at.FilePath))?.Location
                    ?? referenced[paths[0]].FirstOrDefault()?.Location,
                Key = "ref|ignored|" + group.Key,
                Evidence = { new SmellEvidence { Kind = ".gitignore", Text = group.Key, Location = RuleLocation(git, group.Key) } },
            };

            foreach (var path in paths.Take(MaxEvidence))
            {
                var reader = referenced[path].FirstOrDefault();
                finding.Evidence.Add(new SmellEvidence
                {
                    Kind = "除外",
                    Text = folder.Relative(path) + (reader is null ? "" : $"  ← {(reader.Path is { } p ? Path.GetFileName(p) : reader.Location is { } at ? $"{Path.GetFileName(at.FilePath)}:{at.Line}" : "")}"),
                    Path = path,
                    Location = reader?.Location,
                });
            }

            findings.Add(finding);
        }
    }

    private static bool IsModelOrShader(string path) =>
        Regex.IsMatch(path, @"\.(obj|mtl|hlsl|hlsli|fx)$", RegexOptions.IgnoreCase);

    private static SourceLocation? RuleLocation(GitRepository git, string rule)
    {
        // ".gitignore:31: [Oo]bj/"
        var match = Regex.Match(rule, @"^(.*?):(\d+):");
        return match.Success ? new SourceLocation { FilePath = Path.GetFullPath(Path.Combine(git.Root, match.Groups[1].Value)), Line = int.Parse(match.Groups[2].Value), Column = 1 } : null;
    }

    // ---- B: ファイル名 ----

    private void CheckNames()
    {
        // プロジェクトのパス自体。
        if (folder.Directory.Any(c => c > 0x7F) || folder.Directory.Contains(' '))
        {
            findings.Add(new SmellFinding
            {
                Level = SmellLevel.Info,
                Category = SmellCategories.FileName,
                Title = "プロジェクトのフォルダのパスに日本語か空白がある",
                Reason = "古いツール・バッチ・コマンドの中には、日本語や空白を含むパスを扱えないものがある（シェーダーのコンパイラ・外部のビルドスクリプトなど）。"
                    + "C:\\work\\ のような短い英数字のパスに置くと安全。",
                Path = folder.Directory,
                Key = "name|project-path",
            });
        }

        var entries = files.Concat(folders).Where(p => !IsIgnored(p)).ToList();
        AddNameGroups(entries.Where(p => Path.GetFileName(p).Any(c => c > 0x7F)), "non-ascii", "日本語（ASCII 以外の文字）の名前",
            "文字コードの設定によっては開けなくなる。std::filesystem::path・std::wstring・_wfopen などワイド文字の API で開いていれば問題ない。", narrowCheck: true);
        AddNameGroups(entries.Where(p => Path.GetFileName(p).Contains(' ')), "space", "空白を含む名前",
            "コマンド・バッチ・スクリプトで扱うときに引用符が要る。.obj・.mtl の中に書くと、読み込みの書き方によっては空白で切れる。", narrowCheck: false);
        AddNameGroups(entries.Where(p => Symbols.IsMatch(Path.GetFileName(p))), "symbol", "記号（& % ( ) # ; ! ' ^ ,）を含む名前",
            "コマンド・バッチ・URL では特別な意味を持つ記号で、そのまま書くと別の意味になる（& はコマンドの区切り、% は変数、# は URL のアンカー）。英数字と _・- だけにすると安全。", narrowCheck: false);

        CheckTypos(entries.Where(File.Exists).ToList());
    }

    private void AddNameGroups(IEnumerable<string> paths, string kind, string title, string reason, bool narrowCheck)
    {
        foreach (var group in paths.GroupBy(p => Path.GetDirectoryName(p) ?? "", StringComparer.OrdinalIgnoreCase))
        {
            var items = group.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
            var names = items.Select(Path.GetFileName).ToList();
            var finding = new SmellFinding
            {
                Level = SmellLevel.Info,
                Category = SmellCategories.FileName,
                Title = items.Count == 1 ? $"{title}: {names[0]}" : $"{title}: {names[0]} など {items.Count} 個",
                Reason = reason,
                Path = items.Count == 1 ? items[0] : group.Key,
                Key = $"name|{kind}|{folder.Relative(group.Key)}",
            };

            if (narrowCheck)
            {
                // 普通の文字列（L"" でも u8"" でもない）にその名前を書いているか。
                var narrow = literals.Where(l => l.Prefix.Length == 0 && names.Any(n => n is not null && l.Value.Contains(Path.GetFileNameWithoutExtension(n), StringComparison.Ordinal))).ToList();
                if (narrow.Count > 0)
                {
                    finding.Level = SmellLevel.Warning;
                    finding.Reason += " この名前を普通の文字列（\"…\"）で書いている所がある。/utf-8 でコンパイルすると文字列は UTF-8 になるが、"
                        + "fopen・std::ifstream(std::string) などは ANSI（CP932）として解釈するので、名前が食い違って開けない。L\"…\" と _wfopen・std::filesystem::path を使う。";
                    foreach (var literal in narrow.Take(8))
                    {
                        finding.Evidence.Add(new SmellEvidence { Kind = "普通の文字列", Text = LiteralText(literal), Location = literal.Location });
                    }
                }
            }

            foreach (var item in items.Take(MaxEvidence))
            {
                finding.Evidence.Add(new SmellEvidence { Kind = folders.Contains(item) ? "フォルダ" : "ファイル", Text = folder.Relative(item), Path = item });
            }

            findings.Add(finding);
        }
    }

    private void CheckTypos(List<string> candidates)
    {
        var fileNames = candidates.Select(p => BaseName(Path.GetFileName(p))).ToList();
        var fileCounts = fileNames.GroupBy(n => n, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        var reported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < candidates.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = fileNames[i];
            if (name.Length < 6 || !reported.Add(name))
            {
                continue;
            }

            // 名前全体（Objec3d → Object3d）と、単語（Lihting → Lighting）を比べる。
            var suggestion = vocabulary.SuggestName(name, fileCounts);
            string? word = null;
            if (suggestion is null)
            {
                foreach (var part in Vocabulary.Words(name))
                {
                    if (vocabulary.SuggestWord(part) is { } s)
                    {
                        word = part;
                        suggestion = s;
                        break;
                    }
                }
            }

            if (suggestion is null)
            {
                continue;
            }

            var path = candidates[i];
            var others = candidates.Where((p, k) => string.Equals(fileNames[k], name, StringComparison.OrdinalIgnoreCase)).ToList();
            var finding = new SmellFinding
            {
                Level = SmellLevel.Info,
                Category = SmellCategories.FileName,
                Title = word is null
                    ? $"打ち間違い？ {Path.GetFileName(path)}（{name} → {suggestion.Value.Word}）"
                    : $"打ち間違い？ {Path.GetFileName(path)}（{word} → {suggestion.Value.Word}）",
                Reason = $"{suggestion.Value.Source}。名前が違っていても、#include や読み込みが同じ名前で書いてあれば動くが、検索しても見つからず、あとで混乱する。"
                    + "名前を直すときは、読んでいる所（#include・.vcxproj・コードの文字列）も一緒に直す。",
                Path = path,
                Key = "name|typo|" + folder.Relative(path),
            };

            foreach (var other in others.Take(MaxEvidence))
            {
                finding.Evidence.Add(new SmellEvidence { Kind = "ファイル", Text = folder.Relative(other), Path = other });
            }

            findings.Add(finding);
        }
    }

    /// <summary>拡張子と .VS・.PS などを除いた名前（Object3d.VS.hlsl → Object3d）。</summary>
    private static string BaseName(string fileName)
    {
        var dot = fileName.IndexOf('.');
        return dot > 0 ? fileName[..dot] : fileName;
    }

    // ---- D: ゴミ ----

    private void CheckJunk()
    {
        foreach (var broken in brokenFolders)
        {
            var count = 0;
            try
            {
                count = new DirectoryInfo(LongPath(broken)).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }).Take(10000).Count();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }

            findings.Add(new SmellFinding
            {
                Level = SmellLevel.Warning,
                Category = SmellCategories.Junk,
                Title = $"壊れたマクロの跡のフォルダ: {folder.Relative(broken)}" + (count == 0 ? "（空）" : $"（ファイル {count} 個）"),
                Reason = "出力先などの設定で $( ) の書き方を間違えたとき（$ が抜けた・括弧が閉じていない）、マクロがそのままフォルダの名前になって作られる。"
                    + (count == 0 ? "中は空なので、消してよい。" : "中のファイルが要るものか確かめてから消す。")
                    + "今の設定（プロジェクトのプロパティの「出力ディレクトリ」「中間ディレクトリ」）が正しいかも確かめる。",
                Path = broken,
                Key = "junk|macro|" + folder.Relative(broken),
            });
        }

        // 読まれるフォルダの中の、制作用のファイル（.blend・.psd など）。
        var authoring = new List<string>();
        foreach (var directory in referencedFolders.Where(d => folder.Contains(d + "\\") || string.Equals(d, folder.Directory, StringComparison.OrdinalIgnoreCase)))
        {
            if (string.Equals(directory.TrimEnd('\\'), folder.Directory.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                authoring.AddRange(Directory.EnumerateFiles(directory).Where(f => AuthoringExtensions.Contains(Path.GetExtension(f))));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }

        foreach (var group in authoring.Distinct(StringComparer.OrdinalIgnoreCase).GroupBy(f => Path.GetDirectoryName(f)!, StringComparer.OrdinalIgnoreCase))
        {
            var items = group.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
            var size = items.Sum(f => new FileInfo(f).Length);
            findings.Add(new SmellFinding
            {
                Level = SmellLevel.Info,
                Category = SmellCategories.Junk,
                Title = $"ゲームが読まない制作用のファイル: {Path.GetFileName(items[0])}" + (items.Count > 1 ? $" など {items.Count} 個" : "") + $"（{FormatSize(size)}）",
                Reason = "ゲームが読むフォルダ（コードや .mtl が読むファイルのあるフォルダ）に、Blender・Photoshop などの元のファイルがある。"
                    + "ゲームは読まないので、提出物・リポジトリが重くなるだけ。元のファイルは別のフォルダ（art/ など）にまとめると分かりやすい。",
                Path = group.Key,
                Key = "junk|authoring|" + folder.Relative(group.Key),
                Evidence = items.Take(MaxEvidence).Select(f => new SmellEvidence { Kind = "ファイル", Text = $"{folder.Relative(f)}（{FormatSize(new FileInfo(f).Length)}）", Path = f }).ToList(),
            });
        }

        // Thumbs.db・desktop.ini。
        var system = files.Where(f => Path.GetFileName(f) is var n && (n.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase) || n.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)))
            .Where(f => !IsIgnored(f)).ToList();
        if (system.Count > 0)
        {
            findings.Add(new SmellFinding
            {
                Level = SmellLevel.Info,
                Category = SmellCategories.Junk,
                Title = $"Windows が作るファイル: {Path.GetFileName(system[0])}" + (system.Count > 1 ? $" など {system.Count} 個" : ""),
                Reason = "エクスプローラーが勝手に作るファイル。プロジェクトには要らないので、消して .gitignore に入れる。",
                Path = system[0],
                Key = "junk|system",
                Evidence = system.Take(MaxEvidence).Select(f => new SmellEvidence { Kind = "ファイル", Text = folder.Relative(f), Path = f }).ToList(),
            });
        }

        // git で除外していないダンプ・ログ。
        if (folder.Git is not null)
        {
            var logs = files.Where(f => f.EndsWith(".dmp", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
                .Where(f => !IsIgnored(f)).ToList();
            foreach (var group in logs.GroupBy(f => Path.GetDirectoryName(f)!, StringComparer.OrdinalIgnoreCase))
            {
                var items = group.ToList();
                findings.Add(new SmellFinding
                {
                    Level = SmellLevel.Info,
                    Category = SmellCategories.Junk,
                    Title = $".gitignore に入っていないダンプ・ログ: {Path.GetFileName(items[0])}" + (items.Count > 1 ? $" など {items.Count} 個" : ""),
                    Reason = "実行のたびに増えるファイル。git add . で一緒に入ってしまうので、.gitignore に *.dmp・*.log（かフォルダ）を足す。",
                    Path = group.Key,
                    Key = "junk|logs|" + folder.Relative(group.Key),
                    Evidence = items.Take(MaxEvidence).Select(f => new SmellEvidence { Kind = "ファイル", Text = folder.Relative(f), Path = f }).ToList(),
                });
            }
        }
    }

    private static string LongPath(string path) => path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path : @"\\?\" + path;

    private static string ShortPath(string path) => path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;

    private static string FormatSize(long bytes) =>
        bytes >= 1024 * 1024 ? $"{bytes / 1024.0 / 1024.0:F1} MB" : bytes >= 1024 ? $"{bytes / 1024.0:F0} KB" : $"{bytes} B";

    private static string LiteralText(PathLiteral literal) =>
        $"{literal.Prefix}\"{literal.Value}\"" + (literal.Location is { } at ? $"（{Path.GetFileName(at.FilePath)}:{at.Line}）" : "");
}
