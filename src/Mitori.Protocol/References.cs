using System.Collections.Generic;
using Mitori.Protocol.Symbols;

namespace Mitori.Protocol
{
    /// <summary>カーソル位置のシンボルの参照を探す依頼。</summary>
    public sealed class FindReferencesRequest
    {
        /// <summary>解析するファイルと、そのコンパイル設定。</summary>
        public ParseRequest Parse { get; set; } = new ParseRequest();

        /// <summary>カーソルの行（1 始まり）。</summary>
        public int Line { get; set; }

        /// <summary>カーソルの列（1 始まり、文字単位。VS のエディタと同じ数え方）。</summary>
        public int Column { get; set; }
    }

    public sealed class FindReferencesResult
    {
        public bool Succeeded { get; set; }

        /// <summary>失敗したとき、またはカーソル位置にシンボルが無かったときの説明。</summary>
        public string? Message { get; set; }

        /// <summary>追跡したシンボル。</summary>
        public SymbolInfo? Target { get; set; }

        public List<SymbolReference> References { get; set; } = new List<SymbolReference>();

        /// <summary>解析エラーの件数。0 でないとコードを正しく読めておらず、参照が欠けている可能性がある。</summary>
        public int ParseErrorCount { get; set; }

        /// <summary>探した範囲の説明（"プロジェクト全体（索引 52 / 60 ファイル）" など）。</summary>
        public string? Scope { get; set; }

        public double ElapsedMilliseconds { get; set; }
    }
}
