using System.Text.RegularExpressions;
using ClangSharp.Interop;
using Mitori.Analyzer.Clang;
using Mitori.Analyzer.Flow;
using Mitori.Analyzer.Parsing;
using Mitori.Protocol;
using static Mitori.Localization.Text;

namespace Mitori.Analyzer.Gpu;

/// <summary>
/// 関数の本体を上から順に読み、D3D12 の設定の構造体（D3D12_ROOT_PARAMETER・D3D12_INPUT_ELEMENT_DESC・
/// D3D12_GRAPHICS_PIPELINE_STATE_DESC など）に書いた値を控える。
/// D3D12SerializeRootSignature・CreateRootSignature・CreateGraphicsPipelineState を呼んだ所で、その時点の値を写し取る。
/// 描画の関数の SetGraphicsRoot〜・SetGraphicsRootSignature と、リソースを Map した先の型も控える（ルートパラメータの番号違いを見るため）。
/// </summary>
/// <remarks>
/// <para>
/// コンパイラのように全部を実行するのではなく、「a.b[1].c = 値」「{ … } での初期化」「InitAs〜（d3dx12.h）」だけを読む。
/// if の両方の枝は上から順に読む（後に書いた値が残る）。for は「i = 定数; i &lt; 定数; ++i」の形なら回して読む。
/// 値は、数・enum の値・文字列・定数式（constexpr、_countof など。clang に計算させる）と、変数への参照（&amp;x、配列、x.Get()）。
/// </para>
/// <para>
/// 読むのは、D3D12 の名前・.hlsl を含むファイルの、この .cpp が受け持つ関数だけ（索引作りを重くしないため）。
/// </para>
/// </remarks>
internal sealed class PipelineExtractor
{
    private const int MaxLoop = 64;
    private const int MaxElements = 64;

    private static readonly string[] Keywords =
    {
        "D3D12_", "CreateRootSignature", "CreateGraphicsPipelineState", ".hlsl", "InitAs", "SetGraphicsRoot", "GetGPUVirtualAddress", "Map(",
    };

    // SetGraphicsRoot〜 の名前 → 受けるルートパラメータの種類（D3D12_ROOT_PARAMETER_TYPE）。
    internal static readonly Dictionary<string, long> BindingMethods = new(StringComparer.Ordinal)
    {
        ["SetGraphicsRootDescriptorTable"] = 0,
        ["SetGraphicsRoot32BitConstant"] = 1,
        ["SetGraphicsRoot32BitConstants"] = 1,
        ["SetGraphicsRootConstantBufferView"] = 2,
        ["SetGraphicsRootShaderResourceView"] = 3,
        ["SetGraphicsRootUnorderedAccessView"] = 4,
    };
    private static readonly Regex ProfilePattern = new(@"^(vs|ps|gs|hs|ds|cs|ms|as|lib)_\d+_\d+[a-z]?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex EntryPattern = new(@"^[A-Za-z_]\w{0,63}$", RegexOptions.Compiled);

    // x.Get()・x.GetAddressOf()・&x・x->GetBufferPointer() は、x そのものとみなす。
    private static readonly HashSet<string> PassThrough = new(StringComparer.Ordinal)
    {
        "Get", "GetAddressOf", "ReleaseAndGetAddressOf", "GetBufferPointer", "get", "data", "IID_PPV_ARGS_Helper", "addressof",
        "operator&", "operator->", "operator*", "operator T *", "operator T*",
    };

    private static readonly string[] Stages = { "VS", "PS", "GS", "HS", "DS" };

    private readonly StatementText text;
    private readonly HashSet<string> owned;
    private readonly PipelineFacts facts = new();
    private readonly Dictionary<string, bool> interesting = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationToken cancellationToken;

    // 関数ごとの状態。
    private Dictionary<string, Value> store = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> loopValues = new(StringComparer.Ordinal);
    private RootSignatureFact? pendingRoot;
    private string function = "";
    private string functionUsr = "";
    private bool returnsAddress;

    private sealed record Value(long? Number, string? String, string? Ref, string Text, SourceLocation? At);

    private PipelineExtractor(SourceTextCache source, HashSet<string> owned, CancellationToken cancellationToken)
    {
        text = new StatementText(source);
        this.owned = owned;
        this.cancellationToken = cancellationToken;
    }

    /// <summary>受け持つファイルの関数から読む。何も無ければ null。</summary>
    public static PipelineFacts? Extract(CXTranslationUnit translationUnit, SourceTextCache source, HashSet<string> owned, CancellationToken cancellationToken)
    {
        var extractor = new PipelineExtractor(source, owned, cancellationToken);
        if (!owned.Any(extractor.IsInteresting))
        {
            return null;
        }

        extractor.VisitDeclarations(translationUnit.Cursor);
        return extractor.facts.IsEmpty ? null : extractor.facts;
    }

    private bool IsInteresting(string path)
    {
        if (!interesting.TryGetValue(path, out var value))
        {
            try
            {
                var content = File.ReadAllText(path);
                value = Keywords.Any(k => content.Contains(k, StringComparison.Ordinal));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                value = false;
            }

            interesting[path] = value;
        }

        return value;
    }

    // ---- 関数を探す ----

    private void VisitDeclarations(CXCursor parent)
    {
        ClangInterop.VisitChildren(parent, (cursor, _) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (cursor.Kind)
            {
                case CXCursorKind.CXCursor_Namespace:
                case CXCursorKind.CXCursor_LinkageSpec:
                case CXCursorKind.CXCursor_ClassDecl:
                case CXCursorKind.CXCursor_StructDecl:
                    return CXChildVisitResult.CXChildVisit_Recurse;

                case CXCursorKind.CXCursor_FunctionDecl:
                case CXCursorKind.CXCursor_CXXMethod:
                case CXCursorKind.CXCursor_Constructor:
                case CXCursorKind.CXCursor_FunctionTemplate:
                    if (cursor.IsDefinition && text.LocationOf(cursor) is { } at && owned.Contains(at.FilePath) && IsInteresting(at.FilePath))
                    {
                        RunFunction(cursor);
                    }

                    return CXChildVisitResult.CXChildVisit_Continue;

                default:
                    return CXChildVisitResult.CXChildVisit_Continue;
            }
        });
    }

