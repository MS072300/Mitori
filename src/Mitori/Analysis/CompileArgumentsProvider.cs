using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using EnvDTE;
using EnvDTE80;
using Mitori.Protocol;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.VCProjectEngine;
using static Mitori.Localization.Text;

namespace Mitori.Analysis
{
    /// <summary>
    /// .vcxproj の設定（インクルードパス、#define、C++ の版など）を読み取り、CompileArguments にする。
    /// </summary>
    /// <remarks>
    /// ここが正しくないと、clang は MSVC と違う条件でコードを読むことになり、
    /// 「VS ではビルドできるのに Mitori ではエラーになる」状態になる。段階 0 でいちばん大事な部分。
    /// </remarks>
    internal static class CompileArgumentsProvider
    {
        /// <param name="label">
        /// 「プロジェクト名 | 構成」の表示用文字列。設定を読めなかったときは、その理由。
        /// </param>
        /// <returns>C++ プロジェクトの設定を読めなければ null（clang の既定設定で解析する）。</returns>
        public static CompileArguments? TryCreate(DTE2 dte, Document document, out string label)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            var filePath = document.FullName;
            if (!TryFindVCProjectItem(dte, document, out var item, out var project, out var reason))
            {
                label = F($"プロジェクトの設定を読めません: {reason}");
                return null;
            }

            if (!(project.ActiveConfiguration is VCConfiguration configuration))
            {
                label = F($"プロジェクトの設定を読めません: {project.Name} のアクティブな構成を取得できません");
                return null;
            }

            label = $"{project.Name} | {configuration.Name}";
            return Create(filePath, ProjectSettings.Read(configuration), GetClRule(item.Object as VCFile, configuration));
        }

        /// <summary>
        /// プロジェクトの .cpp（ビルドから除外されていないもの）すべての設定。プロジェクト全体の索引に使う。
        /// ファイルが多いと時間がかかるので、yield で時々 UI スレッドを手放す（VS が固まらないように）。
        /// </summary>
        public static async System.Threading.Tasks.Task<List<Protocol.Indexing.IndexFile>> CollectSolutionFilesAsync(
            DTE2 dte, Microsoft.VisualStudio.Threading.JoinableTaskFactory joinableTaskFactory)
        {
            await joinableTaskFactory.SwitchToMainThreadAsync();
            var result = new List<Protocol.Indexing.IndexFile>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // UI スレッドをいったん手放し、ほかの（優先度の高い）仕事を先に済ませてもらってから戻る。
            async System.Threading.Tasks.Task YieldAsync()
            {
                await joinableTaskFactory.RunAsync(VsTaskRunContext.UIThreadBackgroundPriority, async () =>
                {
                    await joinableTaskFactory.SwitchToMainThreadAsync(alwaysYield: true);
                });
                await joinableTaskFactory.SwitchToMainThreadAsync();
            }

            foreach (var project in EnumerateVCProjects(dte).ToList())
            {
                await joinableTaskFactory.SwitchToMainThreadAsync();
                if (!(project.ActiveConfiguration is VCConfiguration configuration) || !(project.Files is IVCCollection files))
                {
                    continue;
                }

                var settings = ProjectSettings.Read(configuration);
                var count = 0;
                foreach (var item in files.Cast<object>().ToList())
                {
                    await joinableTaskFactory.SwitchToMainThreadAsync();
                    if (!(item is VCFile { ItemType: "ClCompile" } file) || IsExcluded(file, configuration) || !seen.Add(file.FullPath))
                    {
                        continue;
                    }

                    result.Add(new Protocol.Indexing.IndexFile
                    {
                        FilePath = file.FullPath,
                        Arguments = Create(file.FullPath, settings, GetClRule(file, configuration)),
                    });

                    if (++count % 10 == 0)
                    {
                        await YieldAsync();
                    }
                }

                await YieldAsync();
            }

            return result;
        }

