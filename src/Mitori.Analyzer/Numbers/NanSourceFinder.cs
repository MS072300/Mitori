using System.Globalization;
using System.Text.RegularExpressions;
using Mitori.Analyzer.Indexing;
using Mitori.Analyzer.Smells;
using Mitori.Protocol;
using Mitori.Protocol.Numbers;
using static Mitori.Localization.Text;

namespace Mitori.Analyzer.Numbers;

/// <summary>
/// 「NaN の出どころ」。NaN になった変数に値を入れている所（代入・初期化・&amp;x で受け取る・Normalize などの呼び出し）を探し、
/// その行と、その行から呼ぶプロジェクトの関数の中の、NaN を作りうる計算（0 での割り算・sqrt・acos・正規化・逆行列など）に印を付ける。
/// </summary>
/// <remarks>
/// 索引の関数の範囲と、ファイルの文字を使う（clang で解析し直さない）。ローカル変数なら止まっている関数の中、
/// メンバ変数ならそのクラスの関数の中（見つからなければプロジェクト全体の obj.x = …）を探す。
/// </remarks>
internal static class NanSourceFinder
{
    private const int MaxRows = 80;
    private const int MaxCalleesPerLine = 4;
    private const int MaxCallees = 30;

    private static readonly (Regex Pattern, string Why)[] Risks =
    {
        (new Regex(@"\b(std::)?(sqrt|sqrtf|sqrtl)\s*\(", RegexOptions.Compiled), L("sqrt: 負の数を入れると NaN（誤差で -0.0000001 になる場合も）。std::max(0.0f, x) で挟む")),
        (new Regex(@"\b(std::)?(acos|acosf|asin|asinf)\s*\(", RegexOptions.Compiled), L("acos・asin: -1〜1 の外（内積の誤差で 1.0000001 など）だと NaN。std::clamp(x, -1.0f, 1.0f) で挟む")),
        (new Regex(@"\b(std::)?(log|logf|log10|log10f|log2|log2f)\s*\(", RegexOptions.Compiled), L("log: 0 は -inf、負の数は NaN")),
        (new Regex(@"\b(std::)?(pow|powf)\s*\(", RegexOptions.Compiled), L("pow: 負の数の小数乗は NaN")),
        (new Regex(@"\b(std::)?(fmod|fmodf)\s*\(", RegexOptions.Compiled), L("fmod: 割る数が 0 だと NaN")),
        (new Regex(@"\b(XMVector[234]Normalize|XMQuaternionNormalize|Normalize|Normalized|normalize|normalized|GetNormalized)\s*\(", RegexOptions.Compiled), L("正規化: 長さ 0 のベクトルを正規化すると 0 ÷ 0 で NaN。長さが 0 に近いときは正規化しない")),
        (new Regex(@"\b(XMMatrixInverse|Inverse|inverse|Inverse4x4|MakeInverse\w*)\s*\(", RegexOptions.Compiled), L("逆行列: 拡大が 0 などで行列式が 0 だと、inf・NaN になる")),
        (new Regex(@"\b(std::)?(tan|tanf)\s*\(", RegexOptions.Compiled), L("tan: 90 度（π/2）付近でとても大きい値・inf になる")),
        (new Regex(@"\b(XMMatrixPerspectiveFov\w*|MakePerspectiveFov\w*|MakeOrthographic\w*)\s*\(", RegexOptions.Compiled), L("射影行列: 縦横比（高さ 0 のウィンドウ）・近い面と遠い面が同じ・画角 0 だと 0 で割る")),
    };

    private static readonly Regex CallName = new(@"\b([A-Za-z_]\w*)\s*\(", RegexOptions.Compiled);
    private static readonly HashSet<string> NotFunctions = new(StringComparer.Ordinal) { "if", "for", "while", "switch", "return", "sizeof", "static_cast", "reinterpret_cast", "const_cast", "dynamic_cast", "decltype" };

