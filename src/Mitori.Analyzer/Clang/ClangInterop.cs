using ClangSharp.Interop;
using Mitori.Analyzer.Parsing;
using Mitori.Protocol;

namespace Mitori.Analyzer.Clang;

/// <summary>
/// libclang の生の値を、Mitori.Protocol の型に変換する小さな道具の集まり。
/// </summary>
internal static unsafe class ClangInterop
{
    /// <summary>
    /// CXString は libclang 側のメモリなので、読んだら解放する必要がある。読んで解放までを 1 回で行う。
    /// </summary>
    public static string Take(CXString value)
    {
        using (value)
        {
            return value.ToString() ?? "";
        }
    }

    /// <param name="text">渡せば、列を clang のバイト単位から VS の文字単位に直す。</param>
    public static SourceLocation? ToLocation(CXSourceLocation location, SourceTextCache? text)
    {
        // マクロ展開の中の位置は、展開された場所（ファイル上の位置）に読み替える。
        location.GetFileLocation(out var file, out var line, out var column, out _);
        if (file.Handle == IntPtr.Zero)
        {
            return null;
        }

        var path = NormalizePath(Take(file.Name));
        return new SourceLocation
        {
            FilePath = path,
            Line = (int)line,
            Column = text?.ToCharColumn(path, (int)line, (int)column) ?? (int)column,
        };
    }

    public static string NormalizePath(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return path;
        }

        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }

    public static bool AreEqual(CXCursor a, CXCursor b) => clang.equalCursors(a, b) != 0;

    /// <summary>
    /// 翻訳単位が読んだファイル（.cpp 自身と、#include したヘッダ）のうち、システムヘッダでないもの。
    /// 索引の「このファイルが変わったら解析し直す」の判定に使う。
    /// </summary>
    public static List<string> GetUserInclusions(CXTranslationUnit translationUnit) => CollectInclusions(translationUnit, includeSystem: false);

    /// <summary>翻訳単位が読んだファイルの数（システムヘッダも含む）。#include グラフに「全部で何個読むか」を出すため。</summary>
    public static int GetAllInclusions(CXTranslationUnit translationUnit) => CollectInclusions(translationUnit, includeSystem: true).Count;

    private static List<string> CollectInclusions(CXTranslationUnit translationUnit, bool includeSystem)
    {
        var state = new InclusionState(translationUnit) { IncludeSystem = includeSystem };
        var handle = System.Runtime.InteropServices.GCHandle.Alloc(state);
        try
        {
            clang.getInclusions(
                (CXTranslationUnitImpl*)translationUnit.Handle,
                &OnInclusion,
                (void*)System.Runtime.InteropServices.GCHandle.ToIntPtr(handle));
        }
        finally
        {
            handle.Free();
        }

        return state.Files.ToList();
    }

    private sealed class InclusionState
    {
        public InclusionState(CXTranslationUnit translationUnit)
        {
            TranslationUnit = translationUnit;
        }

        public CXTranslationUnit TranslationUnit { get; }
        public bool IncludeSystem { get; init; }
        public HashSet<string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    private static void OnInclusion(void* includedFile, CXSourceLocation* inclusionStack, uint includeLength, void* clientData)
    {
        // ネイティブのコールバックの中なので、例外を外へ出さない。
        try
        {
            var state = (InclusionState)System.Runtime.InteropServices.GCHandle.FromIntPtr((IntPtr)clientData).Target!;
            var start = clang.getLocationForOffset((CXTranslationUnitImpl*)state.TranslationUnit.Handle, includedFile, 0);
            if (!state.IncludeSystem && start.IsInSystemHeader)
            {
                return;
            }

            var name = Take(clang.getFileName(includedFile));
            if (!string.IsNullOrEmpty(name))
            {
                state.Files.Add(NormalizePath(name));
            }
        }
        catch
        {
            // 1 ファイル分の情報が欠けるだけなので、無視する。
        }
    }

    public delegate CXChildVisitResult Visitor(CXCursor cursor, CXCursor parent);

    /// <summary>
    /// 子カーソルを順に訪問する。visitor の戻り値で、子へ潜る (Recurse)・兄弟へ進む (Continue)・止める (Break) を決める。
    /// </summary>
    public static void VisitChildren(CXCursor cursor, Visitor visitor)
    {
        // libclang のコールバック中に例外を投げるとネイティブ側を突き抜けてプロセスごと落ちる。
        // いったん捕まえて訪問を止め、戻ってから投げ直す。
        Exception? pending = null;

        CXCursorVisitor callback = (child, parent, _) =>
        {
            try
            {
                return visitor(child, parent);
            }
            catch (Exception e)
            {
                pending = e;
                return CXChildVisitResult.CXChildVisit_Break;
            }
        };

        cursor.VisitChildren(callback, default);
        GC.KeepAlive(callback);

        if (pending is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(pending).Throw();
        }
    }
}
