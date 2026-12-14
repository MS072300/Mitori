using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using static Mitori.Localization.Text;

namespace Mitori.Debugging
{
    internal enum MathState
    {
        Ok,
        Note,
        Problem,
    }

    internal sealed class MathFinding
    {
        public MathFinding(MathState state, string text)
        {
            State = state;
            Text = text;
        }

        public MathState State { get; }
        public string Text { get; }
    }

    /// <summary>行列・ベクトル 1 つを読み解いた結果。</summary>
    internal sealed class MathReport
    {
        public MathReport(string name, string type, double[] values, string kind)
        {
            Name = name;
            Type = type;
            Values = values;
            Kind = kind;
        }

        public string Name { get; }
        public string Type { get; }

        /// <summary>メモリの順（m[0][0], m[0][1], …）の値。</summary>
        public double[] Values { get; }

        /// <summary>"4x4 行列"・"3 次元ベクトル" など。</summary>
        public string Kind { get; }

        /// <summary>一覧に出す 1 行の要約（移動・回転・拡大、長さ など）。</summary>
        public string Summary { get; set; } = "";

        /// <summary>行ベクトル形式（移動が 4 行目）なら 'R'、列ベクトル形式（移動が 4 列目）なら 'C'、決まらなければ ' '。</summary>
        public char Form { get; set; } = ' ';

        public List<MathFinding> Findings { get; } = new List<MathFinding>();

        public MathState State => Findings.Count == 0 ? MathState.Ok : Findings.Max(f => f.State);

        public void Add(MathState state, string text) => Findings.Add(new MathFinding(state, text));
    }

    /// <summary>
    /// デバッガで読んだ行列・ベクトルの値を読み解く（VS には触らない。計算だけ）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 4x4 行列は、移動がどこに入っているかで形を決める。
    /// 4 列目が (0, 0, 0, 1) で移動が 4 行目にあれば行ベクトル形式（DirectX・HLSL の mul(v, M) の流儀）、
    /// 4 行目が (0, 0, 0, 1) で移動が 4 列目にあれば列ベクトル形式（転置した形）。
    /// どちらでもなければ、透視投影か、射影を掛けた行列（WVP など）。
    /// </para>
    /// <para>
    /// 回転の角度は、X → Y → Z の順に回した（行ベクトル形式で Rx·Ry·Rz）として求める。
    /// 学校の MakeAffineMatrix（Rx·Ry·Rz）と同じ順。違う順で作っていれば角度の値は合わないが、拡大・移動・印は変わらない。
    /// </para>
    /// </remarks>
    internal static class MatrixInspector
    {
        private const double RadToDeg = 180.0 / Math.PI;

        public static MathReport Inspect(string name, string type, double[] values)
        {
            var report = values.Length switch
            {
                16 => new MathReport(name, type, values, L("4x4 行列")),
                9 => new MathReport(name, type, values, L("3x3 行列")),
                _ => new MathReport(name, type, values, F($"{values.Length} 次元ベクトル")),
            };

            var bad = Enumerable.Range(0, values.Length).Where(i => double.IsNaN(values[i]) || double.IsInfinity(values[i])).ToList();
            if (bad.Count > 0)
            {
                var where = string.Join(L("・"), bad.Take(6).Select(i => Position(i, values.Length)));
                report.Add(MathState.Problem,
                    F($"{(bad.Any(i => double.IsNaN(values[i])) ? L("NaN（数でない値）") : L("無限大"))}が {where} にあります。0 で割った・長さ 0 のベクトルを正規化した・初期化していない値を使った、などで入ります。これを掛けた先は全部 NaN になり、描かれなくなります。"));
                report.Summary = L("NaN・無限大を含む");
                return report;
            }

            if (values.Length is 16 or 9)
            {
                InspectMatrix(report, values.Length == 16 ? 4 : 3);
            }
            else
            {
                InspectVector(report);
            }

            return report;
        }