    private void RunFunction(CXCursor declaration)
    {
        store = new Dictionary<string, Value>(StringComparer.Ordinal);
        loopValues.Clear();
        pendingRoot = null;
        var name = ClangInterop.Take(declaration.Spelling);
        var parent = declaration.SemanticParent;
        function = parent.Kind is CXCursorKind.CXCursor_ClassDecl or CXCursorKind.CXCursor_StructDecl or CXCursorKind.CXCursor_ClassTemplate
            ? $"{ClangInterop.Take(parent.Spelling)}::{name}"
            : name;
        functionUsr = Usr(declaration);
        returnsAddress = ClangInterop.Take(declaration.ResultType.Spelling).Contains("GPU_VIRTUAL_ADDRESS", StringComparison.Ordinal);

        foreach (var child in Children(declaration))
        {
            if (child.Kind == CXCursorKind.CXCursor_CompoundStmt)
            {
                Exec(child);
            }
        }
    }

    // ---- 文を順に読む ----

    private void Exec(CXCursor cursor)
    {
        cancellationToken.ThrowIfCancellationRequested();
        switch (cursor.Kind)
        {
            case CXCursorKind.CXCursor_LambdaExpr:
                return;

            case CXCursorKind.CXCursor_DeclStmt:
                foreach (var child in Children(cursor))
                {
                    if (child.Kind == CXCursorKind.CXCursor_VarDecl)
                    {
                        Declare(child);
                    }
                }

                return;

            case CXCursorKind.CXCursor_ForStmt:
                ExecFor(cursor);
                return;

            case CXCursorKind.CXCursor_BinaryOperator when cursor.BinaryOperatorKind == CXBinaryOperatorKind.CXBinaryOperator_Assign:
            {
                var parts = Expressions(cursor);
                if (parts.Count == 2)
                {
                    Exec(parts[1]);
                    Assign(parts[0], parts[1]);
                }

                return;
            }

            // return x->GetGPUVirtualAddress();（x ? x->GetGPUVirtualAddress() : 0 も）を返す関数は、x のアドレスを返す関数として控える。
            // D3D12_GPU_VIRTUAL_ADDRESS を返す関数が return constantBuffer_.GetGpuAddress(); なら、その関数を呼ぶ関数として控える。
            case CXCursorKind.CXCursor_ReturnStmt:
                if (functionUsr.Length > 0 && Expressions(cursor) is { Count: 1 } returned)
                {
                    if (FindCall(returned[0], "GetGPUVirtualAddress", 0) is { } addressCall)
                    {
                        if (CalleeBase(addressCall) is { } owner && Key(owner) is { } resourceKey)
                        {
                            facts.Getters.Add(new AddressGetterFact { FunctionUsr = functionUsr, ResourceKey = resourceKey });
                        }
                    }
                    else if (returnsAddress && Unwrap(returned[0]).Kind == CXCursorKind.CXCursor_CallExpr && AddressOf(returned[0]) is { Key: { } inner } address)
                    {
                        facts.Getters.Add(new AddressGetterFact { FunctionUsr = functionUsr, ResourceKey = inner, TypeName = address.TypeName, Size = address.Size });
                    }
                }

                break;

            case CXCursorKind.CXCursor_CallExpr:
            {
                var name = ClangInterop.Take(cursor.Spelling);
                if (name == "operator=" && cursor.NumArguments == 2)
                {
                    Assign(cursor.GetArgument(0), cursor.GetArgument(1));
                    return;
                }

                for (uint i = 0; i < (uint)Math.Max(0, cursor.NumArguments); i++)
                {
                    Exec(cursor.GetArgument(i));
                }

                HandleCall(cursor, name);
                return;
            }
        }

        foreach (var child in Children(cursor))
        {
            Exec(child);
        }
    }

    /// <summary>for (UINT i = 0; i &lt; 3; ++i) は i を 0, 1, 2 にして本体を 3 回読む。それ以外は 1 回。</summary>
    private void ExecFor(CXCursor cursor)
    {
        var parts = Children(cursor);
        if (parts.Count == 4 && parts[0].Kind == CXCursorKind.CXCursor_DeclStmt
            && Children(parts[0]).FirstOrDefault(c => c.Kind == CXCursorKind.CXCursor_VarDecl) is { } variable && !variable.IsNull
            && LastExpression(variable) is { } init && Eval(init).Number is { } start
            && Unwrap(parts[1]) is { Kind: CXCursorKind.CXCursor_BinaryOperator } condition
            && Expressions(condition) is { Count: 2 } sides
            && Unwrap(sides[0]) is { Kind: CXCursorKind.CXCursor_DeclRefExpr } left && Usr(left.Referenced) == Usr(variable)
            && Eval(sides[1]).Number is { } limit
            && (text.Of(parts[2]) ?? "").Contains("++", StringComparison.Ordinal))
        {
            var op = condition.BinaryOperatorKind;
            var key = Usr(variable);
            var count = 0;
            for (var value = start; count < MaxLoop; value++, count++)
            {
                var go = op switch
                {
                    CXBinaryOperatorKind.CXBinaryOperator_LT => value < limit,
                    CXBinaryOperatorKind.CXBinaryOperator_LE => value <= limit,
                    CXBinaryOperatorKind.CXBinaryOperator_NE => value != limit,
                    _ => false,
                };
                if (!go)
                {
                    break;
                }

                loopValues[key] = value;
                Exec(parts[3]);
            }

            loopValues.Remove(key);
            if (count > 0)
            {
                return;
            }
        }

        foreach (var child in parts)
        {
            Exec(child);
        }
    }

    private void Declare(CXCursor variable)
    {
        var key = Usr(variable);
        if (key.Length == 0 || LastExpression(variable) is not { } init)
        {
            return;
        }

        var name = ClangInterop.Take(variable.Spelling);
        if (FindCompile(init) is { } compile)
        {
            AddShader(key, name, compile);
            return;
        }

        Exec(init);
        var typeName = ClangInterop.Take(variable.Type.CanonicalType.Spelling);
        if (typeName.Contains("CD3DX12_", StringComparison.Ordinal) && Unwrap(init) is { Kind: CXCursorKind.CXCursor_CallExpr } constructor)
        {
            Construct(key, typeName, constructor);
            return;
        }

        Store(key, init, variable.Type);
    }

    private void Assign(CXCursor left, CXCursor right)
    {
        if (Key(left) is not { } path)
        {
            return;
        }

        if (FindCompile(right) is { } compile)
        {
            AddShader(path, Short(text.Of(left) ?? path), compile);
            return;
        }

        Store(path, right, left.Type);
    }

