using System.Diagnostics;
using ClangSharp.Interop;
using Mitori.Analyzer.Clang;
using Mitori.Analyzer.Indexing;
using Mitori.Analyzer.Parsing;
using Mitori.Protocol;
using Mitori.Protocol.Symbols;
using static Mitori.Localization.Text;

namespace Mitori.Analyzer.References;

/// <summary>
/// カーソル位置のシンボルを特定し、その参照を集める。
/// </summary>
internal static class ReferenceFinder
{
    public static FindReferencesResult Find(TranslationUnitCache cache, ProjectIndex project, FindReferencesRequest request, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var result = new FindReferencesResult();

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

            var target = ResolveTarget(translationUnit, acquired.FilePath, request.Line, request.Column, text);
            if (target is not { } symbol)
            {
                result.Message = L("カーソル位置に変数・関数・型が見つかりません。名前の上にカーソルを置いてください。");
                return result;
            }

            // 表示用の情報は、定義があれば定義から取る（宣言だけのヘッダより、定義の場所に飛べるほうが便利）。
            var definition = symbol.Definition;
            var described = definition.IsNull ? symbol : definition;
            result.Target = SymbolFactory.Create(described, SymbolFactory.ToSymbolKind(described.Kind), text);

            var collector = new ReferenceCollector(symbol, result.Target, text, cancellationToken);
            collector.Run(translationUnit);

            // 今のファイルから読める範囲（.cpp と #include しているヘッダ）は、今解析した結果を使う（未保存の変更も入っている）。
            // それ以外のファイルの分を、プロジェクトの索引から足す。
            var others = project.ReferencesTo(result.Target.Usr)
                .Where(r => !collector.VisitedFiles.Contains(r.Location.FilePath))
                .GroupBy(r => (r.Location.FilePath.ToLowerInvariant(), r.Location.Line, r.Location.Column))
                .Select(g => g.First())
                .OrderBy(r => r.Location.FilePath, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.Location.Line)
                .ThenBy(r => r.Location.Column);

            result.References = collector.GetResults(acquired.FilePath).Concat(others).ToList();
            result.Scope = project.DescribeScope();
            result.Succeeded = true;
            return result;
        }
        finally
        {
            result.ElapsedMilliseconds = stopwatch.Elapsed.TotalMilliseconds;
        }
    }

    /// <summary>カーソル位置（列は文字単位）にあるシンボルの宣言。クラス図でも使う。</summary>
    internal static CXCursor? ResolveTarget(CXTranslationUnit translationUnit, string filePath, int line, int charColumn, SourceTextCache text)
    {
        var file = translationUnit.GetFile(filePath);
        if (file.Handle == IntPtr.Zero)
        {
            return null;
        }

        var byteColumn = text.ToByteColumn(filePath, line, charColumn);

        // カーソルが名前の直後（"hp|" の位置）にあっても拾えるよう、1 つ手前も試す。
        foreach (var column in new[] { byteColumn, byteColumn - 1 })
        {
            if (column < 1)
            {
                continue;
            }

            var cursor = translationUnit.GetCursor(translationUnit.GetLocation(file, (uint)line, (uint)column));
            if (ResolveSymbol(cursor) is { } symbol)
            {
                return symbol;
            }
        }

        return null;
    }

    /// <summary>カーソルが指しているもの（宣言そのもの、または参照している宣言）。</summary>
    private static CXCursor? ResolveSymbol(CXCursor cursor)
    {
        if (cursor.IsNull || cursor.IsInvalid || cursor.IsTranslationUnit)
        {
            return null;
        }

        var symbol = cursor.IsDeclaration || cursor.Kind == CXCursorKind.CXCursor_MacroDefinition
            ? cursor
            : cursor.Referenced;

        return symbol.IsNull || symbol.IsInvalid || symbol.IsTranslationUnit ? null : symbol;
    }
}
