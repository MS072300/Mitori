using System.IO.Pipes;
using Mitori.Analyzer;
using Mitori.Analyzer.Clang;
using Mitori.Protocol;
using StreamJsonRpc;

// 使い方:
//   Mitori.Analyzer.exe --pipe <名前>         … VS 拡張機能から起動される。名前付きパイプで JSON-RPC を話す。
//   Mitori.Analyzer.exe parse <file> [args…]  … 動作確認用。1 ファイルを解析して結果を表示する。
//                                             args は clang-cl 形式（/std:c++20 /I dir /DNAME など）。
//   Mitori.Analyzer.exe refs <file> <行> <列> [args…]
//                                           … 動作確認用。その位置のシンボルの参照を表示する。2 回実行して再解析の速さも見る。
//   Mitori.Analyzer.exe class <file> <行> <列> [args…]
//                                           … 動作確認用。その位置のクラスを中心にしたクラス図を、文字で表示する。
//   Mitori.Analyzer.exe inspect <file> <行> <列> [args…]
//                                           … 動作確認用。その位置のクラスの仮想関数（オーバーライド）とメモリ配置を表示する。
//   Mitori.Analyzer.exe calls <file> <行> <列> [args…]
//                                           … 動作確認用。その位置の関数の呼び出しグラフを、文字と Mermaid で表示する。
//   Mitori.Analyzer.exe flow <file> <行> <列> [args…]
//                                           … 動作確認用。その位置の関数のフローチャートと、ファイルの関数の複雑度を表示する。
//   Mitori.Analyzer.exe states <file> <行> <列> [args…]
//                                           … 動作確認用。その位置の enum（決まらなければ遷移のいちばん多い enum）の状態遷移図を表示する。
//                                             MITORI_ENUM=名前の一部 で enum を選ぶ。MITORI_JSON=ファイル で図を JSON にも書き出す。
//   Mitori.Analyzer.exe includes <file> [args…]
//                                           … 動作確認用。そのファイルの #include グラフを表示する（上の段は index で索引があるときだけ）。
//   Mitori.Analyzer.exe index <フォルダ> <file> <行> <列> [args…]
//                                           … 動作確認用。フォルダの .cpp すべてで索引を作り（2 回実行すると保存した索引を使う）、
//                                             その位置で追跡・クラス図・仮想関数・呼び出しグラフを、ほかのファイルも含めて表示する。
//   Mitori.Analyzer.exe gpu <フォルダ> [args…]
//                                           … 動作確認用。フォルダの .cpp で索引を作り、フォルダの下のシェーダーの cbuffer・StructuredBuffer を
//                                             C++ の構造体と比べる。MITORI_GPU=名前の一部（* なら全部）で行まで、MITORI_COM=1 で代わりに COM の持ち方を表示する。
//                                             MITORI_PIPE=関数名の一部（* なら全部）で代わりにパイプライン（ルートシグネチャ・入力レイアウト・出力）の突き合わせを表示する。
//                                             MITORI_FRAME=1 で代わりに毎フレームの重い処理を表示する（* なら道すじも）。
//                                             MITORI_SMELLS=1 で代わりに気になる所（delete し忘れ・ファイル名・読むファイル・ゴミ）を表示する
//                                             （フォルダの .vcxproj も読む。* なら理由と根拠も）。
//                                             MITORI_ZIP=<zip のパス> で代わりに提出用の zip を作る。
//                                             MITORI_NAN=<ファイル>|<行>|<式> で代わりに NaN の出どころを表示する。
//                                             MITORI_CHANGES=HEAD（か HEAD~1）で代わりに変更の図を表示する。
//                                             MITORI_SEQ=<ファイル>|<行>|<列> で代わりにシーケンス図、MITORI_NS=<ファイル>|<行> で N-S チャート、
//                                             MITORI_STRUCT=*（か始める関数の名前）で構造図、MITORI_FOLDERS=1（か 2・外も出すなら 1+）でフォルダの依存図を表示する。
//                                             MITORI_LISTS=* で代わりに一覧（input,collision,imgui,tuning,scene をカンマで選べる）を表示する。
//                                             MITORI_PITDUMP=呼び出しの名前の一部（* なら数だけ）で、描画・メモリ・通信の判定の材料をそのまま表示する（開発用）。
//
// 通信に標準入出力ではなく名前付きパイプを使う理由:
//   .NET Framework (VS 側) が標準入力に書くとき、コンソールの設定によっては先頭に BOM (EF BB BF) が付き、
//   JSON-RPC のヘッダが壊れる。パイプなら文字コードの影響を受けない、ただのバイト列の通信路になる。
//   ついでに、標準出力・標準エラーはログに自由に使える（VS 側で出力ウィンドウに転送される）。

Console.OutputEncoding = System.Text.Encoding.UTF8;

if (args.Length >= 2 && args[0] == "parse")
{
    return await ParseCommand.RunAsync(args[1], args.Skip(2).ToList());
}

if (args.Length >= 4 && args[0] == "refs")
{
    return await ReferencesCommand.RunAsync(args[1], int.Parse(args[2]), int.Parse(args[3]), args.Skip(4).ToList());
}

if (args.Length >= 4 && args[0] == "class")
{
    return await ClassDiagramCommand.RunAsync(args[1], int.Parse(args[2]), int.Parse(args[3]), args.Skip(4).ToList());
}

if (args.Length >= 4 && args[0] == "inspect")
{
    return await InspectCommand.RunAsync(args[1], int.Parse(args[2]), int.Parse(args[3]), args.Skip(4).ToList());
}

if (args.Length >= 4 && args[0] == "calls")
{
    using var service = new AnalyzerService();
    var parse = new ParseRequest { FilePath = args[1], Arguments = new CompileArguments { AdditionalArguments = args.Skip(4).ToList() } };
    return await CallGraphCommand.RunAsync(service, parse, int.Parse(args[2]), int.Parse(args[3])) ? 0 : 1;
}

if (args.Length >= 4 && args[0] == "flow")
{
    using var service = new AnalyzerService();
    var parse = new ParseRequest { FilePath = args[1], Arguments = new CompileArguments { AdditionalArguments = args.Skip(4).ToList() } };
    return await FlowCommand.RunAsync(service, parse, int.Parse(args[2]), int.Parse(args[3])) ? 0 : 1;
}