        /// <summary>
        /// 「気になる所」で調べるプロジェクト（.vcxproj ごと）と、今の構成で展開した出力先・作業フォルダ。
        /// </summary>
        public static async System.Threading.Tasks.Task<List<Protocol.Smells.SmellProject>> CollectSmellProjectsAsync(
            DTE2 dte, Microsoft.VisualStudio.Threading.JoinableTaskFactory joinableTaskFactory)
        {
            await joinableTaskFactory.SwitchToMainThreadAsync();
            var result = new List<Protocol.Smells.SmellProject>();
            foreach (var project in EnumerateVCProjects(dte).ToList())
            {
                try
                {
                    if (!(project.ActiveConfiguration is VCConfiguration configuration) || string.IsNullOrEmpty(project.ProjectFile))
                    {
                        continue;
                    }

                    var projectDirectory = configuration.Evaluate("$(ProjectDir)");
                    string FullPath(string value)
                    {
                        if (string.IsNullOrWhiteSpace(value) || value.Contains("$("))
                        {
                            return "";
                        }

                        try
                        {
                            return System.IO.Path.GetFullPath(System.IO.Path.IsPathRooted(value) ? value : System.IO.Path.Combine(projectDirectory, value));
                        }
                        catch (Exception e) when (e is ArgumentException || e is NotSupportedException || e is System.IO.PathTooLongException)
                        {
                            return "";
                        }
                    }

                    var working = FullPath(configuration.Evaluate("$(LocalDebuggerWorkingDirectory)"));
                    result.Add(new Protocol.Smells.SmellProject
                    {
                        ProjectFile = project.ProjectFile,
                        IntermediateDirectory = FullPath(configuration.Evaluate("$(IntDir)")),
                        OutputDirectory = FullPath(configuration.Evaluate("$(OutDir)")),
                        WorkingDirectory = working.Length > 0 ? working : FullPath(projectDirectory),
                    });
                }
                catch (COMException)
                {
                    // 読み込まれていないプロジェクトなど。
                }
            }

            return result;
        }

        private static IEnumerable<VCProject> EnumerateVCProjects(DTE2 dte)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var pending = new Stack<Project>();
            foreach (Project project in dte.Solution.Projects)
            {
                pending.Push(project);
            }

