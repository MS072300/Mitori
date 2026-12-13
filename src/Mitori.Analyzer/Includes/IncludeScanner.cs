using ClangSharp.Interop;
using Mitori.Analyzer.Clang;

namespace Mitori.Analyzer.Includes;

/// <summary>#include 1 つ。From のファイルの Line 行目で To を #include している。</summary>
/// <param name="ToSystem">To がシステムヘッダ（標準ライブラリ・Windows SDK など）か。</param>
internal sealed record IncludeEdge(string From, string To, int Line, bool ToSystem, string Spelling);

/// <summary>
/// 翻訳単位の #include を、書いてある #include の行（プリプロセッサの記録）から集める。
/// </summary>
/// <remarks>
/// clang_getInclusions は「最初に読んだ経路」しか返さない（#pragma once で 2 回目の #include は読まれないため）。
/// それだと「Game.cpp も Character.h を #include している」が抜けるので、#include の行そのものを見る。
/// システムヘッダの中の #include は見ない（標準ライブラリの中の構造は、ゲームのコードを読むのに要らない）。
/// </remarks>
internal static class IncludeScanner
{
    public static List<IncludeEdge> Scan(CXTranslationUnit translationUnit)
    {
        var edges = new List<IncludeEdge>();
        var systemFiles = new Dictionary<IntPtr, bool>();
        var names = new Dictionary<IntPtr, string>();

        string NameOf(CXFile file)
        {
            if (!names.TryGetValue(file.Handle, out var name))
            {
                name = ClangInterop.NormalizePath(ClangInterop.Take(file.Name));
                names[file.Handle] = name;
            }

            return name;
        }

        bool IsSystem(CXFile file)
        {
            if (!systemFiles.TryGetValue(file.Handle, out var isSystem))
            {
                isSystem = translationUnit.GetLocationForOffset(file, 0).IsInSystemHeader;
                systemFiles[file.Handle] = isSystem;
            }

            return isSystem;
        }

        ClangInterop.VisitChildren(translationUnit.Cursor, (cursor, parent) =>
        {
            if (cursor.Kind != CXCursorKind.CXCursor_InclusionDirective || cursor.Location.IsInSystemHeader)
            {
                return CXChildVisitResult.CXChildVisit_Continue;
            }

            var included = cursor.IncludedFile;
            cursor.Location.GetFileLocation(out var file, out var line, out _, out _);
            if (included.Handle == IntPtr.Zero || file.Handle == IntPtr.Zero)
            {
                return CXChildVisitResult.CXChildVisit_Continue;
            }

            edges.Add(new IncludeEdge(NameOf(file), NameOf(included), (int)line, IsSystem(included), ClangInterop.Take(cursor.Spelling)));
            return CXChildVisitResult.CXChildVisit_Continue;
        });

        return edges.Distinct().ToList();
    }

    /// <summary>翻訳単位が読んだファイルの数（全部と、システムヘッダでないもの）。</summary>
    public static (int Total, int User) CountFiles(CXTranslationUnit translationUnit, List<IncludeEdge> edges)
    {
        var all = ClangInterop.GetAllInclusions(translationUnit);
        var user = ClangInterop.GetUserInclusions(translationUnit).Count;
        return (Math.Max(all, edges.Select(e => e.To).Distinct(StringComparer.OrdinalIgnoreCase).Count() + 1), user);
    }
}
