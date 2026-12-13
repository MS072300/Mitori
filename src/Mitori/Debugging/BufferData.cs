using System;
using System.Collections.Generic;

namespace Mitori.Debugging
{
    /// <summary>バッファの 1 要素の中の数 1 つ分（"position.x" など）。</summary>
    internal sealed class BufferColumn
    {
        public BufferColumn(string name, BufferValueKind kind, int offset, string group)
        {
            Name = name;
            Kind = kind;
            Offset = offset;
            Group = group;
        }

        public string Name { get; }
        public BufferValueKind Kind { get; }

        /// <summary>要素の先頭からのバイト数。</summary>
        public int Offset { get; }

        /// <summary>いちばん外のメンバの名前（"position"）。法線・UV の判定に使う。</summary>
        public string Group { get; }

        public bool IsFloat => Kind is BufferValueKind.Float32 or BufferValueKind.Float64;
    }

    internal enum BufferValueKind
    {
        Float32,
        Float64,
        Int8,
        UInt8,
        Int16,
        UInt16,
        Int32,
        UInt32,
        Int64,
        UInt64,
        Bool,
    }

    /// <summary>読んだバッファ。Values[行][列]。</summary>
    internal sealed class BufferData
    {
        public string Expression { get; set; } = "";
        public string ElementType { get; set; } = "";
        public ulong Address { get; set; }
        public int ElementSize { get; set; }
        public List<BufferColumn> Columns { get; } = new List<BufferColumn>();
        public double[][] Values { get; set; } = Array.Empty<double[]>();

        /// <summary>個数が分からず、メモリの領域の終わりまで読んだ（末尾の 0 だけの行は省いた）。</summary>
        public bool CountGuessed { get; set; }

        public List<string> Notes { get; } = new List<string>();
        public int DebuggerCalls { get; set; }
    }
}