if (args.Length >= 4 && args[0] == "states")
{
    using var service = new AnalyzerService();
    var parse = new ParseRequest { FilePath = args[1], Arguments = new CompileArguments { AdditionalArguments = args.Skip(4).ToList() } };
    return await StateMachineCommand.RunAsync(service, parse, int.Parse(args[2]), int.Parse(args[3])) ? 0 : 1;
}

if (args.Length >= 2 && args[0] == "includes")
{
    using var service = new AnalyzerService();
    var parse = new ParseRequest { FilePath = args[1], Arguments = new CompileArguments { AdditionalArguments = args.Skip(2).ToList() } };
    return await IncludeCommand.RunAsync(service, parse) ? 0 : 1;
}

if (args.Length >= 5 && args[0] == "index")
{
    return await IndexCommand.RunAsync(args[1], args[2], int.Parse(args[3]), int.Parse(args[4]), args.Skip(5).ToList());
}

if (args.Length >= 2 && args[0] == "gpu")
{
    return await GpuCommand.RunAsync(args[1], args.Skip(2).ToList());
}

if (args.Length >= 2 && args[0] == "--pipe")
{
    return await ServeAsync(args[1]);
}

Console.Error.WriteLine("使い方: Mitori.Analyzer.exe --pipe <名前> | parse <file> [clang-cl の引数…]");
return 1;

static async Task<int> ServeAsync(string pipeName)
{
    Console.Error.WriteLine($"Mitori.Analyzer 起動 (pid {Environment.ProcessId}, {ClangEnvironment.Version})");

    await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
    await pipe.ConnectAsync(timeout: 10_000);

    using var service = new AnalyzerService();
    using var rpc = JsonRpc.Attach(pipe, service);

    // VS が終了する（またはパイプを閉じる）と Completion が終わり、このプロセスも終了する。
    try
    {
        await rpc.Completion;
    }
    catch (Exception e)
    {
        Console.Error.WriteLine($"通信が切れました: {e.Message}");
    }

    return 0;
}

internal static class ParseCommand
{
    public static async Task<int> RunAsync(string file, List<string> extraArgs)
    {
        var service = new AnalyzerService();
        var info = await service.GetInfoAsync(CancellationToken.None);
        Console.WriteLine($"clang: {info.ClangVersion}");
        Console.WriteLine($"resource-dir: {info.ResourceDirectory ?? "(見つかりません)"}");

        var request = new ParseRequest
        {
            FilePath = file,
            Arguments = new CompileArguments { AdditionalArguments = extraArgs },
        };

        var result = await service.ParseFileAsync(request, CancellationToken.None);

        Console.WriteLine($"引数: {string.Join(" ", result.ClangArguments)}");
        Console.WriteLine($"時間: {result.ElapsedMilliseconds:F0} ms");

        if (!result.Succeeded)
        {
            Console.WriteLine($"失敗: {result.FailureMessage}");
            return 1;
        }

        foreach (var d in result.Diagnostics)
        {
            Console.WriteLine($"{d.Location?.ToString() ?? "(位置なし)"}: {d.Severity.ToString().ToLowerInvariant()}: {d.Message}");
        }

        var errors = result.Diagnostics.Count(d => d.Severity >= DiagnosticSeverity.Error);
        Console.WriteLine($"エラー {errors} 件 / 診断 {result.Diagnostics.Count} 件 / 宣言 {result.Declarations.Count} 件");

        foreach (var s in result.Declarations)
        {
            Console.WriteLine($"  {s.Kind,-14} {s.QualifiedName}  {(s.IsDefinition ? "[定義]" : "")}  line {s.Location?.Line}");
        }

        return errors == 0 ? 0 : 2;
    }
}

internal static class ClassDiagramCommand
{
    /// <summary>MITORI_DEPS: 1 = 中心のクラスに関わる依存の線、2 = すべての依存の線。</summary>
    public static Mitori.Protocol.Graphs.DependencyLines DependencyOption() => Environment.GetEnvironmentVariable("MITORI_DEPS") switch
    {
        "1" => Mitori.Protocol.Graphs.DependencyLines.Center,
        "2" => Mitori.Protocol.Graphs.DependencyLines.All,
        _ => Mitori.Protocol.Graphs.DependencyLines.None,
    };

    public static async Task<int> RunAsync(string file, int line, int column, List<string> extraArgs)
    {
        using var service = new AnalyzerService();
        var request = new Mitori.Protocol.Graphs.ClassDiagramRequest
        {
            Parse = new ParseRequest { FilePath = file, Arguments = new CompileArguments { AdditionalArguments = extraArgs } },
            Line = line,
            Column = column,
            Style = Environment.GetEnvironmentVariable("MITORI_STYLE") == "code"
                ? Mitori.Protocol.Graphs.ClassDiagramStyle.Code
                : Mitori.Protocol.Graphs.ClassDiagramStyle.Simple,
            Dependencies = DependencyOption(),
        };

        var result = await service.GetClassDiagramAsync(request, CancellationToken.None);
        Console.WriteLine($"{result.ElapsedMilliseconds:F0} ms / 解析エラー {result.ParseErrorCount} / 打ち切り {result.Truncated}");
        if (!result.Succeeded || result.Graph is null)
        {
            Console.WriteLine($"失敗: {result.Message}");
            return 1;
        }

        Console.WriteLine(result.Graph.Title);
        foreach (var node in result.Graph.Nodes)
        {
            var attributes = string.Join(" ", node.Attributes.Select(a => $"{a.Key}={a.Value}"));
            Console.WriteLine($"[{node.Label}] {attributes}  {node.Location}");
            foreach (var section in node.Sections)
            {
                Console.WriteLine("  ----");
                foreach (var item in section)
                {
                    Console.WriteLine("  " + item);
                }
            }
        }

        var names = result.Graph.Nodes.ToDictionary(n => n.Id, n => n.Label);
        foreach (var edge in result.Graph.Edges)
        {
            Console.WriteLine($"{names[edge.SourceId]} --{edge.Kind}--> {names[edge.TargetId]}  {edge.Label}  @{edge.Location}");
            Console.WriteLine("    " + edge.Description?.Replace("\n", "\n    "));
        }

        foreach (var node in result.Graph.Nodes)
        {
            await ClassDetailsCommand.PrintAsync(service, request.Parse, node.Id);
        }

        Console.WriteLine("--- Mermaid");
        Console.Write(Mitori.Protocol.Graphs.MermaidWriter.Write(result.Graph));
        return 0;
    }
}

