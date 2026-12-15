using System.Runtime.CompilerServices;
using Mitori.Localization;

namespace Mitori.Tests;

/// <summary>
/// テストは日本語の文（「全部 0」など）で確かめるので、言葉を日本語に決めておく。
/// </summary>
/// <remarks>
/// 決めないと、OS の表示言語に合わせて英語になる。GitHub Actions の Windows は英語なので、
/// 手元では通るテストが CI でだけ落ちていた（"全部 0" ではなく "All zero" が出る）。
/// テストの DLL が読み込まれたとき、どのテストよりも先に 1 回だけ動く。
/// </remarks>
internal static class TestLanguage
{
    [ModuleInitializer]
    internal static void UseJapanese() => Text.Language = Text.Japanese;
}

/// <summary>
/// 言葉を切り替えるテストを入れるまとまり。ほかのテストと同時に動かさない
/// （Text.Language は 1 つしか無いので、切り替えている間にほかのテストの文が英語になってしまう）。
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class LanguageSwitching
{
    public const string Name = "言葉を切り替えるテスト";
}
