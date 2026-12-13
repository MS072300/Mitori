using System.Diagnostics;
using System.Text.RegularExpressions;
using ClangSharp.Interop;
using Mitori.Analyzer.Clang;
using Mitori.Analyzer.Indexing;
using Mitori.Analyzer.Parsing;
using Mitori.Protocol.Graphs;
using Mitori.Protocol.Symbols;
using static Mitori.Localization.Text;

namespace Mitori.Analyzer.Calls;

/// <summary>
/// カーソル位置の関数のシーケンス図。呼び出しグラフと同じ「呼び出しの参照」を、書いてある順（行・列）に並べ、
/// 呼んだ先の関数の中も指定の段数だけ同じようにたどる。
/// </summary>
/// <remarks>
/// 横に並べるのはクラスではなくオブジェクト。player_->Update() と enemy_->Update() は別の縦線にする。
/// オブジェクトは「呼んでいる行の、関数名の手前の式」（player_・enemies_[i]・this）で見分け、
/// 呼んだ先の中の呼び出しは、そのオブジェクトから見た名前（player_ の中の model_ → player_.model_）で続ける。
/// 実行時の値は見ないので、同じオブジェクトを別の名前で呼んでいると別の縦線になる（ポインタを渡した先など）。
///
/// if・ループの中かは、索引の「毎フレームの重い処理」の材料（FrameFacts）から引く。今のファイルの未保存の変更で行がずれていると付かない。
/// </remarks>
internal static class SequenceDiagramBuilder
{
    // "player_->"・"enemies_[i]."・"this->model_->"・"GetPlayer()->" の、関数名の直前の式。
    private static readonly Regex Receiver = new(
        @"((?:[A-Za-z_]\w*(?:\([^()]*\))?(?:\[[^\[\]]*\])*\s*(?:->|\.)\s*)*[A-Za-z_]\w*(?:\([^()]*\))?(?:\[[^\[\]]*\])*)\s*(?:->|\.)\s*$",
        RegexOptions.Compiled);

    // "Player::"・"Math::Vec3::"（static・名前空間付きの呼び出し）。
    private static readonly Regex Qualifier = new(@"(?:[A-Za-z_]\w*\s*::\s*)+$", RegexOptions.Compiled);

    public static SequenceDiagramResult Build(TranslationUnitCache cache, ProjectIndex project, SequenceDiagramRequest request, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var result = new SequenceDiagramResult();
        try
        {
            var acquired = cache.Acquire(request.Parse);
            if (!acquired.Succeeded)
            {
                result.Message = acquired.FailureMessage;
                return result;
            }

            var translationUnit = acquired.TranslationUnit;
            var text = new SourceTextCache(acquired.FilePath, request.Parse.UnsavedContent);
            result.ParseErrorCount = TranslationUnitParser.CountErrors(translationUnit);
            result.Scope = project.DescribeScope();

            if (CallGraphBuilder.FindRootFunction(translationUnit, acquired.FilePath, request.Line, request.Column, text) is not { } root)
            {
                result.Message = L("カーソル位置に関数が見つかりません。関数名の上・呼び出しの上・関数の中のどれかにカーソルを置いてください。");
                return result;
            }

            var rootUsr = ClangInterop.Take(root.Usr);
            var calls = CallGraphBuilder.CollectCalls(translationUnit, text, project, cancellationToken, out var functions);
            if (!functions.ContainsKey(rootUsr))
            {
                functions[rootUsr] = FunctionModel.From(root, rootUsr, root.IsDefinition, text);
            }

            var walker = new Walker(calls, functions, project, text, request, result);
            walker.Run(rootUsr);
            result.Title = F($"{functions[rootUsr].Signature} のシーケンス図");
            result.Subject = functions[rootUsr].Signature;
            if (result.Messages.Count == 0)
            {
                result.Message = F($"{functions[rootUsr].Name} の中に、プロジェクトの関数の呼び出しがありません{((result.HiddenTrivialCount > 0 ? F($"（細かい関数 {result.HiddenTrivialCount} 個は省いています。「出す」にすると出ます）。") : L("（標準ライブラリ・DirectX などの関数は出しません）。")))}");
            }

            result.Succeeded = true;
            return result;
        }
        finally
        {
            result.ElapsedMilliseconds = stopwatch.Elapsed.TotalMilliseconds;
        }
    }

