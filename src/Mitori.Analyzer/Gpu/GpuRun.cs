using System.Text.Json.Serialization;
using static Mitori.Localization.Text;

namespace Mitori.Analyzer.Gpu;

/// <summary>
/// 同じ型の数値が続く並び。Offset から Size バイトずつ Count 個。
/// C++ の構造体と HLSL のバッファを、どちらもこの形にばらしてから比べる。
/// </summary>
/// <param name="Kind">'f' = float・half、'd' = double、'i' = 符号あり整数、'u' = 符号なし整数、'b' = bool。</param>
/// <param name="Path">メンバの名前（"ambient"、"dirLights[0].direction"）。同じ Path の並びは 1 つのメンバ。</param>
/// <param name="IsArray">数値の配列（要素ごとに "[i]" を付けて呼ぶ）。ベクトル・行列は false。</param>
/// <param name="TypeText">宣言に書いた型（"Vector3"、"float3"、"row_major float4x4"）。</param>
internal sealed record GpuRun(long Offset, int Count, int Size, char Kind, string Path, bool IsArray, string TypeText)
{
    [JsonIgnore]
    public long End => Offset + (long)Count * Size;

    /// <summary>1 つずつの数値（位置、大きさ、種類、呼び名）。</summary>
    public IEnumerable<GpuLeaf> Leaves()
    {
        for (var i = 0; i < Count; i++)
        {
            yield return new GpuLeaf(Offset + (long)i * Size, Size, Kind, IsArray && Count > 1 ? $"{Path}[{i}]" : Path, this);
        }
    }

    /// <summary>メンバの名前の、いちばん外側（"dirLights[0].direction" → "dirLights"）。</summary>
    [JsonIgnore]
    public string TopName
    {
        get
        {
            var end = Path.IndexOfAny(new[] { '.', '[' });
            return end < 0 ? Path : Path.Substring(0, end);
        }
    }

    public static string KindText(char kind, int size) => kind switch
    {
        'f' => size == 2 ? "half" : "float",
        'd' => "double",
        'i' => size == 4 ? "int" : F($"{size * 8} ビットの int"),
        'u' => size == 4 ? "uint" : F($"{size * 8} ビットの uint"),
        'b' => size == 1 ? L("bool（1 バイト）") : "bool",
        _ => "?",
    };
}

internal readonly record struct GpuLeaf(long Offset, int Size, char Kind, string Label, GpuRun Run);
