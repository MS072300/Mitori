using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using EnvDTE;
using EnvDTE80;
using Mitori.Protocol.Gpu;
using Microsoft.VisualStudio.Shell;
using static Mitori.Localization.Text;

namespace Mitori.Debugging
{
    /// <summary>定数バッファの 1 行の、C++ の値と、GPU が同じ位置から読む値。</summary>
    internal sealed class ConstantBufferValue
    {
        public string Cpp { get; set; } = "";
        public string Gpu { get; set; } = "";
        public bool Differs { get; set; }
    }

    /// <summary>
    /// 「GPU」タブの「止まっている所の値」。デバッガで止まっているとき、C++ の構造体の変数（Map した先など）を探して、
    /// メンバの値と、HLSL の位置（offset）から GPU が読むはずの値を並べる。
    /// GPU が読む値は、構造体の先頭から offset バイトの所を、HLSL の型（float4 なら float[4]）として読む。
    /// </summary>
    /// <remarks>ボタンを押したときだけ読む。1 つ読むごとにデバッガとやり取りするので、探す範囲と回数に上限を付ける。</remarks>
    internal static class ConstantBufferReader
    {
        private const int MaxCalls = 400;
        private const int MaxInstances = 12;
        private static readonly Regex HlslType = new Regex(@"^(?<base>float|int|uint|bool|dword|min16float|half)(?<rows>[1-4])?(x(?<cols>[1-4]))?\b", RegexOptions.Compiled);

        /// <summary>止まっている所から、型の名前が cppName の変数（とポインタの先）を探す。式の一覧を返す。</summary>
        public static List<string> FindInstances(DTE2 dte, string cppName)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var found = new List<string>();
            var calls = 0;
            var shortName = cppName.Split(new[] { "::" }, StringSplitOptions.None).Last();

            void Consider(Expression expression, string path, int depth)
            {
                if (found.Count >= MaxInstances || calls++ > MaxCalls)
                {
                    return;
                }

                string type, value;
                try
                {
                    type = expression.Type ?? "";
                    value = expression.Value ?? "";
                }
                catch (System.Runtime.InteropServices.COMException)
                {
                    return;
                }

                var bare = Regex.Replace(type, @"\b(const|volatile|struct|class)\b|\s", "");
                var isPointer = bare.EndsWith("*", StringComparison.Ordinal);
                var name = bare.TrimEnd('*', '&');
                name = name.Split(new[] { "::" }, StringSplitOptions.None).Last();
                if (name == shortName)
                {
                    if (!isPointer)
                    {
                        found.Add(path);
                    }
                    else if (!IsNull(value))
                    {
                        found.Add("*" + path);
                    }

                    return;
                }

                // 中を 2 段まで探す（ポインタは、ComPtr や配列の中までは追わない）。
                if (depth >= 2 || isPointer || type.Contains("[") || type.StartsWith("std::", StringComparison.Ordinal) || type.Contains("ComPtr"))
                {
                    return;
                }

                try
                {
                    foreach (Expression member in expression.DataMembers)
                    {
                        var memberName = member.Name;
                        if (memberName.StartsWith("[", StringComparison.Ordinal) || memberName == member.Type)
                        {
                            continue;
                        }

                        Consider(member, $"{path}.{memberName}", depth + 1);
                    }
                }
                catch (System.Runtime.InteropServices.COMException)
                {
                }
            }

            try
            {
                if (dte.Debugger.CurrentStackFrame?.Locals is { } locals)
                {
                    foreach (Expression local in locals)
                    {
                        var name = local.Name;
                        if (name != "this" && !name.StartsWith("[", StringComparison.Ordinal))
                        {
                            Consider(local, name, 0);
                        }
                    }
                }

                var self = dte.Debugger.GetExpression("*this", UseAutoExpandRules: false, Timeout: 1000);
                if (self.IsValidValue)
                {
                    foreach (Expression member in self.DataMembers)
                    {
                        var name = member.Name;
                        if (!name.StartsWith("[", StringComparison.Ordinal) && name != member.Type)
                        {
                            Consider(member, "this->" + name, 1);
                        }
                    }
                }
            }
            catch (System.Runtime.InteropServices.COMException)
            {
            }

            return found.Distinct(StringComparer.Ordinal).ToList();
        }

