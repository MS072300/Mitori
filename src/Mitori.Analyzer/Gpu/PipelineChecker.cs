using System.Diagnostics;
using System.Text.RegularExpressions;
using Mitori.Analyzer.Indexing;
using Mitori.Protocol;
using Mitori.Protocol.Gpu;
using static Mitori.Localization.Text;

namespace Mitori.Analyzer.Gpu;

/// <summary>
/// 索引に控えたパイプラインの設定（PipelineFacts）と、シェーダーのファイルを突き合わせる。
/// </summary>
/// <remarks>
/// <para>どれも、合っていないと CreateGraphicsPipelineState が失敗するか、描画が黙って壊れる所。</para>
/// <list type="bullet">
/// <item>ルートシグネチャ: シェーダーが使うレジスタ（b・t・u・s と space）を、どれかのルートパラメータ・静的サンプラーが、そのシェーダーから見える形で持っているか。</item>
/// <item>頂点の入力: 頂点シェーダーの入力（セマンティクス）が入力レイアウトにあるか、形式の成分の数・型。</item>
/// <item>頂点の構造体: 入力レイアウトの位置・大きさと、C++ の頂点の構造体（名前に Vertex を含む、数値だけの構造体から選ぶ）。</item>
/// <item>VS → PS: ピクセルシェーダーが読むものを、その前の段が出しているか。</item>
/// <item>出力: NumRenderTargets・RTVFormats と、ピクセルシェーダーの SV_Target。</item>
/// <item>描画で渡すもの: 描画の関数の SetGraphicsRoot〜 の番号と、ルートパラメータの種類・シェーダーが受ける型（PipelineChecker.Bindings.cs）。</item>
/// </list>
/// <para>シェーダーは、使われているものだけを見る（入口の関数から呼んでいる関数の中で、名前が出てくるもの）。コンパイラも使わないレジスタは捨てるため。</para>
/// </remarks>
internal static partial class PipelineChecker
{
    private const long MaxShaderBytes = 2 * 1024 * 1024;

    private static readonly Regex SemanticPattern = new(@"^(.*?)(\d*)$", RegexOptions.Compiled);
    private static readonly Regex TypePattern = new(
        @"^(?:(?:snorm|unorm)\s*)?(float|half|double|int|uint|bool|dword|min16float|min10float|min16int|min12int|min16uint|uint16_t|int16_t|float16_t|uint64_t|int64_t)(\d)?(?:x(\d))?$",
        RegexOptions.Compiled);
    private static readonly Regex VectorPattern = new(@"^vector<(\w+),(\d)>$", RegexOptions.Compiled);
    private static readonly Regex FormatPattern = new(@"^((?:[RGBAXSD]\d+)+)_(FLOAT|UNORM|SNORM|UINT|SINT|TYPELESS)(?:_SRGB)?$", RegexOptions.Compiled);

    private static readonly string[] StageOrder = { "VS", "HS", "DS", "GS", "PS" };

