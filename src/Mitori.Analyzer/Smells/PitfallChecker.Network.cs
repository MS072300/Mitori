using System.Text.RegularExpressions;
using Mitori.Protocol.Smells;
using static Mitori.Localization.Text;

namespace Mitori.Analyzer.Smells;

internal static partial class PitfallChecker
{
    /// <summary>返事が来るまで戻ってこない通信の呼び出し。</summary>
    private static readonly HashSet<string> BlockingNetwork = new(StringComparer.Ordinal)
    {
        "WinHttpSendRequest", "WinHttpReceiveResponse", "WinHttpReadData", "WinHttpQueryDataAvailable",
        "InternetOpenUrlA", "InternetOpenUrlW", "InternetOpenUrl", "InternetReadFile", "HttpSendRequestA", "HttpSendRequestW", "HttpSendRequest",
        "HttpSendRequestExA", "HttpSendRequestExW", "curl_easy_perform", "URLDownloadToFileA", "URLDownloadToFileW", "URLDownloadToFile",
    };

    private static bool IsNetwork(PitCall call) =>
        call.Name.StartsWith("WinHttp", StringComparison.Ordinal) || call.Name.StartsWith("Internet", StringComparison.Ordinal)
        || call.Name.StartsWith("Http", StringComparison.Ordinal) && !call.User || call.Name.StartsWith("curl_", StringComparison.Ordinal)
        || call.Name.StartsWith("URLDownloadToFile", StringComparison.Ordinal) || IsHttpLibrary(call);

    private static bool IsHttpLibrary(PitCall call) =>
        !call.User && call.Name is "Get" or "Post" or "Put" or "Delete" or "Patch" or "Head" && call.Parent is "cpr" or "Client" or "SSLClient" or "ClientImpl" or "Session";

    private static void CheckNetwork(Input input, List<SmellFinding> findings)
    {
        var network = input.Calls.Where(IsNetwork).ToList();
        if (network.Count == 0)
        {
            return;
        }

        CheckBlocking(input, network, findings);
        CheckCertificates(input, findings);
        CheckPlainHttp(input, findings);
        CheckHandles(network, findings);
    }

    // ---- メインのスレッド・毎フレームで、通信が終わるのを待っている ----

    private static void CheckBlocking(Input input, List<PitCall> network, List<SmellFinding> findings)
    {
        var asyncWinHttp = network.Any(c => c.Name == "WinHttpOpen" && c.Args.Count >= 5
            && (c.Args[4].Contains("WINHTTP_FLAG_ASYNC", StringComparison.Ordinal) || Int(c.Values[4]) is long flags && (flags & 0x10000000) != 0));
        var blocking = network.Where(c => !c.InThread && (BlockingNetwork.Contains(c.Name) || IsHttpLibrary(c)))
            .Where(c => !(asyncWinHttp && c.Name.StartsWith("WinHttp", StringComparison.Ordinal)))
            .ToList();
        if (blocking.Count == 0)
        {
            return;
        }

        var reach = input.Reach;
        foreach (var group in blocking.GroupBy(c => c.Function, StringComparer.Ordinal).Where(g => !reach.ThreadOnly.Contains(g.Key)))
        {
            var first = group.First();
            var inGameLoop = reach.LoopFunctions.Contains(group.Key) && group.Any(c => c.Loop is not null);
            var reached = reach.IsReached(group.Key, out var always);
            SmellLevel level;
            string title;
            string reason;
            if (reached && always && !first.Conditional)
            {
                level = SmellLevel.Problem;
                title = F($"毎フレーム、通信の返事が来るまでゲームを止めている{Where(first)}");
                reason = F($"{first.Name} は返事が来るまで戻ってこない。毎フレーム呼ぶと、1 回の通信（数十 ms〜数秒）ごとに画面が止まる。");
            }
            else if (reached || inGameLoop)
            {
                level = SmellLevel.Warning;
                title = F($"ゲームの途中で、通信の返事が来るまでゲームを止めている{Where(first)}");
                reason = F($"{first.Name} は返事が来るまで戻ってこない。ゲームループから呼ばれるので、通信の間（数十 ms〜タイムアウトまで数十秒）画面も入力も止まる。");
            }
            else
            {
                level = SmellLevel.Info;
                title = F($"通信の返事が来るまで待っている（起動・終了のときなど）{Where(first)}");
                reason = F($"{first.Name} は返事が来るまで戻ってこない。ゲームループの外なので毎フレームではないが、つながらないときはタイムアウトまで起動が止まる。");
            }

            reason += F($"別のスレッド（std::thread・std::async）で通信して、結果だけをメインのスレッドで受け取る。WinHTTP なら WinHttpOpen に WINHTTP_FLAG_ASYNC を付けて、コールバックで受け取る方法もある。");
            if (reached)
            {
                reason += F($"（呼ばれ方: {reach.PathTo(group.Key)}）");
            }

            findings.Add(Finding(
                level,
                SmellCategories.Network,
                title,
                reason,
                first,
                $"net-block|{FileOf(first)}|{first.FunctionName}",
                group.Select(c => (L("待つ所"), (PitEvent)c))));
        }
    }