internal static class IndexCommand
{
    public static async Task<int> RunAsync(string folder, string file, int line, int column, List<string> extraArgs)
    {
        using var service = new AnalyzerService();
        var arguments = new CompileArguments { AdditionalArguments = extraArgs };
        var files = Directory.EnumerateFiles(folder, "*.cpp", SearchOption.AllDirectories)
            .Select(f => new Mitori.Protocol.Indexing.IndexFile { FilePath = f, Arguments = arguments })
            .ToList();

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var status = await service.UpdateProjectIndexAsync(
            new Mitori.Protocol.Indexing.ProjectIndexRequest { SolutionPath = Path.Combine(Path.GetFullPath(folder), "cli.sln"), Files = files },
            CancellationToken.None);

        // 索引ができるまで待つ（VS では待たずに使える。できた分から結果に足される）。
        while (status.IndexedFiles + status.FailedFiles < status.TotalFiles || status.IsRunning)
        {
            await Task.Delay(200);
            status = await service.GetIndexStatusAsync(CancellationToken.None);
        }

        Console.WriteLine($"索引: {status.IndexedFiles} / {status.TotalFiles} ファイル（失敗 {status.FailedFiles}）/ クラス {status.ClassCount} / 参照 {status.ReferenceCount} / {stopwatch.ElapsedMilliseconds} ms");

        var parse = new ParseRequest { FilePath = file, Arguments = arguments };
        var references = await service.FindReferencesAsync(new FindReferencesRequest { Parse = parse, Line = line, Column = column }, CancellationToken.None);
        Console.WriteLine($"--- 追跡: {references.Target?.QualifiedName ?? references.Message}  {references.Scope}");
        foreach (var r in references.References)
        {
            Console.WriteLine($"  {r.Kind,-11} {Path.GetFileName(r.Location.FilePath)}({r.Location.Line},{r.Location.Column})  [{r.ContainerName}]  {r.LineText}");
        }

        var diagram = await service.GetClassDiagramAsync(
            new Mitori.Protocol.Graphs.ClassDiagramRequest { Parse = parse, Line = line, Column = column, Dependencies = ClassDiagramCommand.DependencyOption() }, CancellationToken.None);
        Console.WriteLine($"--- クラス図: {diagram.Graph?.Title ?? diagram.Message}  {diagram.Scope}");
        if (diagram.Graph is { } graph)
        {
            var names = graph.Nodes.ToDictionary(n => n.Id, n => n.Label);
            foreach (var edge in graph.Edges)
            {
                Console.WriteLine($"  {names[edge.SourceId]} --{edge.Kind}--> {names[edge.TargetId]}  {edge.Label}");
                Console.WriteLine("      " + edge.Description?.Replace("\n", "\n      "));
            }

            foreach (var node in graph.Nodes)
            {
                await ClassDetailsCommand.PrintAsync(service, parse, node.Id);
            }
        }

        var inspection = await service.InspectClassAsync(
            new Mitori.Protocol.Classes.ClassInspectionRequest { Parse = parse, Line = line, Column = column }, CancellationToken.None);
        Console.WriteLine($"--- 仮想関数: {inspection.ClassName} {inspection.Message}  {inspection.Scope}");
        foreach (var f in inspection.VirtualFunctions)
        {
            Console.WriteLine($"  {f.Name,-20} {f.State,-12} 派生での上書き=[{string.Join(", ", f.Overriders.Select(o => $"{o.ClassName}@{Path.GetFileName(o.Location?.FilePath)}"))}]");
        }

        foreach (var w in inspection.Warnings)
        {
            Console.WriteLine($"  注意: {w.Message}");
        }

        await CallGraphCommand.RunAsync(service, parse, line, column);
        await FlowCommand.RunAsync(service, parse, line, column);
        await IncludeCommand.RunAsync(service, parse);

        if (diagram.Graph is { } classGraph)
        {
            Console.WriteLine("--- クラス図の Mermaid");
            Console.Write(Mitori.Protocol.Graphs.MermaidWriter.Write(classGraph));
        }

        return 0;
    }
}

