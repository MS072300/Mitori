using System.Text.RegularExpressions;
using System.Xml.Linq;
using Mitori.Protocol;
using Mitori.Protocol.Smells;

namespace Mitori.Analyzer.Smells;

/// <summary>
/// 使っていない素材（ゴミ）と、clone した直後の状態で動くか（提出）。
/// </summary>
internal sealed partial class FileChecker
{
    // 使っていないかを見る素材。.txt・.json・.csv は、名前を組み立てて読み書きすることが多いので見ない。
    private static readonly HashSet<string> UnusedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".tga", ".dds", ".hdr", ".gif", ".obj", ".mtl", ".gltf", ".glb", ".fbx",
        ".wav", ".mp3", ".ogg", ".flac", ".ttf", ".otf", ".hlsl", ".hlsli", ".fx",
    };

    // .vcxproj の項目のうち、ファイルを指すもの。
    private static readonly HashSet<string> ProjectItemKinds = new(StringComparer.Ordinal)
    {
        "ClCompile", "ClInclude", "FxCompile", "None", "Image", "Text", "ResourceCompile", "Font", "CustomBuild", "Media", "Xml", "CopyFileToFolders",
    };

    private static readonly Regex AbsoluteInProject = new(@"(?<![A-Za-z0-9_])[A-Za-z]:\\[^;<>""]*", RegexOptions.Compiled);

    private List<(string Kind, string Path, int Line)>? projectItems;

    /// <summary>.vcxproj の項目（種類・フルパス・行）。マクロ・ワイルドカードを含むものは除く。</summary>
    private List<(string Kind, string Path, int Line)> ProjectItems()
    {
        if (projectItems is not null)
        {
            return projectItems;
        }

        projectItems = new List<(string, string, int)>();
        try
        {
            var document = XDocument.Load(folder.ProjectFile, LoadOptions.SetLineInfo);
            foreach (var element in document.Descendants().Where(e => ProjectItemKinds.Contains(e.Name.LocalName)))
            {
                var include = (string?)element.Attribute("Include");
                if (string.IsNullOrWhiteSpace(include) || include.Contains("$(", StringComparison.Ordinal) || include.Contains('*') || include.Contains('%'))
                {
                    continue;
                }

                var line = ((System.Xml.IXmlLineInfo)element).LineNumber;
                projectItems.Add((element.Name.LocalName, Path.GetFullPath(Path.Combine(folder.Directory, include)), line));
            }
        }
        catch (Exception e) when (e is IOException or System.Xml.XmlException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }

        return projectItems;
    }

    // ---- 使っていない素材 ----

    /// <summary>素材の置き場: コードが直接読むファイル・フォルダの、プロジェクトのフォルダの直下のフォルダ（resources など）。</summary>
    private List<string> AssetRoots() =>
        referenced.Where(r => r.Value.Any(e => e.Path is null)).Select(r => r.Key).Concat(referencedDirectories)
            .Select(TopFolder)
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private void CheckUnusedAssets()
    {
        var direct = referenced.Where(r => r.Value.Any(e => e.Path is null)).Select(r => r.Key).ToList();
        var roots = AssetRoots();
        if (roots.Count == 0)
        {
            return;
        }

        // フォルダを丸ごと読むとみなすのは、素材の置き場より下のフォルダ（"resources/fireworks/presets" など）だけ。
        // 置き場そのもの（"Resources/"）は、名前を組み立てるための頭の部分として書くことが多い。
        var wholeFolders = referencedDirectories.Where(d => !roots.Contains(d, StringComparer.OrdinalIgnoreCase)).ToList();

        var used = new HashSet<string>(direct, StringComparer.OrdinalIgnoreCase);
        used.UnionWith(ProjectItems().Select(i => i.Path));

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var literal in literals)
        {
            names.Add(Path.GetFileName(literal.Value.Replace('/', '\\').TrimEnd('\\')));
        }

        names.UnionWith(words);
        names.UnionWith(DataFileNames(roots));

        var candidates = files
            .Where(f => UnusedExtensions.Contains(Path.GetExtension(f)))
            .Where(f => roots.Any(r => f.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase)))
            .ToList();
        names.UnionWith(LibraryNames(candidates));

        foreach (var file in candidates)
        {
            if (used.Contains(file))
            {
                continue;
            }

            // 名前だけ（"uvChecker.png"・"player"）・入っているフォルダの名前（"player" → Resources/player/…）が文字列に出てくれば、使っているとみなす。
            var fileName = Path.GetFileName(file);
            if (names.Contains(fileName) || names.Contains(Path.GetFileNameWithoutExtension(fileName))
                || wholeFolders.Any(d => file.StartsWith(d + "\\", StringComparison.OrdinalIgnoreCase)))
            {
                used.Add(file);
                continue;
            }

            var root = roots.First(r => file.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase));
            for (var directory = Path.GetDirectoryName(file); directory is not null && directory.Length > root.Length; directory = Path.GetDirectoryName(directory))
            {
                if (names.Contains(Path.GetFileName(directory)))
                {
                    used.Add(file);
                    break;
                }
            }
        }

        // .obj → .mtl → 画像 のように、使っているファイルから読まれるファイルも使っている。
        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var (path, evidence) in referenced)
            {
                if (!used.Contains(path) && evidence.Any(e => e.Path is { } from && used.Contains(from)))
                {
                    used.Add(path);
                    changed = true;
                }
            }
        }

        var unused = candidates.Where(f => !used.Contains(f) && !IsIgnored(f)).ToList();
        foreach (var group in unused.GroupBy(f => Path.GetDirectoryName(f)!, StringComparer.OrdinalIgnoreCase))
        {
            var items = group.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
            var size = items.Sum(f => new FileInfo(f).Length);
            findings.Add(new SmellFinding
            {
                Level = SmellLevel.Info,
                Category = SmellCategories.Junk,
                Title = $"使っていないらしい素材: {Path.GetFileName(items[0])}" + (items.Count > 1 ? $" など {items.Count} 個" : "") + $"（{FormatSize(size)}）",
                Reason = "コードの文字列・.obj・.mtl・シェーダーの #include・.vcxproj のどこにも、名前（拡張子なしの名前・入っているフォルダの名前も）が出てこない。"
                    + "要らなければ消すと、提出物・リポジトリが軽くなる。"
                    + "名前を実行中に組み立てて読んでいる（\"enemy\" + std::to_string(i) + \".png\" など）なら使っているので、この件は出さないにする。",
                Path = group.Key,
                Key = "junk|unused|" + folder.Relative(group.Key),
                Evidence = items.Take(MaxEvidence).Select(f => new SmellEvidence { Kind = "ファイル", Text = $"{folder.Relative(f)}（{FormatSize(new FileInfo(f).Length)}）", Path = f }).ToList(),
            });
        }
    }

    private static readonly Regex AssetNameInData = new(
        @"[^\s""'<>|:*?,;=()\[\]{}]+\.(png|jpe?g|bmp|tga|dds|hdr|gif|obj|mtl|gltf|glb|fbx|wav|mp3|ogg|flac|ttf|otf|hlsl|hlsli|fx)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>素材の置き場にある、ゲームが読むデータ（.json・独自の形式など、テキストのファイル）に書いてある素材の名前。</summary>
    private HashSet<string> DataFileNames(List<string> roots)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files.Where(f => roots.Any(r => f.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase))))
        {
            var extension = Path.GetExtension(file);
            // .obj・.mtl から読むファイルは、使っている .obj から順にたどる（使っていない .obj が読む .mtl まで「使っている」にしない）。
            if (UnusedExtensions.Contains(extension) || AuthoringExtensions.Contains(extension))
            {
                continue;
            }

            try
            {
                var info = new FileInfo(file);
                if (info.Length > 1024 * 1024)
                {
                    continue;
                }

                var bytes = File.ReadAllBytes(file);
                if (bytes.AsSpan(0, Math.Min(bytes.Length, 4096)).IndexOf((byte)0) >= 0)
                {
                    continue; // バイナリ
                }

                foreach (Match match in AssetNameInData.Matches(System.Text.Encoding.UTF8.GetString(bytes)))
                {
                    result.Add(Path.GetFileName(match.Value.Replace('/', '\\').Replace("\\\\", "\\")));
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }

        return result;
    }

    /// <summary>
    /// エンジン・ライブラリ（.lib・.dll）の中の文字列に出てくる素材の名前（KamataEngine の debugfont.png・EngineShaders など）。
    /// 候補の名前（ファイル名・拡張子なしの名前・フォルダの名前）だけを探す。
    /// </summary>
    private HashSet<string> LibraryNames(List<string> candidates)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var wanted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var wantedStems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var wantedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in candidates)
        {
            wanted.Add(Path.GetFileName(file));
            wantedStems.Add(Path.GetFileNameWithoutExtension(file));
            if (Path.GetFileName(Path.GetDirectoryName(file)) is { Length: > 0 } parent)
            {
                wantedFolders.Add(parent);
            }
        }

        if (wanted.Count == 0)
        {
            return result;
        }

        var libraries = FindLibraries(out var named);

        long total = 0;
        foreach (var library in libraries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            byte[] bytes;
            try
            {
                var length = new FileInfo(library).Length;
                if (length > 64L * 1024 * 1024 || (total += length) > 256L * 1024 * 1024)
                {
                    continue;
                }

                bytes = File.ReadAllBytes(library);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            // ASCII と UTF-16（L"…"）の、パスに使う文字の並び。
            // UTF-16 は、奇数の位置から始まる文字列もあるので、ずらして 2 回読む。
            foreach (var (step, first) in new[] { (1, 0), (2, 0), (2, 1) })
            {
                var token = new System.Text.StringBuilder();
                for (var i = first; i + step - 1 < bytes.Length; i += step)
                {
                    var c = (char)bytes[i];
                    var ok = (step == 1 || bytes[i + 1] == 0) && (char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or '/' or '\\');
                    if (ok && token.Length < 120)
                    {
                        token.Append(c);
                        continue;
                    }

                    if (token.Length >= 3)
                    {
                        var parts = token.ToString().Split('/', '\\');
                        for (var p = 0; p < parts.Length; p++)
                        {
                            // フォルダの名前は、パスの途中に出てきたときだけ（"Resources/EngineShaders/"）。"sound" だけの文字列は別の意味のことが多い。
                            // 拡張子なしの名前（"circle"）も、パスの一部（"Resources/circle"）のときだけ。ライブラリには普通の英単語がたくさん入っている。
                            // ただし .vcxproj に名前を書いてリンクするライブラリ（自分たちのエンジン）は、"axis" だけで読むこともあるので数える。
                            if (wanted.Contains(parts[p]) || (named || parts.Length > 1) && wantedStems.Contains(parts[p]) || p < parts.Length - 1 && wantedFolders.Contains(parts[p]))
                            {
                                result.Add(parts[p]);
                            }
                        }
                    }

                    token.Clear();
                }
            }
        }

        return result;
    }

    /// <summary>
    /// リンクするライブラリ（.vcxproj の AdditionalDependencies の名前）を、ソリューションのフォルダとその 2 つ上までから探す。
    /// 名前が書いてなければ、ソリューションのフォルダの下の .lib・.dll。Debug・Release の同じ名前は 1 つだけ（小さい方）。
    /// </summary>
    private List<string> FindLibraries(out bool named)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (Match match in Regex.Matches(File.ReadAllText(folder.ProjectFile), @"<AdditionalDependencies>([^<]*)</AdditionalDependencies>"))
            {
                foreach (var item in match.Groups[1].Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (item.EndsWith(".lib", StringComparison.OrdinalIgnoreCase) && !item.Contains('%') && !item.Contains("$(", StringComparison.Ordinal))
                    {
                        names.Add(Path.GetFileName(item));
                    }
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }

        // Windows SDK のライブラリ（d3d12.lib など）は探さない。
        names.RemoveWhere(n => Regex.IsMatch(n, @"^(d3d|dxgi|dxguid|dxcompiler|dinput|xinput|winmm|xaudio|mf|ole|user32|kernel32|gdi32|shell|comdlg|advapi|uuid|ws2_|ntdll|dwrite|d2d)", RegexOptions.IgnoreCase));

        named = names.Count > 0;
        var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 6, IgnoreInaccessible = true };
        var found = new List<string>();
        try
        {
            if (names.Count == 0)
            {
                // シェーダーのコンパイラ・FBX SDK など、素材の名前を持たない大きなライブラリは読まない。
                found.AddRange(Directory.EnumerateFiles(folder.SolutionDirectory, "*.*", options)
                    .Where(f => f.EndsWith(".lib", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                    .Where(f => !Regex.IsMatch(Path.GetFileName(f), @"^(dxcompiler|dxil|libfbxsdk|fbxsdk|assimp|fmod|PhysX|behaviortree|libcurl|zlib|openssl|libssl|libcrypto|vulkan|SDL|glfw|d3d|imgui)", RegexOptions.IgnoreCase)));
            }
            else
            {
                var start = new DirectoryInfo(folder.SolutionDirectory);
                foreach (var root in new[] { start, start.Parent }.OfType<DirectoryInfo>())
                {
                    foreach (var name in names)
                    {
                        found.AddRange(Directory.EnumerateFiles(root.FullName, name, options));
                    }

                    if (found.Count > 0)
                    {
                        break;
                    }
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
        }

        return found
            .Where(f => !f.Contains("\\.git\\", StringComparison.OrdinalIgnoreCase) && !f.Contains("\\.vs\\", StringComparison.OrdinalIgnoreCase))
            .Where(f => !folder.OutputDirectories.Any(o => f.StartsWith(o, StringComparison.OrdinalIgnoreCase)))
            .GroupBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderBy(f => new FileInfo(f).Length).First())
            .ToList();
    }

    /// <summary>プロジェクトのフォルダの直下のフォルダ（resources\obj\a.obj → resources）。プロジェクトの外・直下のファイルなら null。</summary>
    private string? TopFolder(string path)
    {
        var root = folder.Directory.TrimEnd('\\') + "\\";
        if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var rest = path[root.Length..];
        var separator = rest.IndexOf('\\');
        if (separator < 0)
        {
            return Directory.Exists(path) ? path.TrimEnd('\\') : null;
        }

        return root + rest[..separator];
    }

    // ---- 重すぎる素材 ----

    private const long LargeWave = 8L * 1024 * 1024;
    private const int LargeImage = 4096;

    private void CheckHeavyAssets()
    {
        var roots = AssetRoots();
        var images = new List<(string Path, string Note)>();
        var waves = new List<(string Path, string Note)>();
        foreach (var file in files.Concat(referenced.Keys).Distinct(StringComparer.OrdinalIgnoreCase)
                     .Where(f => referenced.ContainsKey(f) || roots.Any(r => f.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase))))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var extension = Path.GetExtension(file).ToLowerInvariant();
            try
            {
                if (extension == ".wav" && new FileInfo(file).Length > LargeWave && WaveInfo(file) is { } wave)
                {
                    waves.Add((file, wave));
                }
                else if (extension is ".png" or ".jpg" or ".jpeg" or ".dds" or ".bmp" or ".tga" && ImageSize(file) is { } size
                         && Math.Max(size.Width, size.Height) > LargeImage)
                {
                    var megabytes = (double)size.Width * size.Height * 4 * 4 / 3 / 1024 / 1024;
                    images.Add((file, $"{size.Width}×{size.Height}（GPU で約 {megabytes:F0} MB）"));
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }

        if (images.Count > 0)
        {
            findings.Add(new SmellFinding
            {
                Level = SmellLevel.Info,
                Category = SmellCategories.Junk,
                Title = $"大きすぎる画像: {Path.GetFileName(images[0].Path)}" + (images.Count > 1 ? $" など {images.Count} 個" : "") + $"（{images[0].Note}）",
                Reason = $"一辺が {LargeImage} を超える画像は、読み込みに時間がかかり、GPU のメモリを大きく使う（RGBA 8bit・ミップマップ込みで、8192×8192 なら約 340 MB）。"
                    + "画面に出る大きさに対して大きすぎないか確かめる。縮めるか、BC7 などの圧縮した .dds にすると軽くなる。",
                Path = images[0].Path,
                Key = "junk|large-image|" + folder.Directory,
                Evidence = images.Take(MaxEvidence).Select(i => new SmellEvidence { Kind = "画像", Text = $"{folder.Relative(i.Path)}  {i.Note}", Path = i.Path }).ToList(),
            });
        }

        if (waves.Count > 0)
        {
            findings.Add(new SmellFinding
            {
                Level = SmellLevel.Info,
                Category = SmellCategories.Junk,
                Title = $"大きい WAV: {Path.GetFileName(waves[0].Path)}" + (waves.Count > 1 ? $" など {waves.Count} 個" : "") + $"（{waves[0].Note}）",
                Reason = "WAV は圧縮していないので、44.1kHz・ステレオ・16bit で 1 分あたり約 10 MB になる。読み込みが遅く、メモリも提出物も重くなる。"
                    + "効果音なら長さを詰める・モノラルにする、BGM なら 22kHz にするか、読み込みの関数が対応していれば .mp3・.ogg にする。",
                Path = waves[0].Path,
                Key = "junk|large-wave|" + folder.Directory,
                Evidence = waves.Take(MaxEvidence).Select(w => new SmellEvidence { Kind = "WAV", Text = $"{folder.Relative(w.Path)}  {w.Note}", Path = w.Path }).ToList(),
            });
        }
    }

    /// <summary>WAV の長さ・形式（"3 分 20 秒・44100Hz・ステレオ・16bit・40.3 MB"）。読めなければ null。</summary>
    private static string? WaveInfo(string path)
    {
        using var stream = File.OpenRead(path);
        using var reader = new BinaryReader(stream);
        if (stream.Length < 44 || new string(reader.ReadChars(4)) != "RIFF")
        {
            return null;
        }

        reader.ReadInt32();
        if (new string(reader.ReadChars(4)) != "WAVE")
        {
            return null;
        }

        int channels = 0, rate = 0, byteRate = 0, bits = 0;
        long data = 0;
        while (stream.Position + 8 <= stream.Length)
        {
            var id = new string(reader.ReadChars(4));
            var size = reader.ReadUInt32();
            if (id == "fmt ")
            {
                reader.ReadInt16();
                channels = reader.ReadInt16();
                rate = reader.ReadInt32();
                byteRate = reader.ReadInt32();
                reader.ReadInt16();
                bits = reader.ReadInt16();
                stream.Position += size - 16;
            }
            else if (id == "data")
            {
                data = size;
                break;
            }
            else
            {
                stream.Position += size + (size & 1);
            }
        }

        if (byteRate <= 0)
        {
            return null;
        }

        var seconds = (int)(data / byteRate);
        var channelText = channels switch { 1 => "モノラル", 2 => "ステレオ", _ => $"{channels}ch" };
        return $"{seconds / 60} 分 {seconds % 60} 秒・{rate}Hz・{channelText}・{bits}bit・{FormatSize(stream.Length)}";
    }

    /// <summary>画像の幅と高さ（ファイルの頭だけ読む）。</summary>
    private static (int Width, int Height)? ImageSize(string path)
    {
        var head = new byte[64 * 1024];
        int length;
        using (var stream = File.OpenRead(path))
        {
            length = stream.Read(head, 0, head.Length);
        }

        int Be16(int i) => head[i] << 8 | head[i + 1];
        int Be32(int i) => head[i] << 24 | head[i + 1] << 16 | head[i + 2] << 8 | head[i + 3];
        int Le16(int i) => head[i] | head[i + 1] << 8;
        int Le32(int i) => head[i] | head[i + 1] << 8 | head[i + 2] << 16 | head[i + 3] << 24;

        if (length > 24 && head[0] == 0x89 && head[1] == (byte)'P')
        {
            return (Be32(16), Be32(20));
        }

        if (length > 20 && head[0] == (byte)'D' && head[1] == (byte)'D' && head[2] == (byte)'S')
        {
            return (Le32(16), Le32(12));
        }

        if (length > 26 && head[0] == (byte)'B' && head[1] == (byte)'M')
        {
            return (Le32(18), Math.Abs(Le32(22)));
        }

        if (length > 4 && head[0] == 0xFF && head[1] == 0xD8)
        {
            // JPEG: SOF0〜SOF15（C4・C8・CC を除く）の中に高さと幅がある。
            var i = 2;
            while (i + 9 < length)
            {
                if (head[i] != 0xFF)
                {
                    i++;
                    continue;
                }

                var marker = head[i + 1];
                if (marker is >= 0xC0 and <= 0xCF && marker is not (0xC4 or 0xC8 or 0xCC))
                {
                    return (Be16(i + 7), Be16(i + 5));
                }

                i += 2 + Be16(i + 2);
            }

            return null;
        }

        if (path.EndsWith(".tga", StringComparison.OrdinalIgnoreCase) && length > 18)
        {
            return (Le16(12), Le16(14));
        }

        return null;
    }

    // ---- 提出: clone した直後の状態で動くか ----

    private void CheckSubmission()
    {
        CheckProjectAbsolutePaths();
        CheckProjectItems();
        if (folder.Git is not { } git)
        {
            return;
        }

        CheckUntrackedReferences(git);
        CheckWorkingDirectory(git);
        CheckSolutionTracked(git);
        CheckUncommitted(git);
    }

    private void CheckProjectAbsolutePaths()
    {
        string[] lines;
        try
        {
            lines = File.ReadAllLines(folder.ProjectFile);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return;
        }

        var evidence = new List<SmellEvidence>();
        for (var i = 0; i < lines.Length; i++)
        {
            foreach (Match match in AbsoluteInProject.Matches(lines[i]))
            {
                evidence.Add(new SmellEvidence
                {
                    Kind = "絶対パス",
                    Text = StatementText(lines[i].Trim()),
                    Location = new SourceLocation { FilePath = folder.ProjectFile, Line = i + 1, Column = match.Index + 1 },
                });
            }
        }

        if (evidence.Count == 0)
        {
            return;
        }

        findings.Add(new SmellFinding
        {
            Level = SmellLevel.Problem,
            Category = SmellCategories.Submit,
            Title = $".vcxproj に絶対パスがある（{evidence.Count} か所）: {Path.GetFileName(folder.ProjectFile)}",
            Reason = "インクルードディレクトリ・ライブラリのフォルダなどを C:\\… で書くと、自分の PC でしかビルドできない。"
                + "別の PC（提出先・チームの人）ではフォルダの場所が違うので、ヘッダやライブラリが見つからずビルドが通らない。"
                + "プロジェクトのプロパティで $(ProjectDir)・$(SolutionDir) からの書き方に直す。",
            Location = evidence[0].Location,
            Key = "submit|absolute|" + folder.ProjectFile,
            Evidence = evidence.Take(MaxEvidence).ToList(),
        });
    }

    private void CheckProjectItems()
    {
        var items = ProjectItems();
        var missing = items.Where(i => !File.Exists(i.Path) && !Directory.Exists(i.Path)).ToList();
        if (missing.Count > 0)
        {
            findings.Add(new SmellFinding
            {
                Level = missing.Any(i => i.Kind is "ClCompile" or "FxCompile") ? SmellLevel.Problem : SmellLevel.Warning,
                Category = SmellCategories.Submit,
                Title = $".vcxproj に入っているのにファイルが無い: {Path.GetFileName(missing[0].Path)}" + (missing.Count > 1 ? $" など {missing.Count} 個" : ""),
                Reason = "ファイルを消した・名前を変えた・移したのに、プロジェクトから外していない。.cpp・シェーダーならビルドが通らない。"
                    + "ソリューションエクスプローラーで黄色の印が付いた項目を「プロジェクトから除外」するか、ファイルを戻す。",
                Location = new SourceLocation { FilePath = folder.ProjectFile, Line = missing[0].Line, Column = 1 },
                Key = "submit|missing-item|" + folder.ProjectFile,
                Evidence = missing.Take(MaxEvidence).Select(i => new SmellEvidence
                {
                    Kind = i.Kind,
                    Text = folder.Relative(i.Path),
                    Location = new SourceLocation { FilePath = folder.ProjectFile, Line = i.Line, Column = 1 },
                }).ToList(),
            });
        }

        if (folder.Git is not { } git)
        {
            return;
        }

        var untracked = items.Where(i => File.Exists(i.Path) && !git.IsTracked(i.Path)).ToList();
        if (untracked.Count == 0)
        {
            return;
        }

        var ignored = untracked.Where(i => IsIgnored(i.Path)).ToList();
        var notAdded = untracked.Except(ignored).ToList();
        foreach (var (list, ignoredGroup) in new[] { (notAdded, false), (ignored, true) })
        {
            if (list.Count == 0)
            {
                continue;
            }

            var building = list.Any(i => i.Kind is "ClCompile" or "ClInclude" or "FxCompile");
            findings.Add(new SmellFinding
            {
                Level = building ? SmellLevel.Problem : SmellLevel.Warning,
                Category = SmellCategories.Submit,
                Title = (ignoredGroup ? ".vcxproj のファイルが .gitignore で除外されている: " : ".vcxproj のファイルを git add していない: ")
                    + Path.GetFileName(list[0].Path) + (list.Count > 1 ? $" など {list.Count} 個" : ""),
                Reason = "プロジェクトに入っているのに git に入っていないので、clone した PC にはこのファイルが無い。"
                    + (building ? ".cpp・.h・シェーダーなら、ビルドが通らない。" : "")
                    + (ignoredGroup ? ".gitignore の規則が広すぎないか確かめ、!（除外の取り消し）を足して git add する。" : "git add してコミットする。"),
                Location = new SourceLocation { FilePath = folder.ProjectFile, Line = list[0].Line, Column = 1 },
                Key = (ignoredGroup ? "submit|item-ignored|" : "submit|item-untracked|") + folder.ProjectFile,
                Evidence = list.Take(MaxEvidence).Select(i => new SmellEvidence { Kind = i.Kind, Text = folder.Relative(i.Path), Path = i.Path }).ToList(),
            });
        }
    }

    private void CheckUntrackedReferences(GitRepository git)
    {
        // .gitignore で除外されているものは CheckIgnoredReferences で出すので、ここでは「除外されていないのに add していない」ものだけ。
        var paths = referenced.Keys.Where(p => File.Exists(p) && !git.IsTracked(p) && !IsIgnored(p)).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
        if (paths.Count == 0)
        {
            return;
        }

        findings.Add(new SmellFinding
        {
            Level = SmellLevel.Problem,
            Category = SmellCategories.Submit,
            Title = $"読むファイルを git add していない: {Path.GetFileName(paths[0])}" + (paths.Count > 1 ? $" など {paths.Count} 個" : ""),
            Reason = "コードや .mtl が読むファイルが git に入っていない（git add し忘れ）。clone した PC にはこのファイルが無いので、読み込みに失敗する。git add してコミットする。",
            Location = referenced[paths[0]].FirstOrDefault()?.Location,
            Path = paths[0],
            Key = "submit|ref-untracked|" + folder.Directory,
            Evidence = paths.Take(MaxEvidence).Select(p => new SmellEvidence
            {
                Kind = "add していない",
                Text = folder.Relative(p) + (referenced[p].FirstOrDefault() is { Location: { } at } ? $"  ← {Path.GetFileName(at.FilePath)}:{at.Line}" : ""),
                Location = referenced[p].FirstOrDefault()?.Location,
                Path = p,
            }).ToList(),
        });
    }

    private void CheckWorkingDirectory(GitRepository git)
    {
        if (string.Equals(folder.WorkingDirectory.TrimEnd('\\'), folder.Directory.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // 作業フォルダを .vcxproj（git に入る）に書いていれば、clone した PC でも同じ。.vcxproj.user（ふつう git に入れない）にだけ書いてあると、clone した PC では既定の $(ProjectDir) になる。
        string projectText;
        try
        {
            projectText = File.ReadAllText(folder.ProjectFile);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return;
        }

        var user = folder.ProjectFile + ".user";
        if (projectText.Contains("LocalDebuggerWorkingDirectory", StringComparison.Ordinal) || File.Exists(user) && git.IsTracked(user))
        {
            return;
        }

        // 作業フォルダからでしか見つからない読み込み。
        var onlyThere = new List<PathLiteral>();
        foreach (var literal in literals.Where(l => l.Location is { } at && folder.Contains(at.FilePath) && !AbsolutePath.IsMatch(l.Value)))
        {
            var relative = literal.Value.Replace('/', '\\').TrimStart('\\');
            try
            {
                var fromWorking = Path.GetFullPath(Path.Combine(folder.WorkingDirectory, relative));
                var fromProject = Path.GetFullPath(Path.Combine(folder.Directory, relative));
                if ((File.Exists(fromWorking) || Directory.Exists(fromWorking)) && !File.Exists(fromProject) && !Directory.Exists(fromProject))
                {
                    onlyThere.Add(literal);
                }
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
            {
            }
        }

        if (onlyThere.Count == 0)
        {
            return;
        }

        findings.Add(new SmellFinding
        {
            Level = SmellLevel.Problem,
            Category = SmellCategories.Submit,
            Title = $"作業フォルダを .vcxproj.user にだけ設定していて、そこからでないと読めないファイルがある（{onlyThere.Count} 個）",
            Reason = $"作業フォルダ（デバッグ > 作業ディレクトリ）が {folder.Relative(folder.WorkingDirectory)} になっているが、この設定は .vcxproj.user にあり、ふつう git に入らない。"
                + "clone した PC では作業フォルダがプロジェクトのフォルダに戻るので、ここに挙げた読み込みが失敗する。"
                + "素材をプロジェクトのフォルダからの相対パスにそろえるか、作業ディレクトリの設定を .vcxproj 側（すべての構成）に書く。",
            Location = onlyThere[0].Location,
            Key = "submit|working-directory|" + folder.ProjectFile,
            Evidence = onlyThere.Take(MaxEvidence).Select(l => new SmellEvidence { Kind = "読む", Text = LiteralText(l), Location = l.Location }).ToList(),
        });
    }

    private void CheckSolutionTracked(GitRepository git)
    {
        IEnumerable<string> solutions;
        try
        {
            solutions = Directory.EnumerateFiles(folder.SolutionDirectory, "*.sln").Concat(Directory.EnumerateFiles(folder.SolutionDirectory, "*.slnx")).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return;
        }

        var missing = new[] { folder.ProjectFile, folder.ProjectFile + ".filters" }.Concat(solutions)
            .Where(File.Exists)
            .Where(p => !git.IsTracked(p))
            .ToList();
        if (missing.Count == 0)
        {
            return;
        }

        findings.Add(new SmellFinding
        {
            Level = missing.Any(p => !p.EndsWith(".filters", StringComparison.OrdinalIgnoreCase)) ? SmellLevel.Problem : SmellLevel.Info,
            Category = SmellCategories.Submit,
            Title = $"ソリューション・プロジェクトのファイルを git add していない: {string.Join("・", missing.Select(Path.GetFileName))}",
            Reason = "clone した PC で .sln・.vcxproj が無いと、Visual Studio で開けない（.filters が無いと、ソリューションエクスプローラーのフォルダ分けが消える）。git add してコミットする。",
            Path = missing[0],
            Key = "submit|solution|" + string.Join("|", missing),
            Evidence = missing.Select(p => new SmellEvidence { Kind = "add していない", Text = Path.GetFileName(p), Path = p }).ToList(),
        });
    }

    private void CheckUncommitted(GitRepository git)
    {
        var scope = folder.SolutionDirectory;
        var changes = git.Changes(scope)
            .Where(c => !c.Path.Contains("\\.vs\\", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (changes.Count > 0)
        {
            var added = changes.Count(c => c.Status == "??");
            findings.Add(new SmellFinding
            {
                Level = SmellLevel.Info,
                Category = SmellCategories.Submit,
                Title = $"コミットしていない変更: {changes.Count} ファイル" + (added > 0 ? $"（うち git に入っていない新しいファイル {added}）" : ""),
                Reason = "git で提出する（push・clone）なら、コミットしていない変更は相手に届かない。提出前にコミットして push する。",
                Path = scope,
                Key = "submit|uncommitted|" + git.Root,
                Evidence = changes.Take(MaxEvidence).Select(c => new SmellEvidence
                {
                    Kind = c.Status switch { "??" => "新しい", "M" or "MM" or "AM" => "変更", "D" => "削除", "A" => "add 済み", _ => c.Status },
                    Text = Path.GetRelativePath(git.Root, c.Path),
                    Path = c.Path,
                }).ToList(),
            });
        }

        if (git.UnpushedCount() is { } unpushed && unpushed != 0)
        {
            findings.Add(new SmellFinding
            {
                Level = SmellLevel.Info,
                Category = SmellCategories.Submit,
                Title = unpushed < 0 ? "今のブランチを push したことがない（上流のブランチが無い）" : $"push していないコミット: {unpushed} 個",
                Reason = "リモート（GitHub など）で提出・共有するなら、push するまで相手には見えない。",
                Path = git.Root,
                Key = "submit|unpushed|" + git.Root,
            });
        }
    }

    private static string StatementText(string line) => line.Length > 160 ? line[..159] + "…" : line;
}