    // ---- 証明書を確かめていない ----

    private static void CheckCertificates(Input input, List<SmellFinding> findings)
    {
        // DWORD flags = SECURITY_FLAG_IGNORE_…; WinHttpSetOption(…, WINHTTP_OPTION_SECURITY_FLAGS, &flags, …) のように、変数を通して渡している。
        var setsFlags = input.Calls.Any(c => c.Name.Contains("SetOption", StringComparison.Ordinal) && c.Args.Any(a => a.Contains("SECURITY_FLAGS", StringComparison.Ordinal)));
        if (setsFlags)
        {
            foreach (var e in input.Vars.Where(v => v.Init.Contains("SECURITY_FLAG_IGNORE", StringComparison.Ordinal)).Cast<PitEvent>()
                .Concat(input.Assigns.Where(a => a.Rhs.Contains("SECURITY_FLAG_IGNORE", StringComparison.Ordinal))))
            {
                findings.Add(CertificateFinding(e));
            }
        }

        foreach (var call in input.Calls)
        {
            var args = string.Join(" ", call.Args);
            var off = call.Name is "WinHttpSetOption" or "InternetSetOptionA" or "InternetSetOptionW" or "InternetSetOption" && args.Contains("SECURITY_FLAG_IGNORE", StringComparison.Ordinal)
                || args.Contains("INTERNET_FLAG_IGNORE_CERT_", StringComparison.Ordinal) && IsNetwork(call)
                || call.Name == "curl_easy_setopt" && call.Args.Count >= 3 && Regex.IsMatch(call.Args[1], "SSL_VERIFY(PEER|HOST)") && (Int(call.Values[2]) == 0 || Regex.IsMatch(call.Args[2], @"^(0L?|false|FALSE)$"))
                || call.Name is "VerifySsl" or "enable_server_certificate_verification" && call.Args.Count >= 1 && Regex.IsMatch(call.Args[0], @"^(false|0)$");
            if (off)
            {
                findings.Add(CertificateFinding(call));
            }
        }
    }

    private static SmellFinding CertificateFinding(PitEvent at) =>
            Finding(
                SmellLevel.Problem,
                SmellCategories.Network,
                F($"HTTPS の証明書の確認を切っている{Where(at)}"),
                F($"証明書を確かめないと、通信の途中に割り込んだ人（公衆 Wi-Fi など）が、本物のサーバーのふりをして中身を読んだり書き換えたりできる。HTTPS にしている意味が無くなる。開発中のサーバーの証明書のエラーを消すためなら、Debug ビルドの間だけにするか、正しい証明書を使う。"),
                at,
                $"net-cert|{FileOf(at)}|{at.FunctionName}",
                new[] { (L("切っている所"), at) });