        /// <summary>同じときに読んだ行列どうしを比べる（1 つだけ形が違う＝転置の付け忘れ・付けすぎの疑い）。</summary>
        public static void CrossCheck(IReadOnlyList<MathReport> reports)
        {
            var formed = reports.Where(r => r.Form is 'R' or 'C' && !IsIntentionallyTransposed(r.Name)).ToList();
            var rows = formed.Count(r => r.Form == 'R');
            var columns = formed.Count(r => r.Form == 'C');
            if (rows == 0 || columns == 0 || rows == columns)
            {
                return;
            }

            var minority = rows < columns ? 'R' : 'C';
            foreach (var report in formed.Where(r => r.Form == minority))
            {
                report.Add(MathState.Note,
                    F($"この行列だけ{FormText(minority)}です（ほかの {Math.Max(rows, columns)} 個は{FormText(minority == 'R' ? 'C' : 'R')}）。Transpose の付け忘れ・付けすぎ、掛ける順番の逆、を疑ってください。"));
            }
        }

        // ---- 行列 ----

        private static void InspectMatrix(MathReport report, int size)
        {
            var m = report.Values;
            double At(int row, int column) => m[row * size + column];
            var scale = Math.Max(1.0, m.Max(Math.Abs));
            var eps = 1e-4 * scale;
            bool Near(double value, double target) => Math.Abs(value - target) <= eps;

            if (m.All(v => v == 0))
            {
                report.Add(MathState.Problem, L("全部 0 です（書き込んでいない・初期化していない）。これを掛けると全部 0 になり、何も描かれません。"));
                report.Summary = L("全部 0");
                return;
            }

            var identity = true;
            for (var r = 0; r < size; r++)
            {
                for (var c = 0; c < size; c++)
                {
                    identity &= Near(At(r, c), r == c ? 1 : 0);
                }
            }

            if (identity)
            {
                report.Summary = L("単位行列（何も変換しない）");
                return;
            }

            if (size == 3)
            {
                Decompose(report, new[] { Row(m, 3, 0), Row(m, 3, 1), Row(m, 3, 2) }, null);
                return;
            }

            var rowForm = Near(At(0, 3), 0) && Near(At(1, 3), 0) && Near(At(2, 3), 0) && Near(At(3, 3), 1);
            var columnForm = Near(At(3, 0), 0) && Near(At(3, 1), 0) && Near(At(3, 2), 0) && Near(At(3, 3), 1);
            if (rowForm || columnForm)
            {
                if (rowForm && !columnForm)
                {
                    report.Form = 'R';
                    Decompose(report, new[] { Row(m, 4, 0), Row(m, 4, 1), Row(m, 4, 2) }, new[] { At(3, 0), At(3, 1), At(3, 2) });
                }
                else if (columnForm && !rowForm)
                {
                    report.Form = 'C';
                    Decompose(report, new[] { Column(m, 4, 0), Column(m, 4, 1), Column(m, 4, 2) }, new[] { At(0, 3), At(1, 3), At(2, 3) });
                    report.Add(MathState.Ok, IsIntentionallyTransposed(report.Name)
                        ? L("移動が 4 列目に入っている形です（名前から、逆行列・転置した行列とみなし、形の違いは知らせません。移動・回転・拡大の値は参考です）。")
                        : L("移動が 4 列目に入っている列ベクトル形式です（行ベクトル形式を転置した形）。HLSL の mul(v, M) にそのまま渡すと、移動が効かず、ゆがんで描かれます。"));
                }
                else
                {
                    Decompose(report, new[] { Row(m, 4, 0), Row(m, 4, 1), Row(m, 4, 2) }, new[] { 0.0, 0.0, 0.0 });
                }

                return;
            }

            if (TryPerspective(report, m, transposed: false) || TryPerspective(report, Transpose(m), transposed: true))
            {
                return;
            }

            report.Summary = L("射影を含む行列（ワールド × ビュー × プロジェクション など）");
            var w = Near(At(3, 3), 0) ? L("w = 奥行き") : "";
            report.Add(MathState.Ok, F($"4 列目・4 行目のどちらも (0, 0, 0, 1) ではないので、透視投影を掛けた行列とみなし、移動・回転・拡大には分けません。{w}"));
        }

