using System;
using System.Collections.Generic;
using System.IO;
using EnvDTE;
using EnvDTE80;
using Mitori.Protocol.Graphs;
using Microsoft.VisualStudio.Shell;
using static Mitori.Localization.Text;

namespace Mitori.Diagrams
{
    /// <summary>クラス図で、クラスを枠でまとめる単位。</summary>
    internal enum DiagramGrouping
    {
        /// <summary>ソリューションエクスプローラーのフォルダ（フィルター）。「何の処理か」で分けていることが多いので、既定にする。</summary>
        Folder,

        /// <summary>C++ の名前空間。</summary>
        Namespace,

        /// <summary>まとめない。</summary>
        None,
    }

    /// <summary>クラス図の各ノードが、どの枠に入るかを決める。</summary>
    internal static class DiagramGroups
    {
        /// <summary>プロジェクトに入っていないファイル（エンジンやライブラリのヘッダ）のクラスをまとめる枠の名前。</summary>
        public static string OutsideProject => L("プロジェクト外（エンジン・ライブラリ）");

        /// <returns>ノード ID → 枠の名前。枠に入れないノードは null（フォルダ直下・グローバル名前空間）。</returns>
        public static Dictionary<string, string?> Resolve(DTE2 dte, Graph graph, DiagramGrouping grouping)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var groups = new Dictionary<string, string?>();
            var folderCache = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

            foreach (var node in graph.Nodes)
            {
                groups[node.Id] = grouping switch
                {
                    DiagramGrouping.Folder => node.Location is { } location ? FolderOf(dte, location.FilePath, folderCache) : null,
                    DiagramGrouping.Namespace => node.Attributes.TryGetValue("namespace", out var ns) && ns.Length > 0 ? ns : null,
                    _ => null,
                };
            }

            return groups;
        }

        /// <summary>
        /// ソリューションエクスプローラーでの置き場所（例: "Scene/Title"）。
        /// ディスク上のフォルダではなく、VS のフィルター（仮想フォルダ）を使う。C++ のプロジェクトはファイルを 1 か所に置いて、
        /// フィルターで分類していることが多いため。
        /// </summary>
        private static string? FolderOf(DTE2 dte, string filePath, Dictionary<string, string?> cache)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (cache.TryGetValue(filePath, out var cached))
            {
                return cached;
            }

            string? folder;
            ProjectItem? item = null;
            try
            {
                item = dte.Solution.FindProjectItem(filePath);
            }
            catch (ArgumentException)
            {
            }

            if (item is null)
            {
                folder = OutsideProject;
            }
            else
            {
                // ファイル → フィルター → 親のフィルター → … → プロジェクト の順にたどる。
                var names = new List<string>();
                var parent = item.Collection?.Parent;
                while (parent is ProjectItem folderItem)
                {
                    names.Insert(0, folderItem.Name);
                    parent = folderItem.Collection?.Parent;
                }

                // 「ヘッダー ファイル」「ソース ファイル」は VS が最初から作る分類で、処理の分類ではないので外す。
                // 「ヘッダー ファイル/Scene」なら「Scene」の枠にする。
                if (names.Count > 0 && IsDefaultFilter(names[0]))
                {
                    names.RemoveAt(0);
                }

                // プロジェクト直下（または既定の分類の直下）のファイルは枠に入れない。
                folder = names.Count == 0 ? null : string.Join("/", names);
            }

            cache[filePath] = folder;
            return folder;
        }

        private static bool IsDefaultFilter(string folder) =>
            folder is "ヘッダー ファイル" or "ソース ファイル" or "リソース ファイル" or "Header Files" or "Source Files" or "Resource Files";
    }
}
