using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using Mitori.Diagrams;
using Mitori.ValueHistory;
using Microsoft.VisualStudio.Shell;
using static Mitori.Localization.Text;

namespace Mitori.ToolWindows
{
    /// <summary>
    /// 「履歴」タブのグラフ: 記録した値のうち数値を、式ごとに折れ線にする。
    /// 速度・位置・HP のように、少しずつ変わる値が「どこで跳ねたか」を、表を読むより早く見つけるためのもの。
    /// グラフを開いているときだけ作る（閉じていれば何もしない）。
    /// </summary>
    public partial class MitoriToolWindowControl
    {
        private HistoryChart? historyChart;
        private TimingChart? timingChart;
        private bool historyChartUpdating;

        /// <summary>タイミング図に並べる式の上限（多すぎると 1 段が見えなくなる）。</summary>
        private const int MaxTimingLanes = 24;

        // "100"、"-1.50000000"、"65 'A'" の先頭の数。
        private static readonly Regex LeadingNumber = new Regex(@"^\s*(-?\d+(?:\.\d+)?(?:[eE][-+]?\d+)?)", RegexOptions.Compiled);

        // "{x=1.00000000 y=-2.5 z=0.000000000 }" の成分。
        private static readonly Regex Component = new Regex(@"(\w+)\s*=\s*(-?\d+(?:\.\d+)?(?:[eE][-+]?\d+)?)", RegexOptions.Compiled);

        private void HistoryChartExpander_Changed(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (HistoryChartExpander.IsExpanded && historyChart is null)
            {
                historyChart = new HistoryChart();
                historyChart.PointClicked += point =>
                {
                    if (point.Tag is HistoryRow row)
                    {
                        HistoryList.SelectedItem = row;
                        HistoryList.ScrollIntoView(row);
                    }
                };
                HistoryChartHost.Child = historyChart;
            }

            UpdateHistoryChart();
        }

        private void HistoryChartModeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (HistoryChartSeriesBox is null || TimingScroll is null)
            {
                return;
            }

            var timing = IsTimingSelected;
            HistoryChartHost.Visibility = timing ? Visibility.Collapsed : Visibility.Visible;
            TimingScroll.Visibility = timing ? Visibility.Visible : Visibility.Collapsed;
            TimingLegendHost.Visibility = TimingScroll.Visibility;
            HistoryChartSeriesBox.Visibility = timing ? Visibility.Collapsed : Visibility.Visible;
            HistoryChartSeriesLabel.Visibility = HistoryChartSeriesBox.Visibility;
            if (timing && timingChart is null)
            {
                timingChart = new TimingChart();
                timingChart.PointClicked += point =>
                {
                    if (point.Tag is HistoryRow row)
                    {
                        HistoryList.SelectedItem = row;
                        HistoryList.ScrollIntoView(row);
                    }
                };
                TimingHost.Child = timingChart;
            }

            UpdateHistoryChart();
        }

        private bool IsTimingSelected => (HistoryChartModeBox?.SelectedItem as ComboBoxItem)?.Tag as string == "timing";

        /// <summary>
        /// タイミング図: 式ごとに 1 段。構造体は成分ごと（pos.x など）の段、bool は高い・低い、enum・文字列は値の帯。
        /// 横は履歴の番号なので、全部の段で「同じ時」がそろう。
        /// </summary>
        private void UpdateTimingChart()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (timingChart is null)
            {
                return;
            }

            var lanes = new Dictionary<string, TimingLane>(StringComparer.Ordinal);
            var order = new List<string>();
            foreach (var row in package.History.Rows)
            {
                if (row.IsNote || row.After == HistoryRow.Pending || string.IsNullOrEmpty(row.After))
                {
                    continue;
                }

                var text = row.After.Trim();
                var parts = text == "true" || text == "false"
                    ? new List<(string Name, double? Value, string Text)> { (row.Expression, null, text) }
                    : Numbers(row.Expression, row.After).Select(n => (n.Name, (double?)n.Value, n.Value.ToString("0.#####", CultureInfo.InvariantCulture))).ToList();
                if (parts.Count == 0)
                {
                    parts.Add((row.Expression, null, text.Length > 40 ? text.Substring(0, 39) + "…" : text));
                }

                foreach (var (name, value, shown) in parts)
                {
                    if (!lanes.TryGetValue(name, out var lane))
                    {
                        if (lanes.Count >= MaxTimingLanes)
                        {
                            continue;
                        }

                        lanes[name] = lane = new TimingLane(name);
                        order.Add(name);
                    }

                    lane.Points.Add(new TimingPoint(row.Number, shown, value, row));
                }
            }