        /// <summary>行ベクトル形式の透視投影（DirectX の PerspectiveFovLH / RH）。</summary>
        private static bool TryPerspective(MathReport report, double[] m, bool transposed)
        {
            double At(int row, int column) => m[row * 4 + column];
            var eps = 1e-4 * Math.Max(1.0, m.Max(Math.Abs));
            bool Near(double value, double target) => Math.Abs(value - target) <= eps;

            var handedness = Near(At(2, 3), 1) ? 1 : Near(At(2, 3), -1) ? -1 : 0;
            if (handedness == 0 || !Near(At(0, 3), 0) || !Near(At(1, 3), 0) || !Near(At(3, 3), 0)
                || !Near(At(0, 1), 0) || !Near(At(0, 2), 0) || !Near(At(1, 0), 0) || !Near(At(1, 2), 0) || !Near(At(3, 0), 0) || !Near(At(3, 1), 0)
                || At(0, 0) == 0 || At(1, 1) == 0 || At(2, 2) == 0)
            {
                return false;
            }

            var fovY = 2 * Math.Atan(1 / At(1, 1)) * RadToDeg;
            var aspect = At(1, 1) / At(0, 0);

            // LH: m22 = f/(f-n), m32 = -n·f/(f-n)。RH: m22 = f/(n-f), m32 = n·f/(n-f)。
            var near = handedness > 0 ? -At(3, 2) / At(2, 2) : At(3, 2) / At(2, 2);
            var far = handedness > 0 ? At(2, 2) * near / (At(2, 2) - 1) : At(2, 2) * near / (At(2, 2) + 1);

            report.Form = transposed ? 'C' : 'R';
            report.Summary = F($"透視投影（{(handedness > 0 ? L("左手系") : L("右手系"))}）: 縦の視野角 {Number(fovY)}°・アスペクト比 {Number(aspect)}・near {Number(near)}・far {Number(far)}");
            if (transposed)
            {
                report.Add(MathState.Ok, L("転置した形（列ベクトル形式）の透視投影です。"));
            }

            if (near <= 0)
            {
                report.Add(MathState.Problem, F($"near が {Number(near)} です。0 以下だと奥行きが壊れ、何も描かれないか、全部が手前に描かれます。"));
            }
            else if (far <= near)
            {
                report.Add(MathState.Problem, F($"far（{Number(far)}）が near（{Number(near)}）以下です。near と far を逆に渡していませんか。"));
            }
            else if (far / near > 1e6)
            {
                report.Add(MathState.Note, F($"far / near が {far / near:0.#e+0} と大きいので、奥のほうで深度の精度が足りず、面がちらつきます（near を大きくすると直ります）。"));
            }

            if (fovY < 1 || fovY > 170)
            {
                report.Add(MathState.Note, F($"縦の視野角が {Number(fovY)}° です。度とラジアンを取り違えていませんか（0.45 ラジアン ≒ 26°）。"));
            }

            return true;
        }

        /// <summary>3 つの軸（行ベクトル形式の行）と移動から、拡大・回転・移動に分ける。</summary>
        private static void Decompose(MathReport report, double[][] axes, double[]? translation)
        {
            var scales = axes.Select(Length).ToArray();
            if (scales.Any(s => s < 1e-6))
            {
                report.Add(MathState.Problem, L("長さが 0 の軸があります（拡大が 0）。逆行列が作れず、法線の行列が NaN になります。"));
                report.Summary = F($"{((translation is null ? "" : F($"移動 {Vector(translation)}　")))}拡大 {Vector(scales)}");
                return;
            }

            var rotation = axes.Select((a, i) => a.Select(v => v / scales[i]).ToArray()).ToArray();
            if (Dot(rotation[0], Cross(rotation[1], rotation[2])) < 0)
            {
                scales[0] = -scales[0];
                rotation[0] = rotation[0].Select(v => -v).ToArray();
                report.Add(MathState.Note, L("鏡に映した形です（拡大の符号がマイナス）。面の表と裏が入れ替わるので、カリングで見えなくなる面が出ます。"));
            }

            var skew = Math.Max(Math.Abs(Dot(rotation[0], rotation[1])), Math.Max(Math.Abs(Dot(rotation[0], rotation[2])), Math.Abs(Dot(rotation[1], rotation[2]))));
            if (skew > 1e-3)
            {
                report.Add(MathState.Note,
                    F($"軸どうしが直角ではありません（90° から {90 - Math.Acos(Math.Min(1, skew)) * RadToDeg:0.#}° ずれている。せん断）。拡大・回転・移動を掛ける順番が違う（S·R·T ではない）、一様でない拡大をした親に回転した子を掛けた、などで起きます。下の回転は近似です。"));
            }

            var euler = EulerXyz(rotation);
            var parts = new List<string>();
            if (translation is not null)
            {
                parts.Add(F($"移動 {Vector(translation)}"));
            }

            parts.Add(F($"回転 {Vector(euler.Select(a => a * RadToDeg).ToArray())}°"));
            parts.Add(F($"拡大 {Vector(scales)}"));
            report.Summary = string.Join(Gap, parts);

            if (translation is not null && translation.Any(t => Math.Abs(t) > 1e5))
            {
                report.Add(MathState.Note, L("移動が 10 万を超えています。単位（cm と m など）の取り違えか、毎フレーム足し続けていないか確かめてください。"));
            }
        }

