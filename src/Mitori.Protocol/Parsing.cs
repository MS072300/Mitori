using System.Collections.Generic;
using Mitori.Protocol.Symbols;

namespace Mitori.Protocol
{
    public sealed class ParseRequest
    {
        public string FilePath { get; set; } = "";

        /// <summary>エディタ上で未保存の内容。null ならディスク上のファイルを読む。</summary>
        public string? UnsavedContent { get; set; }

        public CompileArguments Arguments { get; set; } = new CompileArguments();
    }

    public sealed class ParseResult
    {
        /// <summary>翻訳単位（構文木）を作れたか。エラーがあっても構文木はできることが多い。</summary>
        public bool Succeeded { get; set; }

        public string? FailureMessage { get; set; }

        /// <summary>実際に libclang に渡した引数。解析エラーの原因調査に使う。</summary>
        public List<string> ClangArguments { get; set; } = new List<string>();

        public List<DiagnosticInfo> Diagnostics { get; set; } = new List<DiagnosticInfo>();

        /// <summary>解析したファイル自身に書かれている宣言（関数の中身は含まない）。</summary>
        public List<SymbolInfo> Declarations { get; set; } = new List<SymbolInfo>();

        public double ElapsedMilliseconds { get; set; }
    }

    /// <summary>値は libclang の CXDiagnosticSeverity と同じ並び。</summary>
    public enum DiagnosticSeverity
    {
        Ignored = 0,
        Note = 1,
        Warning = 2,
        Error = 3,
        Fatal = 4,
    }

    public sealed class DiagnosticInfo
    {
        public DiagnosticSeverity Severity { get; set; }
        public string Message { get; set; } = "";

        /// <summary>コマンドライン引数の問題など、位置を持たない診断では null。</summary>
        public SourceLocation? Location { get; set; }

        /// <summary>"-Wunused-variable" のような、対応する警告オプション。</summary>
        public string? Option { get; set; }
    }

    public sealed class AnalyzerInfo
    {
        public string ClangVersion { get; set; } = "";

        /// <summary>clang の組み込みヘッダ（stddef.h, intrin.h など）の場所。見つからなければ null。</summary>
        public string? ResourceDirectory { get; set; }

        public int ProcessId { get; set; }
    }
}