    public static NanSourceResult Find(ProjectIndex project, NanSourceRequest request, CancellationToken cancellationToken)
    {
        if (request.Location is not { } at)
        {
            return new NanSourceResult { Message = L("止まっている場所がわかりません。") };
        }

        var (root, member) = Parse(request.Expression);
        if (root.Length == 0)
        {
            return new NanSourceResult { Message = F($"式「{request.Expression}」から変数の名前を取り出せませんでした。") };
        }

        var spans = project.OwnershipFacts.SelectMany(f => f.Functions)
            .GroupBy(s => s.Usr, StringComparer.Ordinal)
            .Select(g => g.First())
            .ToList();
        if (spans.Count == 0)
        {
            return new NanSourceResult { Message = L("索引がまだありません（索引ができてから押してください）。") };
        }

        var files = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        string[] Lines(string path)
        {
            if (!files.TryGetValue(path, out var lines))
            {
                try
                {
                    lines = File.ReadAllLines(path);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    lines = Array.Empty<string>();
                }

                files[path] = lines;
            }

            return lines;
        }

        var current = spans.Where(s => s.FilePath.Equals(at.FilePath, StringComparison.OrdinalIgnoreCase) && s.StartLine <= at.Line && at.Line <= s.EndLine)
            .OrderBy(s => s.EndLine - s.StartLine)
            .FirstOrDefault();

        var result = new NanSourceResult { Succeeded = true };
        var rows = result.Rows;
        var searched = new List<FunctionSpan>();
        var isLocal = current is not null && IsDeclaredIn(Lines(current.FilePath), current, root, at.Line);
        var name = member ?? root;
        if (isLocal && current is not null)
        {
            result.Target = F($"{root}（{current.Name} のローカル変数・引数）");
            searched.Add(current);
        }
        else
        {
            var owner = current?.Name ?? request.FunctionName;
            var separator = owner.LastIndexOf("::", StringComparison.Ordinal);
            var className = separator > 0 ? owner[..separator] : "";
            result.Target = className.Length > 0 ? F($"{root}（{className} のメンバ）") : root;
            searched.AddRange(spans.Where(s => className.Length > 0 && s.Name.StartsWith(className + "::", StringComparison.Ordinal)));
        }

        // 値を入れている所。
        var writes = new List<(FunctionSpan Span, int Line, string Text)>();
        foreach (var span in searched)
        {
            var lines = Lines(span.FilePath);
            for (var line = span.StartLine; line <= Math.Min(span.EndLine, lines.Length); line++)
            {
                var code = CodeOnly(lines[line - 1]);
                if (IsWrite(code, root, isLocal) || member is not null && IsWrite(code, member, false) && code.Contains(root, StringComparison.Ordinal))
                {
                    writes.Add((span, line, lines[line - 1].Trim()));
                }
            }
        }

        // メンバなのにクラスの中で見つからなければ、プロジェクト全体の obj.x = … ・obj->x = …。
        if (writes.Count == 0 && !isLocal)
        {
            var outside = new Regex(@"(\.|->)\s*" + Regex.Escape(name) + @"\b(\s*(\.|->)\s*\w+|\s*\[[^\]]*\])*\s*(=(?!=)|\+=|-=|\*=|/=)");
            foreach (var span in spans)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var lines = Lines(span.FilePath);
                for (var line = span.StartLine; line <= Math.Min(span.EndLine, lines.Length) && writes.Count < MaxRows; line++)
                {
                    if (outside.IsMatch(CodeOnly(lines[line - 1])))
                    {
                        writes.Add((span, line, lines[line - 1].Trim()));
                    }
                }
            }
        }

        var bySpanName = spans.GroupBy(s => ShortName(s.Name), StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (span, line, text) in writes.Take(MaxRows))
        {
            var code = CodeOnly(text);
            rows.Add(new NanSourceRow
            {
                Kind = "write",
                FunctionName = span.Name,
                Location = new SourceLocation { FilePath = span.FilePath, Line = line, Column = 1 },
                Text = text,
                Risk = RiskOf(code),
            });

            // 右辺のローカル変数（facing_.x = direction.x * inverseLength; の inverseLength）を 1 段さかのぼる。
            var equals = code.IndexOf('=');
            var lines0 = Lines(span.FilePath);
            if (equals >= 0)
            {
                var used = Regex.Matches(code[(equals + 1)..], @"(?<![\w.>])[A-Za-z_]\w*\b(?!\s*\()").Select(m => m.Value).Where(v => v != root && v != name).Distinct().Take(6);
                foreach (var local in used)
                {
                    for (var l = line - 1; l >= span.StartLine && l >= 1; l--)
                    {
                        var previous = CodeOnly(lines0[l - 1]);
                        if (IsWrite(previous, local, true) && IsDeclaredIn(lines0, span, local, line))
                        {
                            if (visited.Add($"{span.Usr}:{l}"))
                            {
                                rows.Add(new NanSourceRow
                                {
                                    Kind = "trace",
                                    FunctionName = span.Name + Paren(local),
                                    Location = new SourceLocation { FilePath = span.FilePath, Line = l, Column = 1 },
                                    Text = lines0[l - 1].Trim(),
                                    Risk = RiskOf(previous),
                                });
                            }

                            break;
                        }
                    }
                }
            }

            // この行から呼ぶプロジェクトの関数の中（1 段だけ）。
            foreach (var callee in CallName.Matches(code).Select(m => m.Groups[1].Value).Where(n => !NotFunctions.Contains(n)).Distinct().Take(MaxCalleesPerLine))
            {
                if (!bySpanName.TryGetValue(callee, out var targets) || visited.Count >= MaxCallees)
                {
                    continue;
                }

                foreach (var target in targets.Where(t => visited.Add(t.Usr)).Take(2))
                {
                    var lines = Lines(target.FilePath);
                    for (var l = target.StartLine; l <= Math.Min(target.EndLine, lines.Length); l++)
                    {
                        // 関数の頭（Vector3 Normalize(…) {）は、名前が危ない計算と同じでも数えない。
                        var risk = l == target.StartLine ? "" : RiskOf(CodeOnly(lines[l - 1]));
                        if (risk.Length > 0 && rows.Count < MaxRows * 2)
                        {
                            rows.Add(new NanSourceRow
                            {
                                Kind = "risk",
                                FunctionName = target.Name,
                                Location = new SourceLocation { FilePath = target.FilePath, Line = l, Column = 1 },
                                Text = lines[l - 1].Trim(),
                                Risk = risk,
                            });
                        }
                    }
                }
            }
        }

