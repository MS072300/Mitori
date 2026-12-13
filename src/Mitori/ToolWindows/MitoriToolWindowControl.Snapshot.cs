using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Mitori.Debugging;
using Microsoft.VisualStudio.Shell;
using static Mitori.Localization.Text;

namespace Mitori.ToolWindows
{
    /// <summary>
    /// 「変化」タブ: メンバ関数で止まるたびに *this のメンバを読み、同じオブジェクトの前回の停止（または同じクラスのほかのオブジェクト）と比べる。
    /// VS のウォッチ・ローカルは「直前のステップ」で変わった値しか赤くしないので、
    /// 「前に Update で止まったときから、このオブジェクトの何が変わったか」「正常な Enemy と、おかしい Enemy で何が違うか」を見るためのもの。
    /// </summary>
    public partial class MitoriToolWindowControl
    {
        private readonly ObjectSnapshotStore snapshots = new ObjectSnapshotStore();
        private ObjectSnapshot? currentSnapshot;
        private int stopNumber;
        private bool snapshotSessionEnded;
        private bool snapshotUpdatingBase;

        /// <summary>止まったとき（OnDebuggerBreak から）。</summary>
        private void OnSnapshotBreak(DebuggerBreakEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (snapshotSessionEnded)
            {
                // 前のデバッグのオブジェクトは、アドレスが同じでも別物。
                snapshots.Clear();
                stopNumber = 0;
                snapshotSessionEnded = false;
            }

            stopNumber++;
            SnapshotReadButton.IsEnabled = true;
            if (SnapshotEnabledBox.IsChecked == true)
            {
                TakeSnapshot(e);
            }
        }

        private void OnSnapshotResumed()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            SnapshotReadButton.IsEnabled = false;
        }