            timingChart.Message = L("記録がまだありません（「監視する式」か「変更箇所で値を記録」で記録すると、ここに出ます）。");
            timingChart.Lanes = order.Select(n => lanes[n]).ToList();
            HistoryChartText.Text = lanes.Count == 0
                ? ""
                : F($"{lanes.Count} 段{(lanes.Count >= MaxTimingLanes ? F($"（{MaxTimingLanes} 段まで）") : "")}　横 = 記録の番号（値は次の記録まで同じとみなす）　点にマウスで値、クリックで履歴の行へ");
        }

        private void HistoryChartSeriesBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!historyChartUpdating)
            {
                UpdateHistoryChart();
            }
        }

        /// <summary>履歴が増えたとき（まとめて 1 回）と、式を選び直したときに呼ぶ。</summary>
        private void UpdateHistoryChart()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!HistoryChartExpander.IsExpanded)
            {
                return;
            }

            if (IsTimingSelected)
            {
                UpdateTimingChart();
                return;
            }

            if (historyChart is null)
            {
                return;
            }

            var series = new Dictionary<string, List<ChartPoint>>(StringComparer.Ordinal);
            foreach (var row in package.History.Rows)
            {
                if (row.IsNote || row.After == HistoryRow.Pending || string.IsNullOrEmpty(row.After))
                {
                    continue;
                }

                foreach (var (name, value) in Numbers(row.Expression, row.After))
                {
                    if (!series.TryGetValue(name, out var list))
                    {
                        list = new List<ChartPoint>();
                        series[name] = list;
                    }

                    list.Add(new ChartPoint(row.Number, value, F($"{name} = {value.ToString("0.#####", CultureInfo.InvariantCulture)}（{row.Trigger}・{row.Function}）"), row));
                }
            }

            // 選んでいた式を残す。無ければ、いちばん点の多い式。
            var selected = HistoryChartSeriesBox.SelectedItem as string;
            var names = series.Keys.OrderBy(n => n, StringComparer.Ordinal).ToList();
            historyChartUpdating = true;
            HistoryChartSeriesBox.ItemsSource = names;
            HistoryChartSeriesBox.SelectedItem = selected is not null && series.ContainsKey(selected)
                ? selected
                : names.OrderByDescending(n => series[n].Count).FirstOrDefault();
            historyChartUpdating = false;

            var current = HistoryChartSeriesBox.SelectedItem as string;
            if (current is null)
            {
                historyChart.Message = L("数値の記録がまだありません（「監視する式」か「変更箇所で値を記録」で記録すると、ここに出ます）。");
                historyChart.Points = Array.Empty<ChartPoint>();
                HistoryChartText.Text = "";
                return;
            }

            var points = series[current];
            historyChart.Points = points;
            HistoryChartText.Text = F($"{points.Count} 点　最小 {points.Min(p => p.Value):0.###}　最大 {points.Max(p => p.Value):0.###}　最後 {points[points.Count - 1].Value:0.###}");
        }

        /// <summary>値の文字列から数を取り出す。構造体なら成分ごと（"pos.x" など）。ポインタ・文字列は数にしない。</summary>
        private static IEnumerable<(string Name, double Value)> Numbers(string expression, string value)
        {
            var text = value.Trim();
            if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) || text.StartsWith("\"", StringComparison.Ordinal) || text.StartsWith("L\"", StringComparison.Ordinal))
            {
                yield break;
            }

            if (text == "true" || text == "false")
            {
                yield return (expression, text == "true" ? 1 : 0);
                yield break;
            }

            if (text.StartsWith("{", StringComparison.Ordinal))
            {
                foreach (Match m in Component.Matches(text))
                {
                    if (double.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var component))
                    {
                        yield return ($"{expression}.{m.Groups[1].Value}", component);
                    }
                }

                yield break;
            }

            if (LeadingNumber.Match(text) is { Success: true } number
                && double.TryParse(number.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            {
                yield return (expression, parsed);
            }
        }
    }
}
