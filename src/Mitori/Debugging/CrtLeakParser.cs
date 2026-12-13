using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using static Mitori.Localization.Text;

namespace Mitori.Debugging
{
    /// <summary>メモリリークの 1 件（"{123} normal block at 0x…, 24 bytes long."）。</summary>
    internal sealed class CrtLeak
    {
        /// <summary>確保した順の番号（_crtBreakAlloc に入れると、その確保で止まる）。</summary>
        public long Number { get; set; }

        /// <summary>normal（new・malloc）・client・crt など。</summary>
        public string Kind { get; set; } = "";

        public long Bytes { get; set; }
        public string Address { get; set; } = "";

        /// <summary>_CRTDBG_MAP_ALLOC を付けていれば、確保したファイルと行。</summary>
        public string? File { get; set; }

        public int Line { get; set; }

        /// <summary>先頭 16 バイトの文字（読めない所は .）。</summary>
        public string DataText { get; set; } = "";

        /// <summary>先頭 16 バイト。</summary>
        public byte[] Data { get; set; } = Array.Empty<byte>();
    }

    /// <summary>
    /// 出力ウィンドウ（デバッグ）の、CRT のメモリリークの一覧（_CrtDumpMemoryLeaks・_CRTDBG_LEAK_CHECK_DF が出すもの）を読む。
    /// <code>
    /// Detected memory leaks!
    /// Dumping objects ->
    /// C:\src\Game.cpp(42) : {123} normal block at 0x000002A1B2C3D4E0, 24 bytes long.
    ///  Data: &lt;abc     &gt; 61 62 63 CD CD …
    /// Object dump complete.
    /// </code>
    /// </summary>
    internal static class CrtLeakParser
    {
        private static readonly Regex Block = new Regex(
            @"^(?:(?<file>[^\r\n{]+?)\((?<line>\d+)\)\s*:\s*)?\{(?<n>\d+)\}\s+(?<kind>normal|client|crt|ignore|free)\s+block at 0x(?<addr>[0-9A-Fa-f]+),\s*(?:subtype\s+\w+,\s*)?(?<size>\d+) bytes long\.",
            RegexOptions.Compiled);

        private static readonly Regex DataLine = new Regex(@"^\s*Data:\s*<(?<text>.*)>\s*(?<hex>(?:[0-9A-Fa-f]{2}\s*)+)$", RegexOptions.Compiled);

        /// <summary>最後の「Detected memory leaks!」から後の一覧。無ければ空。</summary>
        public static List<CrtLeak> Parse(string text, out bool found)
        {
            var lines = text.Replace("\r", "").Split('\n');
            var start = Array.FindLastIndex(lines, l => l.Contains("Detected memory leaks!"));
            found = start >= 0;
            var result = new List<CrtLeak>();
            if (start < 0)
            {
                return result;
            }

            CrtLeak? last = null;
            for (var i = start + 1; i < lines.Length; i++)
            {
                var line = lines[i].TrimEnd();
                if (line.Contains("Object dump complete."))
                {
                    break;
                }

                var block = Block.Match(line.TrimStart());
                if (block.Success)
                {
                    var file = block.Groups["file"].Success ? block.Groups["file"].Value.Trim() : null;
                    last = new CrtLeak
                    {
                        Number = long.Parse(block.Groups["n"].Value, CultureInfo.InvariantCulture),
                        Kind = block.Groups["kind"].Value,
                        Address = "0x" + block.Groups["addr"].Value,
                        Bytes = long.Parse(block.Groups["size"].Value, CultureInfo.InvariantCulture),

                        // CRT の中のファイル（"minkernel\crts\…"）や、行の無い所（"#File Error#"）は出さない。
                        File = file is not null && file.IndexOf('#') < 0 ? file : null,
                        Line = block.Groups["line"].Success ? int.Parse(block.Groups["line"].Value, CultureInfo.InvariantCulture) : 0,
                    };
                    result.Add(last);
                    continue;
                }

                var data = DataLine.Match(line);
                if (data.Success && last is not null)
                {
                    last.Data = data.Groups["hex"].Value.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)
                        .Select(h => byte.Parse(h, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToArray();
                    last.DataText = data.Groups["text"].Value;
                }
            }

            return result;
        }

        /// <summary>先頭のバイトから分かる、中身の見当（"文字列らしい"・"中身を入れていない（CD のまま）" など）。</summary>
        public static string Guess(CrtLeak leak)
        {
            var data = leak.Data;
            if (data.Length == 0)
            {
                return "";
            }

            if (data.All(b => b == 0xCD))
            {
                return L("確保しただけで、中身を入れていない（CD のまま）");
            }

            if (data.All(b => b == 0))
            {
                return L("中身が全部 0");
            }

            var printable = data.TakeWhile(b => b != 0).Count(b => b >= 0x20 && b < 0x7F);
            if (printable >= 4 && printable >= data.TakeWhile(b => b != 0).Count() - 1)
            {
                return F($"文字列らしい（\"{Encoding.ASCII.GetString(data.TakeWhile(b => b != 0 && b >= 0x20 && b < 0x7F).ToArray())}\"）");
            }

            if (data.Length >= 8 && data[7] == 0 && data[6] == 0 && (data[5] == 0x7F || data[5] == 0x7E) && leak.Bytes >= 8)
            {
                return L("先頭がポインタ（仮想関数のあるクラス・ポインタを持つ構造体らしい）");
            }

            if (data.Length >= 4 && leak.Bytes % 4 == 0)
            {
                var floats = Enumerable.Range(0, data.Length / 4).Select(i => BitConverter.ToSingle(data, i * 4)).ToList();
                var ints = Enumerable.Range(0, data.Length / 4).Select(i => BitConverter.ToInt32(data, i * 4)).ToList();

                // 小数として読むと穏当な値で、整数として読むと大きすぎる（= 整数ではなさそう）。
                if (floats.All(f => !float.IsNaN(f) && Math.Abs(f) < 1e6 && (f == 0 || Math.Abs(f) > 1e-6)) && floats.Any(f => f != 0)
                    && ints.Any(n => Math.Abs((long)n) > 1_000_000))
                {
                    return F($"小数が並んでいる（座標・色・行列らしい）: {(string.Join(", ", floats.Select(f => f.ToString("0.###", CultureInfo.InvariantCulture))))}");
                }
            }

            return "";
        }
    }
}
