using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Mitori.Localization
{
    /// <summary>
    /// 翻訳の表（{ "日本語": "English", … } の形の JSON）を読む。
    /// </summary>
    /// <remarks>
    /// netstandard2.0 には JSON の読み取りが無く、VS の中で System.Text.Json の版を合わせるのも面倒なので、
    /// 「文字列から文字列への 1 段の表」だけを読む小さな読み取りにしている。
    /// </remarks>
    public static class StringTable
    {
        public static Dictionary<string, string> Parse(string json)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            var i = 0;
            SkipSpace(json, ref i);
            Expect(json, ref i, '{');
            SkipSpace(json, ref i);
            if (Peek(json, i) == '}')
            {
                return result;
            }

            while (true)
            {
                SkipSpace(json, ref i);
                var key = ReadString(json, ref i);
                SkipSpace(json, ref i);
                Expect(json, ref i, ':');
                SkipSpace(json, ref i);
                var value = ReadString(json, ref i);
                result[key] = value;
                SkipSpace(json, ref i);
                if (Peek(json, i) == ',')
                {
                    i++;
                    continue;
                }

                Expect(json, ref i, '}');
                return result;
            }
        }

        /// <summary>表を JSON に書く（鍵の順は渡した順）。tools の翻訳の道具が使う。</summary>
        public static string Write(IEnumerable<KeyValuePair<string, string>> entries)
        {
            var builder = new StringBuilder();
            builder.Append("{\n");
            var first = true;
            foreach (var entry in entries)
            {
                if (!first)
                {
                    builder.Append(",\n");
                }

                first = false;
                builder.Append("  ").Append(Quote(entry.Key)).Append(": ").Append(Quote(entry.Value));
            }

            builder.Append("\n}\n");
            return builder.ToString();
        }

        public static string Quote(string text)
        {
            var builder = new StringBuilder(text.Length + 2);
            builder.Append('"');
            foreach (var c in text)
            {
                switch (c)
                {
                    case '"': builder.Append("\\\""); break;
                    case '\\': builder.Append("\\\\"); break;
                    case '\n': builder.Append("\\n"); break;
                    case '\r': builder.Append("\\r"); break;
                    case '\t': builder.Append("\\t"); break;
                    default:
                        if (c < 0x20)
                        {
                            builder.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            builder.Append(c);
                        }

                        break;
                }
            }

            builder.Append('"');
            return builder.ToString();
        }

        private static string ReadString(string json, ref int i)
        {
            Expect(json, ref i, '"');
            var builder = new StringBuilder();
            while (i < json.Length)
            {
                var c = json[i++];
                if (c == '"')
                {
                    return builder.ToString();
                }

                if (c != '\\')
                {
                    builder.Append(c);
                    continue;
                }

                if (i >= json.Length)
                {
                    break;
                }

                var escaped = json[i++];
                switch (escaped)
                {
                    case 'n': builder.Append('\n'); break;
                    case 'r': builder.Append('\r'); break;
                    case 't': builder.Append('\t'); break;
                    case 'b': builder.Append('\b'); break;
                    case 'f': builder.Append('\f'); break;
                    case 'u':
                        if (i + 4 > json.Length)
                        {
                            throw Error(json, i, "\\u の後が短い");
                        }

                        builder.Append((char)int.Parse(json.Substring(i, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                        i += 4;
                        break;
                    default: builder.Append(escaped); break;
                }
            }

            throw Error(json, i, "文字列が閉じていない");
        }

        private static void SkipSpace(string json, ref int i)
        {
            while (i < json.Length && char.IsWhiteSpace(json[i]))
            {
                i++;
            }
        }

        private static char Peek(string json, int i) => i < json.Length ? json[i] : '\0';

        private static void Expect(string json, ref int i, char c)
        {
            if (Peek(json, i) != c)
            {
                throw Error(json, i, $"'{c}' が要る");
            }

            i++;
        }

        private static FormatException Error(string json, int i, string message)
        {
            var line = 1;
            for (var k = 0; k < i && k < json.Length; k++)
            {
                if (json[k] == '\n')
                {
                    line++;
                }
            }

            return new FormatException($"翻訳の表の {line} 行目: {message}");
        }
    }
}
