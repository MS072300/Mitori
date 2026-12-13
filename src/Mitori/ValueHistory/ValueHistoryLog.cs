using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using Mitori.Protocol;
using Microsoft.VisualStudio.Shell;
using static Mitori.Localization.Text;

namespace Mitori.ValueHistory
{
    /// <summary>
    /// 値の履歴（時系列の表）。2 種類の記録を 1 本の時系列にまとめる。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 止まるたびの記録（監視リスト）: 「前」= 前回止まったときの値、「後」= 今回の値。変わったときだけ行を足す。
    /// </para>
    /// <para>
    /// 変更箇所の記録（トレースポイント）: トレースポイントは行を実行する「前」に値を読む。
    /// 同じ変数（同じアドレス）の次の記録の値が、この行を実行した「後」の値になるので、次の記録が来たときに後から埋める。
    /// 変更箇所はすべて記録しているので、2 つの記録の間で値が変わったなら、それは前の記録の行で変わったことになる。
    /// </para>
    /// UI スレッドからだけ使う。
    /// </remarks>
    internal sealed class ValueHistoryLog
    {
        /// <summary>これ以上は記録しない（メモリと表示の重さを抑えるため）。</summary>
        public const int MaxRows = 5000;

        // 変更箇所の記録: アドレス（取れなければ式）ごとの最後の行。次の記録で「後」を埋める。
        private readonly Dictionary<string, HistoryRow> lastRecordByKey = new Dictionary<string, HistoryRow>();

        // 止まるたびの記録: 式ごとの前回の値。
        private readonly Dictionary<string, string> lastSnapshotByExpression = new Dictionary<string, string>();

        private int counter;

        public ObservableCollection<HistoryRow> Rows { get; } = new ObservableCollection<HistoryRow>();

        public bool IsFull => Rows.Count >= MaxRows;

        /// <summary>止まるたびの記録。値が前回と同じなら何もしないで false を返す。</summary>
        public bool AddSnapshot(string trigger, string expression, string value, SourceLocation? location, string? function)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            lastSnapshotByExpression.TryGetValue(expression, out var previous);
            if (previous == value || IsFull)
            {
                return false;
            }

            lastSnapshotByExpression[expression] = value;
            Add(new HistoryRow(++counter, trigger, expression, previous ?? "", value, location, function));
            return true;
        }

        /// <summary>変更箇所（トレースポイント）での記録。value はその行を実行する前の値。</summary>
        public void AddSiteRecord(string expression, string? address, string value, SourceLocation location, string? function)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (IsFull)
            {
                return;
            }

            // アドレスで区別するので、Player が何体いても値が混ざらない。
            var key = address ?? expression;
            if (lastRecordByKey.TryGetValue(key, out var previous))
            {
                previous.After = value;
            }

            var row = new HistoryRow(++counter, L("変更箇所"), expression, value, HistoryRow.Pending, location, function);
            lastRecordByKey[key] = row;
            Add(row);
        }

        /// <summary>
        /// 「後」がまだ決まっていない行を、理由を書いて確定させる。
        /// 記録を止めた行があると「次の記録の値 = この行を実行した後の値」が成り立たなくなるので、そこで一度区切る。
        /// </summary>
        public void CloseSiteChain(string reason)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            foreach (var row in lastRecordByKey.Values)
            {
                if (row.After == HistoryRow.Pending)
                {
                    row.CloseAsUnknown(reason);
                }
            }

            lastRecordByKey.Clear();
        }

        /// <summary>お知らせを足したとき。出力ウィンドウにも出して、全文を読んだりコピーしたりできるようにする。</summary>
        public event Action<string>? NoteAdded;

        public void AddNote(string message, SourceLocation? location = null)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            NoteAdded?.Invoke(location is null ? message : $"{location}: {message}");
            Add(new HistoryRow(++counter, L("お知らせ"), message, "", "", location, null) { IsNote = true });
        }

        public void Clear()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Rows.Clear();
            lastRecordByKey.Clear();
            lastSnapshotByExpression.Clear();
            counter = 0;
        }

        private void Add(HistoryRow row)
        {
            Rows.Add(row);
            if (IsFull)
            {
                Rows.Add(new HistoryRow(++counter, L("お知らせ"), F($"記録が {MaxRows} 行に達したので、これ以上は記録しません。「クリア」で再開できます。"), "", "", null, null) { IsNote = true });
            }
        }
    }
}
