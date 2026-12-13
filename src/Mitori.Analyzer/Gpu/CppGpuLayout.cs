using ClangSharp.Interop;
using Mitori.Analyzer.Clang;
using static Mitori.Localization.Text;

namespace Mitori.Analyzer.Gpu;

/// <summary>
/// C++ の構造体を、数値の並び（GpuRun）にばらす。シェーダーへ送る構造体の候補として索引に保存する。
/// </summary>
/// <remarks>
/// 候補にするのは、中身が数値（float・int・bool・enum）とその配列・構造体だけでできているもの。
/// ポインタ・参照・仮想関数・ビットフィールド・union を含むものは、GPU へそのまま送る構造体ではないので外す。
/// 位置は clang（MSVC と同じ規則）が計算した値。
///
/// 読みやすさのため、Vector3（float 3 つ）や Matrix4x4（float 16 個）のように、同じ型の数値だけが
/// すき間なく並ぶ小さな構造体（16 個まで）は 1 つのメンバとしてまとめる（"ambient"、"matWorld"）。
/// </remarks>
internal static class CppGpuLayout
{
    private const int MaxRuns = 1024;
    private const long MaxSize = 65536;

    public static List<GpuRun>? Build(CXCursor cls)
    {
        if (cls.Kind == CXCursorKind.CXCursor_ClassTemplate || cls.Kind == CXCursorKind.CXCursor_UnionDecl)
        {
            return null;
        }

        var type = cls.Type;
        var size = type.SizeOf;
        if (size <= 0 || size > MaxSize)
        {
            return null;
        }

        var runs = new List<GpuRun>();
        return AddRecord(cls, 0, "", runs, 0) && runs.Count > 0 && runs.Count <= MaxRuns ? runs : null;
    }

    private static bool AddRecord(CXCursor record, long offset, string prefix, List<GpuRun> runs, int depth)
    {
        if (depth > 12 || record.Kind == CXCursorKind.CXCursor_UnionDecl)
        {
            return false;
        }

        var ok = true;
        ClangInterop.VisitChildren(record, (child, _) =>
        {
            switch (child.Kind)
            {
                case CXCursorKind.CXCursor_CXXBaseSpecifier:
                {
                    var baseDecl = child.Type.CanonicalType.Declaration;
                    var bits = clang.getOffsetOfBase(record, child);
                    if (child.IsVirtualBase || baseDecl.IsNull || bits < 0 || !AddRecord(baseDecl, offset + bits / 8, prefix, runs, depth + 1))
                    {
                        ok = false;
                    }

                    break;
                }

                case CXCursorKind.CXCursor_FieldDecl:
                {
                    var bits = child.OffsetOfField;
                    if (child.IsBitField || bits < 0)
                    {
                        ok = false;
                        break;
                    }

                    var name = ClangInterop.Take(child.Spelling);

                    // std::array<T, N> の中身（MSVC では _Elems）は、名前を付けずに配列として扱う（"lights[0]"）。
                    var path = name == "_Elems" ? prefix : Join(prefix, string.IsNullOrEmpty(name) ? L("(無名)") : name);
                    ok = AddType(child.Type, offset + bits / 8, path, ClangInterop.Take(child.Type.Spelling), runs, depth + 1);
                    break;
                }

                case CXCursorKind.CXCursor_CXXMethod or CXCursorKind.CXCursor_Destructor when child.CXXMethod_IsVirtual:
                    ok = false;
                    break;
            }

            return ok && runs.Count <= MaxRuns ? CXChildVisitResult.CXChildVisit_Continue : CXChildVisitResult.CXChildVisit_Break;
        });

        return ok;
    }

