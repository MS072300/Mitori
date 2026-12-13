using System.Text.RegularExpressions;
using static Mitori.Localization.Text;

namespace Mitori.Analyzer.Gpu;

/// <summary>
/// HLSL のバッファの中身の並び（何バイト目に何があるか）を計算する。
/// </summary>
/// <remarks>
/// 定数バッファ（cbuffer・ConstantBuffer&lt;T&gt;）の規則:
/// ・16 バイトを 1 つの区切り（レジスタ c0, c1, …）として、前から詰める。
/// ・スカラー・ベクトルは、区切りをまたぐなら次の区切りから始める（float3 の後の float3 は 16 バイト目から）。
/// ・構造体・配列・行列は、必ず区切りの頭から始める。
/// ・配列は 1 要素ごとに区切りの頭から始める（float a[4] は 16 バイトおきに並ぶ）。最後の要素の後ろは詰めない。
/// ・行列は、row_major なら 1 行、column_major（HLSL の既定）なら 1 列が、それぞれ 1 つの区切りに入る。
///
/// StructuredBuffer&lt;T&gt; の規則は C と同じ: 4 バイト（double は 8 バイト）ごとに、すき間なく詰める。
///
/// half・min16float などの 16 ビットの型は、-enable-16bit-types を付けないかぎり 4 バイトとして扱われるので、4 バイトで計算する
/// （int16_t・uint16_t・float16_t は 2 バイト）。
/// </remarks>
internal sealed class HlslLayout
{
    private readonly Func<string, string, HlslStruct?> findStruct;
    private readonly IReadOnlyDictionary<string, long> constants;
    private readonly bool structured;
    private readonly string filePath;

    private HlslLayout(Func<string, string, HlslStruct?> findStruct, IReadOnlyDictionary<string, long> constants, bool structured, string filePath)
    {
        this.findStruct = findStruct;
        this.constants = constants;
        this.structured = structured;
        this.filePath = filePath;
    }

    public List<GpuRun> Runs { get; } = new();

    /// <summary>メンバの宣言の行（Path → 行）。</summary>
    public Dictionary<string, int> Lines { get; } = new(StringComparer.Ordinal);

    public long Size { get; private set; }

    /// <summary>読み切れなかったところ（型が見つからない・配列の大きさが計算できない）。</summary>
    public string? Problem { get; private set; }

    /// <param name="findStruct">(型の名前, 使っているファイル) から構造体を探す。</param>
    public static HlslLayout Compute(
        IReadOnlyList<HlslMember> members, bool structured, bool rowMajorDefault, string filePath,
        Func<string, string, HlslStruct?> findStruct, IReadOnlyDictionary<string, long> constants)
    {
        var layout = new HlslLayout(findStruct, constants, structured, filePath);
        var end = layout.LayoutMembers(members, 0, "", rowMajorDefault, emit: true, depth: 0, out var alignment);
        layout.Size = structured ? AlignUp(end, alignment) : end;
        return layout;
    }

    // ---- 型 ----

    private sealed record HType(char Kind, int ScalarSize, int Rows, int Columns, HlslStruct? Struct, string Text)
    {
        public bool IsMatrix => Struct is null && Rows > 1;
        public bool IsScalar => Struct is null && Rows == 1 && Columns == 1;
    }

    private static readonly Regex Numeric = new(
        @"^(min16float|min10float|min16int|min12int|min16uint|float16_t|float32_t|float64_t|int16_t|uint16_t|int32_t|uint32_t|int64_t|uint64_t|float|half|double|int|uint|dword|bool)([1-4])?(?:x([1-4]))?$",
        RegexOptions.Compiled);

    private static readonly Regex VectorTemplate = new(@"^vector<(\w+),(\d)>$", RegexOptions.Compiled);
    private static readonly Regex MatrixTemplate = new(@"^matrix<(\w+),(\d),(\d)>$", RegexOptions.Compiled);

    private HType? Resolve(string name)
    {
        if (name == "vector")
        {
            return new HType('f', 4, 1, 4, null, name);
        }

        if (name == "matrix")
        {
            return new HType('f', 4, 4, 4, null, name);
        }

        if (VectorTemplate.Match(name) is { Success: true } vector && Scalar(vector.Groups[1].Value) is { } v)
        {
            return new HType(v.Kind, v.Size, 1, int.Parse(vector.Groups[2].Value), null, name);
        }

        if (MatrixTemplate.Match(name) is { Success: true } matrix && Scalar(matrix.Groups[1].Value) is { } m)
        {
            return new HType(m.Kind, m.Size, int.Parse(matrix.Groups[2].Value), int.Parse(matrix.Groups[3].Value), null, name);
        }

        if (Numeric.Match(name) is { Success: true } numeric && Scalar(numeric.Groups[1].Value) is { } s)
        {
            var first = numeric.Groups[2].Success ? int.Parse(numeric.Groups[2].Value) : 1;
            if (numeric.Groups[3].Success)
            {
                return new HType(s.Kind, s.Size, first, int.Parse(numeric.Groups[3].Value), null, name);
            }

            return new HType(s.Kind, s.Size, 1, first, null, name);
        }

        return findStruct(name, filePath) is { } structure ? new HType('?', 0, 1, 1, structure, name) : null;
    }

