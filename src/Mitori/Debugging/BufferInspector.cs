using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using static Mitori.Localization.Text;

namespace Mitori.Debugging
{
    /// <summary>バッファの 1 行（要素 1 つ）の見立て。</summary>
    internal sealed class BufferRowReport
    {
        /// <summary>0: 問題なし・1: 参考・2: !・3: ×。</summary>
        public int Level { get; set; }
        public List<string> Notes { get; } = new List<string>();

        public void Add(int level, string note)
        {
            Level = Math.Max(Level, level);
            if (!Notes.Contains(note))
            {
                Notes.Add(note);
            }
        }
    }

    /// <summary>バッファ全体の見立て。</summary>
    internal sealed class BufferReport
    {
        public BufferRowReport[] Rows { get; set; } = Array.Empty<BufferRowReport>();

        /// <summary>位置（x, y, z）の列。無ければ null。</summary>
        public int[]? Position { get; set; }

        /// <summary>三角形（頂点の番号 3 つずつ）。インデックスが無ければ頂点の順に 3 つずつ。</summary>
        public int[] Triangles { get; set; } = Array.Empty<int>();

        /// <summary>おかしい三角形の番号（Triangles の 3 つ組の何番目か）。</summary>
        public HashSet<int> BadTriangles { get; } = new HashSet<int>();

        /// <summary>インデックスの見立て（"× 範囲の外 2" など）。</summary>
        public List<string> IndexNotes { get; } = new List<string>();

        public Dictionary<string, int> Counts { get; } = new Dictionary<string, int>(StringComparer.Ordinal);

        public void Count(string what) => Counts[what] = Counts.TryGetValue(what, out var n) ? n + 1 : 1;
    }

    /// <summary>
    /// 読んだバッファに印を付ける。NaN・無限大（×）、全部 0 の行（!）、長さが 1 でない法線（!・0 なら ×）、
    /// 0〜1 の外の UV・色（参考）、頂点の数を超えるインデックス（×）、面積 0 の三角形（!）。
    /// </summary>
    internal static class BufferInspector
    {
        private static readonly Regex PositionName = new Regex(@"^(pos|position|vertex|vert|p)$", RegexOptions.IgnoreCase);
        private static readonly Regex NormalName = new Regex(@"^(normal|nor|norm|n)$", RegexOptions.IgnoreCase);
        private static readonly Regex UvName = new Regex(@"^(uv|texcoord|tex|texcoords|uvs|st)\d*$", RegexOptions.IgnoreCase);
        private static readonly Regex ColorName = new Regex(@"^(color|colour|col|diffuse)$", RegexOptions.IgnoreCase);