    /// <summary>path に値を書く。{ … } ならメンバ・要素ごとに、構造体のコピーなら中身ごと。</summary>
    private void Store(string path, CXCursor value, CXType type)
    {
        var unwrapped = Unwrap(value);
        if (unwrapped.Kind == CXCursorKind.CXCursor_InitListExpr)
        {
            StoreInit(path, unwrapped, type);
            return;
        }

        var canonical = type.CanonicalType;
        if (canonical.kind == CXTypeKind.CXType_Record && Key(unwrapped) is { } source && source != path)
        {
            var copied = store.Where(e => e.Key.StartsWith(source + ".", StringComparison.Ordinal) || e.Key.StartsWith(source + "[", StringComparison.Ordinal)).ToList();
            foreach (var (key, item) in copied)
            {
                store[path + key.Substring(source.Length)] = item;
            }

            return;
        }

        store[path] = Eval(value);
    }

    private void StoreInit(string path, CXCursor init, CXType type)
    {
        var items = Expressions(init);
        var canonical = type.CanonicalType;
        if (canonical.kind is CXTypeKind.CXType_ConstantArray or CXTypeKind.CXType_IncompleteArray)
        {
            var element = canonical.ArrayElementType;
            for (var i = 0; i < items.Count && i < MaxElements; i++)
            {
                Store($"{path}[{i}]", items[i], element);
            }
        }
        else if (canonical.kind == CXTypeKind.CXType_Record)
        {
            var fields = Fields(canonical);
            for (var i = 0; i < items.Count && i < fields.Count; i++)
            {
                Store($"{path}.{fields[i].Name}", items[i], fields[i].Type);
            }
        }
        else if (items.Count == 1)
        {
            store[path] = Eval(items[0]);
        }
    }

    private static List<(string Name, CXType Type)> Fields(CXType record)
    {
        var fields = new List<(string, CXType)>();
        ClangInterop.VisitChildren(record.Declaration, (child, _) =>
        {
            if (child.Kind == CXCursorKind.CXCursor_FieldDecl)
            {
                fields.Add((ClangInterop.Take(child.Spelling), child.Type));
            }

            return CXChildVisitResult.CXChildVisit_Continue;
        });
        return fields;
    }

    // ---- 呼び出し ----

    private void HandleCall(CXCursor call, string name)
    {
        var at = text.LocationOf(call);
        switch (name)
        {
            case "D3D12SerializeRootSignature":
            case "D3D12SerializeVersionedRootSignature":
            case "D3DX12SerializeVersionedRootSignature":
                if (call.NumArguments > 0 && Key(call.GetArgument(0)) is { } description)
                {
                    pendingRoot = SnapshotRoot(description, at);
                }

                return;

            case "CreateRootSignature" when call.NumArguments >= 1:
            {
                var target = call.GetArgument((uint)(call.NumArguments - 1));
                if (Key(target) is not { } key)
                {
                    return;
                }

                var targetName = Short(text.Of(target) ?? key);
                facts.RootSignatures.Add(pendingRoot is { } root
                    ? new RootSignatureFact
                    {
                        Key = key,
                        Name = targetName,
                        Function = function,
                        Location = root.Location,
                        Flags = root.Flags,
                        Parameters = root.Parameters,
                        Samplers = root.Samplers,
                        Problem = root.Problem,
                    }
                    : new RootSignatureFact
                    {
                        Key = key,
                        Name = targetName,
                        Function = function,
                        Location = at,
                        Problem = L("ルートシグネチャの中身を読めませんでした（D3D12SerializeRootSignature を別の関数で呼んでいるか、シェーダーに書いている）"),
                    });
                pendingRoot = null;
                return;
            }

            case "CreateGraphicsPipelineState" when call.NumArguments >= 1:
                if (Key(call.GetArgument(0)) is { } pso)
                {
                    facts.Pipelines.Add(SnapshotPso(pso, at));
                }

                return;

            case "SetGraphicsRootSignature" when call.NumArguments >= 1 && IsCommandListMethod(call):
                if (MemberKey(call.GetArgument(0)) is { } used)
                {
                    facts.RootUses.Add(new RootUseFact { FunctionUsr = functionUsr, Function = function, RootKey = used, Location = at });
                }

                return;

            case var method when BindingMethods.ContainsKey(method) && call.NumArguments >= 2 && IsCommandListMethod(call):
                AddBinding(call, method, at);
                return;
        }

        AddMap(call, name, at);

        // d3dx12.h の CD3DX12_ROOT_PARAMETER::InitAs〜 / CD3DX12_DESCRIPTOR_RANGE::Init など。
        if (CalleeBase(call) is not { } baseCursor || Key(baseCursor) is not { } path)
        {
            return;
        }

        var baseType = ClangInterop.Take(baseCursor.Type.CanonicalType.Spelling);
        var version1 = baseType.Contains("PARAMETER1", StringComparison.Ordinal);
        switch (name)
        {
            case "InitAsConstantBufferView":
            case "InitAsShaderResourceView":
            case "InitAsUnorderedAccessView":
                SetConstant(path + ".ParameterType", name switch { "InitAsConstantBufferView" => 2, "InitAsShaderResourceView" => 3, _ => 4 }, at);
                SetArgument(path + ".Descriptor.ShaderRegister", call, 0, 0, at);
                SetArgument(path + ".Descriptor.RegisterSpace", call, 1, 0, at);
                SetArgument(path + ".ShaderVisibility", call, version1 ? 3 : 2, 0, at);
                break;

            case "InitAsConstants":
                SetConstant(path + ".ParameterType", 1, at);
                SetArgument(path + ".Constants.Num32BitValues", call, 0, 0, at);
                SetArgument(path + ".Constants.ShaderRegister", call, 1, 0, at);
                SetArgument(path + ".Constants.RegisterSpace", call, 2, 0, at);
                SetArgument(path + ".ShaderVisibility", call, 3, 0, at);
                break;

            case "InitAsDescriptorTable":
                SetConstant(path + ".ParameterType", 0, at);
                SetArgument(path + ".DescriptorTable.NumDescriptorRanges", call, 0, 0, at);
                SetArgument(path + ".DescriptorTable.pDescriptorRanges", call, 1, 0, at);
                SetArgument(path + ".ShaderVisibility", call, 2, 0, at);
                break;

            case "Init" when baseType.Contains("DESCRIPTOR_RANGE", StringComparison.Ordinal):
                SetRange(path, call, at);
                break;

            case "Init" or "Init_1_0" or "Init_1_1" when baseType.Contains("ROOT_SIGNATURE_DESC", StringComparison.Ordinal):
                SetRootDescription(baseType.Contains("VERSIONED", StringComparison.Ordinal) ? path + (name == "Init_1_1" ? ".Desc_1_1" : ".Desc_1_0") : path, call, at);
                break;
        }
    }