    public static PipelineCheckResult Run(ProjectIndex project, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        if (project.GetStatus().TotalFiles == 0 || project.SolutionPath is not { } solution || Path.GetDirectoryName(solution) is not { } root || !Directory.Exists(root))
        {
            return new PipelineCheckResult { Message = L("ソリューションを開いて、プロジェクトの索引ができると調べられます。") };
        }

        var all = project.PipelineFacts;
        var shaders = all.SelectMany(f => f.Shaders).GroupBy(s => s.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var roots = all.SelectMany(f => f.RootSignatures).GroupBy(r => r.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var pipelines = all.SelectMany(f => f.Pipelines)
            .GroupBy(p => $"{p.Location?.FilePath}|{p.Location?.Line}", StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        var files = ReadShaders(root, cancellationToken);
        var library = new ShaderLibrary(files);
        var bindings = BuildBindings(all, roots, project.Calls, files);
        var vertexStructs = project.Classes
            .Where(c => c.GpuRuns is { Count: > 0 } && c.Size is > 0 && c.Name.Contains("Vertex", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var results = new List<PipelineInfo>();
        foreach (var pipeline in pipelines)
        {
            cancellationToken.ThrowIfCancellationRequested();
            results.Add(Check(pipeline, shaders, roots, library, vertexStructs, bindings));
        }

        var order = new Dictionary<GpuMatchState, int>
        {
            [GpuMatchState.Mismatch] = 0, [GpuMatchState.Unreadable] = 1, [GpuMatchState.Note] = 2, [GpuMatchState.Match] = 3, [GpuMatchState.NoCandidate] = 4,
        };

        return new PipelineCheckResult
        {
            Succeeded = true,
            ShaderFileCount = files.Count,
            Scope = project.DescribeScope(),
            ElapsedMilliseconds = stopwatch.Elapsed.TotalMilliseconds,
            Pipelines = results.OrderBy(r => order[r.State]).ThenBy(r => r.Function, StringComparer.Ordinal).ToList(),
            Message = results.Count == 0
                ? L("CreateGraphicsPipelineState を呼んでいる所が見つかりませんでした（索引の .cpp の中で、D3D12_GRAPHICS_PIPELINE_STATE_DESC を組み立てて呼んでいる所を探します）。")
                : null,
        };
    }

    private static List<HlslFile> ReadShaders(string root, CancellationToken cancellationToken)
    {
        var files = new List<HlslFile>();
        foreach (var path in GpuLayoutComparer.EnumerateShaders(root))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (new FileInfo(path).Length <= MaxShaderBytes)
                {
                    files.Add(HlslReader.Read(path, File.ReadAllText(path)));
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }

        return files;
    }

    // ---- 1 つのパイプライン ----

    private static PipelineInfo Check(
        PsoFact pso,
        IReadOnlyDictionary<string, List<ShaderFact>> shaders,
        IReadOnlyDictionary<string, RootSignatureFact> roots,
        ShaderLibrary library,
        IReadOnlyList<Diagrams.ClassModel> vertexStructs,
        BindingContext bindings)
    {
        var rows = new List<PipelineRow>();
        var programs = new Dictionary<string, ShaderProgram>(StringComparer.Ordinal);
        var shaderNames = new List<string>();
        foreach (var stage in StageOrder)
        {
            if (!pso.ShaderKeys.TryGetValue(stage, out var key) || key.Length == 0)
            {
                continue;
            }

            var variable = pso.ShaderTexts.GetValueOrDefault(stage, "");
            if (!shaders.TryGetValue(key, out var compiled))
            {
                shaderNames.Add($"{stage}: {variable}{Paren("?")}");
                rows.Add(Row(L("シェーダー"), PipelineRowState.Unknown, $"{stage} = {variable}", "",
                    F($"{variable} にシェーダーをコンパイルして入れている所が見つかりません（ファイル名を文字列で直接渡している所を探します）。この段は調べられません。"), pso.Location, null));
                continue;
            }

            var fact = compiled[0];
            var program = library.Load(fact, stage);
            shaderNames.Add($"{stage}: {Path.GetFileName(fact.File)}");
            if (program.Problem is { } problem)
            {
                rows.Add(Row(L("シェーダー"), PipelineRowState.Unknown, $"{stage} = {variable}", fact.File, problem, fact.Location, program.EntryFile is { } f ? At(f.FilePath, 1) : null));
                continue;
            }

            if (compiled.Select(c => c.File).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
            {
                rows.Add(Row(L("シェーダー"), PipelineRowState.Note, $"{stage} = {variable}", fact.File,
                    F($"{variable} には {compiled.Count} か所でシェーダーを入れています（{string.Join(L("・"), compiled.Select(c => Path.GetFileName(c.File)).Distinct())}）。最初の {Path.GetFileName(fact.File)} で調べました。"),
                    fact.Location, null));
            }

            programs[stage] = program;
        }

        RootSignatureFact? root = null;
        if (pso.RootSignatureKey is { } rootKey)
        {
            roots.TryGetValue(rootKey, out root);
        }

        CheckRootSignature(pso, root, programs, rows);
        CheckVertexInput(pso, programs.GetValueOrDefault("VS"), rows);
        CheckVertexStruct(pso, vertexStructs, rows);
        CheckStageLink(programs, rows);
        CheckOutput(pso, programs.GetValueOrDefault("PS"), rows);
        CheckBindings(pso, root, programs, bindings, rows);

        var errors = rows.Count(r => r.State == PipelineRowState.Error);
        var notes = rows.Count(r => r.State == PipelineRowState.Note);
        var unknown = rows.Count(r => r.State == PipelineRowState.Unknown);
        var state = errors > 0 ? GpuMatchState.Mismatch
            : unknown > 0 && programs.Count == 0 ? GpuMatchState.Unreadable
            : notes > 0 || unknown > 0 ? GpuMatchState.Note
            : GpuMatchState.Match;
        var first = rows.FirstOrDefault(r => r.State == PipelineRowState.Error)
            ?? rows.FirstOrDefault(r => r.State == PipelineRowState.Unknown)
            ?? rows.FirstOrDefault(r => r.State == PipelineRowState.Note);

        return new PipelineInfo
        {
            Function = pso.Function,
            Location = pso.Location,
            ShaderText = string.Join(" / ", shaderNames),
            RootSignatureText = pso.RootSignatureText,
            RootSignatureLocation = root?.Location,
            State = state,
            ErrorCount = errors,
            WarningCount = notes,
            Summary = first is null ? L("合っています") : $"{first.Section}: {first.Message}",
            Rows = rows,
        };
    }

    // ---- ルートシグネチャ ----

    private sealed record Cover(int Parameter, bool IsSampler, char Class, long? Base, long? Count, long? Space, long? Visibility, bool IsRootDescriptor, SourceLocation? Location)
    {
        public bool Contains(long index, long space, long count) =>
            Base is { } start && (Space ?? 0) == space && index >= start && (Count is not { } n || n < 0 || index + count <= start + n);
    }

    private static void CheckRootSignature(PsoFact pso, RootSignatureFact? root, Dictionary<string, ShaderProgram> programs, List<PipelineRow> rows)
    {
        var section = L("ルートシグネチャ");
        if (pso.RootSignatureKey is null)
        {
            rows.Add(Row(section, PipelineRowState.Unknown, pso.RootSignatureText, "", L("pRootSignature に入れているものが読めませんでした。"), pso.Location, null));
            return;
        }

        if (root is null)
        {
            rows.Add(Row(section, PipelineRowState.Unknown, pso.RootSignatureText, "",
                F($"{pso.RootSignatureText} を CreateRootSignature で作っている所が見つかりません。"), pso.Location, null));
            return;
        }

        if (root.Problem is { } problem && root.Parameters.Count == 0 && root.Samplers.Count == 0)
        {
            rows.Add(Row(section, PipelineRowState.Unknown, root.Name, "", problem, root.Location, null));
            return;
        }

        if (root.Problem is { } partial)
        {
            rows.Add(Row(section, PipelineRowState.Note, root.Name, "", partial, root.Location, null));
        }

        // ルートシグネチャが持っているレジスタ。
        var covers = new List<Cover>();
        foreach (var parameter in root.Parameters)
        {
            switch (parameter.Type)
            {
                case 0:
                    foreach (var range in parameter.Ranges)
                    {
                        covers.Add(new Cover(parameter.Index, false, RangeClass(range.Type), range.Base, range.Count, range.Space, parameter.Visibility, false, parameter.Location));
                    }

                    break;
                case 1 or 2:
                    covers.Add(new Cover(parameter.Index, false, 'b', parameter.Register, 1, parameter.Space, parameter.Visibility, parameter.Type == 2, parameter.Location));
                    break;
                case 3:
                    covers.Add(new Cover(parameter.Index, false, 't', parameter.Register, 1, parameter.Space, parameter.Visibility, true, parameter.Location));
                    break;
                case 4:
                    covers.Add(new Cover(parameter.Index, false, 'u', parameter.Register, 1, parameter.Space, parameter.Visibility, true, parameter.Location));
                    break;
            }
        }

        foreach (var sampler in root.Samplers)
        {
            covers.Add(new Cover(sampler.Index, true, 's', sampler.Register, 1, sampler.Space, sampler.Visibility, false, sampler.Location));
        }

        // シェーダーが使うレジスタを 1 つずつ探す。
        var usedBy = covers.ToDictionary(c => c, _ => new List<(string Text, HlslBinding Binding)>());
        var problems = new List<PipelineRow>();
        foreach (var (stage, program) in programs)
        {
            if (Denied(root.Flags, stage) && program.UsedBindings.Count > 0)
            {
                problems.Add(Row(section, PipelineRowState.Error, $"Flags = {root.Flags}", F($"{stage}: {program.UsedBindings[0].Name} など"),
                    F($"ルートシグネチャのフラグで {stage} からの読み取りを禁止（DENY_{StageName(stage)}_SHADER_ROOT_ACCESS）しているのに、{stage} がリソースを使っています。"),
                    root.Location, At(program.UsedBindings[0])));
            }

            foreach (var binding in program.UsedBindings)
            {
                var shaderText = $"{stage}: {binding.Kind} {binding.Name} : {binding.RegisterText}";
                if (binding.Index is not { } index)
                {
                    problems.Add(Row(section, PipelineRowState.Note, "", shaderText,
                        L("register(…) を書いていないので、番号はコンパイラが決めます。ルートシグネチャと合わせるなら、register を書いてください。"), null, At(binding)));
                    continue;
                }

                var count = binding.Count ?? 1;
                var matches = covers.Where(c => c.Class == binding.Class && c.Contains(index, binding.Space, count)).ToList();
                var visible = matches.Where(c => Visible(c.Visibility, stage)).ToList();
                if (visible.Count == 0)
                {
                    if (matches.Count > 0)
                    {
                        var hidden = matches[0];
                        problems.Add(Row(section, PipelineRowState.Error, CoverText(root, hidden), shaderText,
                            F($"{Label(hidden)} は {VisibilityText(hidden.Visibility)} からしか見えないので、{stage} からは使えません（PSO の作成が失敗します）。ShaderVisibility を ALL か {StageName(stage)} にしてください。"),
                            hidden.Location, At(binding)));
                    }
                    else
                    {
                        var near = covers.Where(c => c.Class == binding.Class && Visible(c.Visibility, stage))
                            .OrderBy(c => Math.Abs((c.Base ?? 0) - index) + Math.Abs((c.Space ?? 0) - binding.Space) * 100)
                            .FirstOrDefault();
                        var hint = near is null
                            ? F($"{ClassText(binding.Class)} を持つルートパラメータが 1 つもありません。")
                            : (near.Space ?? 0) != binding.Space
                                ? F($"{Label(near)} は space{near.Space ?? 0} です。space が違っていないか確かめてください。")
                                : F($"いちばん近いのは {Label(near)}（{binding.Class}{near.Base}）です。番号がずれていないか確かめてください。");
                        problems.Add(Row(section, PipelineRowState.Error, L("（無い）"), shaderText,
                            F($"ルートシグネチャに {binding.RegisterText} がありません（PSO の作成が失敗します）。{hint}"), root.Location, At(binding)));
                    }

                    continue;
                }

                var cover = visible[0];
                usedBy[cover].Add(($"{stage}: {binding.Name}", binding));
                if (visible.Count > 1)
                {
                    problems.Add(Row(section, PipelineRowState.Error, string.Join(L("・"), visible.Select(Label)), shaderText,
                        F($"{binding.RegisterText} を 2 つ以上のルートパラメータが持っています（重なり。シリアライズが失敗します）。"), cover.Location, At(binding)));
                }

                if (cover.IsRootDescriptor && binding.IsTexture)
                {
                    problems.Add(Row(section, PipelineRowState.Error, CoverText(root, cover), shaderText,
                        L("テクスチャはルートの SRV・UAV（バッファ専用）には置けません。ディスクリプタテーブル（D3D12_DESCRIPTOR_RANGE）にしてください。"),
                        cover.Location, At(binding)));
                }
                else if (cover.IsRootDescriptor && count > 1)
                {
                    problems.Add(Row(section, PipelineRowState.Error, CoverText(root, cover), shaderText,
                        F($"配列（{count} 個）はルートの CBV・SRV・UAV（1 つだけ）には置けません。ディスクリプタテーブルにしてください。"), cover.Location, At(binding)));
                }
            }
        }

        // ルートパラメータの順に並べる（Set〜RootDescriptorTable / ConstantBufferView の番号と同じ）。
        foreach (var group in covers.GroupBy(c => (c.IsSampler, c.Parameter)).OrderBy(g => g.Key.IsSampler).ThenBy(g => g.Key.Parameter))
        {
            var first = group.First();
            var users = group.SelectMany(c => usedBy[c]).ToList();
            rows.Add(Row(section,
                users.Count > 0 ? PipelineRowState.Match : PipelineRowState.Note,
                CoverText(root, first),
                string.Join(L("、"), users.Select(u => u.Text).Distinct()),
                users.Count > 0
                    ? L("使われています")
                    : L("どのシェーダーも使っていません（動きますが、番号・space・見える範囲がずれていないか確かめてください）"),
                first.Location, users.Count > 0 ? At(users[0].Binding) : null));
        }

        rows.AddRange(problems);

        if (pso.InputElements is { Count: > 0 } && root.Flags is { } flags && (flags & 1) == 0)
        {
            rows.Add(Row(section, PipelineRowState.Error, $"Flags = {flags}", "",
                L("入力レイアウト（頂点バッファ）を使うのに、ルートシグネチャのフラグに D3D12_ROOT_SIGNATURE_FLAG_ALLOW_INPUT_ASSEMBLER_INPUT_LAYOUT がありません。"),
                root.Location, null));
        }
    }

    private static string CoverText(RootSignatureFact root, Cover cover)
    {
        if (cover.IsSampler)
        {
            return F($"静的サンプラー[{cover.Parameter}] s{cover.Base}{SpaceText(cover.Space)}（{VisibilityText(cover.Visibility)}）");
        }

        var parameter = root.Parameters.First(p => p.Index == cover.Parameter);
        var body = parameter.Type switch
        {
            0 => F($"テーブル {(string.Join(L("・"), parameter.Ranges.Select(r =>
                $"{RangeClass(r.Type)}{r.Base}{(r.Count is 1 ? "" : r.Count is < 0 ? "〜" : $"〜{r.Base + r.Count - 1}")}{SpaceText(r.Space)}")))}"),
            1 => F($"定数 b{parameter.Register}{SpaceText(parameter.Space)}（{parameter.Num32BitValues} 個）"),
            2 => $"CBV b{parameter.Register}{SpaceText(parameter.Space)}",
            3 => $"SRV t{parameter.Register}{SpaceText(parameter.Space)}",
            4 => $"UAV u{parameter.Register}{SpaceText(parameter.Space)}",
            _ => L("種類が読めない"),
        };
        return $"[{cover.Parameter}] {body}{Paren(VisibilityText(parameter.Visibility))}";
    }

    private static string Label(Cover cover) => cover.IsSampler ? F($"静的サンプラー[{cover.Parameter}]") : F($"ルートパラメータ[{cover.Parameter}]");

    private static char RangeClass(long? type) => type switch { 0 => 't', 1 => 'u', 2 => 'b', 3 => 's', _ => '?' };

    private static string ClassText(char registerClass) => registerClass switch
    {
        'b' => L("定数バッファ（b）"),
        't' => "SRV" + Paren("t"),
        'u' => "UAV" + Paren("u"),
        's' => L("サンプラー（s）"),
        _ => registerClass.ToString(),
    };

    private static string SpaceText(long? space) => space is null or 0 ? "" : $" space{space}";

    private static bool Visible(long? visibility, string stage) => visibility switch
    {
        null or 0 => true,
        1 => stage == "VS",
        2 => stage == "HS",
        3 => stage == "DS",
        4 => stage == "GS",
        5 => stage == "PS",
        _ => false,
    };

    private static string VisibilityText(long? visibility) => visibility switch
    {
        null or 0 => "ALL",
        1 => "VERTEX",
        2 => "HULL",
        3 => "DOMAIN",
        4 => "GEOMETRY",
        5 => "PIXEL",
        6 => "AMPLIFICATION",
        7 => "MESH",
        _ => visibility.ToString()!,
    };

    private static string StageName(string stage) => stage switch
    {
        "VS" => "VERTEX",
        "HS" => "HULL",
        "DS" => "DOMAIN",
        "GS" => "GEOMETRY",
        "PS" => "PIXEL",
        _ => stage,
    };

    /// <summary>D3D12_ROOT_SIGNATURE_FLAG_DENY_〜_SHADER_ROOT_ACCESS。</summary>
    private static bool Denied(long? flags, string stage) => flags is { } f && stage switch
    {
        "VS" => (f & 0x2) != 0,
        "HS" => (f & 0x4) != 0,
        "DS" => (f & 0x8) != 0,
        "GS" => (f & 0x10) != 0,
        "PS" => (f & 0x20) != 0,
        _ => false,
    };

    // ---- 頂点の入力 ----

    private static void CheckVertexInput(PsoFact pso, ShaderProgram? vertex, List<PipelineRow> rows)
    {
        var section = L("頂点の入力");
        if (vertex is null)
        {
            return;
        }

        var inputs = vertex.Inputs.Where(i => !i.IsSystemValue).ToList();
        if (pso.InputElements is not { } elements)
        {
            rows.Add(Row(section, PipelineRowState.Unknown, "InputLayout", "", L("入力レイアウト（pInputElementDescs）を読めませんでした。"), pso.InputLayoutLocation, null));
            return;
        }

        if (elements.Count == 0 && inputs.Count == 0)
        {
            return;
        }

        var offsets = Offsets(elements);
        var used = new HashSet<InputElementFact>();
        foreach (var input in inputs)
        {
            var shaderText = $"{input.Type} {input.Name} : {input.SemanticText}";
            var element = elements.FirstOrDefault(e => Same(e.Semantic, e.SemanticIndex, input));
            if (element is null)
            {
                var similar = elements.Where(e => string.Equals(e.Semantic, input.Semantic, StringComparison.OrdinalIgnoreCase)).ToList();
                var hint = similar.Count > 0
                    ? F($"{string.Join(L("・"), similar.Select(e => $"{e.Semantic}{e.SemanticIndex ?? 0}"))} ならあります（SemanticIndex が違っていないか）。")
                    : "";
                rows.Add(Row(section, PipelineRowState.Error, L("（無い）"), shaderText,
                    F($"入力レイアウトに {input.SemanticText} がありません（PSO の作成が失敗します）。{hint}"), pso.InputLayoutLocation, input.Location));
                continue;
            }

            used.Add(element);
            var cppText = ElementText(element, offsets);
            var format = FormatInfo.Of(element.Format);
            var type = ShaderType.Parse(input.Type);
            if (format is null || type is null)
            {
                rows.Add(Row(section, PipelineRowState.Unknown, cppText, shaderText, L("形式か型が読めないので、成分の数は比べていません。"), element.Location, input.Location));
            }
            else if (format.Kind != type.Kind && !(format.Kind == 'f' && type.Kind == 'f'))
            {
                rows.Add(Row(section, PipelineRowState.Note, cppText, shaderText,
                    F($"形式は {format.KindText} ですが、シェーダーは {type.KindText} で受けています（変換されず、ビットのまま読み替えます。意図していなければ形式か型を直してください）。"),
                    element.Location, input.Location));
            }
            else if (format.Components < type.Components)
            {
                rows.Add(Row(section, PipelineRowState.Note, cppText, shaderText,
                    F($"形式は {format.Components} 成分、シェーダーは {type.Components} 成分で受けています。足りない成分は (0, 0, 0, 1) の順で埋まります{((type.Components == 4 && format.Components == 3 ? L("（位置の w = 1 にするためなら、このままで合っています）。") : "。"))}"),
                    element.Location, input.Location));
            }
            else
            {
                rows.Add(Row(section, PipelineRowState.Match, cppText, shaderText,
                    format.Components > type.Components ? F($"合っています（形式は {format.Components} 成分、使うのは {type.Components} 成分）") : L("合っています"),
                    element.Location, input.Location));
            }
        }

        foreach (var duplicate in elements.GroupBy(e => $"{e.Semantic?.ToUpperInvariant()}{e.SemanticIndex ?? 0}").Where(g => g.Count() > 1))
        {
            rows.Add(Row(section, PipelineRowState.Error, string.Join(L("・"), duplicate.Select(e => $"[{e.Index}]")), duplicate.Key,
                L("同じセマンティクスが 2 つ以上あります（PSO の作成が失敗します）。"), duplicate.First().Location, null));
        }

        foreach (var element in elements.Where(e => !used.Contains(e)))
        {
            rows.Add(Row(section, PipelineRowState.Note, ElementText(element, offsets), "",
                L("頂点シェーダーが使っていません（動きますが、むだに読みます。消し忘れ・名前の間違いでないか確かめてください）。"), element.Location, null));
        }
    }

    /// <summary>D3D12_APPEND_ALIGNED_ELEMENT を、スロットごとに前の要素のすぐ後ろとして計算する。</summary>
    private static Dictionary<InputElementFact, long?> Offsets(List<InputElementFact> elements)
    {
        var offsets = new Dictionary<InputElementFact, long?>();
        var running = new Dictionary<long, long?>();
        foreach (var element in elements)
        {
            var slot = element.Slot ?? 0;
            var current = running.GetValueOrDefault(slot, 0);
            var size = FormatInfo.Of(element.Format)?.Bytes;
            long? offset = element.Offset is { } explicitOffset and >= 0 ? explicitOffset
                : current is { } c && size is { } s ? (s >= 4 ? (c + 3) / 4 * 4 : c)
                : null;
            offsets[element] = offset;
            running[slot] = offset is { } o && size is { } bytes ? o + bytes : null;
        }

        return offsets;
    }

    private static string ElementText(InputElementFact element, Dictionary<InputElementFact, long?> offsets)
    {
        var format = FormatInfo.Of(element.Format)?.Name ?? F($"形式 {element.Format?.ToString() ?? "?"}");
        var offset = offsets.GetValueOrDefault(element) is { } o ? $" +{o}" : "";
        var slot = element.Slot is { } s and > 0 ? F($" スロット{s}") : "";
        var instance = element.Classification == 1 ? L(" インスタンスごと") : "";
        return $"[{element.Index}] {element.Semantic ?? "?"}{element.SemanticIndex ?? 0} {format}{offset}{slot}{instance}";
    }

    private static bool Same(string? semantic, long? index, Signature input) =>
        string.Equals(semantic, input.Semantic, StringComparison.OrdinalIgnoreCase) && (index ?? 0) == input.Index;

    // ---- 頂点の構造体 ----

    private static void CheckVertexStruct(PsoFact pso, IReadOnlyList<Diagrams.ClassModel> candidates, List<PipelineRow> rows)
    {
        var section = L("頂点の構造体");
        if (pso.InputElements is not { Count: > 0 } elements)
        {
            return;
        }

        var offsets = Offsets(elements);
        var vertexElements = elements.Where(e => (e.Slot ?? 0) == 0 && e.Classification != 1).ToList();
        var leaves = new List<(InputElementFact Element, long Offset, FormatInfo Format)>();
        foreach (var element in vertexElements)
        {
            if (offsets.GetValueOrDefault(element) is not { } offset || FormatInfo.Of(element.Format) is not { } format)
            {
                return;
            }

            leaves.Add((element, offset, format));
        }

        if (leaves.Count == 0)
        {
            return;
        }

        var stride = leaves.Max(l => l.Offset + l.Format.Bytes);

        // 名前に Vertex を含む構造体のうち、同じ位置・大きさのメンバ・メンバの数・メンバの名前（position ↔ POSITION）がいちばん合うもの。
        Diagrams.ClassModel? best = null;
        var bestScore = 0;
        var bestExact = 0;
        var bestSameCount = false;
        foreach (var candidate in candidates)
        {
            var members = candidate.GpuRuns!.Select(r => r.TopName).Distinct().ToList();
            var exact = leaves.Count(l => candidate.GpuRuns!.Any(r => r.Offset == l.Offset && r.Count * r.Size == l.Format.Bytes));
            var named = leaves.Count(l => l.Element.Semantic is { Length: >= 3 } semantic
                && members.Any(m => m.Contains(semantic.Substring(0, Math.Min(semantic.Length, 6)), StringComparison.OrdinalIgnoreCase)));
            var sameCount = members.Count == leaves.Count;
            var score = exact * 3 + named + (sameCount ? 2 : 0) + (candidate.Size == stride ? 1 : 0);
            if (score > bestScore)
            {
                best = candidate;
                bestScore = score;
                bestExact = exact;
                bestSameCount = sameCount;
            }
        }

        if (best is null || bestScore < 2)
        {
            return;
        }

        // 並びがほとんど合わない候補は、別の頂点の構造体かもしれないので、ずれを ! にとどめる。
        var confident = bestSameCount || bestExact * 2 >= leaves.Count && leaves.Count >= 2;
        var problem = confident ? PipelineRowState.Error : PipelineRowState.Note;
        var guess = confident ? "" : F($"（{best.Name} は推測です。メンバの数・位置があまり合わないので、別の構造体を使っているなら気にしなくてかまいません）");
        var runs = best.GpuRuns!;
        var matchedAll = true;
        foreach (var (element, offset, format) in leaves)
        {
            var cppText = F($"{element.Semantic}{element.SemanticIndex ?? 0} +{offset}（{format.Bytes} バイト）");
            var run = runs.FirstOrDefault(r => r.Offset == offset);
            if (run is not null && run.Count * run.Size == format.Bytes)
            {
                rows.Add(Row(section, PipelineRowState.Match, cppText, $"{best.Name}::{run.Path}{Paren(run.TypeText)}", L("同じ位置・大きさです"), element.Location, best.Location));
                continue;
            }

            matchedAll = false;
            var inside = runs.FirstOrDefault(r => r.Offset <= offset && offset < r.End);
            var message = run is not null
                ? F($"{best.Name}::{run.Path} は {run.Count * run.Size} バイト、形式は {format.Bytes} バイトです。後ろのメンバがずれて読まれます。")
                : inside is not null
                    ? F($"C++ では +{offset} は {inside.Path} の途中です（{inside.Path} は +{inside.Offset} から {inside.Count * inside.Size} バイト）。並び・形式を確かめてください。")
                    : F($"C++ の {best.Name} には +{offset} から始まるメンバがありません。");
            rows.Add(Row(section, problem, cppText, inside is not null ? $"{best.Name}::{inside.Path}{Paren(inside.TypeText)}" : best.Name, message + guess, element.Location, best.Location));
        }

        if (best.Size is { } size && size != stride)
        {
            matchedAll = false;
            rows.Add(Row(section, problem, F($"1 頂点 {stride} バイト"), $"sizeof({best.Name}) = {size}",
                F($"入力レイアウトの 1 頂点の大きさと、C++ の構造体の大きさが違います。頂点バッファのストライドに sizeof({best.Name}) を使っていると、2 つ目以降の頂点がずれます。{guess}"),
                pso.InputLayoutLocation, best.Location));
        }

        if (matchedAll)
        {
            rows.Add(Row(section, PipelineRowState.Match, F($"1 頂点 {stride} バイト"), $"sizeof({best.Name}) = {best.Size}",
                F($"{best.Name} と並び・大きさが合っています（構造体は、名前に Vertex を含み並びがいちばん合うものを選んでいます）。"), pso.InputLayoutLocation, best.Location));
        }
    }

    // ---- VS → PS ----

    private static void CheckStageLink(Dictionary<string, ShaderProgram> programs, List<PipelineRow> rows)
    {
        var section = L("VS → PS");
        if (!programs.TryGetValue("PS", out var pixel))
        {
            return;
        }

        var previousStage = programs.ContainsKey("GS") ? "GS" : programs.ContainsKey("DS") ? "DS" : "VS";
        if (!programs.TryGetValue(previousStage, out var previous))
        {
            return;
        }

        var outputs = previous.Outputs;
        var lastIndex = -1;
        var outOfOrder = false;
        foreach (var input in pixel.Inputs.Where(i => !i.IsSystemValue))
        {
            var shaderText = $"PS: {input.Type} {input.Name} : {input.SemanticText}";
            var match = outputs.FindIndex(o => string.Equals(o.Semantic, input.Semantic, StringComparison.OrdinalIgnoreCase) && o.Index == input.Index);
            if (match < 0)
            {
                rows.Add(Row(section, PipelineRowState.Error, L("（無い）"), shaderText,
                    F($"{previousStage} が {input.SemanticText} を出していません（PSO の作成が失敗します）。"), null, input.Location));
                continue;
            }

            if (match < lastIndex)
            {
                outOfOrder = true;
            }

            lastIndex = match;
            var output = outputs[match];
            var cppText = $"{previousStage}: {output.Type} {output.Name} : {output.SemanticText}";
            var inType = ShaderType.Parse(input.Type);
            var outType = ShaderType.Parse(output.Type);
            if (inType is not null && outType is not null && inType.Kind != outType.Kind)
            {
                rows.Add(Row(section, PipelineRowState.Error, cppText, shaderText, F($"型が違います（{outType.KindText} → {inType.KindText}）。"), output.Location, input.Location));
            }
            else if (inType is not null && outType is not null && inType.Components > outType.Components)
            {
                rows.Add(Row(section, PipelineRowState.Error, cppText, shaderText,
                    F($"{previousStage} は {outType.Components} 成分しか出していないのに、PS は {inType.Components} 成分読んでいます。"), output.Location, input.Location));
            }
            else
            {
                rows.Add(Row(section, PipelineRowState.Match, cppText, shaderText, L("合っています"), output.Location, input.Location));
            }
        }

        if (outOfOrder)
        {
            rows.Add(Row(section, PipelineRowState.Note, previous.EntryText, pixel.EntryText,
                F($"PS の入力の並びが {previousStage} の出力の並びと違います。コンパイラが割り当てるレジスタがずれて、PSO の作成時にリンクのエラーになることがあります（同じ構造体を使うのが安全です）。"),
                previous.EntryLocation, pixel.EntryLocation));
        }
    }

    // ---- 出力 ----

    private static void CheckOutput(PsoFact pso, ShaderProgram? pixel, List<PipelineRow> rows)
    {
        var section = L("出力");
        if (pso.NumRenderTargets is not { } count)
        {
            rows.Add(Row(section, PipelineRowState.Unknown, "NumRenderTargets", "", L("NumRenderTargets を読めませんでした。"), pso.RenderTargetLocation, null));
            return;
        }

        if (pixel is null)
        {
            rows.Add(count == 0
                ? Row(section, PipelineRowState.Match, "NumRenderTargets = 0", L("（ピクセルシェーダー無し）"), L("深度だけを書きます"), pso.RenderTargetLocation, null)
                : Row(section, PipelineRowState.Note, $"NumRenderTargets = {count}", L("（ピクセルシェーダー無し）"), L("ピクセルシェーダーが無いので、色は書かれません。"), pso.RenderTargetLocation, null));
            return;
        }

        var targets = pixel.Outputs
            .Where(o => string.Equals(o.Semantic, "SV_TARGET", StringComparison.OrdinalIgnoreCase))
            .GroupBy(o => o.Index)
            .ToDictionary(g => g.Key, g => g.First());
        var last = Math.Max(count - 1, targets.Count == 0 ? -1 : targets.Keys.Max());
        for (var i = 0; i <= last && i < 8; i++)
        {
            targets.TryGetValue(i, out var written);
            var shaderText = written is null ? "" : $"{written.Type} {written.Name} : SV_TARGET{i}";
            var value = i < pso.RtvFormats.Count ? pso.RtvFormats[i] : 0;
            var format = FormatInfo.Of(value);
            var formatText = i < pso.RtvFormatTexts.Count ? pso.RtvFormatTexts[i] : "";
            var name = format?.Name ?? value?.ToString() ?? "?";
            var cppText = $"RTVFormats[{i}] = " + (formatText.Length > 0 && !formatText.EndsWith(name, StringComparison.Ordinal) ? formatText + Paren(name) : name);
            if (i >= count)
            {
                rows.Add(Row(section, PipelineRowState.Note, $"NumRenderTargets = {count}", shaderText,
                    F($"SV_TARGET{i} に書いていますが、NumRenderTargets = {count} なので捨てられます。"), pso.RenderTargetLocation, written?.Location));
                continue;
            }

            if (value == 0)
            {
                rows.Add(Row(section, PipelineRowState.Error, cppText, shaderText,
                    F($"NumRenderTargets = {count} なのに RTVFormats[{i}] が UNKNOWN です（PSO の作成が失敗します）。"), pso.RenderTargetLocation, written?.Location));
                continue;
            }

            if (written is null)
            {
                rows.Add(Row(section, PipelineRowState.Note, cppText, "",
                    F($"ピクセルシェーダーが SV_TARGET{i} に書いていません（そのレンダーターゲットの中身は決まりません）。"), pso.RenderTargetLocation, pixel.EntryLocation));
                continue;
            }

            var type = ShaderType.Parse(written.Type);
            if (format is not null && type is not null && format.Kind != type.Kind && !(format.Kind == 'f' && type.Kind == 'f'))
            {
                rows.Add(Row(section, PipelineRowState.Error, cppText, shaderText,
                    F($"形式は {format.KindText} ですが、出力は {type.KindText} です（書いた値が正しく入りません）。"), pso.RenderTargetLocation, written.Location));
            }
            else
            {
                rows.Add(Row(section, PipelineRowState.Match, cppText, shaderText, L("合っています"), pso.RenderTargetLocation, written.Location));
            }
        }
    }

    // ---- 小道具 ----

    private static PipelineRow Row(string section, PipelineRowState state, string cpp, string shader, string message, SourceLocation? cppLocation, SourceLocation? shaderLocation) => new()
    {
        Section = section,
        State = state,
        Cpp = cpp,
        Shader = shader,
        Message = message,
        CppLocation = cppLocation,
        ShaderLocation = shaderLocation,
    };

    private static SourceLocation At(string path, int line) => new() { FilePath = path, Line = line, Column = 1 };

    private static SourceLocation At(HlslBinding binding) => At(binding.FilePath, binding.Line);

    /// <summary>シェーダーの入出力 1 つ（セマンティクスと型）。</summary>
    private sealed record Signature(string Semantic, int Index, string Type, string Name, SourceLocation? Location)
    {
        public bool IsSystemValue => Semantic.StartsWith("SV_", StringComparison.OrdinalIgnoreCase);
        public string SemanticText => $"{Semantic}{Index}";
    }

    /// <summary>HLSL の型（float3 → 'f' 3 成分）。</summary>
    private sealed record ShaderType(char Kind, int Components, int Rows)
    {
        public string KindText => Kind switch { 'f' => "float", 'i' => "int", 'u' => "uint", 'b' => "bool", _ => "?" };

        public static ShaderType? Parse(string text)
        {
            text = text.Replace(" ", "");
            var vector = VectorPattern.Match(text);
            if (vector.Success)
            {
                return Parse(vector.Groups[1].Value + vector.Groups[2].Value);
            }

            if (text == "matrix")
            {
                return new ShaderType('f', 4, 4);
            }

            var match = TypePattern.Match(text);
            if (!match.Success)
            {
                return null;
            }

            var kind = match.Groups[1].Value switch
            {
                "int" or "min16int" or "min12int" or "int16_t" or "int64_t" => 'i',
                "uint" or "dword" or "min16uint" or "uint16_t" or "uint64_t" => 'u',
                "bool" => 'b',
                _ => 'f',
            };
            var first = match.Groups[2].Success ? int.Parse(match.Groups[2].Value) : 1;
            if (match.Groups[3].Success)
            {
                // float4x4 は 4 行 × 4 列（セマンティクスを 4 つ使う）。
                return new ShaderType(kind, int.Parse(match.Groups[3].Value), first);
            }

            return new ShaderType(kind, first, 1);
        }
    }

    /// <summary>DXGI_FORMAT の成分の数・型・大きさ。</summary>
    private sealed record FormatInfo(string Name, int Components, char Kind, int Bytes)
    {
        private static readonly Dictionary<long, string> Names = BuildNames();

        public string KindText => Kind switch { 'f' => L("float（FLOAT・UNORM・SNORM）"), 'i' => "int" + Paren("SINT"), 'u' => "uint" + Paren("UINT"), _ => L("型なし（TYPELESS）") };

        public static FormatInfo? Of(long? value)
        {
            if (value is not { } v || !Names.TryGetValue(v, out var name))
            {
                return null;
            }

            var match = FormatPattern.Match(name);
            if (!match.Success)
            {
                return new FormatInfo(name, 0, '?', 0);
            }

            var channels = Regex.Matches(match.Groups[1].Value, @"([RGBAXSD])(\d+)");
            var bits = channels.Sum(c => int.Parse(c.Groups[2].Value));
            var components = channels.Count(c => c.Groups[1].Value != "X");
            var kind = match.Groups[2].Value switch
            {
                "UINT" => 'u',
                "SINT" => 'i',
                "TYPELESS" => '?',
                _ => 'f',
            };
            return new FormatInfo(name, components, kind, bits / 8);
        }

        private static Dictionary<long, string> BuildNames()
        {
            var names = new[]
            {
                "UNKNOWN", "R32G32B32A32_TYPELESS", "R32G32B32A32_FLOAT", "R32G32B32A32_UINT", "R32G32B32A32_SINT", "R32G32B32_TYPELESS", "R32G32B32_FLOAT",
                "R32G32B32_UINT", "R32G32B32_SINT", "R16G16B16A16_TYPELESS", "R16G16B16A16_FLOAT", "R16G16B16A16_UNORM", "R16G16B16A16_UINT", "R16G16B16A16_SNORM",
                "R16G16B16A16_SINT", "R32G32_TYPELESS", "R32G32_FLOAT", "R32G32_UINT", "R32G32_SINT", "R32G8X24_TYPELESS", "D32_FLOAT_S8X24_UINT",
                "R32_FLOAT_X8X24_TYPELESS", "X32_TYPELESS_G8X24_UINT", "R10G10B10A2_TYPELESS", "R10G10B10A2_UNORM", "R10G10B10A2_UINT", "R11G11B10_FLOAT",
                "R8G8B8A8_TYPELESS", "R8G8B8A8_UNORM", "R8G8B8A8_UNORM_SRGB", "R8G8B8A8_UINT", "R8G8B8A8_SNORM", "R8G8B8A8_SINT", "R16G16_TYPELESS",
                "R16G16_FLOAT", "R16G16_UNORM", "R16G16_UINT", "R16G16_SNORM", "R16G16_SINT", "R32_TYPELESS", "D32_FLOAT", "R32_FLOAT", "R32_UINT", "R32_SINT",
                "R24G8_TYPELESS", "D24_UNORM_S8_UINT", "R24_UNORM_X8_TYPELESS", "X24_TYPELESS_G8_UINT", "R8G8_TYPELESS", "R8G8_UNORM", "R8G8_UINT", "R8G8_SNORM",
                "R8G8_SINT", "R16_TYPELESS", "R16_FLOAT", "D16_UNORM", "R16_UNORM", "R16_UINT", "R16_SNORM", "R16_SINT", "R8_TYPELESS", "R8_UNORM", "R8_UINT",
                "R8_SNORM", "R8_SINT", "A8_UNORM",
            };
            var table = new Dictionary<long, string>();
            for (var i = 0; i < names.Length; i++)
            {
                table[i] = names[i];
            }

            table[85] = "B5G6R5_UNORM";
            table[86] = "B5G5R5A1_UNORM";
            table[87] = "B8G8R8A8_UNORM";
            table[88] = "B8G8R8X8_UNORM";
            table[90] = "B8G8R8A8_TYPELESS";
            table[91] = "B8G8R8A8_UNORM_SRGB";
            table[92] = "B8G8R8X8_TYPELESS";
            table[93] = "B8G8R8X8_UNORM_SRGB";
            return table;
        }
    }

    // ---- シェーダーのファイル ----

    /// <summary>1 段分のシェーダー（入口のファイルと、#include したファイル）。</summary>
    private sealed class ShaderProgram
    {
        public HlslFile? EntryFile { get; init; }
        public HlslFunction? Entry { get; init; }
        public string? Problem { get; init; }
        public List<HlslBinding> UsedBindings { get; init; } = new();
        public List<Signature> Inputs { get; init; } = new();
        public List<Signature> Outputs { get; init; } = new();

        public string EntryText => Entry is null ? "" : $"{Path.GetFileName(Entry.FilePath)} {Entry.Name}()";
        public SourceLocation? EntryLocation => Entry is null ? null : At(Entry.FilePath, Entry.Line);
    }

    private sealed class ShaderLibrary
    {
        private readonly List<HlslFile> files;
        private readonly Dictionary<string, HlslFile> byPath;

        public ShaderLibrary(List<HlslFile> files)
        {
            this.files = files;
            byPath = files.GroupBy(f => f.FilePath, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        }

        public ShaderProgram Load(ShaderFact fact, string stage)
        {
            if (Find(fact.File) is not { } file)
            {
                return new ShaderProgram { Problem = F($"シェーダーのファイル {fact.File} が、ソリューションのフォルダの下に見つかりません。") };
            }

            var closure = Closure(file);
            var functions = closure.SelectMany(f => f.Functions).ToList();
            var entryName = fact.Entry ?? "main";
            var entry = file.Functions.FirstOrDefault(f => f.Name == entryName)
                ?? functions.FirstOrDefault(f => f.Name == entryName)
                ?? file.Functions.FirstOrDefault(f => f.Name.Contains(stage, StringComparison.OrdinalIgnoreCase) && f.Name.Contains("main", StringComparison.OrdinalIgnoreCase))
                ?? (file.Functions.Count == 1 ? file.Functions[0] : null);
            if (entry is null)
            {
                return new ShaderProgram
                {
                    EntryFile = file,
                    Problem = F($"{Path.GetFileName(file.FilePath)} に入口の関数（{entryName}）が見つかりません。"),
                };
            }

            // 入口から呼んでいる関数の中に出てくる名前（使っているリソース）。
            var byName = functions.ToLookup(f => f.Name, StringComparer.Ordinal);
            var identifiers = new HashSet<string>(StringComparer.Ordinal);
            var visited = new HashSet<HlslFunction>();
            var queue = new Queue<HlslFunction>();
            queue.Enqueue(entry);
            while (queue.Count > 0)
            {
                var function = queue.Dequeue();
                if (!visited.Add(function))
                {
                    continue;
                }

                foreach (var name in function.Identifiers)
                {
                    identifiers.Add(name);
                    foreach (var callee in byName[name])
                    {
                        queue.Enqueue(callee);
                    }
                }
            }

            var used = closure.SelectMany(f => f.Bindings)
                .Where(b => identifiers.Contains(b.Name) || b.MemberNames.Any(identifiers.Contains))
                .GroupBy(b => b.Name, StringComparer.Ordinal)
                .Select(g => g.First())
                .ToList();

            var structs = closure.SelectMany(f => f.Structs).GroupBy(s => s.Name, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.OrderBy(s => string.Equals(s.FilePath, file.FilePath, StringComparison.OrdinalIgnoreCase) ? 0 : 1).First(), StringComparer.Ordinal);

            var inputs = new List<Signature>();
            var outputs = new List<Signature>();
            foreach (var parameter in entry.Parameters)
            {
                var target = parameter.IsOut && !parameter.IsIn ? outputs : inputs;
                Expand(parameter.TypeName, parameter.Name, parameter.Semantic, At(entry.FilePath, entry.Line), structs, target, 0);
                if (parameter.IsOut && parameter.IsIn)
                {
                    Expand(parameter.TypeName, parameter.Name, parameter.Semantic, At(entry.FilePath, entry.Line), structs, outputs, 0);
                }
            }

            if (entry.ReturnType != "void")
            {
                Expand(entry.ReturnType, L("（戻り値）"), entry.ReturnSemantic, At(entry.FilePath, entry.Line), structs, outputs, 0);
            }

            return new ShaderProgram { EntryFile = file, Entry = entry, UsedBindings = used, Inputs = inputs, Outputs = outputs };
        }

        private static void Expand(string type, string name, string? semantic, SourceLocation at, Dictionary<string, HlslStruct> structs, List<Signature> output, int depth)
        {
            if (semantic is not null)
            {
                var match = SemanticPattern.Match(semantic);
                var baseName = match.Groups[1].Value.ToUpperInvariant();
                var index = match.Groups[2].Value.Length > 0 ? int.Parse(match.Groups[2].Value) : 0;
                var rows = ShaderType.Parse(type)?.Rows ?? 1;
                for (var row = 0; row < rows; row++)
                {
                    output.Add(new Signature(baseName, index + row, rows > 1 ? $"{type}[{row}]" : type, name, at));
                }

                return;
            }

            if (depth < 4 && structs.TryGetValue(type, out var structure))
            {
                foreach (var member in structure.Members)
                {
                    Expand(member.TypeName, member.Name, member.Semantic, At(structure.FilePath, member.Line), structs, output, depth + 1);
                }
            }
        }

        /// <summary>コードに書いたパス（"resources/shaders/Object3d.VS.hlsl"）に後ろが合うファイル。無ければファイル名だけで探す。</summary>
        private HlslFile? Find(string written)
        {
            var normalized = written.Replace('/', '\\').TrimStart('.', '\\');
            var bySuffix = files.Where(f => f.FilePath.EndsWith("\\" + normalized, StringComparison.OrdinalIgnoreCase)).ToList();
            if (bySuffix.Count > 0)
            {
                return bySuffix.OrderBy(f => f.FilePath.Length).First();
            }

            var name = Path.GetFileName(normalized);
            return files.Where(f => string.Equals(Path.GetFileName(f.FilePath), name, StringComparison.OrdinalIgnoreCase)).OrderBy(f => f.FilePath.Length).FirstOrDefault();
        }

        private List<HlslFile> Closure(HlslFile file)
        {
            var result = new List<HlslFile>();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Add(HlslFile current, int depth)
            {
                if (depth > 16 || !visited.Add(current.FilePath))
                {
                    return;
                }

                result.Add(current);
                foreach (var include in current.Includes)
                {
                    var relative = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(current.FilePath) ?? "", include.Replace('/', '\\')));
                    if (byPath.TryGetValue(relative, out var included) || Find(include) is { } found && (included = found) is not null)
                    {
                        Add(included, depth + 1);
                    }
                }
            }

            Add(file, 0);
            return result;
        }
    }
}
