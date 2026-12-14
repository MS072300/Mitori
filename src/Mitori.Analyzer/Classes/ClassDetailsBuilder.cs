using System.Diagnostics;
using System.Text.RegularExpressions;
using Mitori.Analyzer.Diagrams;
using Mitori.Analyzer.Indexing;
using Mitori.Analyzer.Parsing;
using Mitori.Analyzer.References;
using Mitori.Protocol.Classes;
using Mitori.Protocol.Graphs;
using Mitori.Protocol.Symbols;
using static Mitori.Localization.Text;

namespace Mitori.Analyzer.Classes;

/// <summary>
/// クラス図で選んだクラスの詳細。図には出しきれない「メンバ全部」と「ほかから見たこのクラス」
/// （どのクラスが持っているか、どこで作っているか、どの関数が使っているか）をまとめる。
/// </summary>
/// <remarks>
/// 使われ方は追跡と同じ参照の一覧から作る。今のファイルから読める範囲は今解析した結果、それ以外は索引。
/// 今のファイルから定義が読めないクラス（ほかの .cpp だけが #include しているクラス）は、索引の分だけになる。
/// </remarks>
internal static class ClassDetailsBuilder
{
    private const int MaxUsers = 30;

    public static ClassDetailsResult Build(TranslationUnitCache cache, ProjectIndex project, ClassDetailsRequest request, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var result = new ClassDetailsResult { Key = request.ClassKey };

        try
        {
            var acquired = cache.Acquire(request.Parse);
            if (!acquired.Succeeded)
            {
                result.Message = acquired.FailureMessage;
                return result;
            }

            var text = new SourceTextCache(acquired.FilePath, request.Parse.UnsavedContent);
            var index = ClassIndex.Build(acquired.TranslationUnit, text, cancellationToken);
            index.AddExternal(project.Classes);
            result.Scope = project.DescribeScope();

            if (!index.Classes.TryGetValue(request.ClassKey, out var model))
            {
                result.Message = L("クラスが見つかりません（ファイルを変えたあとなら、クラス図を作り直してください）。");
                return result;
            }

            result.Name = model.Name;
            result.QualifiedName = model.QualifiedName;
            result.Kind = model.Kind.ToString().ToLowerInvariant();
            result.IsAbstract = model.IsAbstract;
            result.Namespace = model.Namespace;
            result.Location = model.Location;
            result.Size = model.Size;
            result.Alignment = model.Alignment;

            AddRelations(result, model, index);
            result.Fields = model.Fields.Select(m => new MemberLine { Text = m.Code.Trim(), Location = m.Location }).ToList();
            result.Methods = model.Methods.Select(m => new MemberLine { Text = m.Code.Trim(), Location = m.Location }).ToList();
            AddUsages(result, model, index, CollectReferences(model, text, project, cancellationToken));

            result.Succeeded = true;
            return result;
        }
        finally
        {
            result.ElapsedMilliseconds = stopwatch.Elapsed.TotalMilliseconds;
        }
    }

    /// <summary>基底・派生・持っているクラス。派生と「持っている」は、索引も含めた全クラスから探す（図の範囲に関係なく）。</summary>
    private static void AddRelations(ClassDetailsResult result, ClassModel model, ClassIndex index)
    {
        foreach (var b in model.Bases)
        {
            index.Classes.TryGetValue(b.Key, out var target);
            result.Bases.Add(new ClassLink
            {
                Name = target?.QualifiedName ?? b.Name,
                Key = target?.Key,
                Note = F($"{AccessText(b.Access)} 継承{((b.IsVirtual ? "（virtual）" : ""))}{((target is null ? L("・標準ライブラリなど") : ""))}"),
                Location = target?.Location ?? b.Location,
            });
        }

        foreach (var other in index.Classes.Values.OrderBy(c => c.QualifiedName, StringComparer.Ordinal))
        {
            foreach (var b in other.Bases.Where(b => b.Key == model.Key))
            {
                result.Derived.Add(new ClassLink
                {
                    Name = other.QualifiedName,
                    Key = other.Key,
                    Note = F($"{AccessText(b.Access)} 継承"),
                    Location = other.Location,
                });
            }

            foreach (var use in other.Uses.Where(u => u.TargetKey == model.Key).DistinctBy(u => u.FieldName))
            {
                result.HeldBy.Add(new ClassLink
                {
                    Name = other.QualifiedName,
                    Key = other.Key,
                    Note = $"{use.FieldName} : {use.TypeText}{Gap}" + use.Kind switch
                    {
                        EdgeKind.Composition => L("（コンポジション: 一緒に消える）"),
                        EdgeKind.Aggregation => L("（集約: 共有して持つ）"),
                        _ => L("（関連: 指しているだけ）"),
                    },
                    Location = use.Location ?? other.Location,
                });
            }
        }
    }

