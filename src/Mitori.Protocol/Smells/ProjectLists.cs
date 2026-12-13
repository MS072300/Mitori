using System.Collections.Generic;
using Mitori.Protocol.Graphs;

namespace Mitori.Protocol.Smells
{
    /// <summary>「一覧」タブ: キー操作・当たり判定・ImGui・調整値・シーンの切り替えを、索引から集める。</summary>
    public sealed class ProjectListRequest
    {
    }

    public static class ProjectListKinds
    {
        public const string Input = "input";
        public const string Collision = "collision";
        public const string ImGui = "imgui";
        public const string Tuning = "tuning";
        public const string Scene = "scene";
    }

    public sealed class ProjectListRow
    {
        /// <summary>ProjectListKinds のどれか。</summary>
        public string Kind { get; set; } = "";

        /// <summary>まとめる単位（キー操作ならクラス・シーン、ImGui ならウィンドウ、調整値ならクラス）。</summary>
        public string Group { get; set; } = "";

        /// <summary>主な列（キー・当たる 2 つ・ラベル・名前・切り替え先）。</summary>
        public string Name { get; set; } = "";

        /// <summary>2 つ目の列（押し方・判定の関数・部品・値・条件）。</summary>
        public string Detail { get; set; } = "";

        /// <summary>3 つ目の列（関数・変える変数 など）。</summary>
        public string Extra { get; set; } = "";

        /// <summary>気にした方がよいこと（重複など）。空なら無し。</summary>
        public string Note { get; set; } = "";

        /// <summary>Note が「直した方がよい」ものか（!）。</summary>
        public bool IsWarning { get; set; }

        public string FunctionName { get; set; } = "";
        public SourceLocation? Location { get; set; }
        public string Text { get; set; } = "";
    }

    public sealed class ProjectListResult
    {
        public bool Succeeded { get; set; }
        public string? Message { get; set; }
        public List<ProjectListRow> Rows { get; set; } = new List<ProjectListRow>();

        /// <summary>シーンの切り替えの図（シーン = 角丸、切り替え = 矢印と条件）。切り替えが見つからなければ null。</summary>
        public Graph? SceneGraph { get; set; }

        public int IndexedFiles { get; set; }
        public int TotalFiles { get; set; }
        public double ElapsedMilliseconds { get; set; }
    }
}
