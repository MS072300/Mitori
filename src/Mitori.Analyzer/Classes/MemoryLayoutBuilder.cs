using ClangSharp.Interop;
using Mitori.Analyzer.Clang;
using Mitori.Analyzer.Parsing;
using Mitori.Protocol.Classes;
using static Mitori.Localization.Text;

namespace Mitori.Analyzer.Classes;

/// <summary>
/// クラスのメモリ配置（どのメンバが先頭から何バイト目にあり、どこに隙間があるか）を作る。
/// </summary>
/// <remarks>
/// 位置と大きさは clang が計算した値（clang_Cursor_getOffsetOfField / clang_getOffsetOfBase / clang_Type_getSizeOf）をそのまま使う。
/// 解析は clang-cl（MSVC と同じ規則）なので、MSVC でビルドした exe の中の配置と一致する。
///
/// clang が教えてくれないのは、コンパイラが足す隠れたポインタ（vfptr = 仮想関数表、vbptr = 仮想基底の位置表）。
/// これは「どのメンバにも使われていない隙間」として見えるので、次の規則で名前を付ける:
/// ・仮想関数を持つクラスの先頭の隙間（ポインタ 1 つ分）→ vfptr
/// ・仮想基底を持つクラスの、最初のメンバ変数より前の隙間（ポインタ 1 つ分）→ vbptr
/// ・それ以外の隙間 → パディング
/// </remarks>
internal sealed class MemoryLayoutBuilder
{
    private readonly int pointerSize;
    private readonly VirtualTable virtualTable;
    private readonly SourceTextCache text;
    private readonly List<LayoutEntry> entries = new();
    private long padding;

    private MemoryLayoutBuilder(int pointerSize, VirtualTable virtualTable, SourceTextCache text)
    {
        this.pointerSize = pointerSize;
        this.virtualTable = virtualTable;
        this.text = text;
    }

    public static MemoryLayoutInfo? Build(CXCursor cls, int pointerSize, VirtualTable virtualTable, SourceTextCache text, out string? unavailableReason)
    {
        unavailableReason = null;
        if (cls.Kind == CXCursorKind.CXCursor_ClassTemplate)
        {
            unavailableReason = F($"テンプレートは、型引数が決まるまで大きさが決まらないので、配置を出せません。使っている側（Foo<int> など）の変数の型の上で調べてください。");
            return null;
        }

        var type = cls.Type;
        var size = type.SizeOf;
        var alignment = type.AlignOf;
        if (size < 0 || alignment <= 0)
        {
            unavailableReason = L("このクラスの大きさを計算できません（定義が読めていない、または解析エラーがある）。");
            return null;
        }

        var builder = new MemoryLayoutBuilder(pointerSize, virtualTable, text);
        var ownFields = builder.AddRecord(cls, 0, size, 0, mostDerived: true, out var fieldsStart, out var reorderable);

        return new MemoryLayoutInfo
        {
            Size = size,
            Alignment = alignment,
            PaddingBytes = builder.padding,
            PointerSize = pointerSize,
            Entries = builder.entries,
            ReorderedSize = reorderable ? ReorderedSize(ownFields, fieldsStart, alignment, size) : null,
        };
    }

    /// <summary>並べ方の候補。中身を後ろに続ける（基底・無名 union）なら Cursor に中身のクラスが入る。</summary>
    private sealed record Item(
        long Offset,
        long Size,
        long Alignment,
        LayoutEntryKind Kind,
        string Name,
        string TypeName,
        CXCursor Cursor,
        bool IsContainer,
        int? BitOffset,
        int? BitWidth,
        CXCursor Declaration);

