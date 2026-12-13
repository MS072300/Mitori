using System.ComponentModel;
using System.IO;
using Mitori.Protocol;
using static Mitori.Localization.Text;

namespace Mitori.ValueHistory
{
    /// <summary>値の履歴の 1 行。</summary>
    internal sealed class HistoryRow : INotifyPropertyChanged
    {
        /// <summary>「後」の値がまだ分からないことを表す。</summary>
        public static string Pending => L("（次の記録で確定）");

        private string after;

        public HistoryRow(int number, string trigger, string expression, string before, string after, SourceLocation? location, string? function)
        {
            Number = number;
            Trigger = trigger;
            Expression = expression;
            Before = before;
            this.after = after;
            Location = location;
            Function = function ?? "";
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public int Number { get; }

        /// <summary>何をきっかけに記録したか（ブレークポイント、ステップ、変更箇所 など）。</summary>
        public string Trigger { get; }

        public string Expression { get; }

        public string Before { get; }

        public string After
        {
            get => after;
            set
            {
                if (after == value)
                {
                    return;
                }

                after = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(After)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChanged)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowWhenChangedOnly)));
            }
        }

        public SourceLocation? Location { get; }
        public string Function { get; }

        /// <summary>お知らせの行（高頻度で記録を止めた、など）か。</summary>
        public bool IsNote { get; set; }

        /// <summary>「後」の値が分からないまま確定した行か（記録を止めた、など）。</summary>
        public bool IsAfterUnknown { get; private set; }

        /// <summary>値が変わった行か（太字で表示する）。</summary>
        public bool IsChanged => !IsNote && !IsAfterUnknown && after != Pending && Before != after;

        /// <summary>「変化した行のみ」の表示で残すか。まだ確定していない行・分からない行・お知らせも残す。</summary>
        public bool ShowWhenChangedOnly => IsNote || IsAfterUnknown || after == Pending || Before != after;

        /// <summary>「後」の値が分からないまま確定させる。reason を「後」の欄に出す。</summary>
        public void CloseAsUnknown(string reason)
        {
            IsAfterUnknown = true;
            After = reason;
        }

        public string FileName => Location is null ? "" : Path.GetFileName(Location.FilePath);
        public string Line => Location is null ? "" : Location.Line.ToString();
    }
}