    private static bool AddType(CXType type, long offset, string path, string typeText, List<GpuRun> runs, int depth)
    {
        if (depth > 12 || runs.Count > MaxRuns)
        {
            return false;
        }

        var canonical = type.CanonicalType;
        if (Scalar(canonical) is { } scalar)
        {
            runs.Add(new GpuRun(offset, 1, scalar.Size, scalar.Kind, path, false, typeText));
            return true;
        }

        switch (canonical.kind)
        {
            case CXTypeKind.CXType_ConstantArray:
            {
                var element = canonical.ArrayElementType;
                var count = canonical.ArraySize;
                var stride = element.SizeOf;
                if (count <= 0 || stride <= 0 || count > 4096)
                {
                    return false;
                }

                if (Scalar(element.CanonicalType) is { } item)
                {
                    runs.Add(new GpuRun(offset, (int)count, item.Size, item.Kind, path, true, typeText));
                    return true;
                }

                var elementText = ClangInterop.Take(element.Spelling);
                for (var i = 0; i < count; i++)
                {
                    if (!AddType(element, offset + i * stride, $"{path}[{i}]", elementText, runs, depth + 1))
                    {
                        return false;
                    }
                }

                return true;
            }

            case CXTypeKind.CXType_Record:
            {
                // std::array<T, N> は、libclang が暗黙のテンプレートの実体の中身（_Elems）を見せないので、型引数から配列として扱う。
                if (ClangInterop.Take(canonical.Spelling).StartsWith("std::array<", StringComparison.Ordinal)
                    && clang.Type_getNumTemplateArguments(canonical) >= 1
                    && clang.Type_getTemplateArgumentAsType(canonical, 0) is { } arrayElement
                    && arrayElement.SizeOf > 0)
                {
                    var length = canonical.SizeOf / arrayElement.SizeOf;
                    var elementText = ClangInterop.Take(arrayElement.Spelling);
                    if (Scalar(arrayElement.CanonicalType) is { } item)
                    {
                        runs.Add(new GpuRun(offset, (int)length, item.Size, item.Kind, path, true, typeText));
                        return true;
                    }

                    for (var i = 0; i < length; i++)
                    {
                        if (!AddType(arrayElement, offset + i * arrayElement.SizeOf, $"{path}[{i}]", elementText, runs, depth + 1))
                        {
                            return false;
                        }
                    }

                    return true;
                }

                var inner = new List<GpuRun>();
                if (!AddRecord(canonical.Declaration, offset, path, inner, depth + 1) || inner.Count == 0)
                {
                    return false;
                }

                if (Collapse(inner) is { } single)
                {
                    runs.Add(single with { Path = path, IsArray = false, TypeText = typeText });
                }
                else
                {
                    runs.AddRange(inner);
                }

                return true;
            }

            default:
                // ポインタ・参照・メンバへのポインタなど。
                return false;
        }
    }

    /// <summary>同じ型の数値がすき間なく 16 個以下並んでいれば、1 つの並びにまとめる。</summary>
    private static GpuRun? Collapse(List<GpuRun> runs)
    {
        var first = runs[0];
        var end = first.End;
        var count = first.Count;
        for (var i = 1; i < runs.Count; i++)
        {
            var run = runs[i];
            if (run.Kind != first.Kind || run.Size != first.Size || run.Offset != end)
            {
                return null;
            }

            end = run.End;
            count += run.Count;
        }

        return count <= 16 ? first with { Count = count } : null;
    }

    private static (char Kind, int Size)? Scalar(CXType type)
    {
        var size = (int)type.SizeOf;
        return type.kind switch
        {
            CXTypeKind.CXType_Bool => ('b', size),
            CXTypeKind.CXType_Float or CXTypeKind.CXType_Half or CXTypeKind.CXType_Float16 => ('f', size),
            CXTypeKind.CXType_Double or CXTypeKind.CXType_LongDouble => ('d', size),
            CXTypeKind.CXType_Char_S or CXTypeKind.CXType_SChar or CXTypeKind.CXType_Short or CXTypeKind.CXType_Int
                or CXTypeKind.CXType_Long or CXTypeKind.CXType_LongLong or CXTypeKind.CXType_WChar or CXTypeKind.CXType_Enum => ('i', size),
            CXTypeKind.CXType_Char_U or CXTypeKind.CXType_UChar or CXTypeKind.CXType_UShort or CXTypeKind.CXType_UInt
                or CXTypeKind.CXType_ULong or CXTypeKind.CXType_ULongLong or CXTypeKind.CXType_Char16 or CXTypeKind.CXType_Char32 => ('u', size),
            _ => null,
        };
    }

    private static string Join(string prefix, string name) => prefix.Length == 0 ? name : prefix + "." + name;
}
