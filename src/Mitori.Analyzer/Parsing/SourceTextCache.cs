using System.Text;

namespace Mitori.Analyzer.Parsing;

/// <summary>
/// ソースファイルの中身を読み、clang の「バイト単位の列」と VS の「文字単位の列」を変換する。
/// </summary>
/// <remarks>
/// clang は列をバイト数で数える。VS のエディタは文字数で数える。
/// 行の途中に日本語（コメントや文字列）があると、この 2 つがずれて、ジャンプ先やカーソル位置の判定がずれる。
/// さらに、日本語環境のプロジェクトにはファイルが Shift-JIS で書かれていることがあるので、
/// ファイルごとに文字コードを判定する（UTF-8 として正しく読めれば UTF-8、読めなければ Shift-JIS）。
/// 1 回の解析の間だけ使い捨てる（ファイルの中身は解析のたびに変わりうるため）。
/// </remarks>
internal sealed class SourceTextCache
{
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly Encoding ShiftJis;

    private readonly Dictionary<string, SourceFile?> files = new(StringComparer.OrdinalIgnoreCase);
    private readonly string? unsavedPath;
    private readonly string? unsavedContent;

    static SourceTextCache()
    {
        // .NET (Core) は既定では Shift-JIS などのコードページを持っていないので、登録してから使う。
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        ShiftJis = Encoding.GetEncoding(932);
    }

    /// <param name="unsavedPath">エディタ上で未保存のファイル。そのファイルはディスクではなく unsavedContent を使う。</param>
    public SourceTextCache(string? unsavedPath, string? unsavedContent)
    {
        this.unsavedPath = unsavedPath;
        this.unsavedContent = unsavedContent;
    }

    /// <summary>clang の列（バイト）→ VS の列（文字）。ファイルが読めなければそのまま返す。</summary>
    public int ToCharColumn(string path, int line, int byteColumn) =>
        Get(path)?.ToCharColumn(line, byteColumn) ?? byteColumn;

    /// <summary>VS の列（文字）→ clang の列（バイト）。ファイルが読めなければそのまま返す。</summary>
    public int ToByteColumn(string path, int line, int charColumn) =>
        Get(path)?.ToByteColumn(line, charColumn) ?? charColumn;

    public string? GetLineText(string path, int line) => Get(path)?.GetLineText(line);

    /// <summary>
    /// ソースの範囲の文字列。位置は clang のバイト単位の列で、終わりは含まない。
    /// 複数行にまたがるときは 1 行につなげる。
    /// </summary>
    public string? GetText(string path, int startLine, int startByteColumn, int endLine, int endByteColumn) =>
        Get(path)?.GetText(startLine, startByteColumn, endLine, endByteColumn);

    private SourceFile? Get(string path)
    {
        if (!files.TryGetValue(path, out var file))
        {
            file = Load(path);
            files[path] = file;
        }

        return file;
    }

    private SourceFile? Load(string path)
    {
        // 未保存の内容は、libclang に UTF-8 で渡している（CXUnsavedFile.Create がそうする）。
        if (unsavedContent is not null && string.Equals(path, unsavedPath, StringComparison.OrdinalIgnoreCase))
        {
            return new SourceFile(Encoding.UTF8.GetBytes(unsavedContent));
        }

        try
        {
            return new SourceFile(File.ReadAllBytes(path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private sealed class SourceFile
    {
        private static readonly byte[] Utf8Bom = { 0xEF, 0xBB, 0xBF };

        private readonly byte[] bytes;
        private readonly Encoding encoding;
        private readonly int bomLength;

        // 各行の先頭のバイト位置。lineStarts[0] が 1 行目。
        private readonly List<int> lineStarts = new() { 0 };

        public SourceFile(byte[] bytes)
        {
            this.bytes = bytes;
            encoding = IsUtf8(bytes) ? Encoding.UTF8 : ShiftJis;
            bomLength = bytes.AsSpan().StartsWith(Utf8Bom) ? Utf8Bom.Length : 0;

            for (var i = 0; i < bytes.Length; i++)
            {
                if (bytes[i] == (byte)'\n')
                {
                    lineStarts.Add(i + 1);
                }
            }
        }

        public int ToCharColumn(int line, int byteColumn)
        {
            if (!TryGetLine(line, out var start, out var length))
            {
                return byteColumn;
            }

            // clang の列は、1 行目では BOM のバイトも含めて数える。VS は BOM を文字として数えない。
            var skip = line == 1 ? bomLength : 0;
            var prefixBytes = Math.Clamp(byteColumn - 1 - skip, 0, length - skip);
            return encoding.GetCharCount(bytes, start + skip, prefixBytes) + 1;
        }

        public int ToByteColumn(int line, int charColumn)
        {
            var text = GetLineText(line, trim: false);
            if (text is null)
            {
                return charColumn;
            }

            var prefixChars = Math.Clamp(charColumn - 1, 0, text.Length);
            var skip = line == 1 ? bomLength : 0;
            return encoding.GetByteCount(text.AsSpan(0, prefixChars)) + skip + 1;
        }

        public string? GetLineText(int line) => GetLineText(line, trim: true);

        public string? GetText(int startLine, int startByteColumn, int endLine, int endByteColumn)
        {
            if (endLine < startLine || !TryGetLine(startLine, out _, out _) || !TryGetLine(endLine, out _, out _))
            {
                return null;
            }

            var parts = new List<string>();
            for (var line = startLine; line <= endLine; line++)
            {
                TryGetLine(line, out var start, out var length);
                var from = line == startLine ? Math.Clamp(startByteColumn - 1, 0, length) : 0;
                var to = line == endLine ? Math.Clamp(endByteColumn - 1, from, length) : length;
                parts.Add(encoding.GetString(bytes, start + from, to - from));
            }

            return string.Join(" ", parts.Select(p => p.Trim())).Trim();
        }

        private string? GetLineText(int line, bool trim)
        {
            if (!TryGetLine(line, out var start, out var length))
            {
                return null;
            }

            var skip = line == 1 ? bomLength : 0;
            var text = encoding.GetString(bytes, start + skip, length - skip);
            return trim ? text.Trim() : text;
        }

        /// <summary>行のバイト範囲（改行 \r\n を除く）。</summary>
        private bool TryGetLine(int line, out int start, out int length)
        {
            start = 0;
            length = 0;
            if (line < 1 || line > lineStarts.Count)
            {
                return false;
            }

            start = lineStarts[line - 1];
            var end = line < lineStarts.Count ? lineStarts[line] - 1 : bytes.Length; // '\n' の手前まで
            if (end > start && bytes[end - 1] == (byte)'\r')
            {
                end--;
            }

            length = Math.Max(0, end - start);
            return true;
        }

        private static bool IsUtf8(byte[] bytes)
        {
            try
            {
                StrictUtf8.GetCharCount(bytes);
                return true;
            }
            catch (DecoderFallbackException)
            {
                return false;
            }
        }
    }
}
