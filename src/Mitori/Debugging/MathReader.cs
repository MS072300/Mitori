using System;
using System.Collections.Generic;
using EnvDTE;
using EnvDTE80;
using Microsoft.VisualStudio.Shell;

namespace Mitori.Debugging
{
    /// <summary>止まっている所で見つけた行列・ベクトル 1 つ（メモリの順の値）。</summary>
    internal sealed class MathCandidate
    {
        public MathCandidate(string name, string type, double[] values)
        {
            Name = name;
            Type = type;
            Values = values;
        }

        public string Name { get; }
        public string Type { get; }
        public double[] Values { get; }
    }

    /// <summary>
    /// 止まっている関数のローカル変数・*this のメンバ・指定した式から、行列（16 個・9 個の数）とベクトル（2〜4 個の数）を探して読む。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 型の名前に Matrix・Vector・XMFLOAT・Quaternion・float4x4 などを含むものだけ、中の数を読む（ほかの型は 2 段まで、中のメンバを探すだけ）。
    /// Matrix・Transform を含む型へのポインタ（transformData_ など、Map した先）は、先を 1 回だけたどる。
    /// </para>
    /// <para>
    /// 1 つ読むごとに VS のデバッガとやり取りするので、やり取りの回数と見つける数に上限を付ける（止まったとき・オンにしたときだけ読む）。
    /// </para>
    /// </remarks>
    internal static class MathReader
    {
        public const int MaxCandidates = 60;
        private const int MaxCalls = 3000;
        private const int MaxLeaves = 16;

        private static readonly string[] MathWords =
        {
            "matrix", "float4x4", "float3x3", "mat4", "mat3", "vector2", "vector3", "vector4", "vec2", "vec3", "vec4",
            "xmfloat", "xmvector", "xmmatrix", "quaternion", "quat", "float2", "float3", "float4", "color",
        };

        private enum LeafResult
        {
            Ok,
            TooMany,
            NotNumeric,
        }

        private sealed class Walker
        {
            private readonly DTE2 dte;

            public Walker(DTE2 dte)
            {
                this.dte = dte;
            }

            public List<MathCandidate> Found { get; } = new List<MathCandidate>();
            public int Calls { get; private set; }
            public bool Truncated { get; private set; }

            private bool Spend(int count = 1)
            {
                Calls += count;
                if (Calls > MaxCalls || Found.Count >= MaxCandidates)
                {
                    Truncated = true;
                    return false;
                }

                return true;
            }

            /// <param name="forced">式で指定したもの。型の名前に関係なく、数が 2〜16 個なら読む。</param>
            public void Consider(Expression expression, string display, string path, int depth, bool forced)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (!Spend())
                {
                    return;
                }

                string type, value;
                try
                {
                    type = expression.Type;
                    value = expression.Value;
                }
                catch (System.Runtime.InteropServices.COMException)
                {
                    return;
                }

                var lower = type.ToLowerInvariant();
                if (lower.Contains("std::") || lower.Contains("comptr") || lower.Contains("unique_ptr") || lower.Contains("shared_ptr"))
                {
                    return;
                }

                if (IsPointer(type))
                {
                    // Map した先（TransformationMatrix* transformData_ など）は 1 回だけたどる。
                    if ((LooksMath(lower) || lower.Contains("transform") || forced) && depth <= 1 && !IsNull(value))
                    {
                        Expression target;
                        try
                        {
                            target = dte.Debugger.GetExpression("*(" + path + ")", UseAutoExpandRules: false, Timeout: 1000);
                        }
                        catch (System.Runtime.InteropServices.COMException)
                        {
                            return;
                        }

                        if (target.IsValidValue)
                        {
                            Consider(target, display, "(*(" + path + "))", depth + 1, forced);
                        }
                    }

                    return;
                }

                if (LooksMath(lower) || forced)
                {
                    var leaves = new List<double>();
                    var result = Leaves(expression, leaves, 0);
                    if (result == LeafResult.Ok && (leaves.Count is 16 or 9 || leaves.Count is >= 2 and <= 4))
                    {
                        Found.Add(new MathCandidate(display, type, leaves.ToArray()));
                        return;
                    }

                    if (result != LeafResult.TooMany || depth >= 3)
                    {
                        return;
                    }
                }
                else if (depth >= 2)
                {
                    return;
                }

                // 行列の集まり（TransformationMatrix { wvp, world }）・ほかの構造体（Transform { scale, rotate, translate }）の中を探す。
                foreach (var (child, name) in Children(expression))
                {
                    if (Truncated)
                    {
                        return;
                    }

                    Consider(child, display + "." + name, path + "." + name, depth + 1, false);
                }
            }

            private IEnumerable<(Expression Child, string Name)> Children(Expression expression)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                var list = new List<(Expression, string)>();
                Expressions members;
                try
                {
                    members = expression.DataMembers;
                }
                catch (System.Runtime.InteropServices.COMException)
                {
                    return list;
                }

                if (!Spend())
                {
                    return list;
                }

