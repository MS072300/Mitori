using System.Diagnostics;
using Mitori.Analyzer.Indexing;
using Mitori.Protocol.Smells;
using static Mitori.Localization.Text;

namespace Mitori.Analyzer.Smells;

/// <summary>
/// 「気になる所」の入口。delete し忘れ（索引）と、プロジェクトのフォルダのファイル（ファイル名・読むファイル・ゴミ）を調べてまとめる。
/// </summary>
internal static class SmellChecker
{
    public static SmellResult Run(ProjectIndex project, SmellRequest request, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var status = project.GetStatus();
        var facts = project.OwnershipFacts;
        var findings = new List<SmellFinding>();
        var notes = new List<string>();

        if (status.TotalFiles > 0)
        {
            findings.AddRange(LeakChecker.Check(facts, cancellationToken));
            findings.AddRange(CodeChecker.Check(facts, cancellationToken));
            var pitfalls = PitfallChecker.Check(project, request, cancellationToken);
            findings.AddRange(pitfalls.Findings);
            notes.Add(pitfalls.Note);
            notes.Add(F($"delete: 索引 {status.IndexedFiles} / {status.TotalFiles} ファイル（new {facts.Sum(f => f.Allocs.Count)}・delete {facts.Sum(f => f.Releases.Count)}・ファイル名らしい文字列 {facts.Sum(f => f.Literals.Count)}）"));
        }
        else
        {
            notes.Add(L("delete: 索引がまだ無いので調べていない"));
        }

        if (request.Projects.Count > 0)
        {
            var literals = facts.SelectMany(f => f.Literals).ToList();
            var words = facts.SelectMany(f => f.Words).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var vocabulary = new Vocabulary(VocabularyNames(project));
            foreach (var item in request.Projects.Where(p => File.Exists(p.ProjectFile)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var folder = new ProjectFolder(item);
                findings.AddRange(FileChecker.Check(folder, literals, words, vocabulary, cancellationToken));
                notes.Add(F($"ファイル: {folder.Directory}{((folder.Git is null ? L("（git なし）") : ""))}"));
            }
        }

        // 同じ件（同じキー）は 1 つに。
        var unique = findings
            .GroupBy(f => f.Key, StringComparer.Ordinal)
            .Select(g => g.First())
            .OrderByDescending(f => f.Level)
            .ThenBy(f => CategoryOrder(f.Category))
            .ThenBy(f => f.Location?.FilePath ?? f.Path ?? "", StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f.Location?.Line ?? 0)
            .ToList();

        var problems = unique.Count(f => f.Level == SmellLevel.Problem);
        var warnings = unique.Count(f => f.Level == SmellLevel.Warning);
        return new SmellResult
        {
            Succeeded = true,
            Findings = unique,
            Message = unique.Count == 0 ? L("気になる所は見つかりませんでした。") : F($"× {problems}・! {warnings}・参考 {unique.Count - problems - warnings}"),
            Scope = string.Join("\n", notes),
            ElapsedMilliseconds = stopwatch.Elapsed.TotalMilliseconds,
        };
    }

    private static int CategoryOrder(string category) => category switch
    {
        SmellCategories.Delete => 0,
        SmellCategories.Draw => 1,
        SmellCategories.Memory => 2,
        SmellCategories.Network => 3,
        SmellCategories.Code => 4,
        SmellCategories.Submit => 5,
        SmellCategories.Reference => 6,
        SmellCategories.D3d12 => 7,
        SmellCategories.FileName => 8,
        _ => 9,
    };

    /// <summary>打ち間違いを比べる相手（クラス名・関数名）。</summary>
    private static IEnumerable<string> VocabularyNames(ProjectIndex project)
    {
        foreach (var cls in project.Classes)
        {
            yield return cls.Name;
        }

        foreach (var function in project.Calls.Functions.Values)
        {
            var name = function.Name;
            var colon = name.LastIndexOf("::", StringComparison.Ordinal);
            yield return colon >= 0 ? name[(colon + 2)..] : name;
        }
    }
}
