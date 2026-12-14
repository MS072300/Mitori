using System.Text;
using System.Text.RegularExpressions;
using Localizer;

// 言葉の切り替えの道具。docs/development.ja.md の「言葉の切り替え」を参照。
var repo = FindRepositoryRoot();
if (args.Length == 0)
{
    Console.WriteLine("使い方: Localizer rewrite <フォルダ|ファイル>… | xaml <ファイル>… | extract | check");
    return 1;
}

switch (args[0])
{
    case "rewrite":
    {
        var report = new Report();
        foreach (var file in args.Skip(1).SelectMany(EnumerateSources))
        {
            var text = File.ReadAllText(file);
            var rewritten = CSharpRewriter.Rewrite(text, Path.GetRelativePath(repo, file), report);
            if (rewritten != text)
            {
                WritePreservingEncoding(file, rewritten);
            }
        }

        report.Print();
        return 0;
    }

    case "xaml":
    {
        foreach (var file in args.Skip(1))
        {
            var text = File.ReadAllText(file);
            var rewritten = XamlRewriter.Rewrite(text, out var count);
            WritePreservingEncoding(file, rewritten);
            Console.WriteLine($"{Path.GetFileName(file)}: {count} か所");
        }

        return 0;
    }

    case "extract":
    case "check":
    {
        var keys = KeyExtractor.Collect(repo);
        var path = Path.Combine(repo, "src", "Mitori.Protocol", "Localization", "en.json");
        var table = File.Exists(path)
            ? Mitori.Localization.StringTable.Parse(File.ReadAllText(path))
            : new Dictionary<string, string>();

        var missing = keys.Where(k => !table.TryGetValue(k.Key, out var v) || v.Length == 0).ToList();
        var unused = table.Keys.Where(k => !keys.Any(x => x.Key == k)).ToList();
        Console.WriteLine($"鍵 {keys.Count}・英語あり {keys.Count - missing.Count}・英語なし {missing.Count}・使っていない {unused.Count}");

        if (args[0] == "check")
        {
            foreach (var key in missing.Take(40))
            {
                Console.WriteLine($"  なし: {key.Where}  {key.Key}");
            }

            return missing.Count == 0 ? 0 : 1;
        }

        // 使っている順（ファイルの順）に並べ、英語の無いものは "" で足す。使っていないものは末尾に残す（消すのは人が見てから）。
        var ordered = keys.Select(k => new KeyValuePair<string, string>(k.Key, table.GetValueOrDefault(k.Key, "")))
            .Concat(unused.Select(k => new KeyValuePair<string, string>(k, table[k])));
        File.WriteAllText(path, Mitori.Localization.StringTable.Write(ordered), new UTF8Encoding(false));
        foreach (var key in unused.Take(20))
        {
            Console.WriteLine($"  使っていない: {key}");
        }

        return 0;
    }

    default:
        Console.WriteLine("不明なコマンド: " + args[0]);
        return 1;
}

static IEnumerable<string> EnumerateSources(string path) =>
    File.Exists(path)
        ? new[] { Path.GetFullPath(path) }
        : Directory.EnumerateFiles(path, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Select(Path.GetFullPath);

static void WritePreservingEncoding(string path, string text)
{
    var bytes = File.ReadAllBytes(path);
    var bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
    File.WriteAllText(path, text, new UTF8Encoding(bom));
}

static string FindRepositoryRoot()
{
    var dir = AppContext.BaseDirectory;
    while (dir is not null && !File.Exists(Path.Combine(dir, "Mitori.sln")))
    {
        dir = Path.GetDirectoryName(dir);
    }

    return dir ?? Directory.GetCurrentDirectory();
}

namespace Localizer
{
    internal static partial class Japanese
    {
        /// <summary>かな・漢字を含むか（全角の記号だけのものは含まない）。</summary>
        public static bool Contains(string text) => Pattern().IsMatch(text);

        /// <summary>全角の記号（・、（）「」など）を含むか。</summary>
        public static bool HasFullWidthPunctuation(string text) => Punctuation().IsMatch(text);

        [GeneratedRegex(@"[぀-ヿ一-鿿]")]
        private static partial Regex Pattern();

        [GeneratedRegex(@"[　-〿＀-￯・…→←▶×]")]
        private static partial Regex Punctuation();
    }

    /// <summary>包まなかった所（人が見て決める）。</summary>
    internal sealed class Report
    {
        private readonly Dictionary<string, List<string>> items = new();

        public int Wrapped { get; set; }
        public int Concatenations { get; set; }

        public void Add(string kind, string where) =>
            (items.TryGetValue(kind, out var list) ? list : items[kind] = new List<string>()).Add(where);

        public void Print()
        {
            Console.WriteLine($"包んだ: {Wrapped}（うち + の連結を補間文字列にした: {Concatenations}）");
            foreach (var (kind, list) in items.OrderBy(i => i.Key))
            {
                Console.WriteLine($"--- {kind}: {list.Count}");
                foreach (var where in list)
                {
                    Console.WriteLine("  " + where);
                }
            }
        }
    }
}