    /// <summary>
    /// クラス 1 つ分（基底クラスの中身も再帰で）を entries に足す。
    /// 戻り値はこの階層のメンバ変数（並べ替えの提案に使う）。
    /// </summary>
    /// <param name="baseOffset">このクラスが、いちばん外のクラスの先頭から何バイト目にあるか。</param>
    /// <param name="extent">このクラスが使ってよい大きさ。基底クラスとして入っているときは、仮想基底の分を除いた大きさになる。</param>
    /// <param name="mostDerived">いちばん外のクラスか。仮想基底はいちばん外のクラスの後ろにまとめて置かれるので、そこでだけ出す。</param>
    private List<Item> AddRecord(CXCursor record, long baseOffset, long extent, int depth, bool mostDerived, out long fieldsStart, out bool reorderable)
    {
        var items = CollectItems(record, mostDerived, out var hasVirtualBases, out var hasIrregularMembers);
        var isPolymorphic = virtualTable.SlotsOf(record).Count > 0;
        var isUnion = record.Kind == CXCursorKind.CXCursor_UnionDecl;

        // 位置の順。同じ位置（union の中など）は書いた順のまま（OrderBy は安定）。
        items = items.OrderBy(i => i.Offset).ToList();

        long position = 0;
        var placedVfPtr = false;
        var placedVbPtr = false;
        var seenField = false;
        fieldsStart = -1;
        long occupiedEnd = 0;

        void AddGap(long from, long to)
        {
            while (from < to)
            {
                if (!isUnion && isPolymorphic && !placedVfPtr && from == 0 && to - from >= pointerSize)
                {
                    Add(LayoutEntryKind.VfPtr, from, pointerSize, "vfptr", L("仮想関数表へのポインタ（コンパイラが足す）"));
                    placedVfPtr = true;
                    from += pointerSize;
                    occupiedEnd = from;
                    continue;
                }

                if (!isUnion && hasVirtualBases && !placedVbPtr && !seenField && from % pointerSize == 0 && to - from >= pointerSize)
                {
                    Add(LayoutEntryKind.VbPtr, from, pointerSize, "vbptr", L("仮想基底クラスの位置表へのポインタ（コンパイラが足す）"));
                    placedVbPtr = true;
                    from += pointerSize;
                    occupiedEnd = from;
                    continue;
                }

                Add(LayoutEntryKind.Padding, from, to - from, L("（パディング）"), L("境界合わせの隙間"));
                padding += to - from;
                return;
            }
        }

        void Add(LayoutEntryKind kind, long offset, long size, string name, string typeName) =>
            entries.Add(new LayoutEntry
            {
                Offset = baseOffset + offset,
                Size = size,
                Alignment = kind is LayoutEntryKind.VfPtr or LayoutEntryKind.VbPtr ? pointerSize : 1,
                Depth = depth,
                Kind = kind,
                Name = name,
                TypeName = typeName,
            });

        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item.Offset > position)
            {
                AddGap(position, item.Offset);
                position = item.Offset;
            }

            // 基底・無名 struct が実際に使う大きさ。sizeof には仮想基底の分が入っていることがあるので、次の位置で切る。
            var size = item.Size;
            if (item.IsContainer)
            {
                var next = items.Skip(i + 1).Select(n => n.Offset).Where(o => o > item.Offset).DefaultIfEmpty(extent).First();
                size = Math.Max(0, Math.Min(item.Size, next - item.Offset));
            }

            if (!seenField && item.Kind is LayoutEntryKind.Field or LayoutEntryKind.BitField or LayoutEntryKind.AnonymousRecord)
            {
                seenField = true;
                fieldsStart = occupiedEnd;
            }

            entries.Add(new LayoutEntry
            {
                Offset = baseOffset + item.Offset,
                Size = size,
                Alignment = item.Alignment,
                Depth = depth,
                Kind = item.Kind,
                Name = item.Name,
                TypeName = item.TypeName,
                BitOffset = item.BitOffset,
                BitWidth = item.BitWidth,
                IsContainer = item.IsContainer,
                Location = ClangInterop.ToLocation(item.Declaration.Location, text),
            });

            if (item.IsContainer && size > 0)
            {
                AddRecord(item.Cursor, baseOffset + item.Offset, size, depth + 1, mostDerived: false, out _, out _);
            }