        var risky = rows.Count(r => r.Risk.Length > 0);
        result.Message = writes.Count == 0
            ? F($"{result.Target} に値を入れている所が見つかりませんでした（初期化していないまま使っているなら、それが NaN の元です。メンバの初期値・コンストラクタを確かめてください）。")
            : F($"{result.Target} に値を入れている所 {writes.Count} 個・NaN を作りうる計算 {risky} 個{((isLocal ? "" : L("（クラスの関数の中を探しました）")))}");
        return result;
    }

    /// <summary>"this->a.b" → (a, b)、"wvp" → (wvp, null)。</summary>
    private static (string Root, string? Member) Parse(string expression)
    {
        var text = Regex.Replace(expression, @"^\s*[*&(]+|\)+\s*$", "");
        text = Regex.Replace(text, @"^(this\s*->\s*|\(\s*\*\s*this\s*\)\s*\.)", "");
        var parts = Regex.Split(text, @"\s*(?:\.|->)\s*").Select(p => Regex.Replace(p, @"\[.*$", "").Trim()).Where(p => Regex.IsMatch(p, @"^[A-Za-z_]\w*$")).ToList();
        return parts.Count == 0 ? ("", null) : (parts[0], parts.Count > 1 ? parts[^1] : null);
    }

    /// <summary>止まっている関数の中（止まった行より前）か引数に、この名前の宣言があるか。</summary>
    private static bool IsDeclaredIn(string[] lines, FunctionSpan span, string name, int stopLine)
    {
        var declaration = new Regex(@"(\b[\w:<>,]+\s*[*&]*\s+|[*&]\s*)" + Regex.Escape(name) + @"\s*(=|\{|;|\(|,|\)|\[|:)");
        for (var line = span.StartLine; line <= Math.Min(Math.Max(stopLine, span.StartLine), lines.Length); line++)
        {
            var code = CodeOnly(lines[line - 1]);
            if (declaration.IsMatch(code) && !Regex.IsMatch(code, @"\breturn\b"))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsWrite(string code, string name, bool allowDeclaration)
    {
        var n = Regex.Escape(name);
        if (Regex.IsMatch(code, @"(?<![\w.>])" + n + @"\b(\s*(\.|->)\s*\w+|\s*\[[^\]]*\])*\s*(=(?!=)|\+=|-=|\*=|/=)"))
        {
            return true;
        }

        if (Regex.IsMatch(code, @"&\s*" + n + @"\b(?!\s*(\.|->|\[))") || Regex.IsMatch(code, @"\b" + n + @"\s*(\.|->)\s*(Normalize|normalize|Set\w*|Update\w*|Initialize)\s*\("))
        {
            return true;
        }

        return allowDeclaration && Regex.IsMatch(code, @"\b[\w:<>]+\s*[*&]*\s+" + n + @"\s*(\{|\()");
    }

    /// <summary>この行の、NaN を作りうる計算の説明（無ければ空）。</summary>
    private static string RiskOf(string code)
    {
        var found = Risks.Where(r => r.Pattern.IsMatch(code)).Select(r => r.Why).ToList();
        if (HasRiskyDivision(code))
        {
            found.Insert(0, L("割り算: 割る数が 0 だと inf、0 ÷ 0 なら NaN（長さ・時間・個数で割るとき）"));
        }

        return string.Join(" / ", found);
    }

    /// <summary>0 でない数（2・0.5f など）で割るものは除く。</summary>
    private static bool HasRiskyDivision(string code)
    {
        foreach (Match match in Regex.Matches(code, @"(?<![/*])/(?![/*])=?\s*(?<next>\(?\s*[^\s;,)]+)"))
        {
            var next = match.Groups["next"].Value.Trim('(', ' ');
            var literal = Regex.Match(next, @"^([0-9]+(\.[0-9]*)?|\.[0-9]+)([eE][-+]?[0-9]+)?[fFlLuU]*$");
            if (literal.Success && double.TryParse(literal.Groups[1].Value + literal.Groups[3].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && number != 0)
            {
                continue;
            }

            return true;
        }

        return false;
    }

    private static string CodeOnly(string line) => Regex.Replace(Regex.Replace(line, "\"([^\"\\\\]|\\\\.)*\"", "\"\""), @"//.*$", "");

    private static string ShortName(string name)
    {
        var separator = name.LastIndexOf("::", StringComparison.Ordinal);
        return separator >= 0 ? name[(separator + 2)..] : name;
    }
}