    // ---- http:// で通信している ----

    private static void CheckPlainHttp(Input input, List<SmellFinding> findings)
    {
        foreach (var literal in input.Literals.Where(l => l.Kind == "url" && l.Value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)))
        {
            if (Regex.IsMatch(literal.Value, @"(?i)^http://(localhost|127\.|0\.0\.0\.0|\[::1\]|192\.168\.|10\.|schemas\.|www\.w3\.org)"))
            {
                continue;
            }

            findings.Add(Finding(
                SmellLevel.Warning,
                SmellCategories.Network,
                F($"暗号化しない http:// で通信している（{literal.Value}）"),
                L("http:// の中身は、通り道のだれでも読める・書き換えられる。スコアやユーザー名を送るなら https:// にする（WinHTTP なら WinHttpOpenRequest に WINHTTP_FLAG_SECURE）。"),
                literal,
                $"net-http|{literal.Value}",
                new[] { (L("書いた所"), (PitEvent)literal) }));
        }
    }

    // ---- ハンドルを閉じていない ----

    private static void CheckHandles(List<PitCall> network, List<SmellFinding> findings)
    {
        var families = new[]
        {
            (Open: new[] { "WinHttpOpen", "WinHttpConnect", "WinHttpOpenRequest" }, Close: "WinHttpCloseHandle"),
            (Open: new[] { "InternetOpenA", "InternetOpenW", "InternetOpen", "InternetConnectA", "InternetConnectW", "InternetOpenUrlA", "InternetOpenUrlW", "HttpOpenRequestA", "HttpOpenRequestW" }, Close: "InternetCloseHandle"),
            (Open: new[] { "curl_easy_init" }, Close: "curl_easy_cleanup"),
        };
        foreach (var (open, close) in families)
        {
            var opens = network.Where(c => open.Contains(c.Name)).ToList();
            if (opens.Count == 0 || network.Any(c => c.Name == close))
            {
                continue;
            }

            findings.Add(Finding(
                SmellLevel.Problem,
                SmellCategories.Network,
                F($"{opens[0].Name} で開いたハンドルを、{close} で閉じる所がどこにも無い"),
                F($"開いたハンドルは {close} で閉じるまで、ソケットやメモリを持ったまま。通信するたびに増え、そのうち通信できなくなる・メモリが増え続ける。開いた順と逆に（リクエスト → 接続 → セッション）閉じる。エラーで途中で戻る所でも閉じる（デストラクタで閉じるクラスにすると漏れない）。"),
                opens[0],
                $"net-close|{close}",
                opens.Select(c => (L("開いた所"), (PitEvent)c))));
        }
    }

    // ---- API キーをソースに書いている ----

    private static void CheckSecrets(Input input, List<SmellFinding> findings)
    {
        foreach (var literal in input.Literals.Where(l => l.Kind == "secret"))
        {
            var finding = Finding(
                SmellLevel.Problem,
                SmellCategories.Network,
                F($"API キー・パスワードらしい文字列（{literal.Value}）をソースに直接書いている{((literal.Variable.Length > 0 ? Paren(literal.Variable) : ""))}"),
                F($"ソースに書いたキーは、git に上げた時点で履歴に残り、提出物や exe からも読める。知った人があなたのキーで API を使える（料金がかかる・止められる）。キーは git に入れない設定ファイル（.gitignore に書く）や環境変数から読む。もう上げてしまったなら、そのキーは無効にして作り直す。"),
                literal,
                $"secret|{FileOf(literal)}|{literal.Variable}|{literal.Value}",
                Array.Empty<(string, PitEvent)>());
            finding.Evidence.Add(new Mitori.Protocol.Smells.SmellEvidence { Kind = L("書いた所"), Text = L("（中身は表示しない）"), Location = literal.Location });
            findings.Add(finding);
        }
    }
}