        /// <summary>行ごとに、C++ のメンバの値と、GPU が offset から読む値を読む。</summary>
        public static Dictionary<GpuLayoutRow, ConstantBufferValue> Read(DTE2 dte, string instance, IEnumerable<GpuLayoutRow> rows, long? cppSize)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var result = new Dictionary<GpuLayoutRow, ConstantBufferValue>();
            var baseAddress = $"((const char*)&({instance}))";
            foreach (var row in rows)
            {
                // HLSL の側が「（すき間）」の行（英語では "(gap)"）は、GPU が読む値が無い。
                if (row.State is GpuRowState.Size || row.Hlsl.StartsWith("（", StringComparison.Ordinal) || row.Hlsl.StartsWith("(", StringComparison.Ordinal))
                {
                    continue;
                }

                var value = new ConstantBufferValue();

                // C++: "Vector4 color" の名前の所。複数のメンバにまたがる行（"a・b"）は読まない。
                var cppName = row.Cpp.Split(' ').LastOrDefault()?.Split('[')[0] ?? "";
                if (row.CppOffset is not null && Regex.IsMatch(cppName, @"^[A-Za-z_]\w*$"))
                {
                    value.Cpp = Evaluate(dte, $"({instance}).{cppName}");
                }

                // GPU: HLSL の型で、offset の所を読む。
                var match = HlslType.Match(row.Hlsl);
                if (match.Success && match.Groups["base"].Value != "half" && match.Groups["base"].Value != "min16float")
                {
                    var element = match.Groups["base"].Value switch
                    {
                        "float" => "float",
                        "int" => "int",
                        _ => "unsigned int",
                    };
                    var rowsCount = match.Groups["rows"].Success ? int.Parse(match.Groups["rows"].Value) : 1;
                    var columns = match.Groups["cols"].Success ? int.Parse(match.Groups["cols"].Value) : 1;
                    var count = (int)Math.Min(16, Math.Max(1, Math.Min(rowsCount * columns, row.Size / 4)));
                    if (cppSize is { } size && row.Offset + count * 4 > size)
                    {
                        value.Gpu = F($"（C++ の構造体の外: sizeof {size} バイトを超える。GPU は送った後ろのゴミか 0 を読む）");
                    }
                    else
                    {
                        var type = count == 1 ? $"*({element}*)" : $"*({element}(*)[{count}])";
                        value.Gpu = Evaluate(dte, $"{type}({baseAddress} + {row.Offset})");
                    }
                }

                value.Differs = value.Cpp.Length > 0 && value.Gpu.Length > 0 && Numbers(value.Cpp) is { Count: > 0 } a && Numbers(value.Gpu) is { Count: > 0 } b
                    && !a.Take(b.Count).SequenceEqual(b.Take(a.Count));
                result[row] = value;
            }

            return result;
        }

        private static string Evaluate(DTE2 dte, string text)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                var expression = dte.Debugger.GetExpression(text, UseAutoExpandRules: true, Timeout: 1000);
                if (!expression.IsValidValue)
                {
                    return L("（読めない）");
                }

                var value = expression.Value ?? "";

                // 中身を展開しない表示（{x=1.0 y=2.0 ...}）が出ない型は、メンバを並べる。
                if (!value.Contains("=") && !value.Contains(",") && expression.DataMembers.Count is > 0 and <= 16)
                {
                    var parts = new List<string>();
                    foreach (Expression member in expression.DataMembers)
                    {
                        parts.Add(member.Value);
                    }

                    value = "{" + string.Join(", ", parts) + "}";
                }

                return value.Length > 160 ? value.Substring(0, 157) + "…" : value;
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                return L("（読めない）");
            }
        }

        /// <summary>表示の中の数（比べるため。小数は 4 桁に丸める）。</summary>
        private static List<string> Numbers(string text) =>
            Regex.Matches(Regex.Replace(text, @"0x[0-9a-fA-F]+", ""), @"-?\d+(\.\d+)?(e[-+]?\d+)?")
                .Cast<Match>()
                .Select(m => double.TryParse(m.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var number)
                    ? Math.Round(number, 4).ToString("R", System.Globalization.CultureInfo.InvariantCulture)
                    : m.Value)
                .ToList();

        private static bool IsNull(string value) =>
            value.StartsWith("0x0000000000000000", StringComparison.Ordinal) || value == "0x00000000" || value == "nullptr" || value.StartsWith("<", StringComparison.Ordinal);
    }
}
