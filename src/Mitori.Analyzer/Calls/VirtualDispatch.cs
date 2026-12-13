using Mitori.Analyzer.Classes;
using Mitori.Analyzer.Diagrams;

namespace Mitori.Analyzer.Calls;

/// <summary>
/// 仮想関数の呼び出しが、実行時にどの関数へ行きうるか。
/// </summary>
/// <remarks>
/// 仮想関数は「枠」（最初に virtual にした関数。VirtualTable の Key）で見分ける。
/// Entity::Update の呼び出しは、同じ枠の関数のうち、Entity を基底に持つクラスのもの（Player::Update など）へ行きうる。
/// 段の多い継承（GameObject → Character → Player）では、すぐ下・すぐ上の関数だけを返す（遠いものはその先でつながる）。
/// デストラクタ（枠 "~"）の呼び出しは参照として集めていないので、ここでも扱わない。
/// </remarks>
internal sealed class VirtualDispatch
{
    private readonly ClassIndex classes;

    // 関数の USR → (クラスのキー, 枠)
    private readonly Dictionary<string, (string ClassKey, List<string> Roots)> methods = new(StringComparer.Ordinal);

    // 枠 → その枠の関数（USR, クラスのキー）
    private readonly Dictionary<string, List<(string Usr, string ClassKey)>> bySlot = new(StringComparer.Ordinal);

    private readonly Dictionary<string, HashSet<string>> ancestors = new(StringComparer.Ordinal);

    public VirtualDispatch(ClassIndex classes)
    {
        this.classes = classes;
        foreach (var model in classes.Classes.Values)
        {
            foreach (var method in model.VirtualMethods)
            {
                if (string.IsNullOrEmpty(method.Usr) || method.Roots.Contains(VirtualTable.DestructorSlot))
                {
                    continue;
                }

                methods.TryAdd(method.Usr, (model.Key, method.Roots));
                foreach (var root in method.Roots)
                {
                    if (!bySlot.TryGetValue(root, out var list))
                    {
                        bySlot[root] = list = new List<(string, string)>();
                    }

                    list.Add((method.Usr, model.Key));
                }
            }
        }
    }

    /// <summary>usr の呼び出しが行きうる、派生クラスの上書きした関数（すぐ下の段のもの）。</summary>
    public IEnumerable<string> TargetsOf(string usr)
    {
        if (!methods.TryGetValue(usr, out var method))
        {
            return Array.Empty<string>();
        }

        var below = SameSlot(method.Roots, usr)
            .Where(other => AncestorsOf(other.ClassKey).Contains(method.ClassKey))
            .ToList();

        // 間に別の上書きがあるもの（孫クラスの関数）は除く。それは子クラスの関数からつなぐ。
        return below
            .Where(candidate => !below.Any(middle => middle.ClassKey != candidate.ClassKey && AncestorsOf(candidate.ClassKey).Contains(middle.ClassKey)))
            .Select(candidate => candidate.Usr)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>usr が上書きしている、基底クラスの関数（すぐ上の段のもの）。基底の関数を呼ぶと usr に来ることがある。</summary>
    public IEnumerable<string> SourcesOf(string usr)
    {
        if (!methods.TryGetValue(usr, out var method))
        {
            return Array.Empty<string>();
        }

        var mine = AncestorsOf(method.ClassKey);
        var above = SameSlot(method.Roots, usr)
            .Where(other => mine.Contains(other.ClassKey))
            .ToList();

        return above
            .Where(candidate => !above.Any(middle => middle.ClassKey != candidate.ClassKey && AncestorsOf(middle.ClassKey).Contains(candidate.ClassKey)))
            .Select(candidate => candidate.Usr)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    private IEnumerable<(string Usr, string ClassKey)> SameSlot(List<string> roots, string usr) =>
        roots.SelectMany(root => bySlot.TryGetValue(root, out var list) ? list : Enumerable.Empty<(string Usr, string ClassKey)>())
            .Where(other => other.Usr != usr);

    /// <summary>クラスの基底クラスすべて（直接・間接）。索引に無いクラス（システムヘッダ）の先はたどらない。</summary>
    private HashSet<string> AncestorsOf(string classKey)
    {
        if (ancestors.TryGetValue(classKey, out var known))
        {
            return known;
        }

        var result = new HashSet<string>(StringComparer.Ordinal);
        ancestors[classKey] = result; // 循環（壊れたコード）でも止まるよう、先に入れておく。
        if (classes.Classes.TryGetValue(classKey, out var model))
        {
            foreach (var b in model.Bases)
            {
                if (result.Add(b.Key))
                {
                    result.UnionWith(AncestorsOf(b.Key));
                }
            }
        }

        return result;
    }
}