    /// <summary>関数の短い名前（"Player::Update" → "Update"）。</summary>
    internal static string ShortName(string name)
    {
        var separator = name.LastIndexOf("::", StringComparison.Ordinal);
        return separator < 0 ? name : name[(separator + 2)..];
    }

    /// <summary>関数のクラス名（"Player::Update" → "Player"）。クラスの関数でなければ null。</summary>
    internal static string? ClassName(FunctionModel function)
    {
        if (function.ClassKey is null)
        {
            return null;
        }

        var separator = function.Name.LastIndexOf("::", StringComparison.Ordinal);
        if (separator < 0)
        {
            return null;
        }

        var owner = function.Name[..separator];
        var outer = owner.LastIndexOf("::", StringComparison.Ordinal);
        return outer < 0 ? owner : owner[(outer + 2)..];
    }

    /// <summary>細かい関数: 演算子と、3 行以内でほかの関数を呼ばない関数（呼び出しグラフと同じ決まり）。</summary>
    internal static HashSet<string> TrivialFunctions(IEnumerable<SymbolReference> calls, IReadOnlyDictionary<string, FunctionModel> functions, string root)
    {
        var callers = calls.Select(c => c.ContainerUsr!).ToHashSet(StringComparer.Ordinal);
        return functions.Values
            .Where(f => f.Usr != root && (f.IsOperator || (f.BodyLines is > 0 and <= 3 && !callers.Contains(f.Usr))))
            .Select(f => f.Usr)
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>if・ループの中か。索引の FrameFacts から、(呼ぶ側, 呼ばれる側, ファイル, 行) で引く。</summary>
    internal static Dictionary<(string, string, string, int), (bool Conditional, bool InLoop)> CallContexts(ProjectIndex project)
    {
        var contexts = new Dictionary<(string, string, string, int), (bool, bool)>();
        foreach (var facts in project.FrameFacts)
        {
            foreach (var call in facts.Calls)
            {
                if (call.Location is { } at)
                {
                    var key = (call.Caller, call.Callee, at.FilePath.ToLowerInvariant(), at.Line);
                    contexts[key] = contexts.TryGetValue(key, out var existing)
                        ? (existing.Item1 || call.Conditional, existing.Item2 || call.InLoop)
                        : (call.Conditional, call.InLoop);
                }
            }
        }

        return contexts;
    }

    private sealed class Walker
    {
        private readonly ILookup<string, SymbolReference> callsByCaller;
        private readonly HashSet<string> trivial;
        private readonly HashSet<string> callers;
        private readonly IReadOnlyDictionary<string, FunctionModel> functions;
        private readonly Dictionary<(string, string, string, int), (bool Conditional, bool InLoop)> contexts;
        private readonly SourceTextCache text;
        private readonly SequenceDiagramRequest request;
        private readonly SequenceDiagramResult result;
        private readonly Dictionary<string, SequenceLifeline> lifelines = new(StringComparer.Ordinal);
        private readonly List<string> stack = new();

        public Walker(List<SymbolReference> calls, Dictionary<string, FunctionModel> functions, ProjectIndex project, SourceTextCache text, SequenceDiagramRequest request, SequenceDiagramResult result)
        {
            var distinct = calls
                .GroupBy(c => (c.Usr, c.ContainerUsr, c.Location.FilePath.ToLowerInvariant(), c.Location.Line, c.Location.Column))
                .Select(g => g.First())
                .Where(c => !(functions.TryGetValue(c.Usr, out var f) && f.IsLambda) && !(functions.TryGetValue(c.ContainerUsr!, out var g) && g.IsLambda))
                .ToList();
            trivial = request.HideTrivial ? TrivialFunctions(distinct, functions, "") : new HashSet<string>(StringComparer.Ordinal);
            callers = distinct.Select(c => c.ContainerUsr!).ToHashSet(StringComparer.Ordinal);
            callsByCaller = distinct.ToLookup(c => c.ContainerUsr!, StringComparer.Ordinal);
            this.functions = functions;
            contexts = CallContexts(project);
            this.text = text;
            this.request = request;
            this.result = result;
        }

        public void Run(string root)
        {
            var function = functions[root];
            var className = ClassName(function);
            var self = className is null ? Lifeline("", null) : Lifeline("this", className);
            Visit(root, self, "", 0);
        }

        /// <summary>関数 1 つの中の呼び出しを、書いてある順に矢印にする。</summary>
        private void Visit(string usr, string self, string prefix, int depth)
        {
            stack.Add(usr);
            var ordered = callsByCaller[usr]
                .OrderBy(c => c.Location.FilePath, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.Location.Line)
                .ThenBy(c => c.Location.Column)
                .ToList();

            var number = 0;
            foreach (var call in ordered)
            {
                if (trivial.Contains(call.Usr))
                {
                    result.HiddenTrivialCount++;
                    continue;
                }

                if (result.Messages.Count >= request.MaxMessages)
                {
                    result.Truncated = true;
                    break;
                }

                if (!functions.TryGetValue(call.Usr, out var callee))
                {
                    continue;
                }

                number++;
                var target = TargetOf(call, callee, self);
                contexts.TryGetValue((usr, call.Usr, call.Location.FilePath.ToLowerInvariant(), call.Location.Line), out var context);
                var message = new SequenceMessage
                {
                    Number = prefix + number,
                    From = self,
                    To = target,
                    Name = ShortName(callee.Name),
                    FunctionName = callee.Name,
                    Text = call.LineText ?? "",
                    Location = call.Location,
                    Depth = depth,
                    Conditional = context.Conditional,
                    InLoop = context.InLoop,
                };
                result.Messages.Add(message);

                if (callers.Contains(call.Usr))
                {
                    if (stack.Contains(call.Usr))
                    {
                        message.NotExpanded = L("再帰（同じ関数の中から呼んでいる）");
                    }
                    else if (depth + 1 >= request.Depth)
                    {
                        message.NotExpanded = L("段数の上限（中でも関数を呼んでいる）");
                    }
                    else
                    {
                        Visit(call.Usr, target, message.Number + ".", depth + 1);
                    }
                }

                message.EndIndex = result.Messages.Count - 1;
            }

            stack.RemoveAt(stack.Count - 1);
        }

        /// <summary>呼ばれる側の縦線。関数名の手前の式（player_-> など）で、呼ぶ側のオブジェクトから見た名前を作る。</summary>
        private string TargetOf(SymbolReference call, FunctionModel callee, string self)
        {
            var className = ClassName(callee);
            if (className is null)
            {
                // グローバル関数・名前空間の関数は、まとめて 1 本。
                return Lifeline("", null);
            }

            var receiver = ReceiverOf(call);
            if (receiver is null)
            {
                // 名前だけの呼び出し（同じクラスのメンバ関数・基底クラスの関数）か Player::Create() のような static。
                return IsQualifiedCall(call) || self == "f:" ? Lifeline("", className) : self;
            }

            if (receiver is "this" or "(*this)")
            {
                return self;
            }

            if (receiver.EndsWith(")", StringComparison.Ordinal))
            {
                // XboxController::GetInstance().Vibrate() のように、関数の戻り値に対する呼び出しは、どのオブジェクトか名前で分からないのでクラスの線にする。
                return Lifeline("", className);
            }

            if (receiver.StartsWith("this->", StringComparison.Ordinal))
            {
                receiver = receiver["this->".Length..];
            }

            var owner = lifelines[self].Name;
            var name = owner is "" or "this" ? receiver : owner + "." + receiver;
            return Lifeline(name, className);
        }

        private string? ReceiverOf(SymbolReference call)
        {
            var prefix = PrefixOf(call);
            if (prefix is null)
            {
                return null;
            }

            var match = Receiver.Match(prefix);
            return match.Success ? Regex.Replace(match.Groups[1].Value, @"\s+", "") : null;
        }

        private bool IsQualifiedCall(SymbolReference call) => PrefixOf(call) is { } prefix && Qualifier.IsMatch(prefix);

        /// <summary>呼んでいる行の、関数名より前の文字。</summary>
        private string? PrefixOf(SymbolReference call)
        {
            var path = call.Location.FilePath;
            var line = call.Location.Line;
            var byteColumn = text.ToByteColumn(path, line, call.Location.Column);
            return byteColumn <= 1 ? "" : text.GetText(path, line, 1, line, byteColumn);
        }

        /// <summary>名前と型で縦線を引く（無ければ足す）。名前が空ならクラスそのもの（static）か、型も無ければグローバル関数。</summary>
        private string Lifeline(string name, string? typeName)
        {
            var id = name.Length > 0 ? "o:" + name : typeName is not null ? "c:" + typeName : "f:";
            if (!lifelines.ContainsKey(id))
            {
                var lifeline = new SequenceLifeline { Id = id, Name = name, TypeName = typeName ?? L("（関数）") };
                lifelines[id] = lifeline;
                result.Lifelines.Add(lifeline);
            }

            return id;
        }
    }
}