    /// <summary>CD3DX12_〜 x(…) のコンストラクタ。</summary>
    private void Construct(string path, string typeName, CXCursor constructor)
    {
        var at = text.LocationOf(constructor);
        if (typeName.Contains("STATIC_SAMPLER_DESC", StringComparison.Ordinal))
        {
            SetArgument(path + ".ShaderRegister", constructor, 0, 0, at);
            SetArgument(path + ".ShaderVisibility", constructor, 11, 0, at);
            SetArgument(path + ".RegisterSpace", constructor, 12, 0, at);
        }
        else if (typeName.Contains("DESCRIPTOR_RANGE", StringComparison.Ordinal) && constructor.NumArguments >= 3)
        {
            SetRange(path, constructor, at);
        }
        else if (typeName.Contains("ROOT_SIGNATURE_DESC", StringComparison.Ordinal) && constructor.NumArguments >= 2)
        {
            SetRootDescription(typeName.Contains("VERSIONED", StringComparison.Ordinal) ? path + ".Desc_1_1" : path, constructor, at);
        }
    }

    // ---- 描画の関数 ----

    /// <summary>
    /// instance-&gt;rootSignature_.Get() のように、ほかのオブジェクトのメンバ変数なら、そのメンバ変数の USR
    /// （作った所の this-&gt;rootSignature_ とつなぐため）。それ以外は Key と同じ。
    /// </summary>
    private string? MemberKey(CXCursor expression)
    {
        var e = Unwrap(expression);
        for (var i = 0; i < 4 && e.Kind == CXCursorKind.CXCursor_CallExpr && PassThrough.Contains(ClangInterop.Take(e.Spelling)); i++)
        {
            if (CalleeBase(e) is { } inner)
            {
                e = Unwrap(inner);
            }
            else if (e.NumArguments > 0)
            {
                e = Unwrap(e.GetArgument(0));
            }
            else
            {
                break;
            }
        }

        return e.Kind == CXCursorKind.CXCursor_MemberRefExpr && e.Referenced.Kind == CXCursorKind.CXCursor_FieldDecl
            ? NullIfEmpty(Usr(e.Referenced))
            : Key(expression);
    }

    /// <summary>ID3D12GraphicsCommandList の関数か（自作の SrvManager::SetGraphicsRootDescriptorTable などと分ける）。</summary>
    private static bool IsCommandListMethod(CXCursor call) =>
        ClangInterop.Take(call.Referenced.SemanticParent.Spelling).StartsWith("ID3D12GraphicsCommandList", StringComparison.Ordinal);

    private void AddBinding(CXCursor call, string method, SourceLocation? at)
    {
        // 番号を引数・変数で渡している（自作の包んだ関数の中など）ときは、どこに渡すか分からないので控えない。
        if (Eval(call.GetArgument(0)).Number is not { } index)
        {
            return;
        }

        var value = call.GetArgument(method == "SetGraphicsRoot32BitConstants" ? 2u : 1u);
        string? targetKey = null;
        string? typeName = null;
        long? size = null;
        long? count = null;
        switch (method)
        {
            case "SetGraphicsRootConstantBufferView":
            case "SetGraphicsRootShaderResourceView":
            case "SetGraphicsRootUnorderedAccessView":
                (targetKey, typeName, size) = AddressOf(value);
                break;

            case "SetGraphicsRoot32BitConstant":
                count = 1;
                break;

            case "SetGraphicsRoot32BitConstants" when call.NumArguments >= 3:
                count = Eval(call.GetArgument(1)).Number;
                if (PointedType(value) is { } pointed)
                {
                    typeName = TypeName(pointed);
                    size = SizeOf(pointed);
                }

                break;
        }

        facts.Bindings.Add(new RootBindingFact
        {
            FunctionUsr = functionUsr,
            Function = function,
            Method = method,
            Index = index,
            TargetKey = targetKey,
            TargetText = Short(StatementText.CollapseSpaces(text.Of(value) ?? "")),
            TypeName = typeName,
            Size = size,
            Count = count,
            Location = at,
        });
    }

    /// <summary>
    /// x-&gt;GetGPUVirtualAddress() なら x のキー、自作の関数（lights_-&gt;GetGpuAddress()）なら "call:" + その関数の USR。
    /// 呼んでいるのが ConstantBuffer&lt;T&gt; のような、型を 1 つ取るテンプレートのクラスの関数なら、T も返す。
    /// </summary>
    private (string? Key, string? TypeName, long? Size) AddressOf(CXCursor expression)
    {
        var e = Unwrap(expression);
        if (e.Kind != CXCursorKind.CXCursor_CallExpr)
        {
            return (Key(e), null, null);
        }

        if (ClangInterop.Take(e.Spelling) == "GetGPUVirtualAddress")
        {
            return (CalleeBase(e) is { } owner ? Key(owner) : null, null, null);
        }

        var callee = e.Referenced;
        if (callee.Kind is not (CXCursorKind.CXCursor_CXXMethod or CXCursorKind.CXCursor_FunctionDecl) || Usr(callee) is not { Length: > 0 } usr)
        {
            return (null, null, null);
        }

        if (CalleeBase(e) is { } baseCursor)
        {
            var holder = baseCursor.Type.CanonicalType;
            if (holder.kind == CXTypeKind.CXType_Pointer)
            {
                holder = holder.PointeeType.CanonicalType;
            }

            if (holder.kind == CXTypeKind.CXType_Record && clang.Type_getNumTemplateArguments(holder) == 1
                && clang.Type_getTemplateArgumentAsType(holder, 0) is var argument && argument.CanonicalType.kind == CXTypeKind.CXType_Record)
            {
                return ("call:" + usr, TypeName(argument), SizeOf(argument));
            }
        }

        return ("call:" + usr, null, null);
    }