        public static BufferReport Inspect(BufferData data, uint[]? indices)
        {
            var report = new BufferReport { Rows = data.Values.Select(_ => new BufferRowReport()).ToArray() };
            var groups = data.Columns.Select((c, i) => (c, i)).GroupBy(x => x.c.Group, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Where(x => x.c.IsFloat).Select(x => x.i).ToArray(), StringComparer.Ordinal);

            int[]? Pick(Regex name, int min)
            {
                foreach (var pair in groups)
                {
                    if (name.IsMatch(pair.Key) && pair.Value.Length >= min)
                    {
                        return pair.Value;
                    }
                }

                return null;
            }

            var position = Pick(PositionName, 3);
            if (position is null && data.Columns.Count >= 3 && data.Columns.Take(3).All(c => c.IsFloat))
            {
                // 名前が分からなくても、先頭の 3 つが小数なら位置とみなす（float* の頂点・XMFLOAT3 の配列など）。
                position = new[] { 0, 1, 2 };
            }

            report.Position = position?.Take(3).ToArray();
            var normal = Pick(NormalName, 3)?.Take(3).ToArray();
            var uv = Pick(UvName, 2)?.Take(2).ToArray();
            var color = Pick(ColorName, 3);

            for (var r = 0; r < data.Values.Length; r++)
            {
                var row = data.Values[r];
                var rowReport = report.Rows[r];
                if (row.Any(v => double.IsNaN(v)))
                {
                    rowReport.Add(3, "NaN");
                    report.Count("NaN");
                }
                else if (row.Any(double.IsInfinity))
                {
                    rowReport.Add(3, L("無限大"));
                    report.Count(L("無限大"));
                }

                if (row.Length > 1 && row.All(v => v == 0))
                {
                    rowReport.Add(2, L("全部 0"));
                    report.Count(L("全部 0"));
                    continue;
                }

                if (normal is not null)
                {
                    var length = Math.Sqrt(normal.Sum(i => row[i] * row[i]));
                    if (length < 1e-6)
                    {
                        rowReport.Add(3, L("法線が 0"));
                        report.Count(L("法線が 0"));
                    }
                    else if (Math.Abs(length - 1) > 0.02)
                    {
                        rowReport.Add(2, F($"法線の長さ {length:0.###}"));
                        report.Count(L("法線の長さが 1 でない"));
                    }
                }

                if (uv is not null && uv.Any(i => row[i] < -0.001 || row[i] > 1.001))
                {
                    rowReport.Add(1, L("UV が 0〜1 の外"));
                    report.Count(L("UV が 0〜1 の外"));
                }

                if (color is not null && color.Any(i => row[i] < -0.001 || row[i] > 1.001))
                {
                    rowReport.Add(1, L("色が 0〜1 の外"));
                    report.Count(L("色が 0〜1 の外"));
                }
            }

            // 三角形: インデックスがあればそれで、無ければ頂点の順に 3 つずつ。
            var vertexCount = data.Values.Length;
            var triangles = new List<int>();
            if (indices is not null)
            {
                var outside = 0;
                for (var i = 0; i + 2 < indices.Length; i += 3)
                {
                    for (var k = 0; k < 3; k++)
                    {
                        triangles.Add(indices[i + k] < vertexCount ? (int)indices[i + k] : -1);
                        if (indices[i + k] >= vertexCount)
                        {
                            outside++;
                        }
                    }
                }

                if (outside > 0)
                {
                    report.IndexNotes.Add(F($"× 頂点の数（{vertexCount}）を超える番号 {outside} 個（読んだ頂点の数が足りないか、インデックスが壊れている）"));
                }

                if (indices.Length % 3 != 0)
                {
                    report.IndexNotes.Add(F($"! インデックスの数 {indices.Length} が 3 の倍数でない（三角形のリストなら端数は描かれない）"));
                }
            }
            else
            {
                for (var i = 0; i < vertexCount / 3 * 3; i++)
                {
                    triangles.Add(i);
                }
            }

            report.Triangles = triangles.ToArray();
            var degenerate = 0;
            for (var t = 0; t + 2 < report.Triangles.Length; t += 3)
            {
                var a = report.Triangles[t];
                var b = report.Triangles[t + 1];
                var c = report.Triangles[t + 2];
                if (a < 0 || b < 0 || c < 0)
                {
                    report.BadTriangles.Add(t / 3);
                    continue;
                }

                var zero = a == b || b == c || a == c;
                if (!zero && report.Position is { } p)
                {
                    zero = Area(data.Values[a], data.Values[b], data.Values[c], p) < 1e-12;
                }

                if (zero)
                {
                    degenerate++;
                    report.BadTriangles.Add(t / 3);
                    foreach (var v in new[] { a, b, c })
                    {
                        report.Rows[v].Add(1, L("面積 0 の三角形の頂点"));
                    }
                }
            }

            if (degenerate > 0)
            {
                report.IndexNotes.Add(F($"! 面積が 0 の三角形 {degenerate} 個（同じ頂点を 2 回使っている・3 点が一直線。描いても見えない）"));
            }

            return report;
        }

        private static double Area(double[] a, double[] b, double[] c, int[] p)
        {
            var ux = b[p[0]] - a[p[0]];
            var uy = b[p[1]] - a[p[1]];
            var uz = b[p[2]] - a[p[2]];
            var vx = c[p[0]] - a[p[0]];
            var vy = c[p[1]] - a[p[1]];
            var vz = c[p[2]] - a[p[2]];
            var x = uy * vz - uz * vy;
            var y = uz * vx - ux * vz;
            var z = ux * vy - uy * vx;
            return x * x + y * y + z * z;
        }
    }
}