/// <summary>gpu &lt;フォルダ&gt; [clang-cl の引数…]: フォルダの .cpp で索引を作り、フォルダの下のシェーダーのバッファと比べる。</summary>
internal static class GpuCommand
{
    public static async Task<int> RunAsync(string folder, List<string> extraArgs)
    {
        using var service = new AnalyzerService();
        var arguments = new CompileArguments { AdditionalArguments = extraArgs };
        var files = Directory.EnumerateFiles(folder, "*.cpp", SearchOption.AllDirectories)
            .Select(f => new Mitori.Protocol.Indexing.IndexFile { FilePath = f, Arguments = arguments })
            .ToList();
        var status = await service.UpdateProjectIndexAsync(
            new Mitori.Protocol.Indexing.ProjectIndexRequest { SolutionPath = Path.Combine(Path.GetFullPath(folder), "cli.sln"), Files = files },
            CancellationToken.None);
        while (status.IndexedFiles + status.FailedFiles < status.TotalFiles || status.IsRunning)
        {
            await Task.Delay(200);
            status = await service.GetIndexStatusAsync(CancellationToken.None);
        }

        // 開発用: 「エラーは出ないけど動きがおかしい」の材料をそのまま出す（MITORI_PITDUMP=呼び出しの名前の一部。* なら数だけ）。
        if (Environment.GetEnvironmentVariable("MITORI_PITDUMP") is { Length: > 0 } pitDump)
        {
            var pit = service.Project.PitfallFacts;
            var calls = pit.SelectMany(f => f.Calls).ToList();
            Console.WriteLine($"--- 材料: 呼び出し {calls.Count}・代入 {pit.Sum(f => f.Assigns.Count)}・変数 {pit.Sum(f => f.Vars.Count)}・文字列 {pit.Sum(f => f.Literals.Count)}");
            foreach (var group in calls.GroupBy(c => c.Name).OrderByDescending(g => g.Count()).Take(pitDump == "*" ? 80 : 0))
            {
                Console.WriteLine($"  {group.Count(),5} {group.Key} ({group.First().Parent})");
            }

            if (pitDump != "*")
            {
                foreach (var c in calls.Where(c => c.Name.Contains(pitDump, StringComparison.OrdinalIgnoreCase)).Take(60))
                {
                    Console.WriteLine($"  [{c.FunctionName} #{c.Order}{(c.Loop is null ? "" : " loop")}{(c.Conditional ? " if" : "")}] {c.Receiver}->{c.Name}({string.Join(" | ", c.Args)}) vals=[{string.Join(",", c.Values)}] {c.Extra}  {Path.GetFileName(c.Location?.FilePath)}:{c.Location?.Line}");
                }

                foreach (var a in pit.SelectMany(f => f.Assigns).Where(a => (a.Lhs + a.Rhs).Contains(pitDump, StringComparison.OrdinalIgnoreCase)).Take(40))
                {
                    Console.WriteLine($"  = [{a.FunctionName} #{a.Order}] {a.Lhs} {a.Op} {a.Rhs}  root={a.Root}:{a.RootType} val={a.Value}  {Path.GetFileName(a.Location?.FilePath)}:{a.Location?.Line}");
                }

                foreach (var l in pit.SelectMany(f => f.Literals).Take(20))
                {
                    Console.WriteLine($"  \" [{l.Kind}] {l.Value} var={l.Variable}  {Path.GetFileName(l.Location?.FilePath)}:{l.Location?.Line}");
                }
            }

            return 0;
        }

        if (Environment.GetEnvironmentVariable("MITORI_SEQ") is { Length: > 0 } seq && seq.Split('|') is { Length: 3 } seqParts)
        {
            var sequence = await service.GetSequenceDiagramAsync(new Mitori.Protocol.Graphs.SequenceDiagramRequest
            {
                Parse = new ParseRequest { FilePath = Path.GetFullPath(seqParts[0]), Arguments = arguments },
                Line = int.Parse(seqParts[1]),
                Column = int.Parse(seqParts[2]),
                Depth = int.TryParse(Environment.GetEnvironmentVariable("MITORI_DEPTH"), out var seqDepth) ? seqDepth : 2,
            }, CancellationToken.None);
            Console.WriteLine($"--- {sequence.Title} {sequence.Message}  矢印 {sequence.Messages.Count}・省略 {sequence.HiddenTrivialCount}{(sequence.Truncated ? "・打ち切り" : "")}  {sequence.ElapsedMilliseconds:F0} ms");
            var names = sequence.Lifelines.ToDictionary(l => l.Id, l => l.Name.Length > 0 ? $"{l.Name}:{l.TypeName}" : l.TypeName);
            Console.WriteLine("    縦線: " + string.Join(" | ", sequence.Lifelines.Select(l => names[l.Id])));
            foreach (var m in sequence.Messages)
            {
                Console.WriteLine($"  {new string(' ', m.Depth * 2)}{m.Number} {names[m.From]} → {names[m.To]}  {(m.InLoop ? "↻" : "")}{(m.Conditional ? "◇" : "")}{m.Name}()  [~{m.EndIndex}] {m.NotExpanded}  // {m.Text}");
            }

            return 0;
        }

        if (Environment.GetEnvironmentVariable("MITORI_NS") is { Length: > 0 } ns && ns.Split('|') is { Length: 2 } nsParts)
        {
            var flow = await service.GetFlowchartAsync(new Mitori.Protocol.Graphs.FlowchartRequest
            {
                Parse = new ParseRequest { FilePath = Path.GetFullPath(nsParts[0]), Arguments = arguments },
                Line = int.Parse(nsParts[1]),
                Column = 1,
            }, CancellationToken.None);
            Console.WriteLine($"--- N-S チャート: {flow.Graph?.Title ?? flow.Message}");
            void Print(List<Mitori.Protocol.Graphs.NsBlock> blocks, string indent)
            {
                foreach (var block in blocks)
                {
                    Console.WriteLine($"{indent}[{block.Kind} {block.FirstLine}-{block.LastLine}] {block.Text.Replace("\n", " / ")}");
                    Print(block.Body, indent + "  | ");
                    foreach (var branch in block.Branches)
                    {
                        Console.WriteLine($"{indent}  <{branch.Label}>");
                        Print(branch.Blocks, indent + "    ");
                    }
                }
            }

            Print(flow.NsChart, "  ");
            return 0;
        }

        if (Environment.GetEnvironmentVariable("MITORI_STRUCT") is { Length: > 0 } structRoot)
        {
            var chart = await service.GetStructureChartAsync(new Mitori.Protocol.Graphs.StructureChartRequest
            {
                RootName = structRoot == "*" ? "" : structRoot,
                Depth = int.TryParse(Environment.GetEnvironmentVariable("MITORI_DEPTH"), out var structDepth) ? structDepth : 3,
            }, CancellationToken.None);
            Console.WriteLine($"--- 構造図: {chart.Graph?.Title ?? chart.Message}  省略 {chart.HiddenTrivialCount}{(chart.Truncated ? "・打ち切り" : "")}  {chart.ElapsedMilliseconds:F0} ms");
            if (chart.Graph is { } structure)
            {
                var labels = structure.Nodes.ToDictionary(n => n.Id, n => n.Label.Replace("\n", " "));
                foreach (var edge in structure.Edges)
                {
                    Console.WriteLine($"  {labels[edge.SourceId]} --{edge.Label}--> {labels[edge.TargetId]}");
                }
            }

            return 0;
        }

        if (Environment.GetEnvironmentVariable("MITORI_FOLDERS") is { Length: > 0 } folderDepth)
        {
            var sln = Directory.EnumerateFiles(folder, "*.sln").FirstOrDefault() ?? Path.GetFullPath(folder);
            var folders = await service.GetFolderGraphAsync(new Mitori.Protocol.Graphs.FolderGraphRequest
            {
                SolutionFile = sln,
                Depth = int.Parse(folderDepth.TrimEnd('+')),
                ShowOutside = folderDepth.EndsWith("+", StringComparison.Ordinal),
            }, CancellationToken.None);
            Console.WriteLine($"--- フォルダの依存: {folders.Message}  {folders.ElapsedMilliseconds:F0} ms");
            if (folders.Graph is { } folderGraph)
            {
                foreach (var node in folderGraph.Nodes)
                {
                    Console.WriteLine($"  [{node.Attributes.GetValueOrDefault("change") ?? ""}] {node.Label.Replace("\n", " ")}");
                }

                foreach (var edge in folderGraph.Edges)
                {
                    Console.WriteLine($"  {edge.SourceId} --{edge.Label}--> {edge.TargetId}");
                }
            }

            folders.Cycles.ForEach(c => Console.WriteLine("  循環: " + c));
            return 0;
        }

        if (Environment.GetEnvironmentVariable("MITORI_NAN") is { Length: > 0 } nan && nan.Split('|') is { Length: 3 } nanParts)
        {
            var nanResult = await service.FindNanSourcesAsync(new Mitori.Protocol.Numbers.NanSourceRequest
            {
                Location = new Mitori.Protocol.SourceLocation { FilePath = Path.GetFullPath(nanParts[0]), Line = int.Parse(nanParts[1]) },
                Expression = nanParts[2],
            }, CancellationToken.None);
            Console.WriteLine($"--- NaN の出どころ: {nanResult.Message}");
            foreach (var row in nanResult.Rows)
            {
                Console.WriteLine($"  [{row.Kind}] {row.FunctionName}  {Path.GetFileName(row.Location?.FilePath)}:{row.Location?.Line}  {row.Text}{(row.Risk.Length > 0 ? "\n        ※" + row.Risk : "")}");
            }

            return 0;
        }

        if (Environment.GetEnvironmentVariable("MITORI_CHANGES") is { Length: > 0 } changeBase)
        {
            var sln = Directory.EnumerateFiles(folder, "*.sln").FirstOrDefault() ?? folder;
            var changes = await service.GetChangeGraphAsync(new Mitori.Protocol.Graphs.ChangeGraphRequest { SolutionFile = sln, Base = changeBase }, CancellationToken.None);
            Console.WriteLine($"--- 変更の図: {changes.Message}  {changes.ElapsedMilliseconds:F0} ms");
            changes.ChangedFunctions.ForEach(c => Console.WriteLine("    変えた: " + c));
            changes.OutsideFunctions.ForEach(c => Console.WriteLine("    関数の外: " + c));
            if (changes.Graph is { } changeGraph)
            {
                foreach (var node in changeGraph.Nodes)
                {
                    Console.WriteLine($"    [{node.Attributes.GetValueOrDefault("change") ?? node.Attributes["role"]}] {node.Label}  {node.Attributes["detail"]}");
                }

                Console.WriteLine($"    矢印 {changeGraph.Edges.Count} 本");
            }

            return 0;
        }

        if (Environment.GetEnvironmentVariable("MITORI_LISTS") is { Length: > 0 } listKinds)
        {
            var lists = await service.GetProjectListsAsync(new Mitori.Protocol.Smells.ProjectListRequest(), CancellationToken.None);
            Console.WriteLine($"--- 一覧: {lists.Message}  {lists.ElapsedMilliseconds:F0} ms");
            foreach (var row in lists.Rows.Where(r => listKinds == "*" || listKinds.Split(',').Contains(r.Kind)))
            {
                var place = row.Location is { } at ? $"{Path.GetFileName(at.FilePath)}:{at.Line}" : "";
                Console.WriteLine($"{(row.IsWarning ? "!" : " ")} [{row.Kind}] {row.Group} | {row.Name} | {row.Detail} | {row.Extra}  {place}{(row.Note.Length > 0 ? "  ※" + row.Note : "")}");
            }

            if (lists.SceneGraph is { } scenes)
            {
                Console.WriteLine($"    シーン {scenes.Nodes.Count} 個: " + string.Join(", ", scenes.Edges.Select(e => $"{e.SourceId[6..]}→{e.TargetId[6..]}{(e.Label is { } l ? $"[{l}]" : "")}")));
            }

            return 0;
        }

        if (Environment.GetEnvironmentVariable("MITORI_ZIP") is { Length: > 0 } zipPath)
        {
            var zipRequest = new Mitori.Protocol.Smells.SubmissionZipRequest { OutputPath = Path.GetFullPath(zipPath) };
            foreach (var project in Directory.EnumerateFiles(folder, "*.vcxproj", SearchOption.TopDirectoryOnly))
            {
                zipRequest.Projects.Add(new Mitori.Protocol.Smells.SmellProject { ProjectFile = Path.GetFullPath(project) });
            }

            var zip = await service.CreateSubmissionZipAsync(zipRequest, CancellationToken.None);
            Console.WriteLine($"--- 提出用 zip: {zip.Message}（{zip.Root}）");
            zip.Skipped.ForEach(s => Console.WriteLine("    入れない: " + s));
            zip.Outside.ForEach(s => Console.WriteLine("    zip の外: " + s));
            return 0;
        }

        if (Environment.GetEnvironmentVariable("MITORI_SMELLS") is { } smells)
        {
            var request = new Mitori.Protocol.Smells.SmellRequest();
            foreach (var project in Directory.EnumerateFiles(folder, "*.vcxproj", SearchOption.TopDirectoryOnly))
            {
                request.Projects.Add(new Mitori.Protocol.Smells.SmellProject { ProjectFile = Path.GetFullPath(project) });
            }

            var check = await service.CheckSmellsAsync(request, CancellationToken.None);
            Console.WriteLine($"--- 気になる所: {check.Message}  {check.ElapsedMilliseconds:F0} ms");
            Console.WriteLine("    " + (check.Scope ?? "").Replace("\n", "\n    "));
            foreach (var f in check.Findings)
            {
                var mark = f.Level switch { Mitori.Protocol.Smells.SmellLevel.Problem => "×", Mitori.Protocol.Smells.SmellLevel.Warning => "!", _ => "・" };
                var place = f.Location is { } at ? $"{Path.GetFileName(at.FilePath)}:{at.Line}" : f.Path ?? "";
                Console.WriteLine($"{mark} [{f.Category}] {f.Title}{(f.IsGuess ? "（推定）" : "")}  {place}");
                if (smells == "*")
                {
                    Console.WriteLine($"     {f.Reason}");
                    foreach (var e in f.Evidence.Take(8))
                    {
                        var where = e.Location is { } l ? $"{Path.GetFileName(l.FilePath)}:{l.Line}" : "";
                        Console.WriteLine($"       {e.Kind,-8} {where,-22} {e.Text}");
                    }
                }
            }

            return 0;
        }

        if (Environment.GetEnvironmentVariable("MITORI_COM") is not null)
        {
            var com = await service.GetComHoldersAsync(new Mitori.Protocol.Com.ComHoldersRequest(), CancellationToken.None);
            Console.WriteLine($"--- COM: {com.Message} {com.Scope}  {com.ElapsedMilliseconds:F0} ms");
            foreach (var h in com.Holders)
            {
                Console.WriteLine($"[{h.State}] {h.ClassName}::{h.Member}  {h.Interface}  {h.HoldText}  {h.Note}");
                foreach (var e in h.Evidence.Take(6))
                {
                    Console.WriteLine($"       {e.Kind,-8} {Path.GetFileName(e.Location.FilePath)}:{e.Location.Line}  {e.LineText}");
                }
            }

            return 0;
        }

        if (Environment.GetEnvironmentVariable("MITORI_FRAME") is { } frame)
        {
            var check = await service.CheckFrameCostAsync(new Mitori.Protocol.Performance.FrameCostRequest(), CancellationToken.None);
            Console.WriteLine($"--- 毎フレームの重い処理: {check.Message} {check.Scope}  {check.ElapsedMilliseconds:F0} ms");
            foreach (var root in check.Roots)
            {
                Console.WriteLine($"  根: {root.Function}  {Path.GetFileName(root.Location?.FilePath)}:{root.Location?.Line}  {root.Reason}");
            }

            foreach (var f in check.Findings)
            {
                Console.WriteLine($"[{f.State}] {f.Kind}  {f.Call}  {f.Function}  {Path.GetFileName(f.Location?.FilePath)}:{f.Location?.Line}  毎フレーム={f.EveryFrame} ループ={f.InLoop}");
                Console.WriteLine($"     {f.Text}");
                if (frame == "*")
                {
                    Console.WriteLine("     " + string.Join(" → ", f.Path.Select(s => s.Function + (s.Location is { } at ? $"({Path.GetFileName(at.FilePath)}:{at.Line}{(s.Conditional ? " 条件" : "")}{(s.InLoop ? " ループ" : "")})" : ""))));
                }
            }

            return 0;
        }

        if (Environment.GetEnvironmentVariable("MITORI_PIPE") is { } pipe)
        {
            var check = await service.CheckPipelinesAsync(new Mitori.Protocol.Gpu.PipelineCheckRequest(), CancellationToken.None);
            Console.WriteLine($"--- パイプライン: {check.Message} シェーダー {check.ShaderFileCount} ファイル {check.Scope}  {check.ElapsedMilliseconds:F0} ms");
            foreach (var p in check.Pipelines)
            {
                Console.WriteLine($"[{p.State}] {p.Function}  {Path.GetFileName(p.Location?.FilePath)}:{p.Location?.Line}  {p.ShaderText}  root={p.RootSignatureText}  ×{p.ErrorCount} !{p.WarningCount}");
                Console.WriteLine($"     {p.Summary}");
                if (pipe == "*" || p.Function.Contains(pipe, StringComparison.Ordinal))
                {
                    foreach (var r in p.Rows)
                    {
                        Console.WriteLine($"       {r.State,-7} {r.Section,-10} {r.Cpp,-48} | {r.Shader,-48} {r.Message}  ({Path.GetFileName(r.CppLocation?.FilePath)}:{r.CppLocation?.Line} / {Path.GetFileName(r.ShaderLocation?.FilePath)}:{r.ShaderLocation?.Line})");
                    }
                }
            }

            return 0;
        }

        var result = await service.GetGpuLayoutsAsync(new Mitori.Protocol.Gpu.GpuLayoutRequest(), CancellationToken.None);
        Console.WriteLine($"--- GPU: {result.Message} {result.Scope}  {result.ElapsedMilliseconds:F0} ms");
        var only = Environment.GetEnvironmentVariable("MITORI_GPU");
        foreach (var b in result.Buffers)
        {
            Console.WriteLine($"[{b.State}] {b.Title}  {Path.GetFileName(b.Location?.FilePath)}:{b.Location?.Line}  ×{b.DuplicateCount + 1}  HLSL {b.HlslSize}  ↔ {b.CppName} ({b.CppSize})  {b.MatchReason}");
            Console.WriteLine($"     {b.Summary}");
            if (only is not null && (only == "*" || b.Title.Contains(only, StringComparison.Ordinal)))
            {
                foreach (var r in b.Rows)
                {
                    Console.WriteLine($"       {r.State,-12} {r.Offset,5} {r.Register,-5} {r.Hlsl,-40} | {r.Cpp,-40} {r.Note}");
                }

                Console.WriteLine("       候補: " + string.Join(", ", b.Candidates.Select(c => $"{c.Name}={c.Score}")));
            }
        }

        return 0;
    }
}

