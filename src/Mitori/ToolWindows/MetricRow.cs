using Mitori.Protocol;
using Mitori.Protocol.Metrics;
using static Mitori.Localization.Text;

namespace Mitori.ToolWindows
{
    /// <summary>「フロー」タブの右の一覧の 1 行（関数 1 つの複雑さ）。</summary>
    internal sealed class MetricRow
    {
        private MetricRow(FunctionMetrics metrics, bool isCurrent)
        {
            Metrics = metrics;
            IsCurrent = isCurrent;
        }

        public FunctionMetrics Metrics { get; }

        public int Complexity => Metrics.Complexity;
        public int Nesting => Metrics.MaxNesting;
        public int Lines => Metrics.Lines;
        public string Name => Metrics.Name;
        public SourceLocation? Location => Metrics.Location;

        /// <summary>いまフローチャートに描いている関数か。</summary>
        public bool IsCurrent { get; }

        /// <summary>0 = 単純、1 = やや複雑、2 = 複雑、3 = とても複雑（色分けに使う）。</summary>
        public int Level => LevelOf(Metrics.Complexity);

        public string Tip =>
            F($"{Metrics.Signature}\n複雑度 {Metrics.Complexity}（{Describe(Metrics.Complexity)}）　入れ子 {Metrics.MaxNesting} 段　{Metrics.Lines} 行　引数 {Metrics.Parameters} 個　return {Metrics.Returns} 個\nダブルクリックでフローチャートを出す");

        public static MetricRow From(FunctionMetrics metrics, bool isCurrent) => new MetricRow(metrics, isCurrent);

        public static int LevelOf(int complexity) => complexity switch
        {
            <= 10 => 0,
            <= 20 => 1,
            <= 50 => 2,
            _ => 3,
        };

        /// <summary>よく使われる目安（McCabe の 10、SEI の 20 / 50 の区切り）。</summary>
        public static string Describe(int complexity) => LevelOf(complexity) switch
        {
            0 => L("単純"),
            1 => L("やや複雑"),
            2 => L("複雑。分けることを考える"),
            _ => L("とても複雑。テストしきれない"),
        };
    }
}