    /// <summary>
    /// resource-&gt;Map(0, nullptr, reinterpret_cast&lt;void**&gt;(&amp;data_)) や、それを包んだ自作の関数 MapBuffer(resource.Get(), (void**)&amp;data_)。
    /// void** の引数に「型の付いたポインタのアドレス」を渡していれば、リソースにその型を書くとみなす。
    /// </summary>
    private void AddMap(CXCursor call, string name, SourceLocation? at)
    {
        var arguments = (int)Math.Max(0, call.NumArguments);
        for (var i = 0; i < arguments; i++)
        {
            var argument = call.GetArgument((uint)i);
            if (ClangInterop.Take(argument.Type.CanonicalType.Spelling) != "void **")
            {
                continue;
            }

            var address = Unwrap(argument);
            if (address.Kind != CXCursorKind.CXCursor_UnaryOperator
                || !(text.Of(address) ?? "").TrimStart().StartsWith("&", StringComparison.Ordinal)
                || Expressions(address) is not { Count: 1 } operand)
            {
                continue;
            }

            var pointer = operand[0].Type.CanonicalType;
            if (pointer.kind != CXTypeKind.CXType_Pointer || pointer.PointeeType.CanonicalType.kind == CXTypeKind.CXType_Void)
            {
                continue;
            }

            string? resource = null;
            if (name == "Map" && CalleeBase(call) is { } owner)
            {
                resource = Key(owner);
            }

            for (var j = 0; resource is null && j < arguments; j++)
            {
                var other = call.GetArgument((uint)j);
                if (j != i && ClangInterop.Take(other.Type.CanonicalType.Spelling).Contains("ID3D12Resource", StringComparison.Ordinal))
                {
                    resource = Key(other);
                }
            }

            if (resource is not null)
            {
                var pointee = pointer.PointeeType;
                facts.Maps.Add(new MapFact { ResourceKey = resource, TypeName = TypeName(pointee), Size = SizeOf(pointee), Location = at });
            }

            return;
        }
    }

