using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Mitori.Analyzer.Diagrams;
using Mitori.Analyzer.Indexing;
using Mitori.Protocol;
using Mitori.Protocol.Gpu;
using static Mitori.Localization.Text;

namespace Mitori.Analyzer.Gpu;

/// <summary>
/// ソリューションの下のシェーダーを全部読み、cbuffer・StructuredBuffer ごとに対応する C++ の構造体を探して、並びを比べる。
/// </summary>
/// <remarks>
/// 対応する構造体は、名前の似ている度合いで選ぶ（メンバ名がいちばん効く。型の名前は少し効く。並びが合っているかは最後の決め手）。
/// 並びが合っているかで選ぶと、ずれている組を見つけられないため。
/// 選び間違えていたら、画面で別の候補を選び直せる（request.CppKey）。
/// </remarks>
internal static class GpuLayoutComparer
{
    private const int MaxShaderFiles = 4000;
    private const long MaxShaderBytes = 2 * 1024 * 1024;

    // ビルドの出力やツールのフォルダ（コピーされたシェーダーが重なって出ないように）。
    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".vs", ".git", ".svn", "x64", "x86", "Win32", "ARM64", "bin", "obj", "Debug", "Release", "Generated", "packages", "node_modules", "out",
    };

    public static GpuLayoutResult Run(ProjectIndex project, GpuLayoutRequest request, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        if (project.SolutionPath is not { } solution || Path.GetDirectoryName(solution) is not { } root || !Directory.Exists(root))
        {
            return new GpuLayoutResult { Message = L("ソリューションを開くと調べられます（プロジェクトの索引の対象からシェーダーの場所を決めます）。") };
        }

        // ---- シェーダーを読む ----
        var files = new List<HlslFile>();
        foreach (var path in EnumerateShaders(root))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (new FileInfo(path).Length <= MaxShaderBytes)
                {
                    files.Add(HlslReader.Read(path, File.ReadAllText(path)));
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        var structs = files.SelectMany(f => f.Structs).GroupBy(s => s.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var constants = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            foreach (var (name, value) in file.Constants)
            {
                constants.TryAdd(name, value);
            }
        }

        var byPath = files.ToDictionary(f => f.FilePath, StringComparer.OrdinalIgnoreCase);
        HlslStruct? FindStruct(string name, string usedIn)
        {
            if (!structs.TryGetValue(name, out var list))
            {
                return null;
            }

            if (list.Count == 1)
            {
                return list[0];
            }

            // 同じ名前の構造体がいくつもあれば、同じファイル → #include したファイル → 最初のもの。
            var same = list.FirstOrDefault(s => string.Equals(s.FilePath, usedIn, StringComparison.OrdinalIgnoreCase));
            if (same is not null)
            {
                return same;
            }

            if (byPath.TryGetValue(usedIn, out var file))
            {
                var included = list.FirstOrDefault(s => file.Includes.Any(include => s.FilePath.EndsWith(include.Replace('/', '\\'), StringComparison.OrdinalIgnoreCase)));
                if (included is not null)
                {
                    return included;
                }
            }

            return list[0];
        }

        // ---- C++ の候補 ----
        var candidates = project.Classes
            .Where(c => c.GpuRuns is { Count: > 0 } && c.Size is > 0 && c.Kind != ClassKind.Template)
            .Select(c => new Candidate(c))
            .ToList();
        var candidatesByKey = candidates.ToDictionary(c => c.Model.Key, StringComparer.Ordinal);

        // ---- バッファごとに比べる ----
        var results = new List<GpuBufferInfo>();
        var seen = new Dictionary<string, GpuBufferInfo>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            foreach (var buffer in file.Buffers)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var id = $"{buffer.FilePath}|{buffer.Name}";
                if (request.BufferId is { } only && only != id)
                {
                    continue;
                }

                var info = Inspect(buffer, id, FindStruct, constants, candidates, candidatesByKey, request.BufferId is not null ? request.CppKey : null);
                if (info is null)
                {
                    continue;
                }

                // コピーしたシェーダー（同じ中身）は 1 つにまとめる。
                var signature = info.Kind + "|" + info.TypeName + "|" + string.Join(";", info.Rows.Select(r => $"{r.Offset}:{r.Hlsl}"));
                if (request.BufferId is null && seen.TryGetValue(signature, out var first))
                {
                    first.DuplicateCount++;
                    continue;
                }

                seen[signature] = info;
                results.Add(info);
            }
        }

        var order = new Dictionary<GpuMatchState, int>
        {
            [GpuMatchState.Mismatch] = 0,
            [GpuMatchState.Unreadable] = 1,
            [GpuMatchState.Note] = 2,
            [GpuMatchState.Match] = 3,
            [GpuMatchState.NoCandidate] = 4,
        };

        var status = project.GetStatus();
        return new GpuLayoutResult
        {
            Succeeded = true,
            ShaderFileCount = files.Count,
            CppCandidateCount = candidates.Count,
            Buffers = results
                .OrderBy(b => order[b.State])
                .ThenBy(b => b.Location?.FilePath, StringComparer.OrdinalIgnoreCase)
                .ThenBy(b => b.Location?.Line)
                .ToList(),
            Scope = F($"シェーダー: {root} の下の .hlsl / .hlsli {files.Count} 個　C++: 索引の、数値だけでできた構造体 {candidates.Count} 個{((status.IndexedFiles < status.TotalFiles ? F($"（索引 {status.IndexedFiles} / {status.TotalFiles} ファイル。作り終えると候補が増えます）") : ""))}"),
            ElapsedMilliseconds = stopwatch.Elapsed.TotalMilliseconds,
        };
    }

    internal static IEnumerable<string> EnumerateShaders(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        var count = 0;
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            string[] entries;
            string[] children;
            try
            {
                entries = Directory.GetFiles(directory);
                children = Directory.GetDirectories(directory);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var file in entries)
            {
                if (file.EndsWith(".hlsl", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".hlsli", StringComparison.OrdinalIgnoreCase))
                {
                    if (++count > MaxShaderFiles)
                    {
                        yield break;
                    }

                    yield return file;
                }
            }

            foreach (var child in children)
            {
                if (!SkippedDirectories.Contains(Path.GetFileName(child)))
                {
                    pending.Push(child);
                }
            }
        }
    }

    // ---- 1 つのバッファ ----

    private sealed class Candidate
    {
        public Candidate(ClassModel model)
        {
            Model = model;
            Runs = model.GpuRuns!;
            Names = Runs.Select(r => Normalize(r.TopName)).Where(n => n.Length > 0).Distinct().ToList();
            Words = Words(model.QualifiedName);
        }

        public ClassModel Model { get; }
        public List<GpuRun> Runs { get; }
        public List<string> Names { get; }
        public HashSet<string> Words { get; }

        private Dictionary<long, GpuLeaf>? leaves;
        private Dictionary<string, long>? labelStarts;
        private Dictionary<string, long>? pathStarts;

        public Dictionary<long, GpuLeaf> Leaves => leaves ??= BuildLeaves(Runs);

        /// <summary>メンバ（配列は要素ごと）の呼び名 → 始まりの位置。</summary>
        public Dictionary<string, long> LabelStarts => labelStarts ??= BuildLabelStarts(Runs);

        /// <summary>メンバの名前（数値の配列は配列ごと。"padding[0]" ではなく "padding"）→ 始まりの位置。</summary>
        public Dictionary<string, long> PathStarts => pathStarts ??= BuildPathStarts(Runs);
    }

    private static Dictionary<long, GpuLeaf> BuildLeaves(IEnumerable<GpuRun> runs)
    {
        var map = new Dictionary<long, GpuLeaf>();
        foreach (var run in runs)
        {
            foreach (var leaf in run.Leaves())
            {
                map.TryAdd(leaf.Offset, leaf);
            }
        }

        return map;
    }

    private static Dictionary<string, long> BuildLabelStarts(IEnumerable<GpuRun> runs)
    {
        var map = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var run in runs)
        {
            foreach (var leaf in run.Leaves())
            {
                map.TryAdd(leaf.Label, leaf.Offset);
            }
        }

        return map;
    }

    private static Dictionary<string, long> BuildPathStarts(IEnumerable<GpuRun> runs)
    {
        var map = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var run in runs.Where(r => r.Count > 0))
        {
            map[run.Path] = map.TryGetValue(run.Path, out var start) ? Math.Min(start, run.Offset) : run.Offset;
        }

        return map;
    }

    private static GpuBufferInfo? Inspect(
        HlslBuffer buffer, string id, Func<string, string, HlslStruct?> findStruct, IReadOnlyDictionary<string, long> constants,
        List<Candidate> candidates, Dictionary<string, Candidate> candidatesByKey, string? forcedKey)
    {
        var info = new GpuBufferInfo
        {
            Id = id,
            Kind = buffer.Kind,
            TypeName = buffer.TypeName,
            Location = new SourceLocation { FilePath = buffer.FilePath, Line = buffer.Line, Column = 1 },
            Title = buffer.Members is not null
                ? $"{buffer.Kind} {buffer.Name}" + (buffer.Register is { } r ? $" : {r}" : "")
                : $"{buffer.Kind}<{buffer.TypeName}> {buffer.Name}" + (buffer.Register is { } r2 ? $" : {r2}" : ""),
        };

        IReadOnlyList<HlslMember> members;
        var rowMajor = buffer.RowMajorDefault;
        if (buffer.Members is { } direct)
        {
            members = direct;
        }
        else if (findStruct(buffer.TypeName, buffer.FilePath) is { } structure)
        {
            members = structure.Members;
            rowMajor = structure.RowMajorDefault;
        }
        else
        {
            // StructuredBuffer<float4> のような数値だけのバッファは、比べる構造体が無いので出さない。
            return null;
        }

        var layout = HlslLayout.Compute(members, buffer.IsStructured, rowMajor, buffer.FilePath, findStruct, constants);
        info.HlslSize = layout.Size;
        if (layout.Problem is { } problem || layout.Runs.Count == 0)
        {
            info.State = GpuMatchState.Unreadable;
            info.Summary = layout.Problem ?? L("中身がありません。");
            return info;
        }

        // ---- 相手を選ぶ ----
        var hlslNames = layout.Runs.Select(r => Normalize(r.TopName)).Where(n => n.Length > 0).Distinct().ToList();
        var hlslWords = Words(buffer.TypeName);
        var hlslLeaves = layout.Runs.SelectMany(r => r.Leaves()).ToList();

        var scored = candidates
            .Select(c => (Candidate: c, Score: Score(hlslNames, hlslWords, hlslLeaves, layout.Size, c, out var reason), Reason: reason))
            .Where(x => x.Score >= 0.2)
            .OrderByDescending(x => x.Score)
            .Take(8)
            .ToList();

        info.Candidates = scored.Select(x => new GpuCandidate
        {
            Key = x.Candidate.Model.Key,
            Name = x.Candidate.Model.QualifiedName,
            Size = x.Candidate.Model.Size ?? 0,
            Score = Math.Round(x.Score, 2),
        }).ToList();

        Candidate? chosen = null;
        if (forcedKey is not null && candidatesByKey.TryGetValue(forcedKey, out var forced))
        {
            chosen = forced;
            info.MatchReason = L("選んだ構造体");
            if (info.Candidates.All(c => c.Key != forcedKey))
            {
                info.Candidates.Insert(0, new GpuCandidate { Key = forced.Model.Key, Name = forced.Model.QualifiedName, Size = forced.Model.Size ?? 0 });
            }
        }
        else if (scored.Count > 0 && scored[0].Score >= 0.45)
        {
            chosen = scored[0].Candidate;
            info.MatchReason = scored[0].Reason;
        }

        if (chosen is null)
        {
            info.State = GpuMatchState.NoCandidate;
            info.Summary = scored.Count > 0
                ? F($"名前の合う C++ の構造体が見つかりません（いちばん近い候補: {scored[0].Candidate.Model.QualifiedName}）。")
                : L("名前の合う C++ の構造体が見つかりません（float の配列などに詰めて送っているなら、比べる相手がありません）。");
            info.Rows = HlslOnlyRows(layout, buffer);
            return info;
        }

        info.CppKey = chosen.Model.Key;
        info.CppName = chosen.Model.QualifiedName;
        info.CppLocation = chosen.Model.Location;
        info.CppSize = chosen.Model.Size;
        Compare(info, layout, buffer, chosen);
        return info;
    }

    /// <summary>0〜1。メンバ名の一致が 6 割、型の名前が 2.5 割、同じ位置に同じ型があるかが 1.5 割。</summary>
    private static double Score(List<string> hlslNames, HashSet<string> hlslWords, List<GpuLeaf> hlslLeaves, long hlslSize, Candidate candidate, out string reason)
    {
        var matched = hlslNames.Count(h => candidate.Names.Any(c => SameName(h, c)));
        var names = hlslNames.Count == 0 ? 0 : (double)matched / hlslNames.Count;

        // C++ 側にだけある名前が多いもの（大きなクラスにたまたま同じ名前があるだけ）は下げる。
        var extra = candidate.Names.Count(c => !c.StartsWith("pad", StringComparison.Ordinal) && !hlslNames.Any(h => SameName(h, c)));
        if (candidate.Names.Count > 0)
        {
            names *= 1.0 - 0.5 * extra / candidate.Names.Count;
        }

        var words = hlslWords.Count == 0 ? 0 : (double)hlslWords.Count(w => candidate.Words.Contains(w)) / hlslWords.Count;

        var leaves = candidate.Leaves;
        var same = hlslLeaves.Count(l => leaves.TryGetValue(l.Offset, out var c) && c.Size == l.Size && Compatible(l.Kind, c.Kind));
        var layout = hlslLeaves.Count == 0 ? 0 : (double)same / hlslLeaves.Count;
        if (candidate.Model.Size is { } size && size == HlslLayout.AlignUp(hlslSize, 16))
        {
            layout = Math.Min(1, layout + 0.1);
        }

        reason = F($"メンバ名 {matched}/{hlslNames.Count} が一致{((words > 0 ? L("・型の名前が似ている") : ""))}");
        return 0.6 * names + 0.25 * words + 0.15 * layout;
    }

    private static void Compare(GpuBufferInfo info, HlslLayout layout, HlslBuffer buffer, Candidate cpp)
    {
        var cppLeaves = cpp.Leaves;
        var cppSize = cpp.Model.Size ?? 0;
        var rows = new List<(long Order, GpuLayoutRow Row)>();
        var covered = new List<(long Start, long End)>();
        GpuLayoutRow? firstProblem = null;
        long previousEnd = 0;

        foreach (var group in layout.Runs.GroupBy(r => r.Path))
        {
            var runs = group.ToList();
            var leaves = runs.SelectMany(r => r.Leaves()).ToList();
            var start = leaves.Min(l => l.Offset);
            var end = leaves.Max(l => l.Offset + l.Size);
            covered.AddRange(leaves.Select(l => (l.Offset, l.Offset + (long)l.Size)));

            var row = new GpuLayoutRow
            {
                Offset = start,
                Size = end - start,
                Register = buffer.IsStructured ? "" : Register(start),
                Hlsl = runs[0].IsArray ? $"{runs[0].TypeText} {group.Key}[{runs[0].Count}]" : $"{runs[0].TypeText} {group.Key}",
                HlslLocation = layout.Lines.TryGetValue(StripIndexes(group.Key), out var line) || layout.Lines.TryGetValue(group.Key, out line)
                    ? new SourceLocation { FilePath = buffer.FilePath, Line = line, Column = 1 }
                    : null,
            };

            // 同じ範囲にある C++ のメンバ。数値の配列は要素ごとでなく 1 つ（"float[3] padding"）。
            var overlapping = cpp.Runs
                .SelectMany(r => r.Leaves())
                .Where(c => c.Offset < end && c.Offset + c.Size > start)
                .Select(c => $"{c.Run.TypeText} {c.Run.Path}")
                .Distinct()
                .ToList();
            row.Cpp = CollapseLabels(overlapping);

            // C++ のメンバの途中から始まっている（float3 の後の float3 で、C++ だけ詰めている など）なら、数値の位置が合っていてもずれ。
            // ただし、C++ で 1 つにまとめた小さな構造体（ambient）の中のメンバ（HLSL の ambient.intensity）は、途中にあって当たり前。
            var startsInside = cppLeaves.TryGetValue(start, out var head)
                && cpp.LabelStarts[head.Label] != start
                && !group.Key.StartsWith(head.Run.Path + ".", StringComparison.Ordinal);
            var missing = leaves.Where(l => !cppLeaves.ContainsKey(l.Offset)).ToList();
            var wrong = leaves.Where(l => cppLeaves.TryGetValue(l.Offset, out var c) && (c.Size != l.Size || !Compatible(l.Kind, c.Kind))).ToList();
            var byName = FindByName(cpp, group.Key);

            if (byName is { } moved && moved.Offset != start)
            {
                row.State = GpuRowState.Shifted;
                row.CppOffset = moved.Offset;
                var difference = moved.Offset - start;
                row.Note = F($"C++ では {moved.Offset} バイト目（HLSL は {start} バイト目、{(difference > 0 ? "+" : "")}{difference}）。");
            }
            else if (startsInside)
            {
                row.State = GpuRowState.Missing;
                row.Note = F($"C++ ではこの位置が {head.Label} の途中。");
            }
            else if (missing.Count == 0 && wrong.Count == 0)
            {
                row.State = GpuRowState.Match;
                var signs = leaves.Any(l => cppLeaves[l.Offset].Kind != l.Kind && (l.Kind, cppLeaves[l.Offset].Kind) is ('i', 'u') or ('u', 'i'));
                if (signs)
                {
                    row.State = GpuRowState.Note;
                    row.Note = L("符号あり・なしが違う（値が負にならないなら問題ない）。");
                }

                if (runs[0].TypeText.StartsWith("column_major", StringComparison.Ordinal))
                {
                    row.State = GpuRowState.Note;
                    row.Note = L("HLSL は列ごと（column_major）に読む。C++ の m[行][列] をそのまま送ると、HLSL では行と列が入れ替わる（転置して送るか、mul の順番で合わせていれば問題ない）。");
                }
            }
            else if (missing.Count == 0)
            {
                row.State = GpuRowState.TypeMismatch;
                var h = wrong[0];
                var c = cppLeaves[h.Offset];
                row.Note = h.Kind == 'b' && c.Kind == 'b' && c.Size == 1
                    ? L("HLSL の bool は 4 バイト、C++ の bool は 1 バイト。C++ 側を int32_t か uint32_t にする。")
                    : F($"型が違う: HLSL は {GpuRun.KindText(h.Kind, h.Size)}、C++ は {GpuRun.KindText(c.Kind, c.Size)}（{c.Label}）。");
            }
            else if (start >= cppSize)
            {
                row.State = GpuRowState.Missing;
                row.Note = F($"C++ の構造体はここまで届いていない（sizeof = {cppSize}）。");
            }
            else
            {
                row.State = GpuRowState.Missing;
                var inside = cpp.Runs.SelectMany(r => r.Leaves()).FirstOrDefault(c => c.Offset < start && c.Offset + c.Size > start);
                row.Note = inside.Run is not null
                    ? F($"C++ ではこの位置が {inside.Label} の途中。")
                    : L("C++ のこの位置にメンバが無い。");
            }

            if (row.State is GpuRowState.Shifted or GpuRowState.TypeMismatch or GpuRowState.Missing)
            {
                info.ProblemCount++;
                if (firstProblem is null)
                {
                    firstProblem = row;
                    row.Note += Cause(row, start, previousEnd, buffer, group.Key);
                }
            }

            previousEnd = end;
            rows.Add((start, row));
        }

        // HLSL のすき間に入っている C++ のメンバ（詰め物か、シェーダーからは読まれないメンバ）。
        foreach (var group in cpp.Runs.GroupBy(r => r.Path))
        {
            var leaves = group.SelectMany(r => r.Leaves()).ToList();
            if (leaves.Any(c => covered.Any(h => c.Offset < h.End && c.Offset + c.Size > h.Start)))
            {
                continue;
            }

            var start = leaves.Min(l => l.Offset);
            var end = leaves.Max(l => l.Offset + l.Size);
            var isPadding = Regex.IsMatch(group.Key, "pad|dummy|reserved|unused|_+$", RegexOptions.IgnoreCase);
            rows.Add((start, new GpuLayoutRow
            {
                State = isPadding ? GpuRowState.Padding : GpuRowState.Unused,
                Offset = start,
                Size = end - start,
                Register = buffer.IsStructured ? "" : Register(start),
                Hlsl = L("（すき間）"),
                Cpp = $"{group.First().TypeText} {group.Key}",
                Note = isPadding
                    ? L("詰め物（HLSL のすき間を埋めている）。")
                    : L("HLSL のすき間に入っている。シェーダーからは読まれない（HLSL に書き忘れていないか）。"),
            }));
        }

        // 大きさ。
        var sizeRow = new GpuLayoutRow
        {
            State = GpuRowState.Size,
            Offset = Math.Max(layout.Size, cppSize),
            Hlsl = buffer.IsStructured ? F($"1 要素 {layout.Size} バイト") : F($"{layout.Size} バイト（16 バイト単位で {HlslLayout.AlignUp(layout.Size, 16)}）"),
            Cpp = $"sizeof = {cppSize}",
        };
        if (buffer.IsStructured && cppSize != layout.Size)
        {
            sizeRow.IsSizeProblem = true;
            sizeRow.Note = L("StructuredBuffer の 1 要素の大きさが違う。StructureByteStride = sizeof(C++) にしていると、2 つ目以降の要素がずれる。");
            info.ProblemCount++;
            firstProblem ??= sizeRow;
        }
        else if (!buffer.IsStructured && cppSize < layout.Size)
        {
            sizeRow.IsSizeProblem = true;
            sizeRow.Note = L("C++ の方が小さい。シェーダーは C++ の構造体の後ろのメモリを読む（バッファを sizeof で作っていると範囲外）。");
            info.ProblemCount++;
            firstProblem ??= sizeRow;
        }
        else
        {
            sizeRow.Note = buffer.IsStructured ? L("一致。") : L("定数バッファは 256 バイト単位で作る（(sizeof + 255) & ~255）。");
        }

        rows.Add((long.MaxValue, sizeRow));

        info.Rows = rows.OrderBy(r => r.Order).Select(r => r.Row).ToList();
        if (firstProblem is not null)
        {
            info.State = GpuMatchState.Mismatch;
            info.Summary = (firstProblem == sizeRow ? L("大きさ: ") : $"{firstProblem.Hlsl}: ") + firstProblem.Note;
        }
        else if (info.Rows.Any(r => r.State is GpuRowState.Note or GpuRowState.Unused))
        {
            info.State = GpuMatchState.Note;
            var note = info.Rows.First(r => r.State is GpuRowState.Note or GpuRowState.Unused);
            info.Summary = F($"一致（気をつけること: {((note.State == GpuRowState.Unused ? F($"{note.Cpp} はシェーダーから読まれない") : note.Note.Split('（', '(')[0]))}）");
        }
        else
        {
            info.State = GpuMatchState.Match;
            info.Summary = F($"一致（{layout.Size} バイト）");
        }
    }

    /// <summary>最初のずれの、ありそうな原因。</summary>
    private static string Cause(GpuLayoutRow row, long start, long previousEnd, HlslBuffer buffer, string path)
    {
        if (row.State != GpuRowState.Shifted || row.CppOffset is not { } cppOffset)
        {
            return "";
        }

        if (!buffer.IsStructured && Regex.IsMatch(path, @"\[[1-9]\d*\]"))
        {
            return F($" 原因: HLSL の定数バッファの配列は、1 要素ごとに 16 バイトの区切りから始まる。float・float2 の配列なら float4 の配列にするか、C++ の 1 要素を 16 バイトにする。");
        }

        if (!buffer.IsStructured && cppOffset < start && start % 16 == 0 && previousEnd < start)
        {
            return F($" 原因: HLSL は 16 バイトの区切りをまたがないよう、ここを {start} バイト目に送った（前に {start - previousEnd} バイトのすき間）。C++ 側の前に {start - cppOffset} バイトの詰め物を足すか、HLSL の並びを変える（float3 の後ろに float を置くなど）。");
        }

        return cppOffset > start
            ? F($" 原因: C++ 側が {cppOffset - start} バイト多い（前のメンバの大きさの違いか、C++ にだけある詰め物）。")
            : F($" 原因: C++ 側が {start - cppOffset} バイト少ない（HLSL にだけあるメンバか詰め物）。");
    }

    /// <summary>対応する C++ のメンバが見つからないときの行（HLSL の並びだけ見せる）。</summary>
    private static List<GpuLayoutRow> HlslOnlyRows(HlslLayout layout, HlslBuffer buffer)
    {
        var rows = new List<GpuLayoutRow>();
        foreach (var group in layout.Runs.GroupBy(r => r.Path))
        {
            var leaves = group.SelectMany(r => r.Leaves()).ToList();
            var start = leaves.Min(l => l.Offset);
            rows.Add(new GpuLayoutRow
            {
                State = GpuRowState.Note,
                Offset = start,
                Size = leaves.Max(l => l.Offset + l.Size) - start,
                Register = buffer.IsStructured ? "" : Register(start),
                Hlsl = $"{group.First().TypeText} {group.Key}",
                HlslLocation = layout.Lines.TryGetValue(StripIndexes(group.Key), out var line)
                    ? new SourceLocation { FilePath = buffer.FilePath, Line = line, Column = 1 }
                    : null,
            });
        }

        rows.Add(new GpuLayoutRow
        {
            State = GpuRowState.Size,
            Offset = layout.Size,
            Hlsl = buffer.IsStructured ? F($"1 要素 {layout.Size} バイト") : F($"{layout.Size} バイト（16 バイト単位で {HlslLayout.AlignUp(layout.Size, 16)}）"),
            Note = L("C++ 側はこの位置・大きさに合わせる。"),
        });
        return rows;
    }

    /// <summary>
    /// 同じ名前の C++ のメンバの、最初の数値。いちばん内側の名前と、[] の添字の並びが同じもの（"pointLights[1].color" と "pointLights[1].color"）。
    /// 名前が同じものが無ければ、片方がもう片方を含むもの（world と matWorld）を、1 つに決まるときだけ使う。
    /// </summary>
    /// <remarks>
    /// 名前はメンバの名前（<see cref="GpuRun.Path"/>）で比べる。数値 1 つずつの呼び名（<see cref="GpuLeaf.Label"/>）で比べると、
    /// C++ の <c>float padding[3]</c> は "padding[0]"・"padding[1]"… になり、HLSL の <c>float3 padding</c> と添字の数が合わない。
    /// すると同じ名前が見つからず、名前を含むだけの別のメンバ（cameraPadding）を選んで「ずれ」にしてしまう。
    /// <para>
    /// HLSL の "ambient.color" のように親があるときは、C++ の同じ親の中で探す。C++ の側で親そのものが 1 つのメンバに
    /// まとめてある（Vector3 + float の AmbientLightData → "ambient"）なら、名前では決めずに位置で比べる。
    /// どちらでもないと、別の親の同じ名前（"directional.color"）を選んで「ずれ」にしてしまう。
    /// </para>
    /// </remarks>
    private static GpuLeaf? FindByName(Candidate cpp, string hlslPath)
    {
        var target = Normalize(LastName(hlslPath));
        var indexes = Indexes(hlslPath);
        var sameIndexes = cpp.PathStarts.Keys.Where(path => Indexes(path) == indexes).ToList();

        var parent = ParentPath(hlslPath);
        if (parent.Length > 0)
        {
            if (cpp.PathStarts.ContainsKey(parent))
            {
                return null;
            }

            // 親の名前が C++ と違う（HLSL は sun、C++ は sunLight など）ときは、今までどおり全体から探す。
            var inParent = sameIndexes.Where(path => path.StartsWith(parent + ".", StringComparison.Ordinal)).ToList();
            if (inParent.Count > 0)
            {
                sameIndexes = inParent;
            }
        }

        var exact = sameIndexes.Where(path => Normalize(LastName(path)) == target).ToList();
        var chosen = exact.Count >= 1 ? exact.OrderBy(path => path == hlslPath ? 0 : 1).First() : null;
        if (chosen is null)
        {
            var similar = sameIndexes.Where(path => SameName(target, Normalize(LastName(path)))).ToList();
            chosen = similar.Count == 1 ? similar[0] : null;
        }

        return chosen is null ? null : cpp.Leaves[cpp.PathStarts[chosen]];
    }

    private static string Indexes(string path) => string.Concat(Regex.Matches(path, @"\[\d+\]").Select(m => m.Value));

    private static string LastName(string path)
    {
        var name = Regex.Replace(path, @"\[\d+\]", "");
        var dot = name.LastIndexOf('.');
        return dot < 0 ? name : name.Substring(dot + 1);
    }

    private static string StripIndexes(string path) => Regex.Replace(path, @"\[\d+\]", "");

    /// <summary>"pointLights[1].color" → "pointLights[1]"、"color" → ""。</summary>
    private static string ParentPath(string path)
    {
        var dot = path.LastIndexOf('.');
        return dot < 0 ? "" : path.Substring(0, dot);
    }

    /// <summary>4 個までは全部、それより多ければ先頭の 3 個と「ほか n」。</summary>
    private static string CollapseLabels(List<string> labels)
    {
        if (labels.Count <= 4)
        {
            return string.Join(", ", labels);
        }

        return F($"{(string.Join(", ", labels.Take(3)))}, ほか {labels.Count - 3}");
    }

    private static string Register(long offset)
    {
        var index = offset / 16;
        var component = offset % 16 / 4;
        return component == 0 ? $"c{index}" : $"c{index}.{"xyzw"[(int)component]}";
    }

    /// <summary>bool（4 バイト）と int・uint は、GPU では同じに扱える。</summary>
    private static bool Compatible(char hlsl, char cpp) =>
        hlsl == cpp
        || (hlsl is 'i' or 'u' or 'b' && cpp is 'i' or 'u');

    // ---- 名前 ----

    /// <summary>小文字にして、m_ / g_ / m・g + 大文字 の頭と、_ を外す（m_uv_scale → uvscale、gObjectCount → objectcount）。</summary>
    private static string Normalize(string name)
    {
        if (name.Length > 2 && (name[0] is 'm' or 'g') && (name[1] == '_' || char.IsUpper(name[1])))
        {
            name = name.Substring(name[1] == '_' ? 2 : 1);
        }

        return name.Replace("_", "").ToLowerInvariant();
    }

    /// <summary>同じ名前とみなすか。片方がもう片方を含む（4 文字以上）ものも同じとする（world と matWorld、boundsCenter と boundsCenterX）。</summary>
    private static bool SameName(string a, string b) =>
        a == b
        || (a.Length >= 4 && b.Contains(a, StringComparison.Ordinal))
        || (b.Length >= 4 && a.Contains(b, StringComparison.Ordinal));

    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "cb", "const", "constant", "constants", "buffer", "data", "gpu", "for", "struct", "param", "params", "parameter", "parameters",
        "uniform", "uniforms", "shader", "hlsl", "per", "info", "information",
    };

    /// <summary>型の名前を単語に分ける（"ConstBufferDataWorldTransform" → world, transform）。</summary>
    private static HashSet<string> Words(string name)
    {
        var words = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in Regex.Matches(name, "[A-Z]+(?![a-z])|[A-Z]?[a-z]+|[0-9]+"))
        {
            var word = match.Value.ToLowerInvariant();
            if (word.Length >= 2 && !StopWords.Contains(word))
            {
                words.Add(word);
            }
        }

        return words;
    }
}
