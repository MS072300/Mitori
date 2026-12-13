using System.Diagnostics;
using ClangSharp.Interop;
using Mitori.Analyzer.Clang;
using Mitori.Analyzer.Diagrams;
using Mitori.Analyzer.Indexing;
using Mitori.Analyzer.Parsing;
using Mitori.Analyzer.References;
using Mitori.Protocol.Classes;

namespace Mitori.Analyzer.Classes;

/// <summary>
/// カーソル位置のクラスの、仮想関数（オーバーライド一覧）とメモリ配置をまとめて返す。
/// どちらも「クラス 1 つをよく見る」ためのもので、同じクラスの解決・同じ仮想関数の計算を使うので 1 回の依頼にしている。
/// </summary>
internal static class ClassInspector
{
    public static ClassInspectionResult Inspect(TranslationUnitCache cache, ProjectIndex project, ClassInspectionRequest request, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var result = new ClassInspectionResult();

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

            // 派生クラスは、プロジェクトの索引（ほかの .cpp）からも探す。
            var index = ClassIndex.Build(translationUnit, text, cancellationToken);
            index.AddExternal(project.Classes);
            result.Scope = project.DescribeScope();

            var rootKey = ClassDiagramBuilder.FindRootClass(translationUnit, acquired.FilePath, request.Line, request.Column, text, index);
            if (rootKey is null || !index.Classes.TryGetValue(rootKey, out var model))
            {
                result.Message = "カーソル位置にクラスが見つかりません。クラス名の上か、クラスのメンバ関数の中にカーソルを置いてください。"
                    + "（標準ライブラリなどシステムヘッダのクラスは調べません）";
                return result;
            }

            // 前方宣言（class Enemy;）しか見えていないクラスは、大きさも仮想関数もこのファイルからは分からない。
            if (!model.IsLive)
            {
                result.Message = $"{model.QualifiedName} の定義はこのファイルから読めません（前方宣言だけ）。"
                    + $"定義のあるファイル（{Path.GetFileName(model.Location?.FilePath ?? "")}）か、そのヘッダを #include しているファイルで調べてください。";
                return result;
            }

            result.ClassName = model.QualifiedName;
            result.ClassLocation = model.Location;

            var table = new VirtualTable(text);
            var slots = table.SlotsOf(model.Cursor);
            var derived = VirtualTable.DerivedClasses(index, rootKey);
            var overriders = VirtualTable.FindOverriders(index, rootKey, slots.Select(s => s.Key).ToList());

            foreach (var slot in slots)
            {
                cancellationToken.ThrowIfCancellationRequested();
                result.VirtualFunctions.Add(ToInfo(slot, model, rootKey, overriders, text));
            }

            // カーソルが仮想関数の上なら、その行を選べるようにする。
            if (ReferenceFinder.ResolveTarget(translationUnit, acquired.FilePath, request.Line, request.Column, text) is { } symbol
                && symbol.Kind is CXCursorKind.CXCursor_CXXMethod or CXCursorKind.CXCursor_Destructor
                && symbol.CXXMethod_IsVirtual)
            {
                var roots = table.RootsOf(symbol);
                result.FocusSlot = slots.Select(s => s.Key).FirstOrDefault(roots.Contains);
            }

            result.Warnings = table.Check(model, hasDerived: derived.Count > 0);
            result.Layout = MemoryLayoutBuilder.Build(model.Cursor, PointerSize(translationUnit), table, text, out var reason);
            result.LayoutUnavailableReason = reason;
            result.Succeeded = true;
            return result;
        }
        finally
        {
            result.ElapsedMilliseconds = stopwatch.Elapsed.TotalMilliseconds;
        }
    }

    private static VirtualFunctionInfo ToInfo(
        VirtualSlot slot,
        ClassModel model,
        string rootKey,
        Dictionary<string, List<OverriderInfo>> overriders,
        SourceTextCache text)
    {
        var isDestructor = slot.Key == VirtualTable.DestructorSlot;
        var state = slot.IntroducedInKey == rootKey ? VirtualFunctionState.Introduced
            : slot.ImplementedInKey != rootKey ? VirtualFunctionState.Inherited
            : slot.IsImplicit ? VirtualFunctionState.ImplicitlyOverridden
            : VirtualFunctionState.Overridden;

        var (hasOverride, hasFinal) = slot.IsImplicit ? (false, false) : VirtualTable.Keywords(slot.Implementation);

        return new VirtualFunctionInfo
        {
            Slot = slot.Key,
            Name = isDestructor ? $"~{model.Name}()" : slot.Name,
            Signature = slot.IsImplicit
                ? $"~{model.Name}()（書いていないので、コンパイラが作る）"
                : Signature(slot.Implementation, introduces: slot.IntroducedInKey == slot.ImplementedInKey, hasOverride, hasFinal),
            IntroducedIn = slot.IntroducedIn,
            ImplementedIn = slot.ImplementedIn,
            State = state,
            IsPure = slot.IsPure,
            // デストラクタに override を書く人は少ないので、書いていなくても注意しない。
            MissingOverrideKeyword = state == VirtualFunctionState.Overridden && !isDestructor && !hasOverride && !hasFinal,
            IsFinal = hasFinal,
            Location = slot.IsImplicit ? model.Location : ClangInterop.ToLocation(slot.Implementation.Location, text),
            Overriders = overriders.TryGetValue(slot.Key, out var list) ? list : new List<OverriderInfo>(),
        };
    }

    /// <summary>
    /// 書いてあるとおりの宣言。override / final は書いてあるときだけ付ける（書き忘れが分かるように）。
    /// 例: "virtual void Update(float dt) = 0"、"void Draw() const final"
    /// </summary>
    private static string Signature(CXCursor method, bool introduces, bool hasOverride, bool hasFinal)
    {
        var parameters = new List<string>();
        for (var i = 0; i < method.NumArguments; i++)
        {
            var argument = method.GetArgument((uint)i);
            var name = ClangInterop.Take(argument.Spelling);
            var type = ClangInterop.Take(argument.Type.Spelling);
            parameters.Add(string.IsNullOrEmpty(name) ? type : $"{type} {name}");
        }

        var isDestructor = method.Kind == CXCursorKind.CXCursor_Destructor;
        var returnType = isDestructor ? "" : ClangInterop.Take(method.ResultType.Spelling) + " ";
        return (introduces ? "virtual " : "")
            + returnType
            + $"{ClangInterop.Take(method.Spelling)}({string.Join(", ", parameters)})"
            + (method.CXXMethod_IsConst ? " const" : "")
            + (hasOverride ? " override" : "")
            + (hasFinal ? " final" : "")
            + (method.CXXMethod_IsPureVirtual ? " = 0" : "");
    }

    /// <summary>解析の対象（clang-cl の既定は x64）のポインタの大きさ。</summary>
    private static int PointerSize(CXTranslationUnit translationUnit)
    {
        using var info = translationUnit.TargetInfo;
        var bits = info.PointerWidth;
        return bits > 0 ? bits / 8 : 8;
    }
}
