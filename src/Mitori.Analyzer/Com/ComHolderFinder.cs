using System.Diagnostics;
using System.Text.RegularExpressions;
using Mitori.Analyzer.Indexing;
using Mitori.Protocol.Com;
using Mitori.Protocol.Symbols;
using static Mitori.Localization.Text;

namespace Mitori.Analyzer.Com;

/// <summary>
/// クラスのメンバ変数のうち、COM オブジェクト（ID3D12Device など）を持つものを索引から集め、
/// 作る所・Release する所・ComPtr の Get() から受け取る所を見て、持ち方を判定する。
/// </summary>
/// <remarks>
/// COM オブジェクトは参照カウントで寿命が決まる。作る（Create〜・IID_PPV_ARGS(&amp;p)）と +1 で受け取り、Release で -1、0 で消える。
/// ・ComPtr は、作り直し・クラスが消えるときに自動で Release するので安全。
/// ・生ポインタで作って受け取り、Release する所が無ければリーク。
/// ・ComPtr の Get() から受け取った生ポインタは借りているだけ（参照カウントは増えない）。持ち主の ComPtr が先に消えると使えなくなる。
/// ・ComPtr に &amp; を付けると、今の中身を Release してからアドレスを渡す（作り直し用の書き方）。中身を渡すだけなら GetAddressOf()。
/// </remarks>
internal static class ComHolderFinder
{
    // ComPtr でなく生ポインタで書いたとき、COM のインターフェースとみなす名前。
    private static readonly Regex ComInterface = new(
        @"^I(D3D|DXGI|Dxc|DXC|D2D|DWrite|WIC|XAudio|MF|Unknown|DStorage|Direct|Audio|MMDevice|Dxgi)\w*$", RegexOptions.Compiled);

    private static readonly Regex ComPtrType = new(@"ComPtr\s*<\s*(?:[\w]+::)*(\w+)\s*>", RegexOptions.Compiled);
    private static readonly Regex RawPointerType = new(@"(?:^|[^\w:])(?:\w+::)*(I[A-Z]\w*)\s*\*", RegexOptions.Compiled);

    public static ComHoldersResult Find(ProjectIndex project, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var status = project.GetStatus();
        if (status.TotalFiles == 0)
        {
            return new ComHoldersResult { Message = L("ソリューションを開いて、プロジェクトの索引ができると調べられます。") };
        }

        var holders = new List<ComHolder>();
        foreach (var cls in project.Classes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var field in cls.Fields)
            {
                // Code は "- static Microsoft::WRL::ComPtr<ID3D12Device> device_" の形。
                var code = field.Code;
                var space = code.LastIndexOf(' ');
                if (space < 0)
                {
                    continue;
                }

                var name = code.Substring(space + 1);
                var typeText = code.Substring(code.IndexOf(' ') + 1, space - code.IndexOf(' ') - 1).Trim();
                var isStatic = typeText.StartsWith("static ", StringComparison.Ordinal);
                if (isStatic)
                {
                    typeText = typeText.Substring(7);
                }

                string? iface = null;
                var isComPtr = false;
                if (ComPtrType.Match(typeText) is { Success: true } comPtr)
                {
                    iface = comPtr.Groups[1].Value;
                    isComPtr = true;
                }
                else if (RawPointerType.Match(typeText) is { Success: true } raw && ComInterface.IsMatch(raw.Groups[1].Value))
                {
                    iface = raw.Groups[1].Value;
                }

                if (iface is null)
                {
                    continue;
                }

                var holder = new ComHolder
                {
                    ClassName = cls.QualifiedName,
                    ClassKey = cls.Key,
                    Member = name,
                    Interface = iface,
                    TypeText = typeText,
                    IsComPtr = isComPtr,
                    IsStatic = isStatic,
                    IsMany = Regex.IsMatch(typeText, @"\[|vector<|array<|list<|map<|deque<"),
                    Location = field.Location,
                };

                var usr = cls.Key + (isStatic ? "@" : "@FI@") + name;
                Judge(holder, project.ReferencesTo(usr));
                holders.Add(holder);
            }
        }

