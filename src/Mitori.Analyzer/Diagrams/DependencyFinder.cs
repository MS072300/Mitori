using ClangSharp.Interop;
using Mitori.Analyzer.Indexing;
using Mitori.Analyzer.Parsing;
using Mitori.Analyzer.References;
using Mitori.Protocol.Symbols;

namespace Mitori.Analyzer.Diagrams;

/// <summary>
/// クラス図の「依存」の線の材料。クラス A のメンバ関数（引数・戻り値・本体）が、クラス B やそのメンバを使っている所を集める。
/// </summary>
/// <remarks>
/// 追跡と同じ参照の一覧を使う。今のファイルから読める範囲は今解析した結果（未保存の変更を含む）、それ以外は索引。
/// 参照の「入れ物」（参照を囲む関数）の USR から、それがどのクラスのメンバ関数かを決める。
/// メンバ関数の USR はクラスの USR で始まる（c:@S@Player → c:@S@Player@F@Update#）ので、後ろから @ で切って探す。
/// メンバ変数の型・基底クラスの指定（入れ物がクラスそのもの）は、持っている関係・継承の線で描くので数えない。
/// </remarks>
internal sealed class DependencyFinder
{
    private readonly ClassIndex index;
    private readonly Dictionary<string, string?> ownerCache = new(StringComparer.Ordinal);

    private DependencyFinder(ClassIndex index)
    {
        this.index = index;
    }

    /// <summary>(使う側のクラス, 使われる側のクラス) → 使っている所。</summary>
    public Dictionary<(string From, string To), List<SymbolReference>> Uses { get; } = new();

    public static DependencyFinder Find(CXTranslationUnit translationUnit, SourceTextCache text, ProjectIndex project, ClassIndex index, CancellationToken cancellationToken)
    {
        var finder = new DependencyFinder(index);

        var collector = ReferenceCollector.ForAllSymbols(text, _ => true, cancellationToken);
        collector.Run(translationUnit);
        foreach (var reference in collector.AllResults)
        {
            finder.Add(reference);
        }

        project.ForEachReference(reference =>
        {
            if (!collector.VisitedFiles.Contains(reference.Location.FilePath))
            {
                finder.Add(reference);
            }
        });

        return finder;
    }

    /// <summary>そのクラスが使っているクラス（使っている所の多い順）。</summary>
    public IEnumerable<string> TargetsOf(string from) =>
        Uses.Where(p => p.Key.From == from)
            .OrderByDescending(p => p.Value.Count)
            .Select(p => p.Key.To);

    /// <summary>そのクラスを使っているクラス（使っている所の多い順）。</summary>
    public IEnumerable<string> SourcesOf(string to) =>
        Uses.Where(p => p.Key.To == to)
            .OrderByDescending(p => p.Value.Count)
            .Select(p => p.Key.From);

    private void Add(SymbolReference reference)
    {
        // 宣言・定義はそのシンボル自身の所。Override は基底クラスの指定と、関数の上書き（継承の線で描く）。
        if (reference.Kind is ReferenceKind.Declaration or ReferenceKind.Definition or ReferenceKind.Override
            || reference.ContainerUsr is not { } container
            || index.Classes.ContainsKey(container))
        {
            return;
        }

        if (OwnerOf(container) is not { } from || OwnerOf(reference.Usr) is not { } to || from == to)
        {
            return;
        }

        if (!Uses.TryGetValue((from, to), out var list))
        {
            Uses[(from, to)] = list = new List<SymbolReference>();
        }

        list.Add(reference);
    }

    /// <summary>そのシンボル自身か、それを含むクラス（入れ子のクラスなら、いちばん内側）。クラスの外のシンボルなら null。</summary>
    private string? OwnerOf(string usr)
    {
        if (ownerCache.TryGetValue(usr, out var cached))
        {
            return cached;
        }

        string? owner = null;
        for (var current = usr; current.Length > 2;)
        {
            if (index.Classes.ContainsKey(current))
            {
                owner = current;
                break;
            }

            var at = current.LastIndexOf('@');
            if (at <= 2)
            {
                break;
            }

            current = current.Substring(0, at);
        }

        ownerCache[usr] = owner;
        return owner;
    }
}
