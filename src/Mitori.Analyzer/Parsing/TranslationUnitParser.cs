using System.Diagnostics;
using ClangSharp.Interop;
using Mitori.Analyzer.Clang;
using Mitori.Protocol;
using static Mitori.Localization.Text;

namespace Mitori.Analyzer.Parsing;

/// <summary>
/// 1 つのソースファイルを解析し、診断（エラー・警告）と宣言の一覧を返す。
/// </summary>
internal static class TranslationUnitParser
{
    public static ParseResult Parse(TranslationUnitCache cache, ParseRequest request, string? resourceDirectory, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var result = new ParseResult();

        if (resourceDirectory is null)
        {
            result.Diagnostics.Add(MissingResourceDirectoryWarning());
        }

        var acquired = cache.Acquire(request);
        result.ClangArguments = acquired.Arguments;

        if (!acquired.Succeeded)
        {
            result.FailureMessage = acquired.FailureMessage;
            result.ElapsedMilliseconds = stopwatch.Elapsed.TotalMilliseconds;
            return result;
        }

        var text = new SourceTextCache(acquired.FilePath, request.UnsavedContent);
        result.Succeeded = true;
        CollectDiagnostics(acquired.TranslationUnit, text, result.Diagnostics);
        cancellationToken.ThrowIfCancellationRequested();
        DeclarationCollector.Collect(acquired.TranslationUnit, text, result.Declarations, cancellationToken);

        result.ElapsedMilliseconds = stopwatch.Elapsed.TotalMilliseconds;
        return result;
    }

    public static void CollectDiagnostics(CXTranslationUnit translationUnit, SourceTextCache text, List<DiagnosticInfo> output)
    {
        for (uint i = 0; i < translationUnit.NumDiagnostics; i++)
        {
            using var diagnostic = translationUnit.GetDiagnostic(i);

            var option = ClangInterop.Take(diagnostic.GetOption(out var disable));
            disable.Dispose();

            output.Add(new DiagnosticInfo
            {
                Severity = (DiagnosticSeverity)(int)diagnostic.Severity,
                Message = ClangInterop.Take(diagnostic.Spelling),
                Location = ClangInterop.ToLocation(diagnostic.Location, text),
                Option = string.IsNullOrEmpty(option) ? null : option,
            });
        }
    }

    public static int CountErrors(CXTranslationUnit translationUnit)
    {
        var count = 0;
        for (uint i = 0; i < translationUnit.NumDiagnostics; i++)
        {
            using var diagnostic = translationUnit.GetDiagnostic(i);
            if (diagnostic.Severity >= CXDiagnosticSeverity.CXDiagnostic_Error)
            {
                count++;
            }
        }

        return count;
    }

    private static DiagnosticInfo MissingResourceDirectoryWarning() => new()
    {
        Severity = DiagnosticSeverity.Warning,
        Message = F($"clang の組み込みヘッダ (resource-dir) が見つかりません。LLVM {ClangEnvironment.MajorVersion} を入れるか、環境変数 {ClangEnvironment.ResourceDirEnvironmentVariable} で場所を指定してください。"),
    };
}