        return new ComHoldersResult
        {
            Succeeded = true,
            Holders = holders
                .OrderByDescending(h => h.State)
                .ThenBy(h => h.ClassName, StringComparer.Ordinal)
                .ThenBy(h => h.Member, StringComparer.Ordinal)
                .ToList(),
            Scope = F($"プロジェクトの索引（{status.IndexedFiles} / {status.TotalFiles} ファイル）のクラスのメンバ変数"),
            ElapsedMilliseconds = stopwatch.Elapsed.TotalMilliseconds,
        };
    }

    private static readonly string[] CreatingCalls =
    {
        "IID_PPV_ARGS", "__uuidof", "Create", "QueryInterface", "As(", "GetBuffer", "Compile", "Serialize", "Reflect", "Load", "Open",
    };

    private static void Judge(ComHolder holder, IReadOnlyList<SymbolReference> references)
    {
        var name = Regex.Escape(holder.Member);
        var creates = 0;
        var releases = 0;
        var borrows = 0;
        var detaches = 0;
        var ampersands = 0;

        foreach (var reference in references.OrderBy(r => r.Location.FilePath, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Location.Line))
        {
            var line = reference.LineText ?? "";
            string? kind = null;

            if (Regex.IsMatch(line, $@"\b{name}\s*(\[[^\]]*\])?\s*(->|\.)\s*Release\s*\(") || Regex.IsMatch(line, $@"(SafeRelease|SAFE_RELEASE)\s*\(\s*&?\s*(this->)?{name}\b"))
            {
                kind = "Release";
                releases++;
            }
            else if (Regex.IsMatch(line, $@"\b{name}\s*(\[[^\]]*\])?\s*(->|\.)\s*AddRef\s*\("))
            {
                kind = "AddRef";
            }
            else if (Regex.IsMatch(line, $@"\b{name}\s*(\[[^\]]*\])?\s*\.\s*Detach\s*\("))
            {
                kind = "Detach";
                detaches++;
            }
            else if (Regex.IsMatch(line, $@"&\s*(this->)?{name}\b(?!\s*\.)") || (holder.IsComPtr && Regex.IsMatch(line, $@"\b{name}\s*(\[[^\]]*\])?\s*\.\s*(GetAddressOf|ReleaseAndGetAddressOf)\s*\(")))
            {
                if (CreatingCalls.Any(c => line.Contains(c)))
                {
                    kind = L("作る");
                    creates++;
                }
                else if (holder.IsComPtr && !line.Contains("GetAddressOf"))
                {
                    kind = L("& で渡す");
                    ampersands++;
                }
            }
            else if (!holder.IsComPtr && reference.Kind is ReferenceKind.Write or ReferenceKind.ReadWrite
                && Regex.IsMatch(line, $@"\b{name}\s*(\[[^\]]*\])?\s*=(?!=)") && !Regex.IsMatch(line, $@"\b{name}\s*=\s*(nullptr|NULL|0)\s*;"))
            {
                kind = L("借りる");
                borrows++;
            }
            else if (holder.IsComPtr && reference.Kind is ReferenceKind.Write or ReferenceKind.ReadWrite
                && Regex.IsMatch(line, $@"\b{name}\s*(\[[^\]]*\])?\s*=(?!=)") && !line.Contains("nullptr"))
            {
                kind = L("作る");
                creates++;
            }

            if (kind is not null && holder.Evidence.Count < 30)
            {
                holder.Evidence.Add(new ComEvidence { Kind = kind, Location = reference.Location, LineText = line, Function = reference.ContainerName });
            }
        }

        if (holder.IsComPtr)
        {
            holder.HoldText = holder.IsMany ? L("ComPtr（複数）") : "ComPtr";
            if (ampersands > 0)
            {
                holder.State = ComHolderState.Warning;
                holder.Note = F($"ComPtr に & を付けて渡している所が {ampersands} か所（作る関数ではない）。& は今の中身を Release してからアドレスを渡すので、中身が消える。中身を渡すだけなら GetAddressOf() を使う。");
            }
            else if (detaches > 0)
            {
                holder.State = ComHolderState.Note;
                holder.Note = L("Detach している。受け取った側で Release が必要。");
            }
            else
            {
                holder.State = ComHolderState.Ok;
                holder.Note = L("持っている。作り直し・クラスが消えるときに自動で Release される。");
            }

            return;
        }

        holder.HoldText = holder.IsMany ? L("生ポインタ（複数）") : L("生ポインタ");
        if (creates > 0 && releases == 0)
        {
            holder.State = ComHolderState.Warning;
            holder.HoldText += L("・持っている");
            holder.Note = L("作って受け取っている（参照カウント +1）のに、Release している所が見つからない。リークになる。ComPtr にすると自動で Release される。");
        }
        else if (creates > 0)
        {
            holder.State = ComHolderState.Note;
            holder.HoldText += L("・持っている");
            holder.Note = F($"自分で Release している（作る {creates} / Release {releases}）。ComPtr にすると、Release 忘れ・二重 Release が起きない。");
        }
        else if (releases > 0)
        {
            holder.State = ComHolderState.Note;
            holder.HoldText += L("・持っている？");
            holder.Note = L("Release しているが、作っている所が見つからない。受け取ったときに AddRef しているか確認（していなければ二重 Release）。");
        }
        else
        {
            holder.State = ComHolderState.Ok;
            holder.HoldText += L("・借りている");
            holder.Note = borrows > 0
                ? L("借りている（参照カウントは増やしていない）。持ち主の ComPtr が先に消えると使えなくなるので、持ち主より長く使わない。")
                : L("借りている（作る所も Release も無い）。持ち主より長く使わない。");
        }
    }
}