internal static class FlowCommand
{
    public static async Task<bool> RunAsync(AnalyzerService service, ParseRequest parse, int line, int column)
    {
        var metrics = await service.GetFunctionMetricsAsync(new Mitori.Protocol.Metrics.FunctionMetricsRequest { Parse = parse }, CancellationToken.None);
        Console.WriteLine($"--- 複雑度: {metrics.Functions.Count} 関数 {metrics.Message} {metrics.ElapsedMilliseconds:F0} ms");
        foreach (var f in metrics.Functions)
        {
            Console.WriteLine($"  {f.Complexity,3}  入れ子 {f.MaxNesting}  {f.Lines,4} 行  引数 {f.Parameters}  return {f.Returns}  {f.Signature}  :{f.Location?.Line}");
        }

        var result = await service.GetFlowchartAsync(
            new Mitori.Protocol.Graphs.FlowchartRequest { Parse = parse, Line = line, Column = column, MergeStatements = Environment.GetEnvironmentVariable("MITORI_MERGE") != "0" },
            CancellationToken.None);
        Console.WriteLine($"--- フローチャート: {result.Graph?.Title ?? result.Message}  複雑度 {result.Metrics?.Complexity}  {result.ElapsedMilliseconds:F0} ms");
        if (result.Graph is not { } graph)
        {
            return false;
        }

        foreach (var node in graph.Nodes)
        {
            Console.WriteLine($"  {node.Id,-4} [{node.Shape,-8}] {node.Label.Replace("\n", " / ")}  :{node.Location?.Line}");
        }

        foreach (var edge in graph.Edges)
        {
            Console.WriteLine($"  {edge.SourceId} -> {edge.TargetId}  {edge.Label}");
        }

        Console.WriteLine("--- フローチャートの Mermaid");
        Console.Write(Mitori.Protocol.Graphs.MermaidWriter.Write(graph));
        return true;
    }
}