    /// <summary>このクラスへの参照（今のファイルから読める範囲は今の解析、それ以外は索引）。</summary>
    private static List<SymbolReference> CollectReferences(ClassModel model, SourceTextCache text, ProjectIndex project, CancellationToken cancellationToken)
    {
        var indexed = project.ReferencesTo(model.Key);
        if (!model.IsLive)
        {
            return indexed.ToList();
        }

        var info = SymbolFactory.Create(model.Cursor, SymbolFactory.ToSymbolKind(model.Cursor.Kind), text);
        info.Usr = model.Key;
        var collector = new ReferenceCollector(model.Cursor, info, text, cancellationToken);
        collector.Run(model.Cursor.TranslationUnit);
        return collector.AllResults
            .Concat(indexed.Where(r => !collector.VisitedFiles.Contains(r.Location.FilePath)))
            .ToList();
    }

    /// <summary>
    /// 作っている所（new / make_unique / make_shared）と、使っている関数。
    /// 宣言・定義・継承の指定と、このクラス自身のメンバ関数の中（void Player::Update() の Player:: など）は数えない。
    /// </summary>
    private static void AddUsages(ClassDetailsResult result, ClassModel model, ClassIndex index, List<SymbolReference> references)
    {
        var ownPrefix = model.Key + "@";
        var usages = references
            .Where(r => r.Kind is not (ReferenceKind.Declaration or ReferenceKind.Definition or ReferenceKind.Override))
            .Where(r => r.ContainerUsr is null || (r.ContainerUsr != model.Key && !r.ContainerUsr.StartsWith(ownPrefix, StringComparison.Ordinal)))
            .DistinctBy(r => (r.Location.FilePath.ToLowerInvariant(), r.Location.Line, r.Location.Column))
            .OrderBy(r => r.Location.FilePath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.Location.Line)
            .ToList();

        result.UsageCount = usages.Count;

        var name = Regex.Escape(model.Name);
        var creation = new Regex(
            $@"\bnew\s+(?:[\w:]+::)?{name}\b|\bmake_(?:unique|shared)\s*<\s*(?:[\w:]+::)?{name}\s*>",
            RegexOptions.CultureInvariant);
        result.Creations = usages
            .Where(r => r.LineText is { } line && creation.IsMatch(line))
            .DistinctBy(r => (r.Location.FilePath.ToLowerInvariant(), r.Location.Line))
            .Select(r => new UsageLine { Container = r.ContainerName, LineText = r.LineText, Location = r.Location })
            .ToList();

        result.Users = usages
            // メンバ変数の型として書いている所は、入れ物がクラスになる。関数と見分けられるようにする。
            .GroupBy(r => r.ContainerUsr is { } container && index.Classes.ContainsKey(container)
                ? F($"{r.ContainerName}（メンバ変数の型）")
                : r.ContainerName ?? L("（関数の外）"))
            .Select(g => new UsageGroup { Container = g.Key, Count = g.Count(), Location = g.First().Location })
            .OrderByDescending(g => g.Count)
            .ThenBy(g => g.Container, StringComparer.Ordinal)
            .Take(MaxUsers)
            .ToList();
    }

    private static string AccessText(string access) => access switch
    {
        "#" => "protected",
        "-" => "private",
        _ => "public",
    };
}
