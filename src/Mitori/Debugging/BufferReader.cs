using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using EnvDTE;
using EnvDTE80;
using Microsoft.VisualStudio.Shell;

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

    /// <summary>
    /// 「バッファ」タブ: デバッガで止まっているとき、頂点・インデックス・StructuredBuffer などの中身を読む。
    /// 要素の型・大きさ・メンバの位置（offset）だけデバッガに聞き、中身はゲームのメモリから ReadProcessMemory でまとめて読む
    /// （1 つずつデバッガに聞くと、1 万頂点で何分もかかるため）。
    /// </summary>
    /// <remarks>
    /// Map した先（アップロードヒープ）もゲームのメモリなので読める。GPU だけにあるメモリ（DEFAULT ヒープ）は読めない。
    /// 読むのはボタンを押したときだけで、ゲームの中身は書き換えない。
    /// </remarks>
    internal static class BufferReader
    {
        public const int MaxElements = 65536;
        private const int MaxColumns = 64;
        private const int MaxBytes = 64 * 1024 * 1024;
        private const int Timeout = 2000;

        public static BufferData Read(DTE2 dte, string expression, int? count)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var data = new BufferData { Expression = expression };
            var calls = 0;

            Expression Eval(string text)
            {
                calls++;
                return dte.Debugger.GetExpression(text, false, Timeout);
            }

            var root = Eval(expression);
            if (!root.IsValidValue)
            {
                throw new BufferReadException($"{expression} を読めませんでした: {root.Value}");
            }

            var type = Clean(root.Type ?? "");
            string elementExpression;
            string addressExpression;
            int? knownCount = null;
            var arrayMatch = Regex.Match(type, @"^(?<t>.+?)\s*\[(?<n>\d+)\]");
            if (type.StartsWith("std::vector<", StringComparison.Ordinal))
            {
                var first = $"({expression})._Mypair._Myval2._Myfirst";
                var last = $"({expression})._Mypair._Myval2._Mylast";
                knownCount = (int)Math.Min(int.MaxValue, ParseInteger(Eval($"{last} - {first}").Value) ?? 0);
                elementExpression = $"(*{first})";
                addressExpression = first;
            }
            else if (arrayMatch.Success)
            {
                knownCount = int.Parse(arrayMatch.Groups["n"].Value, CultureInfo.InvariantCulture);
                elementExpression = $"({expression})[0]";
                addressExpression = $"&({expression})[0]";
            }
            else if (type.EndsWith("*", StringComparison.Ordinal))
            {
                if (Regex.IsMatch(type, @"^void\s*\*$"))
                {
                    throw new BufferReadException($"{expression} は void* なので、中の型が分かりません。(VertexData*){expression} のように型を付けて入れてください。");
                }

                elementExpression = $"({expression})[0]";
                addressExpression = $"({expression})";
            }
            else
            {
                knownCount = 1;
                elementExpression = $"({expression})";
                addressExpression = $"&({expression})";
            }

            var address = ParseAddress(Eval(addressExpression).Value);
            if (address is null or 0)
            {
                throw new BufferReadException($"{expression} の指す先が nullptr です（まだ Map していない・作っていない）。");
            }

            data.Address = address.Value;
            var element = Eval(elementExpression);
            data.ElementType = Clean(element.Type ?? "");
            data.ElementSize = (int)(ParseInteger(Eval($"sizeof({elementExpression})").Value) ?? 0);
            if (data.ElementSize <= 0)
            {
                throw new BufferReadException($"{data.ElementType} の大きさを読めませんでした。");
            }

            // 要素の中の数の並び（メンバの位置はデバッガに計算させる）。
            void Layout(Expression item, string itemExpression, string name, string group, int depth)
            {
                if (data.Columns.Count >= MaxColumns)
                {
                    return;
                }

                var itemType = Clean(item.Type ?? "");
                var offset = depth == 0 ? 0 : (int)(ParseInteger(Eval($"(char*)&({itemExpression}) - (char*)&({elementExpression})").Value) ?? -1);
                if (offset < 0)
                {
                    data.Notes.Add($"{name} の位置を読めなかったので飛ばした");
                    return;
                }

                if (AddLeaves(data, itemType, name.Length == 0 ? "値" : name, group, offset))
                {
                    return;
                }

                if (depth >= 3 || itemType.EndsWith("*", StringComparison.Ordinal))
                {
                    if (depth > 0)
                    {
                        data.Notes.Add($"{name}（{itemType}）は数ではないので飛ばした");
                    }

                    return;
                }

                foreach (Expression member in item.DataMembers)
                {
                    var memberName = member.Name ?? "";
                    if (memberName.Length == 0 || memberName == "__vfptr" || memberName.StartsWith("[", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    // 基底クラスは、名前が型の名前になっている（中のメンバはそのまま並べる）。
                    var isBase = Clean(member.Type ?? "") == memberName;
                    var path = isBase ? $"(({memberName}&){itemExpression})" : $"{itemExpression}.{memberName}";
                    var shown = isBase ? name : name.Length == 0 ? memberName : $"{name}.{memberName}";
                    Layout(member, path, shown, depth == 0 && !isBase ? memberName : group, depth + 1);
                }
            }

            Layout(element, elementExpression, "", "", 0);
            if (data.Columns.Count == 0)
            {
                throw new BufferReadException($"{data.ElementType} の中に、読める数（float・int など）がありませんでした。");
            }

            // 個数: 入れた数 → vector・配列の数 → 分からなければメモリの領域の終わりまで。
            var processId = dte.Debugger.CurrentProcess?.ProcessID ?? 0;
            var handle = OpenProcess(ProcessVmRead | ProcessQueryInformation, false, processId);
            if (handle == IntPtr.Zero)
            {
                throw new BufferReadException($"ゲームのメモリを開けませんでした（{new Win32Exception(Marshal.GetLastWin32Error()).Message}）。");
            }

            try
            {
                var elements = count ?? knownCount;
                if (elements is null)
                {
                    var remaining = RegionRemaining(handle, data.Address);
                    elements = (int)Math.Min(MaxElements, remaining / (ulong)data.ElementSize);
                    data.CountGuessed = true;
                }

                if (elements > MaxElements)
                {
                    data.Notes.Add($"{elements} 個のうち、先頭の {MaxElements} 個だけ読んだ");
                    elements = MaxElements;
                }

                var bytes = ReadMemory(handle, data.Address, (long)elements.Value * data.ElementSize, out var readBytes);
                var rows = (int)(readBytes / data.ElementSize);
                if (rows < elements)
                {
                    data.Notes.Add(rows == 0 ? "メモリを読めませんでした（GPU だけにあるメモリか、もう解放されている）" : $"{elements} 個のうち {rows} 個までしか読めなかった（その先はメモリが無い）");
                }

                data.Values = Decode(bytes, rows, data.ElementSize, data.Columns);
                if (data.CountGuessed)
                {
                    var trimmed = data.Values.Length;
                    while (trimmed > 1 && data.Values[trimmed - 1].All(v => v == 0))
                    {
                        trimmed--;
                    }

                    if (trimmed < data.Values.Length)
                    {
                        data.Notes.Add($"個数が分からないので、メモリの領域の終わりまで読み、末尾の 0 だけの {data.Values.Length - trimmed} 個は省いた（個数を入れるとその数だけ読む）");
                        data.Values = data.Values.Take(trimmed).ToArray();
                    }
                    else
                    {
                        data.Notes.Add("個数が分からないので、メモリの領域の終わりまで読んだ（バッファより多く読んでいるかもしれない。個数を入れるとその数だけ読む）");
                    }
                }
            }
            finally
            {
                CloseHandle(handle);
            }

            data.DebuggerCalls = calls;
            return data;
        }

        /// <summary>止まっている所のローカル変数と this のメンバから、バッファらしいもの（構造体・数へのポインタ・vector・配列）を探す。</summary>
        public static List<string> FindCandidates(DTE2 dte, int maxCalls = 300)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var found = new List<string>();
            var calls = 0;

            void Consider(Expression expression, string path, int depth)
            {
                if (calls++ > maxCalls || found.Count >= 40)
                {
                    return;
                }

                string type, value;
                try
                {
                    type = Clean(expression.Type ?? "");
                    value = expression.Value ?? "";
                }
                catch (COMException)
                {
                    return;
                }

                if (type.StartsWith("std::vector<", StringComparison.Ordinal) && !type.StartsWith("std::vector<std::", StringComparison.Ordinal)
                    && !Regex.IsMatch(value, @"size=0\b"))
                {
                    found.Add(path);
                    return;
                }

                if (type.EndsWith("*", StringComparison.Ordinal))
                {
                    var pointee = type.TrimEnd('*').Trim();
                    if (!Regex.IsMatch(pointee, @"^(void|char|wchar_t|const char|const wchar_t|ID3D12\w*|IDXGI\w*|I[A-Z]\w+)$") && ParseAddress(value) is > 0)
                    {
                        found.Add(path);
                    }

                    return;
                }

                if (Regex.IsMatch(type, @"\[\d+\]$") && !type.StartsWith("char", StringComparison.Ordinal) && !type.StartsWith("wchar_t", StringComparison.Ordinal))
                {
                    found.Add(path);
                    return;
                }

                if (depth >= 1 || type.StartsWith("std::", StringComparison.Ordinal) || type.Contains("ComPtr"))
                {
                    return;
                }

                foreach (Expression member in expression.DataMembers)
                {
                    var name = member.Name ?? "";
                    if (name.Length == 0 || name == "__vfptr")
                    {
                        continue;
                    }

                    Consider(member, path.Length == 0 ? name : $"{path}.{name}", depth + 1);
                }
            }

            var frame = dte.Debugger.CurrentStackFrame;
            if (frame is null)
            {
                return found;
            }

            foreach (Expression local in frame.Locals)
            {
                var name = local.Name ?? "";
                if (name == "this")
                {
                    foreach (Expression member in local.DataMembers)
                    {
                        var memberName = member.Name ?? "";
                        if (memberName.Length > 0 && memberName != "__vfptr")
                        {
                            Consider(member, $"this->{memberName}", 1);
                        }
                    }
                }
                else if (name.Length > 0)
                {
                    Consider(local, name, 0);
                }
            }

            return found;
        }

        // ---- 型 ----

        private static string Clean(string type) => Regex.Replace(Regex.Replace(type, @"\b(const|volatile|struct|class)\b", ""), @"\s+", " ").Trim();

        private static readonly Dictionary<string, BufferValueKind> Kinds = new Dictionary<string, BufferValueKind>(StringComparer.Ordinal)
        {
            ["float"] = BufferValueKind.Float32,
            ["FLOAT"] = BufferValueKind.Float32,
            ["double"] = BufferValueKind.Float64,
            ["int"] = BufferValueKind.Int32,
            ["long"] = BufferValueKind.Int32,
            ["int32_t"] = BufferValueKind.Int32,
            ["INT"] = BufferValueKind.Int32,
            ["unsigned int"] = BufferValueKind.UInt32,
            ["unsigned long"] = BufferValueKind.UInt32,
            ["uint32_t"] = BufferValueKind.UInt32,
            ["UINT"] = BufferValueKind.UInt32,
            ["DWORD"] = BufferValueKind.UInt32,
            ["short"] = BufferValueKind.Int16,
            ["int16_t"] = BufferValueKind.Int16,
            ["unsigned short"] = BufferValueKind.UInt16,
            ["uint16_t"] = BufferValueKind.UInt16,
            ["WORD"] = BufferValueKind.UInt16,
            ["char"] = BufferValueKind.Int8,
            ["signed char"] = BufferValueKind.Int8,
            ["int8_t"] = BufferValueKind.Int8,
            ["unsigned char"] = BufferValueKind.UInt8,
            ["uint8_t"] = BufferValueKind.UInt8,
            ["BYTE"] = BufferValueKind.UInt8,
            ["bool"] = BufferValueKind.Bool,
            ["__int64"] = BufferValueKind.Int64,
            ["long long"] = BufferValueKind.Int64,
            ["int64_t"] = BufferValueKind.Int64,
            ["unsigned __int64"] = BufferValueKind.UInt64,
            ["unsigned long long"] = BufferValueKind.UInt64,
            ["uint64_t"] = BufferValueKind.UInt64,
            ["size_t"] = BufferValueKind.UInt64,
        };

        public static int SizeOf(BufferValueKind kind) => kind switch
        {
            BufferValueKind.Float64 or BufferValueKind.Int64 or BufferValueKind.UInt64 => 8,
            BufferValueKind.Float32 or BufferValueKind.Int32 or BufferValueKind.UInt32 => 4,
            BufferValueKind.Int16 or BufferValueKind.UInt16 => 2,
            _ => 1,
        };

        /// <summary>数・数の配列・__m128（XMVECTOR）なら列にして true。</summary>
        private static bool AddLeaves(BufferData data, string type, string name, string group, int offset)
        {
            if (type is "__m128" or "DirectX::XMVECTOR" or "XMVECTOR")
            {
                for (var i = 0; i < 4; i++)
                {
                    data.Columns.Add(new BufferColumn($"{name}.{"xyzw"[i]}", BufferValueKind.Float32, offset + i * 4, group));
                }

                return true;
            }

            var array = Regex.Match(type, @"^(?<t>[^\[]+?)\s*(?<dims>(\[\d+\])+)$");
            var baseType = array.Success ? array.Groups["t"].Value.Trim() : type;
            if (!Kinds.TryGetValue(baseType, out var kind))
            {
                return false;
            }

            if (!array.Success)
            {
                data.Columns.Add(new BufferColumn(name, kind, offset, group));
                return true;
            }

            var dims = Regex.Matches(array.Groups["dims"].Value, @"\d+").Cast<Match>().Select(m => int.Parse(m.Value, CultureInfo.InvariantCulture)).ToList();
            var total = dims.Aggregate(1, (a, b) => a * b);
            for (var i = 0; i < total && data.Columns.Count < MaxColumns; i++)
            {
                var label = dims.Count == 2 ? $"{name}[{i / dims[1]}][{i % dims[1]}]" : $"{name}[{i}]";
                data.Columns.Add(new BufferColumn(label, kind, offset + i * SizeOf(kind), group));
            }

            return true;
        }

        private static double[][] Decode(byte[] bytes, int rows, int stride, List<BufferColumn> columns)
        {
            var values = new double[rows][];
            for (var r = 0; r < rows; r++)
            {
                var row = new double[columns.Count];
                var start = r * stride;
                for (var c = 0; c < columns.Count; c++)
                {
                    var column = columns[c];
                    var at = start + column.Offset;
                    if (at + SizeOf(column.Kind) > bytes.Length || column.Offset + SizeOf(column.Kind) > stride)
                    {
                        row[c] = double.NaN;
                        continue;
                    }

                    row[c] = column.Kind switch
                    {
                        BufferValueKind.Float32 => BitConverter.ToSingle(bytes, at),
                        BufferValueKind.Float64 => BitConverter.ToDouble(bytes, at),
                        BufferValueKind.Int8 => (sbyte)bytes[at],
                        BufferValueKind.UInt8 => bytes[at],
                        BufferValueKind.Int16 => BitConverter.ToInt16(bytes, at),
                        BufferValueKind.UInt16 => BitConverter.ToUInt16(bytes, at),
                        BufferValueKind.Int32 => BitConverter.ToInt32(bytes, at),
                        BufferValueKind.UInt32 => BitConverter.ToUInt32(bytes, at),
                        BufferValueKind.Int64 => BitConverter.ToInt64(bytes, at),
                        BufferValueKind.UInt64 => BitConverter.ToUInt64(bytes, at),
                        _ => bytes[at] != 0 ? 1 : 0,
                    };
                }

                values[r] = row;
            }

            return values;
        }

        // ---- デバッガの値 ----

        /// <summary>"0x000001f0a1b2c000 {x=1.0 …}" の先頭のアドレス。</summary>
        public static ulong? ParseAddress(string? value)
        {
            var m = Regex.Match(value ?? "", @"0x([0-9a-fA-F]+)");
            return m.Success && ulong.TryParse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var address) ? address : null;
        }

        /// <summary>"24"・"0x00000018"・"24 '\x18'" などの整数。</summary>
        public static long? ParseInteger(string? value)
        {
            var text = (value ?? "").Trim();
            var hex = Regex.Match(text, @"^-?0x([0-9a-fA-F]+)");
            if (hex.Success)
            {
                return long.TryParse(hex.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var h) ? (text.StartsWith("-", StringComparison.Ordinal) ? -h : h) : null;
            }

            var dec = Regex.Match(text, @"^-?\d+");
            return dec.Success && long.TryParse(dec.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var d) ? d : null;
        }

        // ---- ゲームのメモリを読む ----

        private const uint ProcessVmRead = 0x0010;
        private const uint ProcessQueryInformation = 0x0400;
        private const uint MemCommit = 0x1000;

        private static ulong RegionRemaining(IntPtr process, ulong address)
        {
            if (VirtualQueryEx(process, new IntPtr((long)address), out var info, (IntPtr)Marshal.SizeOf<MemoryBasicInformation>()) == IntPtr.Zero
                || info.State != MemCommit)
            {
                return 0;
            }

            var end = (ulong)info.BaseAddress.ToInt64() + (ulong)info.RegionSize.ToInt64();
            return end > address ? Math.Min(end - address, MaxBytes) : 0;
        }

        private static byte[] ReadMemory(IntPtr process, ulong address, long length, out long read)
        {
            length = Math.Min(length, MaxBytes);
            var buffer = new byte[length];
            read = 0;
            const int chunk = 1 << 20;
            while (read < length)
            {
                var size = (int)Math.Min(chunk, length - read);
                var part = new byte[size];
                if (!ReadProcessMemory(process, new IntPtr((long)(address + (ulong)read)), part, (IntPtr)size, out var got) || got == IntPtr.Zero)
                {
                    break;
                }

                Buffer.BlockCopy(part, 0, buffer, (int)read, (int)got);
                read += (long)got;
                if ((long)got < size)
                {
                    break;
                }
            }

            return buffer;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryBasicInformation
        {
            public IntPtr BaseAddress;
            public IntPtr AllocationBase;
            public uint AllocationProtect;
            public ushort PartitionId;
            public IntPtr RegionSize;
            public uint State;
            public uint Protect;
            public uint Type;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint access, bool inherit, int processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadProcessMemory(IntPtr process, IntPtr address, [Out] byte[] buffer, IntPtr size, out IntPtr read);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr VirtualQueryEx(IntPtr process, IntPtr address, out MemoryBasicInformation info, IntPtr length);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);
    }

    internal sealed class BufferReadException : Exception
    {
        public BufferReadException(string message)
            : base(message)
        {
        }
    }
}