internal static class StateMachineCommand
{
    public static async Task<bool> RunAsync(AnalyzerService service, ParseRequest parse, int line, int column)
    {
        var request = new Mitori.Protocol.Graphs.StateMachineRequest { Parse = parse, Line = line, Column = column };
        var result = await service.GetStateMachineAsync(request, CancellationToken.None);
        if (Environment.GetEnvironmentVariable("MITORI_ENUM") is { } wanted
            && result.Candidates.FirstOrDefault(c => c.Name.Contains(wanted, StringComparison.OrdinalIgnoreCase)) is { } pick)
        {
            request.EnumUsr = pick.Usr;
            result = await service.GetStateMachineAsync(request, CancellationToken.None);
        }

        Console.WriteLine($"--- 状態遷移図: {result.Graph?.Title ?? result.Message}  {result.ElapsedMilliseconds:F0} ms / 解析エラー {result.ParseErrorCount}");
        Console.WriteLine("候補: " + string.Join("、", result.Candidates.Select(c => $"{c.Name}（遷移 {c.Transitions} / switch {c.Switches}）")));
        Console.WriteLine("変数: " + string.Join("、", result.Variables.Select(v => $"{v.ClassName}::{v.Name}（switch {v.Switches}{(v.IsAuxiliary ? " 補助" : "")}）")));
        if (!result.Succeeded || result.Graph is not { } graph)
        {
            return false;
        }

        foreach (var node in graph.Nodes)
        {
            node.Attributes.TryGetValue("role", out var role);
            node.Attributes.TryGetValue("detail", out var detail);
            Console.WriteLine($"  [{role,-7}] {node.Label}  {detail}  :{node.Location?.Line}");
        }

        var names = graph.Nodes.ToDictionary(n => n.Id, n => n.Label);
        foreach (var edge in graph.Edges)
        {
            Console.WriteLine($"  {names[edge.SourceId]} --{edge.Kind}--> {names[edge.TargetId]}  「{edge.Label}」  :{edge.Location?.Line}");
            if (Environment.GetEnvironmentVariable("MITORI_VERBOSE") is not null)
            {
                Console.WriteLine("      " + edge.Description?.Replace("\n", "\n      "));
            }
        }

        foreach (var finding in result.Findings)
        {
            Console.WriteLine($"  {finding.Level,-7} {finding.Message}  :{finding.Location?.Line}");
        }

        // 画面の描画を試すため、図を JSON で書き出す（MITORI_JSON=書き出すファイル）。
        if (Environment.GetEnvironmentVariable("MITORI_JSON") is { Length: > 0 } json)
        {
            File.WriteAllText(json, System.Text.Json.JsonSerializer.Serialize(graph));
        }

        Console.WriteLine("--- Mermaid");
        Console.Write(Mitori.Protocol.Graphs.MermaidWriter.Write(graph));
        return true;
    }
}

