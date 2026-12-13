namespace Mitori.Protocol
{
    /// <summary>ソース上の位置。行と列は 1 始まり（VS の表示と同じ）。</summary>
    public sealed class SourceLocation
    {
        public string FilePath { get; set; } = "";
        public int Line { get; set; }
        public int Column { get; set; }

        /// <summary>
        /// "C:\a.cpp(12,5)" 形式。VS の出力ウィンドウではこの形式の行をダブルクリックすると該当箇所へ飛べる。
        /// </summary>
        public override string ToString() => $"{FilePath}({Line},{Column})";
    }
}
