using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Mitori.Localization
{
    /// <summary>
    /// 画面と解析の結果に出す文字を、日本語か英語にする。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 日本語の文そのものを鍵にする（gettext と同じ考え）。コードには日本語のまま書き、
    /// <c>L("調べる")</c>・<c>F($"{n} 個")</c> で包む。英語は Localization/en.json に「日本語 → 英語」で置く。
    /// 鍵の名前を別に考えなくてよく、コードを読めば何が出るか分かる。
    /// </para>
    /// <para>
    /// <c>F</c> は補間文字列を FormattableString で受け取るので、鍵は <c>"{0} 個"</c> のように
    /// 値の所が番号になった形（<see cref="FormattableString.Format"/>）。英語の側も同じ番号を使う。
    /// </para>
    /// <para>
    /// 英語が無い文は日本語のまま出す（足りない文は <see cref="Missing"/> に溜まる。tests の TranslationTests でも見つかる）。
    /// </para>
    /// <para>
    /// 言葉は VS 拡張機能と解析サーバーで同じにする。VS 拡張機能が決めて、解析サーバーには
    /// 環境変数 <see cref="EnvironmentVariable"/> で渡す。
    /// </para>
    /// </remarks>
    public static class Text
    {
        /// <summary>言葉を決める環境変数（"ja" か "en"）。無ければ OS・VS の表示言語に合わせる。</summary>
        public const string EnvironmentVariable = "MITORI_LANG";

        public const string Japanese = "ja";
        public const string English = "en";

        private static readonly object Gate = new object();
        private static Dictionary<string, string>? table;
        private static string language = Detect(null);

        /// <summary>今の言葉（"ja" か "en"）。</summary>
        public static string Language
        {
            get => language;
            set
            {
                lock (Gate)
                {
                    language = Detect(value);
                    table = null;
                }
            }
        }

        public static bool IsJapanese => language == Japanese;

        /// <summary>
        /// 行頭の印（参考・箇条書き）。<c>L("・")</c> は区切り（英語では ", "）なので、印にはこちらを使う。
        /// </summary>
        public static string Bullet => IsJapanese ? "・" : "•";

        /// <summary>補足のかっこ。日本語は全角の（）、英語は前に空白を置いた半角の ( )。</summary>
        public static string Paren(string text) => IsJapanese ? "（" + text + "）" : " (" + text + ")";

        /// <summary>項目どうしの間（日本語は全角の空白、英語は半角 2 つ）。</summary>
        public static string Gap => IsJapanese ? "\u3000" : "  ";

        /// <summary>英語にしようとして見つからなかった文（開発用）。</summary>
        public static HashSet<string> Missing { get; } = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>文 1 つ（値を埋め込まないもの）。</summary>
        public static string L(string japanese) => Lookup(japanese);

        /// <summary>値を埋め込む文。<c>F($"{count} 個")</c> のように補間文字列で書く。</summary>
        public static string F(FormattableString japanese)
        {
            var format = Lookup(japanese.Format);
            try
            {
                return string.Format(CultureInfo.CurrentCulture, format, japanese.GetArguments());
            }
            catch (FormatException)
            {
                // 英語の側の {番号} が壊れていても、日本語で出す。
                return japanese.ToString(CultureInfo.CurrentCulture);
            }
        }

        /// <summary>"ja"・"en"・"ja-JP"・"en-US" など。空なら環境変数、それも無ければ表示言語。</summary>
        public static string Detect(string? requested)
        {
            if (string.IsNullOrWhiteSpace(requested))
            {
                requested = Environment.GetEnvironmentVariable(EnvironmentVariable);
            }

            if (string.IsNullOrWhiteSpace(requested))
            {
                requested = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            }

            return requested!.StartsWith(Japanese, StringComparison.OrdinalIgnoreCase) ? Japanese : English;
        }

        /// <summary>英語の表（テスト用にも公開）。</summary>
        public static IReadOnlyDictionary<string, string> EnglishTable
        {
            get
            {
                lock (Gate)
                {
                    return table ??= Load(English);
                }
            }
        }

        private static string Lookup(string japanese)
        {
            if (language == Japanese || japanese.Length == 0)
            {
                return japanese;
            }

            if (EnglishTable.TryGetValue(japanese, out var english) && english.Length > 0)
            {
                return english;
            }

            lock (Gate)
            {
                Missing.Add(japanese);
            }

            return japanese;
        }

        private static Dictionary<string, string> Load(string name)
        {
            var assembly = typeof(Text).Assembly;
            using var stream = assembly.GetManifestResourceStream($"Mitori.Localization.{name}.json");
            if (stream is null)
            {
                return new Dictionary<string, string>(StringComparer.Ordinal);
            }

            using var reader = new StreamReader(stream, Encoding.UTF8);
            return StringTable.Parse(reader.ReadToEnd());
        }
    }
}