internal static class IncludeCommand
{
    public static async Task<bool> RunAsync(AnalyzerService service, ParseRequest parse)
    {
        var result = await service.GetIncludeGraphAsync(new Mitori.Protocol.Graphs.IncludeGraphRequest { Parse = parse }, CancellationToken.None);
        Console.WriteLine($"--- #include: {result.Graph?.Title ?? result.Message}  読むファイル {result.TotalFiles}（うちシステムヘッダ以外 {result.UserFiles}）  打ち切り {result.Truncated}  {result.Scope}  {result.ElapsedMilliseconds:F0} ms");
        if (result.Graph is not { } graph)
        {
            return false;
        }

        foreach (var node in graph.Nodes)
        {
            Console.WriteLine($"  [{node.Attributes["role"],-4}] {node.Label}  {node.Attributes.GetValueOrDefault("detail")}");
        }

        var names = graph.Nodes.ToDictionary(n => n.Id, n => n.Label);
        foreach (var edge in graph.Edges)
        {
            Console.WriteLine($"  {names[edge.SourceId]} -> {names[edge.TargetId]}   {edge.Description}");
        }

        return true;
    }
}

internal static class ClassDetailsCommand
{
    public static async Task PrintAsync(AnalyzerService service, ParseRequest parse, string classKey)
    {
        var d = await service.GetClassDetailsAsync(new Mitori.Protocol.Classes.ClassDetailsRequest { Parse = parse, ClassKey = classKey }, CancellationToken.None);
        Console.WriteLine($"--- 詳細: {d.QualifiedName} {d.Message}  {d.Kind}{(d.IsAbstract ? " 抽象" : "")}  sizeof={d.Size} alignof={d.Alignment}  {d.Location}  {d.ElapsedMilliseconds:F0} ms");
        static string Links(List<Mitori.Protocol.Classes.ClassLink> links) => string.Join(", ", links.Select(l => $"{l.Name}({l.Note}){(l.Key is null ? "" : "*")}"));
        Console.WriteLine($"  基底: {Links(d.Bases)}");
        Console.WriteLine($"  派生: {Links(d.Derived)}");
        Console.WriteLine($"  持たれている: {Links(d.HeldBy)}");
        Console.WriteLine($"  メンバ変数 {d.Fields.Count} / メンバ関数 {d.Methods.Count}");
        foreach (var c in d.Creations)
        {
            Console.WriteLine($"  作る: [{c.Container}] {Path.GetFileName(c.Location?.FilePath)}:{c.Location?.Line}  {c.LineText}");
        }

        Console.WriteLine($"  使っている所 {d.UsageCount}: {string.Join(", ", d.Users.Select(u => $"{u.Container}×{u.Count}"))}");
    }
}