            position = Math.Max(position, item.Offset + size);
            if (item.Kind is not LayoutEntryKind.Field and not LayoutEntryKind.BitField and not LayoutEntryKind.AnonymousRecord)
            {
                occupiedEnd = Math.Max(occupiedEnd, item.Offset + size);
            }
        }

        if (position < extent)
        {
            AddGap(position, extent);
        }

        var fields = items.Where(i => i.Kind == LayoutEntryKind.Field).ToList();

        // 並べ替えの提案は、単純な形（ビットフィールド・無名 union・仮想基底なし、メンバが基底より後ろ）のときだけ出す。
        reorderable = !isUnion && !hasVirtualBases && !hasIrregularMembers && fields.Count >= 2
            && items.Where(i => i.Kind != LayoutEntryKind.Field).All(i => i.Offset < fields.Min(f => f.Offset));
        if (fieldsStart < 0)
        {
            fieldsStart = occupiedEnd;
        }

        return fields;
    }

    private List<Item> CollectItems(CXCursor record, bool mostDerived, out bool hasVirtualBases, out bool hasIrregularMembers)
    {
        var items = new List<Item>();
        var virtualBases = false;
        var irregular = false;
        var recordType = record.Type;

        ClangInterop.VisitChildren(record, (child, parent) =>
        {
            switch (child.Kind)
            {
                case CXCursorKind.CXCursor_CXXBaseSpecifier:
                {
                    var isVirtual = child.IsVirtualBase;
                    virtualBases |= isVirtual;
                    if (isVirtual && !mostDerived)
                    {
                        break;
                    }

                    if (VirtualTable.DefinitionOfBase(child) is not { } baseClass)
                    {
                        break;
                    }

                    var bits = clang.getOffsetOfBase(record, child);
                    var size = baseClass.Type.SizeOf;
                    if (bits < 0 || size < 0)
                    {
                        break;
                    }

                    items.Add(new Item(
                        bits / 8,
                        size,
                        baseClass.Type.AlignOf,
                        isVirtual ? LayoutEntryKind.VirtualBase : LayoutEntryKind.Base,
                        VirtualTable.ClassNameOf(baseClass),
                        isVirtual ? L("仮想基底クラス") : L("基底クラス"),
                        baseClass,
                        true,
                        null,
                        null,
                        baseClass));
                    break;
                }

                case CXCursorKind.CXCursor_FieldDecl:
                {
                    var bits = child.OffsetOfField;
                    if (bits < 0)
                    {
                        break;
                    }

                    var name = ClangInterop.Take(child.Spelling);
                    var typeName = ClangInterop.Take(child.Type.Spelling);
                    if (child.IsBitField)
                    {
                        irregular = true;
                        var width = child.FieldDeclBitWidth;
                        if (width <= 0)
                        {
                            // int : 0; は「次の単位から始める」という印で、場所を取らない。
                            break;
                        }

                        var startBit = (int)(bits % 8);
                        items.Add(new Item(
                            bits / 8,
                            (startBit + width + 7) / 8,
                            1,
                            LayoutEntryKind.BitField,
                            name,
                            typeName,
                            default,
                            false,
                            startBit,
                            width,
                            child));
                        break;
                    }

                    var (size, alignment) = SizeOf(child.Type);
                    if (size < 0)
                    {
                        break;
                    }

                    items.Add(new Item(bits / 8, size, alignment, LayoutEntryKind.Field, name, typeName, default, false, null, null, child));
                    break;
                }

                case CXCursorKind.CXCursor_StructDecl:
                case CXCursorKind.CXCursor_UnionDecl:
                {
                    // union { float v[3]; struct { float x, y, z; }; }; のような、名前のない入れ子。
                    // 中のメンバはこのクラスのメンバとして使えるので、中身も並べる。
                    if (!child.IsAnonymousRecordDecl)
                    {
                        break;
                    }

                    irregular = true;
                    if (AnonymousOffset(recordType, child) is not { } offset)
                    {
                        break;
                    }

                    var size = child.Type.SizeOf;
                    if (size < 0)
                    {
                        break;
                    }

                    var isUnion = child.Kind == CXCursorKind.CXCursor_UnionDecl;
                    items.Add(new Item(
                        offset,
                        size,
                        child.Type.AlignOf,
                        LayoutEntryKind.AnonymousRecord,
                        isUnion ? L("（名前のない union）") : L("（名前のない struct）"),
                        isUnion ? "union" : "struct",
                        child,
                        true,
                        null,
                        null,
                        child));
                    break;
                }
            }

            return CXChildVisitResult.CXChildVisit_Continue;
        });

        hasVirtualBases = virtualBases;
        hasIrregularMembers = irregular;
        return items;
    }

    /// <summary>
    /// 参照のメンバ変数は、sizeof では参照先の大きさになってしまうが、実際はポインタ 1 つ分の場所を取る。
    /// </summary>
    private (long Size, long Alignment) SizeOf(CXType type)
    {
        var canonical = type.CanonicalType;
        if (canonical.kind is CXTypeKind.CXType_LValueReference or CXTypeKind.CXType_RValueReference)
        {
            return (pointerSize, pointerSize);
        }

        return (canonical.SizeOf, Math.Max(1, canonical.AlignOf));
    }

    /// <summary>
    /// 名前のない struct / union が、外のクラスの何バイト目にあるか。
    /// clang はこれを直接返さないので、中の最初の名前付きメンバの位置（外から見た位置 − 中での位置）で求める。
    /// </summary>
    private static unsafe long? AnonymousOffset(CXType outerType, CXCursor anonymous)
    {
        long? result = null;
        ClangInterop.VisitChildren(anonymous, (child, parent) =>
        {
            if (child.Kind != CXCursorKind.CXCursor_FieldDecl)
            {
                return CXChildVisitResult.CXChildVisit_Continue;
            }

            var name = ClangInterop.Take(child.Spelling);
            var inner = child.OffsetOfField;
            if (string.IsNullOrEmpty(name) || inner < 0)
            {
                return CXChildVisitResult.CXChildVisit_Continue;
            }

            var bytes = System.Text.Encoding.UTF8.GetBytes(name + "\0");
            fixed (byte* pointer = bytes)
            {
                var outer = clang.Type_getOffsetOf(outerType, (sbyte*)pointer);
                if (outer >= 0)
                {
                    result = (outer - inner) / 8;
                }
            }

            return CXChildVisitResult.CXChildVisit_Break;
        });

        return result;
    }

    /// <summary>
    /// メンバ変数を境界の大きい順に並べ替えたときの sizeof。並べ替えで隙間が減るなら、その大きさを返す。
    /// </summary>
    private static long? ReorderedSize(List<Item> fields, long start, long classAlignment, long currentSize)
    {
        // 境界が同じなら元の順を保つ（OrderBy は安定）。
        var position = start;
        foreach (var field in fields.OrderByDescending(f => f.Alignment))
        {
            position = AlignUp(position, field.Alignment) + field.Size;
        }

        var size = Math.Max(1, AlignUp(position, classAlignment));
        return size < currentSize ? size : null;
    }

    private static long AlignUp(long value, long alignment) =>
        alignment <= 1 ? value : (value + alignment - 1) / alignment * alignment;
}