        /// <summary>R = Rx·Ry·Rz（行ベクトル形式）として、X・Y・Z の角度（ラジアン）。</summary>
        private static double[] EulerXyz(double[][] r)
        {
            // row0 = [cy·cz, cy·sz, -sy]、row1[2] = sx·cy、row2[2] = cx·cy。
            var sy = -r[0][2];
            if (Math.Abs(sy) > 0.99999)
            {
                // ジンバルロック（Y がほぼ ±90°）: Z を 0 として X を決める。
                var y = Math.Sign(sy) * Math.PI / 2;
                var x = Math.Atan2(-r[2][1], r[1][1]);
                return new[] { x, y, 0.0 };
            }

            return new[] { Math.Atan2(r[1][2], r[2][2]), Math.Asin(Math.Max(-1, Math.Min(1, sy))), Math.Atan2(r[0][1], r[0][0]) };
        }

        // ---- ベクトル ----

        private static void InspectVector(MathReport report)
        {
            var v = report.Values;
            var name = report.Name.ToLowerInvariant();
            var type = report.Type.ToLowerInvariant();
            var length = Length(v);
            report.Summary = F($"{Vector(v)}　長さ {Number(length)}");

            var last = LastName(name);
            var isQuaternion = v.Length == 4 && (type.Contains("quat") || last.Contains("quat") || last.Contains("orientation"));
            if (isQuaternion)
            {
                // (x, y, z, w) の順とする。
                var angle = 2 * Math.Acos(Math.Max(-1, Math.Min(1, v[3] / Math.Max(length, 1e-12)))) * RadToDeg;
                report.Summary = F($"{Vector(v)}　回転 {Number(angle)}°（軸 {Vector(new[] { v[0], v[1], v[2] })}）　長さ {Number(length)}");
                if (length < 1e-6)
                {
                    report.Add(MathState.Problem, L("長さ 0 のクォータニオンです。回転として使うと NaN になります（初期値は (0, 0, 0, 1)）。"));
                }
                else if (Math.Abs(length - 1) > 1e-3)
                {
                    report.Add(MathState.Note, L("クォータニオンの長さが 1 ではありません。回転に拡大が混ざります（掛け合わせたあとの Normalize 忘れ）。"));
                }

                return;
            }

            if (v.Length == 3 && IsDirection(last))
            {
                if (length < 1e-6)
                {
                    report.Add(MathState.Problem, L("向きのベクトルの長さが 0 です。正規化すると NaN になります。"));
                }
                else if (Math.Abs(length - 1) > 1e-3)
                {
                    report.Add(MathState.Note, F($"向きのベクトルの長さが {Number(length)} です（1 ではない）。ライティング・内積の計算がずれます（Normalize 忘れ）。"));
                }
            }

            if (v.Length == 3 && (last.Contains("rotat") || last.Contains("euler") || last == "rotate" || last == "rot"))
            {
                var degreesLike = v.Where(a => Math.Abs(a) >= 7 && Math.Abs(a - Math.Round(a)) < 1e-4).ToList();
                if (degreesLike.Count > 0)
                {
                    report.Add(MathState.Note,
                        F($"回転の値に {string.Join(L("・"), degreesLike.Select(Number))} があります。sin・cos はラジアンなので、度のまま入れていませんか（90° = 1.5708）。"));
                }

                report.Summary += F($"　（度にすると {Vector(v.Select(a => a * RadToDeg).ToArray())}°）");
            }

            if (v.Length == 4 && last.Contains("color") && v[3] == 0)
            {
                report.Add(MathState.Note, L("色の a（4 つ目）が 0 です。ブレンドすると透明になり、a = 0 を discard するシェーダーでは何も描かれません。"));
            }

            if (v.Length >= 2 && last.Contains("scale") && v.Any(s => s == 0))
            {
                report.Add(MathState.Problem, L("拡大に 0 があります。逆行列が作れず、法線の行列が NaN になります。"));
            }
        }

