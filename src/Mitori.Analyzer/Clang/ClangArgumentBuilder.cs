using Mitori.Protocol;

namespace Mitori.Analyzer.Clang;

/// <summary>
/// CompileArguments を libclang に渡すコマンドラインに変換する。
/// </summary>
/// <remarks>
/// clang-cl（MSVC 互換のドライバ）として振る舞わせる。理由:
/// <list type="bullet">
/// <item>/imsvc で渡したディレクトリが clang 組み込みヘッダの「後」に並ぶ。MSVC の intrin.h などが
///   clang 側のヘッダを #include_next する作りなので、この順番でないと壊れる。</item>
/// <item>/X で clang 自身による VS の自動検出を止められる。プロジェクトの設定と違う版の
///   MSVC ヘッダを拾う事故を防ぐ。</item>
/// <item>-fms-compatibility, -fms-extensions などが既定で有効になる。</item>
/// </list>
/// </remarks>
internal static class ClangArgumentBuilder
{
    private const string DefaultTriple = "x86_64-pc-windows-msvc";

    /// <summary>
    /// 先頭要素 (argv[0]) を含む完全なコマンドラインを返す。
    /// CXTranslationUnit.TryParseFullArgv と組み合わせて使う。
    /// </summary>
    public static List<string> Build(string filePath, CompileArguments arguments, string? resourceDirectory)
    {
        var args = new List<string>
        {
            "clang-cl.exe",
            "--driver-mode=cl",
        };

        var isC = string.Equals(Path.GetExtension(filePath), ".c", StringComparison.OrdinalIgnoreCase);

        // ヘッダ (.h) を単体で開いたときも C++ として扱う。
        args.Add(isC ? "/TC" : "/TP");

        // ヘッダを単体で解析すると "#pragma once in main file" が必ず出るので止める。
        args.Add("-Wno-pragma-once-outside-header");
        args.Add("--target=" + (arguments.TargetTriple ?? DefaultTriple));

        if (!string.IsNullOrWhiteSpace(arguments.LanguageStandard))
        {
            args.Add("/std:" + arguments.LanguageStandard);
        }

        if (!isC)
        {
            args.Add("/EHsc");

            // MSVC の STL は「この版の clang 以上でないと使えない」と static_assert で止める（STL1000）。
            // VS の更新で STL だけ新しくなると、同梱の libclang が 1 つ古いだけで全ファイルの先頭でエラーになるので、
            // この確認だけ外す（解析は STL の中身をほぼそのまま読めるので、実害はまず無い）。
            args.Add("/D_ALLOW_COMPILER_AND_STL_VERSION_MISMATCH");
        }

        if (!string.IsNullOrWhiteSpace(arguments.MsvcCompatibilityVersion))
        {
            args.Add("-fms-compatibility-version=" + arguments.MsvcCompatibilityVersion);
        }

        if (resourceDirectory is not null)
        {
            args.Add("-resource-dir");
            args.Add(resourceDirectory);
        }

        if (arguments.SystemIncludeDirectories.Count > 0)
        {
            args.Add("/X");
            foreach (var directory in arguments.SystemIncludeDirectories)
            {
                args.Add("/imsvc");
                args.Add(directory);
            }
        }

        foreach (var define in arguments.Defines)
        {
            args.Add("/D" + define);
        }

        foreach (var directory in arguments.IncludeDirectories)
        {
            args.Add("/I");
            args.Add(directory);
        }

        foreach (var file in arguments.ForcedIncludes)
        {
            args.Add("/FI");
            args.Add(file);
        }

        args.AddRange(arguments.AdditionalArguments);
        return args;
    }
}
