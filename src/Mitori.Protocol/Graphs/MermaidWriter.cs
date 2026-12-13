using System.Collections.Generic;
using System.Linq;
using System.Text;
using static Mitori.Localization.Text;

namespace Mitori.Protocol.Graphs
{
    /// <summary>
    /// 図（Graph）を Mermaid の文に書き出す。GitHub や Notion、VS Code のプレビューなどに貼ると、同じ図が描かれる。
    /// </summary>
    /// <remarks>
    /// クラス図は Mermaid の classDiagram、それ以外（呼び出しグラフなど）は flowchart にする。
    /// Mermaid の名前には記号を使えないので、ノードは c0, c1 … / n0, n1 … と番号で呼び、表示名はラベルとして付ける。
    /// 配置は Mermaid が自分で決めるので、Mitori の画面の図と同じ形にはならない。
    /// </remarks>
    public static class MermaidWriter
    {
        public static string Write(Graph graph) =>
            graph.Kind == GraphKind.ClassDiagram ? WriteClassDiagram(graph) : WriteFlowchart(graph);

        /// <summary>Markdown に貼れる形（```mermaid で囲む）。</summary>
        public static string WriteMarkdown(Graph graph) =>
            "```mermaid\n" + Write(graph) + "```\n";

        private static string WriteClassDiagram(Graph graph)
        {
            var builder = new StringBuilder();
            WriteTitle(builder, graph);
            builder.Append("classDiagram\n");
            builder.Append("    direction TB\n");

            var ids = graph.Nodes.Select((node, i) => (node.Id, Name: "c" + i)).ToDictionary(p => p.Id, p => p.Name);
            foreach (var node in graph.Nodes)
            {
                builder.Append("    class ").Append(ids[node.Id]).Append("[\"").Append(EscapeLabel(node.Label)).Append("\"]{\n");

                node.Attributes.TryGetValue("kind", out var kind);
                if (node.Attributes.ContainsKey("abstract"))
                {
                    builder.Append("        <<abstract>>\n");
                }
                else if (kind == "struct" || kind == "template")
                {
                    builder.Append("        <<").Append(kind).Append(">>\n");
                }

                foreach (var line in node.Sections.SelectMany(section => section))
                {
                    var member = EscapeMember(line);
                    if (member.Length > 0)
                    {
                        builder.Append("        ").Append(member).Append('\n');
                    }
                }

                builder.Append("    }\n");
            }

            foreach (var edge in graph.Edges)
            {
                if (!ids.TryGetValue(edge.SourceId, out var source) || !ids.TryGetValue(edge.TargetId, out var target))
                {
                    continue;
                }

                // 継承は「基底 <|-- 派生」、持っている関係は「持ち主 *-- 持たれる側」、依存は「使う側 ..> 使われる側」。
                var line = edge.Kind switch
                {
                    EdgeKind.Inheritance => $"{target} <|-- {source}",
                    EdgeKind.Composition => $"{source} *-- {target}",
                    EdgeKind.Aggregation => $"{source} o-- {target}",
                    EdgeKind.Dependency => $"{source} ..> {target}",
                    EdgeKind.Nesting => F($"{source} -- {target} : 入れ子"),
                    _ => $"{source} --> {target}",
                };

                builder.Append("    ").Append(line);
                if (!string.IsNullOrEmpty(edge.Label))
                {
                    builder.Append(" : ").Append(EscapeRelationLabel(edge.Label!));
                }

                builder.Append('\n');
            }

            return builder.ToString();
        }

        private static string WriteFlowchart(Graph graph)
        {
            var builder = new StringBuilder();
            WriteTitle(builder, graph);
            builder.Append("flowchart TB\n");

            var ids = graph.Nodes.Select((node, i) => (node.Id, Name: "n" + i)).ToDictionary(p => p.Id, p => p.Name);
            foreach (var node in graph.Nodes)
            {
                var label = EscapeLabel(node.Label);
                if (node.Attributes.TryGetValue("detail", out var detail) && !string.IsNullOrEmpty(detail))
                {
                    label += "<br/><small>" + EscapeLabel(detail) + "</small>";
                }

                // オブジェクト図: 箱の中の値の行も入れる。
                foreach (var section in node.Sections)
                {
                    foreach (var line in section)
                    {
                        label += "<br/>" + EscapeLabel(line);
                    }
                }

                var (open, close) = node.Shape switch
                {
                    NodeShape.Terminal => ("([", "])"),
                    NodeShape.Diamond => ("{", "}"),
                    NodeShape.Ellipse => ("((", "))"),
                    _ => ("[", "]"),
                };

                builder.Append("    ").Append(ids[node.Id]).Append(open).Append('"').Append(label).Append('"').Append(close).Append('\n');
            }

            foreach (var edge in graph.Edges)
            {
                if (!ids.TryGetValue(edge.SourceId, out var source) || !ids.TryGetValue(edge.TargetId, out var target))
                {
                    continue;
                }

                // 仮想関数の行き先は点線にする（Mitori の画面と同じ）。
                // 状態遷移図の候補・オブジェクト図の weak_ptr（依存）も点線。
                var arrow = edge.Kind is EdgeKind.Override or EdgeKind.Dependency ? "-.->" : "-->";
                builder.Append("    ").Append(source).Append(' ').Append(arrow);
                if (!string.IsNullOrEmpty(edge.Label))
                {
                    builder.Append("|\"").Append(EscapeLabel(edge.Label!)).Append("\"|");
                }

                builder.Append(' ').Append(target).Append('\n');
            }

            // 中心の関数を太枠にする。
            foreach (var node in graph.Nodes)
            {
                if (node.Attributes.TryGetValue("role", out var role) && role == "root")
                {
                    builder.Append("    style ").Append(ids[node.Id]).Append(" stroke-width:3px\n");
                }
            }

            return builder.ToString();
        }

        private static void WriteTitle(StringBuilder builder, Graph graph)
        {
            if (!string.IsNullOrEmpty(graph.Title))
            {
                builder.Append("---\ntitle: ").Append(graph.Title.Replace("\n", " ")).Append("\n---\n");
            }
        }

        /// <summary>["…"] の中。" と、HTML として読まれる &lt; &gt; を文字参照にする。</summary>
        /// <summary>箱の中の文字。記号は Mermaid の文字参照にし、改行（フローチャートのまとめた文）は &lt;br/&gt; にする。</summary>
        private static string EscapeLabel(string text) =>
            text.Replace("&", "#amp;").Replace("\"", "#quot;").Replace("<", "#lt;").Replace(">", "#gt;")
                .Replace("\r\n", "\n").Replace("\n", "<br/>");

        /// <summary>
        /// クラスの中の 1 行。Mermaid はテンプレートの &lt;T&gt; を ~T~ と書き、{ } は区切りと読むので使えない。
        /// デストラクタの ~ もテンプレートの印と読まれてしまうので、形の似た「∼」（U+223C）に置き換える。
        /// 「+ hp : int」の記号の後の空白は詰める（記号が先頭に付いていないと public などと読まれない）。
        /// </summary>
        private static string EscapeMember(string line)
        {
            var text = line.Trim()
                .Replace('~', '∼')
                .Replace('<', '~').Replace('>', '~')
                .Replace("{", "").Replace("}", "").Replace("\"", "'");
            if (text.Length >= 2 && "+-#~".IndexOf(text[0]) >= 0 && text[1] == ' ')
            {
                text = text[0] + text.Substring(2).TrimStart();
            }

            return text;
        }

        private static string EscapeRelationLabel(string text) =>
            text.Replace("[*]", "[]").Replace("\"", "'").Replace(":", "：");
    }
}