    private static (char Kind, int Size)? Scalar(string name) => name switch
    {
        "float" or "half" or "min16float" or "min10float" or "float32_t" => ('f', 4),
        "float16_t" => ('f', 2),
        "double" or "float64_t" => ('d', 8),
        "int" or "min16int" or "min12int" or "int32_t" => ('i', 4),
        "int16_t" => ('i', 2),
        "int64_t" => ('i', 8),
        "uint" or "dword" or "min16uint" or "uint32_t" => ('u', 4),
        "uint16_t" => ('u', 2),
        "uint64_t" => ('u', 8),
        "bool" => ('b', 4),
        _ => null,
    };

    // ---- 並べる ----

    /// <summary>メンバを順に並べて、終わりの位置を返す。emit が false なら大きさを測るだけ。</summary>
    private long LayoutMembers(IReadOnlyList<HlslMember> members, long baseOffset, string prefix, bool rowMajorDefault, bool emit, int depth, out int alignment)
    {
        alignment = 4;
        if (depth > 8)
        {
            Problem ??= L("構造体の入れ子が深すぎます。");
            return 0;
        }

        long cursor = 0;
        foreach (var member in members)
        {
            if (Resolve(member.TypeName) is not { } type)
            {
                Problem ??= F($"型 {member.TypeName}（{member.Name}）が見つかりません。");
                return cursor;
            }

            long count = 1;
            var isArray = member.ArrayDimensions.Count > 0;
            foreach (var dimension in member.ArrayDimensions)
            {
                if (HlslReader.Evaluate(dimension, constants) is not { } n || n <= 0)
                {
                    Problem ??= F($"{member.Name} の配列の大きさ [{string.Join(" ", dimension)}] を計算できません。");
                    return cursor;
                }

                count *= n;
            }

            var rowMajor = member.RowMajor ?? type.Struct?.RowMajorDefault ?? rowMajorDefault;
            var elementSize = SizeOf(type, rowMajor, depth, out var elementAlignment);
            if (Problem is not null)
            {
                return cursor;
            }

            var stride = structured ? elementSize : AlignUp(elementSize, 16);
            var size = isArray ? (count - 1) * stride + elementSize : elementSize;

            long offset;
            if (member.PackOffset is { } packed && !structured)
            {
                offset = packed;
            }
            else if (structured)
            {
                offset = AlignUp(cursor, elementAlignment);
            }
            else if (isArray || type.Struct is not null || type.IsMatrix || (cursor % 16) + size > 16)
            {
                offset = AlignUp(cursor, 16);
            }
            else
            {
                offset = cursor;
            }

            alignment = Math.Max(alignment, elementAlignment);
            var path = prefix + member.Name;
            if (emit)
            {
                Lines.TryAdd(path, member.Line);
                var text = TypeText(type, member, rowMajor);
                if (!isArray)
                {
                    Emit(type, baseOffset + offset, path, text, rowMajor, depth);
                }
                else if (structured && type.IsScalar)
                {
                    Runs.Add(new GpuRun(baseOffset + offset, (int)Math.Min(count, 65536), type.ScalarSize, type.Kind, path, true, text));
                }
                else
                {
                    for (var e = 0; e < Math.Min(count, 1024); e++)
                    {
                        Emit(type, baseOffset + offset + e * stride, $"{path}[{e}]", text, rowMajor, depth);
                    }
                }
            }

            cursor = Math.Max(cursor, offset + size);
        }

        return cursor;
    }

    private long SizeOf(HType type, bool rowMajor, int depth, out int alignment)
    {
        alignment = Math.Max(4, type.ScalarSize);
        if (type.Struct is { } structure)
        {
            var end = LayoutMembers(structure.Members, 0, "", structure.RowMajorDefault, emit: false, depth + 1, out alignment);
            return structured ? AlignUp(end, alignment) : end;
        }

        if (!type.IsMatrix)
        {
            return (long)type.Columns * type.ScalarSize;
        }

        // 行列: row_major は行ごと、column_major は列ごとに 1 つのベクトルとして並ぶ。
        var vectors = rowMajor ? type.Rows : type.Columns;
        var length = rowMajor ? type.Columns : type.Rows;
        return structured
            ? (long)vectors * length * type.ScalarSize
            : (vectors - 1) * 16L + (long)length * type.ScalarSize;
    }

    private void Emit(HType type, long offset, string path, string text, bool rowMajor, int depth)
    {
        if (type.Struct is { } structure)
        {
            LayoutMembers(structure.Members, offset, path + ".", structure.RowMajorDefault, emit: true, depth + 1, out _);
            return;
        }

        if (!type.IsMatrix)
        {
            Runs.Add(new GpuRun(offset, type.Columns, type.ScalarSize, type.Kind, path, false, text));
            return;
        }

        var vectors = rowMajor ? type.Rows : type.Columns;
        var length = rowMajor ? type.Columns : type.Rows;
        var stride = structured ? (long)length * type.ScalarSize : 16;
        for (var v = 0; v < vectors; v++)
        {
            Runs.Add(new GpuRun(offset + v * stride, length, type.ScalarSize, type.Kind, path, false, text));
        }
    }

    private static string TypeText(HType type, HlslMember member, bool rowMajor)
    {
        // 配列の大きさは書かない（行の名前に [i] が付く）。
        return type.IsMatrix ? (rowMajor ? "row_major " : "column_major ") + type.Text : type.Text;
    }

    public static long AlignUp(long value, long alignment) => alignment <= 1 ? value : (value + alignment - 1) / alignment * alignment;
}