internal static class CallGraphCommand
{
    public static async Task<bool> RunAsync(AnalyzerService service, ParseRequest parse, int line, int column)
    {
        var request = new Mitori.Protocol.Graphs.CallGraphRequest
        {
            Parse = parse,
            Line = line,
            Column = column,
            CallerDepth = int.TryParse(Environment.GetEnvironmentVariable("MITORI_CALLERS"), out var callers) ? callers : 2,
            CalleeDepth = int.TryParse(Environment.GetEnvironmentVariable("MITORI_CALLEES"), out var callees) ? callees : 2,
            FollowVirtual = Environment.GetEnvironmentVariable("MITORI_VIRTUAL") != "0",
            HideTrivial = Environment.GetEnvironmentVariable("MITORI_TRIVIAL") != "1",
        };

        var result = await service.GetCallGraphAsync(request, CancellationToken.None);
        Console.WriteLine($"--- 呼び出しグラフ: {result.Graph?.Title ?? result.Message}  {result.Scope}  {result.ElapsedMilliseconds:F0} ms / 解析エラー {result.ParseErrorCount} / 打ち切り {result.Truncated} / 省いた細かい関数 {result.HiddenTrivialCount}");
        if (!result.Succeeded || result.Graph is not { } graph)
        {
            return false;
        }

        foreach (var node in graph.Nodes)
        {
            Console.WriteLine($"  [{node.Attributes["role"],-6}] {node.Label}  {node.Attributes["detail"]}");
        }

        var names = graph.Nodes.ToDictionary(n => n.Id, n => n.Label);
        foreach (var edge in graph.Edges)
        {
            Console.WriteLine($"  {names[edge.SourceId]} --{edge.Kind}--> {names[edge.TargetId]}  {edge.Label}");
            Console.WriteLine("      " + edge.Description?.Replace("\n", "\n      "));
        }

        Console.WriteLine("--- 呼び出しグラフの Mermaid");
        Console.Write(Mitori.Protocol.Graphs.MermaidWriter.Write(graph));
        return true;
    }
}

internal static class InspectCommand
{
    public static async Task<int> RunAsync(string file, int line, int column, List<string> extraArgs)
    {
        using var service = new AnalyzerService();
        var request = new Mitori.Protocol.Classes.ClassInspectionRequest
        {
            Parse = new ParseRequest { FilePath = file, Arguments = new CompileArguments { AdditionalArguments = extraArgs } },
            Line = line,
            Column = column,
        };

        var result = await service.InspectClassAsync(request, CancellationToken.None);
        Console.WriteLine($"{result.ElapsedMilliseconds:F0} ms / 解析エラー {result.ParseErrorCount}");
        if (!result.Succeeded)
        {
            Console.WriteLine($"失敗: {result.Message}");
            return 1;
        }

        Console.WriteLine($"クラス: {result.ClassName}  {result.ClassLocation}");
        Console.WriteLine($"仮想関数 {result.VirtualFunctions.Count} 個  (カーソルの枠: {result.FocusSlot ?? "なし"})");
        foreach (var f in result.VirtualFunctions)
        {
            var flags = (f.IsPure ? " [純粋]" : "") + (f.MissingOverrideKeyword ? " [override なし]" : "") + (f.IsFinal ? " [final]" : "");
            var by = string.Join(", ", f.Overriders.Select(o => o.ClassName));
            Console.WriteLine($"  {f.State,-20} {f.Name,-28} 初出={f.IntroducedIn} 実装={f.ImplementedIn}{flags}  派生での上書き=[{by}]");
            Console.WriteLine($"      {f.Signature}  {f.Location}");
        }

        foreach (var w in result.Warnings)
        {
            Console.WriteLine($"注意: {w.Message}  {w.Location}");
        }

        if (result.Layout is not { } layout)
        {
            Console.WriteLine($"配置: {result.LayoutUnavailableReason}");
            return 0;
        }

        Console.WriteLine($"配置: sizeof {layout.Size} / alignof {layout.Alignment} / パディング {layout.PaddingBytes} / 並べ替えると {layout.ReorderedSize?.ToString() ?? "-"} / ポインタ {layout.PointerSize}");
        foreach (var e in layout.Entries)
        {
            var bits = e.BitWidth is { } width ? $" (bit {e.BitOffset}, {width} bit)" : "";
            Console.WriteLine($"  {e.Offset,4} +{e.Size,-4} {new string(' ', e.Depth * 2)}{e.Kind,-15} {e.Name} : {e.TypeName}{bits}  align {e.Alignment}{(e.IsContainer ? " ▼" : "")}");
        }

        return 0;
    }
}

internal static class ReferencesCommand
{
    public static async Task<int> RunAsync(string file, int line, int column, List<string> extraArgs)
    {
        using var service = new AnalyzerService();
        var request = new FindReferencesRequest
        {
            Parse = new ParseRequest { FilePath = file, Arguments = new CompileArguments { AdditionalArguments = extraArgs } },
            Line = line,
            Column = column,
        };

        // 1 回目は構文木を作る。2 回目はキャッシュからの再解析になるので、その速さも見る。
        var first = await service.FindReferencesAsync(request, CancellationToken.None);
        var second = await service.FindReferencesAsync(request, CancellationToken.None);
        Console.WriteLine($"1 回目 {first.ElapsedMilliseconds:F0} ms / 2 回目 {second.ElapsedMilliseconds:F0} ms / 解析エラー {second.ParseErrorCount}");

        if (!second.Succeeded || second.Target is null)
        {
            Console.WriteLine($"失敗: {second.Message}");
            return 1;
        }

        Console.WriteLine($"対象: {second.Target.QualifiedName} ({second.Target.Kind}) {second.Target.Location}");
        foreach (var r in second.References)
        {
            Console.WriteLine($"  {r.Kind,-11} {Path.GetFileName(r.Location.FilePath)}({r.Location.Line},{r.Location.Column})  [{r.ContainerName}]  式={r.AccessExpression}  {r.LineText}");
        }

        return 0;
    }
}