        private void OnSnapshotDebuggingEnded()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            SnapshotReadButton.IsEnabled = false;
            snapshotSessionEnded = true;
        }

        private void SnapshotEnabledBox_Changed(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (SnapshotEnabledBox.IsChecked == true && package.Debugger.LastBreak is { } stop)
            {
                TakeSnapshot(stop);
            }
        }

        private void SnapshotReadButton_Click(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (package.Debugger.LastBreak is { } stop)
            {
                TakeSnapshot(stop);
            }
        }

        private void TakeSnapshot(DebuggerBreakEventArgs stop)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            var snapshot = ObjectSnapshotReader.Read(package.Debugger.Dte, stop, stopNumber);
            if (snapshot is null)
            {
                SnapshotStatusText.Text = F($"{ConditionChecker.ShortFunction(stop.FunctionName ?? "")} はメンバ関数ではない（this が無い）ので、読みませんでした。");
                return;
            }

            // 同じ停止で読み直したときは、前回ではなく、その前のものと比べる。
            ObjectSnapshot? previous;
            if (currentSnapshot is { } current && current.StopNumber == snapshot.StopNumber && current.Address == snapshot.Address)
            {
                previous = SnapshotBaseBox.Items.OfType<SnapshotBaseItem>().FirstOrDefault()?.Snapshot;
                snapshots.Swap(snapshot);
            }
            else
            {
                previous = snapshots.Swap(snapshot);
            }

            currentSnapshot = snapshot;
            var elapsed = stopwatch.ElapsedMilliseconds;

            // 比べる相手の候補: 同じオブジェクトの前回 → 同じクラスのほかのオブジェクト。
            var bases = new List<SnapshotBaseItem>();
            if (previous is not null)
            {
                bases.Add(new SnapshotBaseItem(previous, isSame: true));
            }

            bases.AddRange(snapshots.OthersOf(snapshot).OrderByDescending(s => s.StopNumber).Select(s => new SnapshotBaseItem(s, isSame: false)));

            snapshotUpdatingBase = true;
            SnapshotBaseBox.ItemsSource = bases;
            SnapshotBaseBox.SelectedIndex = bases.Count > 0 ? 0 : -1;
            SnapshotBaseBox.IsEnabled = bases.Count > 0;
            snapshotUpdatingBase = false;

            ShowSnapshotComparison(elapsed);
        }

        private void SnapshotBaseBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!snapshotUpdatingBase)
            {
                ShowSnapshotComparison(null);
            }
        }

        private void SnapshotFilterBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            // InitializeComponent の途中にも呼ばれる。
            if (SnapshotList is not null)
            {
                ShowSnapshotComparison(null);
            }
        }

        private void ShowSnapshotComparison(long? elapsed)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (currentSnapshot is not { } current)
            {
                return;
            }

            var baseSnapshot = (SnapshotBaseBox.SelectedItem as SnapshotBaseItem)?.Snapshot;
            var before = baseSnapshot?.Values.GroupBy(v => v.Path).ToDictionary(g => g.Key, g => g.First()) ?? new Dictionary<string, SnapshotValue>();
            var nowPaths = new HashSet<string>(current.Values.Select(v => v.Path));

            var rows = new List<SnapshotRow>();
            foreach (var value in current.Values)
            {
                before.TryGetValue(value.Path, out var old);
                rows.Add(new SnapshotRow(value.Path, value.Type, old?.Value, value.Value, hasBase: baseSnapshot is not null));
            }

            // 前にはあって今は無いもの（vector の要素が減った など）。
            if (baseSnapshot is not null)
            {
                rows.AddRange(baseSnapshot.Values.Where(v => !nowPaths.Contains(v.Path)).Select(v => new SnapshotRow(v.Path, v.Type, v.Value, null, hasBase: true)));
            }

            var changed = rows.Count(r => r.IsChanged || r.IsOneSided);
            var onlyChanged = (SnapshotFilterBox.SelectedItem as ComboBoxItem)?.Tag as string == "Changed";
            SnapshotList.ItemsSource = onlyChanged && baseSnapshot is not null ? rows.Where(r => r.IsChanged || r.IsOneSided).ToList() : rows;

            var where = Describe(current);
            var text = baseSnapshot is null
                ? F($"{current.ClassName}（{current.Address}）: {where}。このオブジェクトで止まったのは初めてなので、比べる相手がありません（次に止まったときから比べます）。")
                : F($"{current.ClassName}（{current.Address}）: {where} ↔ {((baseSnapshot.Address == current.Address ? L("前回 ") : F($"別のオブジェクト {baseSnapshot.Address} ")))}{Describe(baseSnapshot)}　変わったもの {changed} / {current.Values.Count}");
            if (current.Truncated)
            {
                text += F($"（メンバが多いので {ObjectSnapshotReader.MaxValues} 個・4 段・1 つの配列 32 要素までで切りました）");
            }

            if (elapsed is { } ms)
            {
                text += F($"　読むのに {ms} ms");
            }

            SnapshotStatusText.Text = text;
        }

        private static string Describe(ObjectSnapshot snapshot) =>
            F($"{snapshot.StopNumber} 回目の停止（{ConditionChecker.ShortFunction(snapshot.Function ?? "")}{((snapshot.Location is { } at ? $" {Path.GetFileName(at.FilePath)}:{at.Line}" : ""))}）");

        private sealed class SnapshotBaseItem
        {
            public SnapshotBaseItem(ObjectSnapshot snapshot, bool isSame)
            {
                Snapshot = snapshot;
                IsSame = isSame;
            }

            public ObjectSnapshot Snapshot { get; }
            public bool IsSame { get; }

            public override string ToString() =>
                F($"{((IsSame ? L("前回（同じオブジェクト）") : F($"別の {Snapshot.ClassName} {Snapshot.Address}")))} {Snapshot.StopNumber} 回目の停止");
        }

        private sealed class SnapshotRow
        {
            public SnapshotRow(string path, string type, string? before, string? after, bool hasBase)
            {
                Path = path;
                Type = type;
                Before = before ?? (hasBase ? L("（無い）") : "");
                After = after ?? L("（無い）");
                IsOneSided = hasBase && (before is null || after is null);
                IsChanged = hasBase && before is not null && after is not null && before != after;
            }

            public string Path { get; }
            public string Type { get; }
            public string Before { get; }
            public string After { get; }
            public bool IsChanged { get; }
            public bool IsOneSided { get; }

            public string Mark => IsOneSided ? (After == L("（無い）") ? L("消えた") : L("増えた")) : IsChanged ? "●" : "";

            public string Tip => F($"{Path} : {Type}\n比べる相手: {Before}\n今: {After}");
        }
    }
}