                foreach (Expression member in members)
                {
                    string name, type;
                    try
                    {
                        name = member.Name;
                        type = member.Type;
                    }
                    catch (System.Runtime.InteropServices.COMException)
                    {
                        continue;
                    }

                    // VS の表示用の子・配列の要素（[0]）・基底クラスは、名前で式を作れないので飛ばす。
                    if (name.StartsWith("[", StringComparison.Ordinal) || name == type || type.EndsWith(" " + name, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    list.Add((member, name));
                }

                return list;
            }

            /// <summary>中の数を、メモリの順に集める（XMVECTOR は m128_f32 だけ）。</summary>
            private LeafResult Leaves(Expression expression, List<double> leaves, int depth)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (depth > 4 || !Spend())
                {
                    return LeafResult.NotNumeric;
                }

                Expressions members;
                int count;
                try
                {
                    members = expression.DataMembers;
                    count = members.Count;
                }
                catch (System.Runtime.InteropServices.COMException)
                {
                    return LeafResult.NotNumeric;
                }

                if (count == 0)
                {
                    string value;
                    try
                    {
                        value = expression.Value;
                    }
                    catch (System.Runtime.InteropServices.COMException)
                    {
                        return LeafResult.NotNumeric;
                    }

                    if (MatrixInspector.ParseValue(value) is not { } number)
                    {
                        return LeafResult.NotNumeric;
                    }

                    leaves.Add(number);
                    return leaves.Count > MaxLeaves ? LeafResult.TooMany : LeafResult.Ok;
                }

                Expression? simd = null;
                foreach (Expression member in members)
                {
                    try
                    {
                        if (member.Name == "m128_f32")
                        {
                            simd = member;
                            break;
                        }
                    }
                    catch (System.Runtime.InteropServices.COMException)
                    {
                    }
                }

                if (simd is not null)
                {
                    return Leaves(simd, leaves, depth + 1);
                }

                foreach (Expression member in members)
                {
                    string name;
                    try
                    {
                        name = member.Name;
                    }
                    catch (System.Runtime.InteropServices.COMException)
                    {
                        continue;
                    }

                    if (name.StartsWith("[Raw", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var result = Leaves(member, leaves, depth + 1);
                    if (result != LeafResult.Ok)
                    {
                        return result;
                    }
                }

                return LeafResult.Ok;
            }
        }

        /// <summary>ローカル変数・*this のメンバ・指定した式から探す。</summary>
        public static List<MathCandidate> Read(DTE2 dte, IReadOnlyList<string> expressions, out bool truncated, out int calls)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var walker = new Walker(dte);

            // 指定した式（いちばん先に。上限で切られないように）。
            foreach (var text in expressions)
            {
                try
                {
                    var expression = dte.Debugger.GetExpression(text, UseAutoExpandRules: false, Timeout: 1000);
                    if (expression.IsValidValue)
                    {
                        walker.Consider(expression, text, "(" + text + ")", 0, forced: true);
                    }
                }
                catch (System.Runtime.InteropServices.COMException)
                {
                }
            }

            // ローカル変数。
            try
            {
                if (dte.Debugger.CurrentStackFrame?.Locals is { } locals)
                {
                    foreach (Expression local in locals)
                    {
                        string name;
                        try
                        {
                            name = local.Name;
                        }
                        catch (System.Runtime.InteropServices.COMException)
                        {
                            continue;
                        }

                        if (name != "this" && !name.StartsWith("[", StringComparison.Ordinal))
                        {
                            walker.Consider(local, name, name, 0, forced: false);
                        }
                    }
                }
            }
            catch (System.Runtime.InteropServices.COMException)
            {
            }

            // *this のメンバ。
            try
            {
                var self = dte.Debugger.GetExpression("*this", UseAutoExpandRules: false, Timeout: 1000);
                if (self.IsValidValue)
                {
                    foreach (Expression member in self.DataMembers)
                    {
                        string name, type;
                        try
                        {
                            name = member.Name;
                            type = member.Type;
                        }
                        catch (System.Runtime.InteropServices.COMException)
                        {
                            continue;
                        }

                        if (name.StartsWith("[", StringComparison.Ordinal) || name == type || type.EndsWith(" " + name, StringComparison.Ordinal))
                        {
                            continue;
                        }

                        walker.Consider(member, name, "this->" + name, 0, forced: false);
                    }
                }
            }
            catch (System.Runtime.InteropServices.COMException)
            {
            }

            truncated = walker.Truncated;
            calls = walker.Calls;
            return walker.Found;
        }

        private static bool LooksMath(string lowerType)
        {
            foreach (var word in MathWords)
            {
                if (lowerType.Contains(word))
                {
                    return true;
                }
            }

            // float[16]・float[4][4]・float[3] など。
            return lowerType.StartsWith("float[", StringComparison.Ordinal) || lowerType.StartsWith("double[", StringComparison.Ordinal);
        }

        private static bool IsPointer(string type) => type.EndsWith("*", StringComparison.Ordinal) || type.Contains("* const");

        private static bool IsNull(string value) => value.StartsWith("0x0000000000000000", StringComparison.Ordinal) || value.StartsWith("0x00000000 ", StringComparison.Ordinal) || value == "0x00000000" || value == "nullptr";
    }
}