        private static bool IsDirection(string name) =>
            name.Contains("direction") || name.Contains("dir") || name.Contains("normal") || name.Contains("axis") || name.Contains("forward")
            || name == "up" || name.EndsWith("_up") || name.StartsWith("up_") || name.EndsWith("up_");

        private static bool IsIntentionallyTransposed(string name)
        {
            var lower = name.ToLowerInvariant();
            return lower.Contains("normal") || lower.Contains("inverse") || lower.Contains("invtrans") || lower.Contains("transpose") || lower.Contains("inv");
        }

        // ---- 表示 ----

        /// <summary>値を行列の形に並べた文字列（等幅で表示する）。</summary>
        public static string Grid(MathReport report)
        {
            var v = report.Values;
            var columns = v.Length == 16 ? 4 : v.Length == 9 ? 3 : v.Length;
            var text = new StringBuilder();
            for (var i = 0; i < v.Length; i++)
            {
                text.Append(Cell(v[i]).PadLeft(12));
                if ((i + 1) % columns == 0)
                {
                    text.AppendLine();
                }
            }

            return text.ToString();
        }

        private static string Cell(double value) =>
            double.IsNaN(value) ? "NaN" : double.IsPositiveInfinity(value) ? "+Inf" : double.IsNegativeInfinity(value) ? "-Inf"
            : Math.Abs(value) >= 1e6 || (value != 0 && Math.Abs(value) < 1e-4) ? value.ToString("0.###e+0", CultureInfo.InvariantCulture)
            : value.ToString("0.0000", CultureInfo.InvariantCulture);

        public static string FormText(char form) => form switch
        {
            'R' => L("行ベクトル形式（移動が 4 行目）"),
            'C' => L("列ベクトル形式（移動が 4 列目）"),
            _ => "",
        };

        private static string Position(int index, int count) => count switch
        {
            16 => $"[{index / 4}][{index % 4}]",
            9 => $"[{index / 3}][{index % 3}]",
            _ => "xyzw"[Math.Min(index, 3)].ToString(),
        };

        public static string Number(double value)
        {
            if (Math.Abs(value) < 5e-5)
            {
                return "0";
            }

            return Math.Abs(value) >= 1e5 ? value.ToString("0.###e+0", CultureInfo.InvariantCulture) : value.ToString("0.####", CultureInfo.InvariantCulture);
        }

        private static string Vector(double[] values) => "(" + string.Join(", ", values.Select(Number)) + ")";

        private static string LastName(string path)
        {
            var cut = Math.Max(path.LastIndexOf('.'), Math.Max(path.LastIndexOf('>'), path.LastIndexOf(')')));
            return cut >= 0 ? path.Substring(cut + 1) : path;
        }

        // ---- 計算 ----

        private static double[] Row(double[] m, int size, int row) => Enumerable.Range(0, 3).Select(c => m[row * size + c]).ToArray();

        private static double[] Column(double[] m, int size, int column) => Enumerable.Range(0, 3).Select(r => m[r * size + column]).ToArray();

        private static double[] Transpose(double[] m) => Enumerable.Range(0, 16).Select(i => m[(i % 4) * 4 + i / 4]).ToArray();

        private static double Length(double[] v) => Math.Sqrt(v.Sum(x => x * x));

        private static double Dot(double[] a, double[] b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];

        private static double[] Cross(double[] a, double[] b) =>
            new[] { a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0] };

        /// <summary>
        /// デバッガの値の文字列を数にする。"1.00000000"・"-1.#INF0000"・"-nan(ind)"・"inf"・"1.4e-45#DEN" など。数でなければ null。
        /// </summary>
        public static double? ParseValue(string text)
        {
            var value = text.Trim();
            var space = value.IndexOf(' ');
            if (space > 0)
            {
                value = value.Substring(0, space);
            }

            var lower = value.ToLowerInvariant();
            if (lower.Contains("nan") || lower.Contains("#ind") || lower.Contains("#qnan") || lower.Contains("#snan"))
            {
                return double.NaN;
            }

            if (lower.Contains("inf"))
            {
                return lower.StartsWith("-") ? double.NegativeInfinity : double.PositiveInfinity;
            }

            lower = lower.Replace("#den", "");
            if (lower.EndsWith("f") && !lower.StartsWith("0x"))
            {
                lower = lower.Substring(0, lower.Length - 1);
            }

            return double.TryParse(lower, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : (double?)null;
        }
    }
}