            while (pending.Count > 0)
            {
                var project = pending.Pop();
                object? inner = null;
                try
                {
                    inner = project.Object;

                    // ソリューションフォルダの中のプロジェクト。
                    if (project.Kind == ProjectKinds.vsProjectKindSolutionFolder && project.ProjectItems is ProjectItems children)
                    {
                        foreach (ProjectItem child in children)
                        {
                            if (child.SubProject is Project sub)
                            {
                                pending.Push(sub);
                            }
                        }
                    }
                }
                catch (Exception e) when (e is COMException || e is NotImplementedException)
                {
                    // 読み込まれていないプロジェクトなど。
                }

                if (inner is VCProject vcProject)
                {
                    yield return vcProject;
                }
            }
        }

        private static bool IsExcluded(VCFile file, VCConfiguration configuration)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                return file.FileConfigurations is IVCCollection configurations
                    && configurations.Item(configuration.Name) is VCFileConfiguration fileConfiguration
                    && fileConfiguration.ExcludedFromBuild;
            }
            catch (COMException)
            {
                return false;
            }
        }

        /// <summary>プロジェクト単位で決まる設定（ファイルごとに読むと遅いので、プロジェクトごとに 1 回だけ読む）。</summary>
        private sealed class ProjectSettings
        {
            public string ProjectDirectory { get; private set; } = "";
            public string? TargetTriple { get; private set; }
            public string? MsvcVersion { get; private set; }
            public List<string> SystemDirectories { get; private set; } = new List<string>();
            public List<string> UserIncludePath { get; private set; } = new List<string>();

            public static ProjectSettings Read(VCConfiguration configuration)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                var projectDirectory = configuration.Evaluate("$(ProjectDir)");

                // システムヘッダとして扱うのは、MSVC・Windows SDK・「外部インクルード」だけ。
                // システムヘッダの中は追跡のときに読み飛ばすので、ここに自分のコードが入ると追跡から漏れる。
                var systemDirectories = SplitPaths(
                        configuration.Evaluate("$(VC_IncludePath)") + ";"
                        + configuration.Evaluate("$(WindowsSDK_IncludePath)") + ";"
                        + configuration.Evaluate("$(ExternalIncludePath)"),
                        projectDirectory)
                    .ToList();

                return new ProjectSettings
                {
                    ProjectDirectory = projectDirectory,
                    TargetTriple = ToTargetTriple(configuration.Evaluate("$(Platform)")),
                    MsvcVersion = ToMsvcVersion(configuration.Evaluate("$(VCToolsVersion)")),
                    SystemDirectories = systemDirectories,
                    // 「VC++ ディレクトリ」のインクルードパス (IncludePath) には、上のシステムヘッダに加えて
                    // プロジェクトが足したもの（KamataEngine などのライブラリ）が入っている。足された分は普通の /I として渡す。
                    UserIncludePath = SplitPaths(configuration.Evaluate("$(IncludePath)"), projectDirectory)
                        .Where(path => !systemDirectories.Contains(path, StringComparer.OrdinalIgnoreCase))
                        .ToList(),
                };
            }
        }

        private static CompileArguments Create(string filePath, ProjectSettings settings, IVCRulePropertyStorage? cl)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var isC = string.Equals(Path.GetExtension(filePath), ".c", StringComparison.OrdinalIgnoreCase);

            var arguments = new CompileArguments
            {
                LanguageStandard = isC
                    ? ToCStandard(cl?.GetEvaluatedPropertyValue("LanguageStandard_C"))
                    : ToCppStandard(cl?.GetEvaluatedPropertyValue("LanguageStandard")),
                TargetTriple = settings.TargetTriple,
                MsvcCompatibilityVersion = settings.MsvcVersion,
            };

            arguments.IncludeDirectories.AddRange(
                SplitPaths(cl?.GetEvaluatedPropertyValue("AdditionalIncludeDirectories"), settings.ProjectDirectory)
                    .Concat(settings.UserIncludePath)
                    .Distinct(StringComparer.OrdinalIgnoreCase));

            arguments.SystemIncludeDirectories.AddRange(settings.SystemDirectories);

            arguments.Defines.AddRange(SplitList(cl?.GetEvaluatedPropertyValue("PreprocessorDefinitions")));

            arguments.ForcedIncludes.AddRange(
                SplitPaths(cl?.GetEvaluatedPropertyValue("ForcedIncludeFiles"), settings.ProjectDirectory));

            return arguments;
        }

        /// <summary>
        /// ファイルが属する C++ プロジェクトを探す。
        /// まずドキュメント自身が知っているプロジェクト項目を見て、駄目ならソリューション全体からパスで探す
        /// （開き方によっては、ドキュメントが「その他のファイル」扱いになっていることがあるため）。
        /// </summary>
        private static bool TryFindVCProjectItem(
            DTE2 dte, Document document,
            out ProjectItem item, out VCProject project, out string reason)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            var reasons = new List<string>();
            var candidates = new[]
            {
                (L("ドキュメント"), (Func<ProjectItem?>)(() =>
                {
                    ThreadHelper.ThrowIfNotOnUIThread();
                    return document.ProjectItem;
                })),
                (L("ソリューション検索"), () =>
                {
                    ThreadHelper.ThrowIfNotOnUIThread();
                    return dte.Solution?.FindProjectItem(document.FullName);
                }),
            };

            foreach (var (source, getItem) in candidates)
            {
                try
                {
                    var candidate = getItem();
                    if (candidate is null)
                    {
                        reasons.Add(F($"{source}: 見つからない"));
                        continue;
                    }

                    var containingProject = candidate.ContainingProject;
                    var projectObject = containingProject?.Object;
                    if (projectObject is VCProject vcProject)
                    {
                        item = candidate;
                        project = vcProject;
                        reason = "";
                        return true;
                    }

                    // COM オブジェクトでも、TypeDescriptor なら実際のクラス名がわかる。
                    var typeName = projectObject is null ? "null" : System.ComponentModel.TypeDescriptor.GetClassName(projectObject);
                    reasons.Add(F($"{source}: プロジェクト '{containingProject?.Name}' (種類 {containingProject?.Kind}, {typeName}) は C++ プロジェクトとして読めない"));
                }
                catch (Exception e) when (e is COMException || e is InvalidCastException || e is NotImplementedException)
                {
                    reasons.Add($"{source}: {e.GetType().Name} {e.Message}");
                }
            }

            item = null!;
            project = null!;
            reason = string.Join(" / ", reasons);
            return false;
        }

        /// <summary>
        /// コンパイラ (CL) の設定を取る。ファイル個別の設定（そのファイルだけ #define が違う等）があればそちらを優先する。
        /// </summary>
        private static IVCRulePropertyStorage? GetClRule(VCFile? vcFile, VCConfiguration configuration)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                // ヘッダ (ClInclude) にはコンパイラ設定が無いので、.cpp (ClCompile) のときだけファイル個別の設定を見る。
                if (vcFile is { ItemType: "ClCompile" } file
                    && file.FileConfigurations is IVCCollection fileConfigurations
                    && fileConfigurations.Item(configuration.Name) is VCFileConfiguration fileConfiguration
                    && fileConfiguration.Tool is IVCRulePropertyStorage fileRule)
                {
                    return fileRule;
                }
            }
            catch (COMException)
            {
            }

            return (configuration.Rules as IVCCollection)?.Item("CL") as IVCRulePropertyStorage;
        }

        /// <summary>"stdcpp20" → "c++20"</summary>
        private static string? ToCppStandard(string? value)
        {
            if (string.IsNullOrWhiteSpace(value) || !value!.StartsWith("stdcpp", StringComparison.OrdinalIgnoreCase))
            {
                return null; // 既定 (C++14)
            }

            var version = value.Substring("stdcpp".Length);

            // "23preview" など、clang-cl が知らない可能性のある値は latest に寄せる。
            return version is "14" or "17" or "20" ? "c++" + version : "c++latest";
        }

        /// <summary>"stdc17" → "c17"</summary>
        private static string? ToCStandard(string? value)
        {
            if (string.IsNullOrWhiteSpace(value) || !value!.StartsWith("stdc", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var version = value.Substring("stdc".Length);
            return version is "11" or "17" ? "c" + version : "c17";
        }

        private static string? ToTargetTriple(string? platform) => platform?.ToUpperInvariant() switch
        {
            "X64" => "x86_64-pc-windows-msvc",
            "WIN32" => "i686-pc-windows-msvc",
            "X86" => "i686-pc-windows-msvc",
            "ARM64" => "aarch64-pc-windows-msvc",
            _ => null,
        };

        /// <summary>ツールセット "14.44.35207" → _MSC_VER 相当 "19.44"</summary>
        private static string? ToMsvcVersion(string? toolsVersion)
        {
            var parts = toolsVersion?.Split('.');
            return parts is { Length: >= 2 } && int.TryParse(parts[1], out var minor) ? $"19.{minor}" : null;
        }

        /// <summary>";" 区切りのリストを分解する。評価されずに残った %(...) $(...) は捨てる。</summary>
        private static IEnumerable<string> SplitList(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return Enumerable.Empty<string>();
            }

            return value!
                .Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim().Trim('"'))
                .Where(s => s.Length > 0 && !s.Contains("%(") && !s.Contains("$("))
                .Distinct(StringComparer.Ordinal);
        }

        private static IEnumerable<string> SplitPaths(string? value, string baseDirectory) =>
            SplitList(value)
                .Select(path => ToFullPath(path, baseDirectory))
                .Distinct(StringComparer.OrdinalIgnoreCase);

        private static string ToFullPath(string path, string baseDirectory)
        {
            try
            {
                return Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(baseDirectory, path));
            }
            catch (Exception e) when (e is ArgumentException || e is NotSupportedException || e is PathTooLongException)
            {
                return path;
            }
        }
    }
}
