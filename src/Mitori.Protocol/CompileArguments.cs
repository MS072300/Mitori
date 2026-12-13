using System.Collections.Generic;

namespace Mitori.Protocol
{
    /// <summary>
    /// .vcxproj から読み取ったコンパイル設定。
    /// VS 側は「プロジェクトに何が書いてあるか」だけを集め、clang の引数への変換は解析サーバー側で行う。
    /// こうしておくと、解析サーバーを VS なしでも（コマンドラインから）試せる。
    /// </summary>
    public sealed class CompileArguments
    {
        /// <summary>"c++14" "c++17" "c++20" "c++latest" "c11" "c17" など。null ならコンパイラの既定。</summary>
        public string? LanguageStandard { get; set; }

        /// <summary>"x86_64-pc-windows-msvc" など。null なら x64。</summary>
        public string? TargetTriple { get; set; }

        /// <summary>_MSC_VER に相当する値。"19.44" など。MSVC 標準ライブラリの版チェックに使われる。</summary>
        public string? MsvcCompatibilityVersion { get; set; }

        /// <summary>/I に相当（プロジェクトの追加インクルードディレクトリ）。</summary>
        public List<string> IncludeDirectories { get; set; } = new List<string>();

        /// <summary>
        /// MSVC と Windows SDK のヘッダなど、システム扱いのディレクトリ。
        /// 1 つ以上あれば clang の自動検出を止め、ここに書いたものだけを使う。
        /// </summary>
        public List<string> SystemIncludeDirectories { get; set; } = new List<string>();

        /// <summary>"NAME" または "NAME=VALUE"。</summary>
        public List<string> Defines { get; set; } = new List<string>();

        /// <summary>/FI に相当（強制インクルード）。</summary>
        public List<string> ForcedIncludes { get; set; } = new List<string>();

        /// <summary>そのまま clang に渡す追加引数（clang-cl 形式）。</summary>
        public List<string> AdditionalArguments { get; set; } = new List<string>();
    }
}