    private static CXCursor? FindCall(CXCursor cursor, string name, int depth)
    {
        if (depth > 4)
        {
            return null;
        }

        var e = Unwrap(cursor);
        if (e.Kind == CXCursorKind.CXCursor_CallExpr && ClangInterop.Take(e.Spelling) == name)
        {
            return e;
        }

        foreach (var child in Expressions(e))
        {
            if (FindCall(child, name, depth + 1) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>&amp;x なら x の型、ポインタならその先の型。</summary>
    private CXType? PointedType(CXCursor expression)
    {
        var e = Unwrap(expression);
        if (e.Kind == CXCursorKind.CXCursor_UnaryOperator && (text.Of(e) ?? "").TrimStart().StartsWith("&", StringComparison.Ordinal)
            && Expressions(e) is { Count: 1 } operand)
        {
            return operand[0].Type;
        }

        var type = e.Type.CanonicalType;
        return type.kind == CXTypeKind.CXType_Pointer && type.PointeeType.CanonicalType.kind != CXTypeKind.CXType_Void ? type.PointeeType : null;
    }

    /// <summary>構造体なら名前空間を付けない名前（Material）、それ以外は型の書き方（float[4]）。</summary>
    private static string TypeName(CXType type)
    {
        var canonical = type.CanonicalType;
        return canonical.kind == CXTypeKind.CXType_Record
            ? ClangInterop.Take(canonical.Declaration.Spelling)
            : ClangInterop.Take(canonical.Spelling).Replace("const ", "", StringComparison.Ordinal);
    }

    private static long? SizeOf(CXType type)
    {
        var size = type.CanonicalType.SizeOf;
        return size > 0 ? size : null;
    }

    private void SetRange(string path, CXCursor call, SourceLocation? at)
    {
        SetArgument(path + ".RangeType", call, 0, 0, at);
        SetArgument(path + ".NumDescriptors", call, 1, 0, at);
        SetArgument(path + ".BaseShaderRegister", call, 2, 0, at);
        SetArgument(path + ".RegisterSpace", call, 3, 0, at);
    }

    private void SetRootDescription(string path, CXCursor call, SourceLocation? at)
    {
        SetArgument(path + ".NumParameters", call, 0, 0, at);
        SetArgument(path + ".pParameters", call, 1, 0, at);
        SetArgument(path + ".NumStaticSamplers", call, 2, 0, at);
        SetArgument(path + ".pStaticSamplers", call, 3, 0, at);
        SetArgument(path + ".Flags", call, 4, 0, at);
    }

    private void SetArgument(string path, CXCursor call, int index, long fallback, SourceLocation? at) =>
        store[path] = index < call.NumArguments ? Eval(call.GetArgument((uint)index)) : new Value(fallback, null, null, L("（既定）"), at);

    private void SetConstant(string path, long value, SourceLocation? at) => store[path] = new Value(value, null, null, "", at);

    // ---- 写し取る ----

    private RootSignatureFact SnapshotRoot(string description, SourceLocation? at)
    {
        var root = description;
        if (HasPrefix(description + ".Desc_1_1"))
        {
            root += ".Desc_1_1";
        }
        else if (HasPrefix(description + ".Desc_1_0"))
        {
            root += ".Desc_1_0";
        }

        string? problem = null;
        var parameters = new List<RootParameterFact>();
        var parameterArray = Get(root + ".pParameters")?.Ref;
        var parameterCount = Number(root + ".NumParameters", null);
        if (parameterArray is not null && parameterCount is null)
        {
            problem = L("NumParameters を読めないので、書いてある分だけ読みました");
        }

        var count = (int)Math.Min(MaxElements, parameterCount ?? (parameterArray is null ? 0 : CountOf(parameterArray)));
        for (var i = 0; i < count && parameterArray is not null; i++)
        {
            var element = Element(parameterArray, i);
            var type = Number(element + ".ParameterType");
            var ranges = new List<RangeFact>();
            if (type == 0)
            {
                var rangeArray = Get(element + ".DescriptorTable.pDescriptorRanges")?.Ref;
                var rangeCount = Number(element + ".DescriptorTable.NumDescriptorRanges", null) ?? (rangeArray is null ? 0 : CountOf(rangeArray));
                for (var j = 0; j < Math.Min(MaxElements, rangeCount) && rangeArray is not null; j++)
                {
                    var range = Element(rangeArray, j);
                    var descriptors = Number(range + ".NumDescriptors");
                    ranges.Add(new RangeFact
                    {
                        Type = Number(range + ".RangeType"),
                        Count = descriptors is 0xFFFFFFFF or -1 ? -1 : descriptors,
                        Base = Number(range + ".BaseShaderRegister"),
                        Space = Number(range + ".RegisterSpace"),
                    });
                }
            }

            var holder = type == 1 ? ".Constants" : ".Descriptor";
            parameters.Add(new RootParameterFact
            {
                Index = i,
                Type = type,
                Visibility = Number(element + ".ShaderVisibility"),
                Register = type == 0 ? null : Number(element + holder + ".ShaderRegister"),
                Space = type == 0 ? null : Number(element + holder + ".RegisterSpace"),
                Num32BitValues = type == 1 ? Number(element + ".Constants.Num32BitValues") : null,
                Ranges = ranges,
                Location = FirstLocation(element),
            });
        }

        var samplers = new List<SamplerFact>();
        var samplerArray = Get(root + ".pStaticSamplers")?.Ref;
        var samplerCount = Number(root + ".NumStaticSamplers", null) ?? (samplerArray is null ? 0 : CountOf(samplerArray));
        for (var i = 0; i < Math.Min(MaxElements, samplerCount) && samplerArray is not null; i++)
        {
            var element = Element(samplerArray, i);
            samplers.Add(new SamplerFact
            {
                Index = i,
                Register = Number(element + ".ShaderRegister"),
                Space = Number(element + ".RegisterSpace"),
                Visibility = Number(element + ".ShaderVisibility"),
                Location = FirstLocation(element),
            });
        }

        return new RootSignatureFact
        {
            Function = function,
            Location = at,
            Flags = Number(root + ".Flags"),
            Parameters = parameters,
            Samplers = samplers,
            Problem = problem,
        };
    }

    private PsoFact SnapshotPso(string description, SourceLocation? at)
    {
        var shaderKeys = new Dictionary<string, string>(StringComparer.Ordinal);
        var shaderTexts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var stage in Stages)
        {
            if (Get($"{description}.{stage}.pShaderBytecode") is not { } bytecode)
            {
                continue;
            }

            if (bytecode.Ref is { } key)
            {
                shaderKeys[stage] = key;
                shaderTexts[stage] = Short(bytecode.Text);
            }
            else if (bytecode.Number == 0)
            {
                shaderKeys[stage] = "";
            }
        }

        List<InputElementFact>? elements = new();
        var layout = description + ".InputLayout";
        var elementArray = Get(layout + ".pInputElementDescs");
        if (elementArray?.Ref is { } array)
        {
            var count = Number(layout + ".NumElements", null) ?? CountOf(array);
            for (var i = 0; i < Math.Min(MaxElements, count); i++)
            {
                var element = Element(array, i);
                var offset = Number(element + ".AlignedByteOffset");
                elements.Add(new InputElementFact
                {
                    Index = i,
                    Semantic = Get(element + ".SemanticName")?.String,
                    SemanticIndex = Number(element + ".SemanticIndex"),
                    Format = Number(element + ".Format"),
                    Slot = Number(element + ".InputSlot"),
                    Offset = offset is 0xFFFFFFFF or -1 ? -1 : offset,
                    Classification = Number(element + ".InputSlotClass"),
                    Location = FirstLocation(element),
                });
            }
        }
        else if (elementArray is not null && elementArray.Number != 0)
        {
            elements = null;
        }

        var formats = new List<long?>();
        var formatTexts = new List<string>();
        for (var i = 0; i < 8; i++)
        {
            var format = Get($"{description}.RTVFormats[{i}]");
            formats.Add(format is null ? 0 : format.Number);
            formatTexts.Add(format?.Text ?? "");
        }

        var root = Get(description + ".pRootSignature");
        return new PsoFact
        {
            Function = function,
            Location = at,
            RootSignatureKey = root?.Ref,
            RootSignatureText = root is null ? "" : Short(root.Text),
            ShaderKeys = shaderKeys,
            ShaderTexts = shaderTexts,
            InputElements = elements,
            NumRenderTargets = Number(description + ".NumRenderTargets"),
            RtvFormats = formats,
            RtvFormatTexts = formatTexts,
            InputLayoutLocation = elementArray?.At ?? FirstLocation(layout),
            RenderTargetLocation = Get(description + ".NumRenderTargets")?.At ?? Get(description + ".RTVFormats[0]")?.At,
        };
    }

    private Value? Get(string path) => store.TryGetValue(path, out var value) ? value : null;

    /// <summary>書いていなければ missing（構造体は {} で 0 にしてから書くので、既定は 0）。</summary>
    private long? Number(string path, long? missing = 0) => store.TryGetValue(path, out var value) ? value.Number : missing;

    private bool HasPrefix(string path) => store.Keys.Any(k => k.StartsWith(path + ".", StringComparison.Ordinal) || k.StartsWith(path + "[", StringComparison.Ordinal));

    /// <summary>配列なら array[i]、&amp;x（1 つだけ）なら x。</summary>
    private string Element(string array, int index) =>
        index == 0 && !store.Keys.Any(k => k.StartsWith(array + "[", StringComparison.Ordinal)) ? array : $"{array}[{index}]";

    private int CountOf(string array)
    {
        var max = -1;
        var prefix = array + "[";
        foreach (var key in store.Keys)
        {
            if (key.StartsWith(prefix, StringComparison.Ordinal))
            {
                var end = key.IndexOf(']', prefix.Length);
                if (end > 0 && int.TryParse(key.AsSpan(prefix.Length, end - prefix.Length), out var index))
                {
                    max = Math.Max(max, index);
                }
            }
        }

        return max >= 0 ? max + 1 : (HasPrefix(array) ? 1 : 0);
    }

    private SourceLocation? FirstLocation(string prefix) =>
        store.Where(e => e.Key == prefix || e.Key.StartsWith(prefix + ".", StringComparison.Ordinal) || e.Key.StartsWith(prefix + "[", StringComparison.Ordinal))
            .Select(e => e.Value.At)
            .Where(a => a is not null)
            .OrderBy(a => a!.Line)
            .FirstOrDefault();

    // ---- シェーダーのコンパイル ----

    private sealed record CompileCall(string File, string? Profile, string? Entry, SourceLocation? At);

    /// <summary>"….hlsl" の文字列を引数に渡している呼び出し（シェーダーのコンパイル）を探す。</summary>
    private CompileCall? FindCompile(CXCursor expression)
    {
        CompileCall? found = null;
        void Search(CXCursor cursor, int depth)
        {
            if (found is not null || depth > 12)
            {
                return;
            }

            if (cursor.Kind == CXCursorKind.CXCursor_CallExpr && cursor.NumArguments > 0)
            {
                var strings = new List<string>();
                for (uint i = 0; i < (uint)cursor.NumArguments; i++)
                {
                    CollectStrings(cursor.GetArgument(i), strings, 0);
                }

                var file = strings.FirstOrDefault(s => s.EndsWith(".hlsl", StringComparison.OrdinalIgnoreCase));
                if (file is not null)
                {
                    var profile = strings.FirstOrDefault(s => ProfilePattern.IsMatch(s));
                    var entry = strings.FirstOrDefault(s => s != profile && EntryPattern.IsMatch(s));
                    found = new CompileCall(file, profile, entry, text.LocationOf(cursor));
                    return;
                }
            }

            foreach (var child in Children(cursor))
            {
                Search(child, depth + 1);
            }
        }

        Search(expression, 0);
        return found;
    }

    private static void CollectStrings(CXCursor cursor, List<string> strings, int depth)
    {
        if (depth > 6)
        {
            return;
        }

        if (cursor.Kind == CXCursorKind.CXCursor_StringLiteral)
        {
            strings.Add(StringValue(ClangInterop.Take(cursor.Spelling)));
            return;
        }

        foreach (var child in Children(cursor))
        {
            CollectStrings(child, strings, depth + 1);
        }
    }

    private void AddShader(string key, string name, CompileCall compile) =>
        facts.Shaders.Add(new ShaderFact
        {
            Key = key,
            Name = name,
            File = compile.File,
            Profile = compile.Profile,
            Entry = compile.Entry,
            Location = compile.At,
        });

    // ---- 式 ----

    /// <summary>書き込み先・参照先の名前（"USR[2].Descriptor.ShaderRegister"）。分からなければ null。</summary>
    private string? Key(CXCursor expression)
    {
        var e = Unwrap(expression);
        switch (e.Kind)
        {
            case CXCursorKind.CXCursor_DeclRefExpr:
            {
                var referenced = e.Referenced;
                return referenced.Kind is CXCursorKind.CXCursor_VarDecl or CXCursorKind.CXCursor_ParmDecl or CXCursorKind.CXCursor_FieldDecl
                    ? NullIfEmpty(Usr(referenced))
                    : null;
            }

            case CXCursorKind.CXCursor_MemberRefExpr:
            {
                var name = ClangInterop.Take(e.Spelling);
                var parts = Expressions(e);
                if (parts.Count == 0 || Unwrap(parts[0]).Kind == CXCursorKind.CXCursor_CXXThisExpr)
                {
                    return e.Referenced.Kind == CXCursorKind.CXCursor_FieldDecl ? NullIfEmpty(Usr(e.Referenced)) : null;
                }

                return Key(parts[0]) is { } baseKey ? $"{baseKey}.{name}" : null;
            }

            case CXCursorKind.CXCursor_ArraySubscriptExpr:
            {
                var parts = Expressions(e);
                if (parts.Count != 2 || Key(parts[0]) is not { } baseKey)
                {
                    return null;
                }

                return $"{baseKey}[{Eval(parts[1]).Number?.ToString() ?? "?"}]";
            }

            case CXCursorKind.CXCursor_UnaryOperator:
                return Expressions(e) is { Count: 1 } operand ? Key(operand[0]) : null;

            case CXCursorKind.CXCursor_CallExpr:
            {
                var name = ClangInterop.Take(e.Spelling);
                if (!PassThrough.Contains(name))
                {
                    return null;
                }

                if (CalleeBase(e) is { } target)
                {
                    return Key(target);
                }

                return e.NumArguments > 0 ? Key(e.GetArgument(0)) : null;
            }

            default:
                return null;
        }
    }

    private Value Eval(CXCursor expression)
    {
        var at = text.LocationOf(expression);
        var display = StatementText.CollapseSpaces(text.Of(expression) ?? "");
        var e = Unwrap(expression);
        switch (e.Kind)
        {
            case CXCursorKind.CXCursor_StringLiteral:
                return new Value(null, StringValue(ClangInterop.Take(e.Spelling)), null, display, at);

            case CXCursorKind.CXCursor_CXXNullPtrLiteralExpr:
            case CXCursorKind.CXCursor_GNUNullExpr:
                return new Value(0, null, null, display, at);

            case CXCursorKind.CXCursor_DeclRefExpr:
            {
                var referenced = e.Referenced;
                if (referenced.Kind == CXCursorKind.CXCursor_EnumConstantDecl)
                {
                    return new Value(referenced.EnumConstantDeclValue, null, null, ClangInterop.Take(referenced.Spelling), at);
                }

                if (loopValues.TryGetValue(Usr(referenced), out var loopValue))
                {
                    return new Value(loopValue, null, null, display, at);
                }

                if (IsObject(e.Type))
                {
                    return new Value(null, null, Key(e), display, at);
                }

                break;
            }

            case CXCursorKind.CXCursor_MemberRefExpr:
            case CXCursorKind.CXCursor_ArraySubscriptExpr:
                if (IsObject(e.Type))
                {
                    return new Value(null, null, Key(e), display, at);
                }

                if (Key(e) is { } path && store.TryGetValue(path, out var known))
                {
                    return known with { Text = display, At = at };
                }

                break;

            case CXCursorKind.CXCursor_UnaryOperator:
            {
                var operand = Expressions(e);
                if (operand.Count != 1)
                {
                    break;
                }

                var symbol = display.TrimStart();
                if (symbol.StartsWith("&", StringComparison.Ordinal))
                {
                    return new Value(null, null, Key(operand[0]), display, at);
                }

                if (symbol.StartsWith("-", StringComparison.Ordinal) && Eval(operand[0]).Number is { } negated)
                {
                    return new Value(-negated, null, null, display, at);
                }

                if (symbol.StartsWith("!", StringComparison.Ordinal) && Eval(operand[0]).Number is { } inverted)
                {
                    return new Value(inverted == 0 ? 1 : 0, null, null, display, at);
                }

                break;
            }

            case CXCursorKind.CXCursor_BinaryOperator:
            {
                var sides = Expressions(e);
                if (sides.Count == 2 && Eval(sides[0]).Number is { } a && Eval(sides[1]).Number is { } b && Calculate(e.BinaryOperatorKind, a, b) is { } result)
                {
                    return new Value(result, null, null, display, at);
                }

                break;
            }

            case CXCursorKind.CXCursor_ConditionalOperator:
            {
                var parts = Expressions(e);
                if (parts.Count == 3 && Eval(parts[0]).Number is { } condition)
                {
                    return Eval(parts[condition != 0 ? 1 : 2]) with { Text = display, At = at };
                }

                break;
            }

            case CXCursorKind.CXCursor_CallExpr:
                if (PassThrough.Contains(ClangInterop.Take(e.Spelling)))
                {
                    return new Value(null, null, Key(e), display, at);
                }

                break;
        }

        return new Value(ClangEvaluate(e), null, null, display, at);
    }

    private static long? Calculate(CXBinaryOperatorKind op, long a, long b) => op switch
    {
        CXBinaryOperatorKind.CXBinaryOperator_Add => a + b,
        CXBinaryOperatorKind.CXBinaryOperator_Sub => a - b,
        CXBinaryOperatorKind.CXBinaryOperator_Mul => a * b,
        CXBinaryOperatorKind.CXBinaryOperator_Div => b == 0 ? null : a / b,
        CXBinaryOperatorKind.CXBinaryOperator_Rem => b == 0 ? null : a % b,
        CXBinaryOperatorKind.CXBinaryOperator_Or => a | b,
        CXBinaryOperatorKind.CXBinaryOperator_And => a & b,
        CXBinaryOperatorKind.CXBinaryOperator_Xor => a ^ b,
        CXBinaryOperatorKind.CXBinaryOperator_Shl => a << (int)b,
        CXBinaryOperatorKind.CXBinaryOperator_Shr => a >> (int)b,
        CXBinaryOperatorKind.CXBinaryOperator_LT => a < b ? 1 : 0,
        CXBinaryOperatorKind.CXBinaryOperator_GT => a > b ? 1 : 0,
        CXBinaryOperatorKind.CXBinaryOperator_LE => a <= b ? 1 : 0,
        CXBinaryOperatorKind.CXBinaryOperator_GE => a >= b ? 1 : 0,
        CXBinaryOperatorKind.CXBinaryOperator_EQ => a == b ? 1 : 0,
        CXBinaryOperatorKind.CXBinaryOperator_NE => a != b ? 1 : 0,
        CXBinaryOperatorKind.CXBinaryOperator_LAnd => a != 0 && b != 0 ? 1 : 0,
        CXBinaryOperatorKind.CXBinaryOperator_LOr => a != 0 || b != 0 ? 1 : 0,
        _ => null,
    };

    /// <summary>定数式を clang に計算させる（constexpr の変数・_countof・sizeof・マクロの数など）。</summary>
    private static long? ClangEvaluate(CXCursor cursor)
    {
        if (!IsExpression(cursor))
        {
            return null;
        }

        var result = cursor.Evaluate;
        if (result.Handle == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            return result.Kind == CXEvalResultKind.CXEval_Int
                ? result.IsUnsignedInt ? (long)result.AsUnsigned : result.AsLongLong
                : null;
        }
        finally
        {
            result.Dispose();
        }
    }

    // ---- 小道具 ----

    private static bool IsObject(CXType type) =>
        type.CanonicalType.kind is CXTypeKind.CXType_Record or CXTypeKind.CXType_ConstantArray or CXTypeKind.CXType_IncompleteArray;

    private static bool IsExpression(CXCursor cursor) => clang.isExpression(cursor.Kind) != 0;

    /// <summary>かっこ・暗黙の型変換・キャストをはがす。</summary>
    private static CXCursor Unwrap(CXCursor cursor)
    {
        for (var i = 0; i < 16; i++)
        {
            if (cursor.Kind is not (CXCursorKind.CXCursor_UnexposedExpr or CXCursorKind.CXCursor_ParenExpr or CXCursorKind.CXCursor_CStyleCastExpr
                or CXCursorKind.CXCursor_CXXStaticCastExpr or CXCursorKind.CXCursor_CXXFunctionalCastExpr or CXCursorKind.CXCursor_CXXConstCastExpr
                or CXCursorKind.CXCursor_CXXReinterpretCastExpr))
            {
                break;
            }

            var inner = Expressions(cursor);
            if (inner.Count == 0)
            {
                break;
            }

            cursor = inner[inner.Count - 1];
        }

        return cursor;
    }

    /// <summary>メンバ関数の呼び出しの「.」の左（x.Get() の x）。無ければ null。</summary>
    private static CXCursor? CalleeBase(CXCursor call)
    {
        var children = Children(call);
        if (children.Count == 0 || children[0].Kind != CXCursorKind.CXCursor_MemberRefExpr)
        {
            return null;
        }

        var parts = Expressions(children[0]);
        return parts.Count == 0 ? null : parts[0];
    }

    private static CXCursor? LastExpression(CXCursor cursor)
    {
        var parts = Expressions(cursor);
        return parts.Count == 0 ? null : parts[parts.Count - 1];
    }

    private static List<CXCursor> Children(CXCursor cursor)
    {
        var children = new List<CXCursor>();
        ClangInterop.VisitChildren(cursor, (child, _) =>
        {
            children.Add(child);
            return CXChildVisitResult.CXChildVisit_Continue;
        });
        return children;
    }

    private static List<CXCursor> Expressions(CXCursor cursor) => Children(cursor).Where(IsExpression).ToList();

    private static string Usr(CXCursor cursor) => cursor.IsNull ? "" : ClangInterop.Take(cursor.Usr);

    private static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;

    /// <summary>L"abc" / u8"abc" / "abc" → abc。</summary>
    private static string StringValue(string literal)
    {
        var start = literal.IndexOf('"');
        var end = literal.LastIndexOf('"');
        return start >= 0 && end > start ? literal.Substring(start + 1, end - start - 1).Replace("\\\\", "\\") : literal;
    }

    /// <summary>"rootSignature_.Get()" → "rootSignature_"、"vs->GetBufferPointer()" → "vs"。</summary>
    private static string Short(string value)
    {
        value = StatementText.CollapseSpaces(value).Trim().TrimStart('&');
        foreach (var suffix in new[] { ".Get()", ".GetAddressOf()", ".ReleaseAndGetAddressOf()", "->GetBufferPointer()", ".get()" })
        {
            if (value.EndsWith(suffix, StringComparison.Ordinal))
            {
                value = value.Substring(0, value.Length - suffix.Length);
            }
        }

        if (value.StartsWith("IID_PPV_ARGS(", StringComparison.Ordinal) && value.EndsWith(")", StringComparison.Ordinal))
        {
            value = Short(value.Substring(13, value.Length - 14));
        }

        return value;
    }
}
