using ClangSharp.Interop;
using Mitori.Analyzer.Clang;
using Mitori.Protocol;
using static Mitori.Localization.Text;

namespace Mitori.Analyzer.Parsing;

/// <summary>
/// 直前に解析した翻訳単位（構文木）を 1 つだけ取っておき、同じファイルなら作り直さずに再解析 (Reparse) する。
/// </summary>
/// <remarks>
/// 解析時間の大半は、#include されたヘッダ（windows.h や STL）の読み込み。
/// 「プリコンパイル済みプリアンブル」を有効にすると、libclang はファイル先頭の #include 部分の解析結果を保存しておき、
/// 2 回目以降はファイル本体だけを解析し直す。同じファイルで追跡を繰り返すときに速くなる。
/// ヘッダが変更されていれば、libclang が自分で気づいてプリアンブルを作り直す。
///
/// スレッド安全ではない。AnalyzerService が同時に 1 つしか解析を走らせないことに依存している。
/// </remarks>
internal sealed class TranslationUnitCache : IDisposable
{
    private const CXTranslationUnit_Flags Flags =
        // マクロ定義も構文木に残す（マクロも追跡対象にするため）。
        CXTranslationUnit_Flags.CXTranslationUnit_DetailedPreprocessingRecord
        // #include が見つからないなどの致命的エラーがあっても、作れるところまで構文木を作る。
        | CXTranslationUnit_Flags.CXTranslationUnit_KeepGoing
        // ヘッダ内の警告は出さない（エラーは出す）。
        | CXTranslationUnit_Flags.CXTranslationUnit_IgnoreNonErrorsFromIncludedFiles
        // 先頭の #include 部分の解析結果を保存して、2 回目以降を速くする。
        | CXTranslationUnit_Flags.CXTranslationUnit_PrecompiledPreamble
        | CXTranslationUnit_Flags.CXTranslationUnit_CreatePreambleOnFirstParse;

    private readonly string? resourceDirectory;
    private Entry? entry;

    public TranslationUnitCache(string? resourceDirectory)
    {
        this.resourceDirectory = resourceDirectory;
    }

    /// <summary>
    /// request のファイルの構文木を返す。返した構文木は次に Acquire を呼ぶまで有効（呼び出し側で破棄しないこと）。
    /// </summary>
    public AcquiredTranslationUnit Acquire(ParseRequest request)
    {
        var filePath = ClangInterop.NormalizePath(request.FilePath);
        var arguments = ClangArgumentBuilder.Build(filePath, request.Arguments, resourceDirectory);
        var key = filePath + "\n" + string.Join("\n", arguments);

        var unsavedFiles = request.UnsavedContent is null
            ? Array.Empty<CXUnsavedFile>()
            : new[] { CXUnsavedFile.Create(filePath, request.UnsavedContent) };

        try
        {
            if (entry is not null && entry.Key == key)
            {
                var reparsed = entry.TranslationUnit.Reparse(unsavedFiles, entry.TranslationUnit.DefaultReparseOptions);
                if (reparsed == CXErrorCode.CXError_Success)
                {
                    return new AcquiredTranslationUnit(entry.TranslationUnit, filePath, arguments, null);
                }

                // 再解析に失敗した構文木は壊れているので、捨てて作り直す。
                Console.Error.WriteLine(F($"再解析に失敗したので作り直します ({reparsed})"));
            }

            entry?.Dispose();
            entry = null;

            var index = CXIndex.Create(excludeDeclarationsFromPch: false, displayDiagnostics: false);
            var error = CXTranslationUnit.TryParseFullArgv(
                index, filePath, arguments.ToArray(), unsavedFiles, Flags, out var translationUnit);

            if (error != CXErrorCode.CXError_Success || translationUnit.Handle == IntPtr.Zero)
            {
                index.Dispose();
                return new AcquiredTranslationUnit(default, filePath, arguments, F($"libclang が構文木を作れませんでした ({error})。"));
            }

            entry = new Entry(key, index, translationUnit);
            return new AcquiredTranslationUnit(translationUnit, filePath, arguments, null);
        }
        finally
        {
            // libclang は未保存の内容を自分の側にコピーするので、呼び出しが終われば解放してよい。
            foreach (var unsaved in unsavedFiles)
            {
                unsaved.Dispose();
            }
        }
    }

    public void Dispose()
    {
        entry?.Dispose();
        entry = null;
    }

    private sealed class Entry : IDisposable
    {
        public Entry(string key, CXIndex index, CXTranslationUnit translationUnit)
        {
            Key = key;
            Index = index;
            TranslationUnit = translationUnit;
        }

        public string Key { get; }
        public CXIndex Index { get; }
        public CXTranslationUnit TranslationUnit { get; }

        public void Dispose()
        {
            // 構文木 → インデックスの順に破棄する（構文木はインデックスに属している）。
            TranslationUnit.Dispose();
            Index.Dispose();
        }
    }
}

internal readonly record struct AcquiredTranslationUnit(
    CXTranslationUnit TranslationUnit,
    string FilePath,
    List<string> Arguments,
    string? FailureMessage)
{
    public bool Succeeded => FailureMessage is null;
}
