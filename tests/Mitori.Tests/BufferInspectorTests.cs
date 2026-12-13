using Mitori.Debugging;

namespace Mitori.Tests;

/// <summary>「バッファ」タブ: 読んだ頂点・インデックスに印を付ける。</summary>
public sealed class BufferInspectorTests
{
    /// <summary>position(xyzw)・texcoord(xy)・normal(xyz) の頂点。立方体の 8 頂点と、おかしい行を 2 つ。</summary>
    private static BufferData Cube()
    {
        var data = new BufferData();
        var names = new[]
        {
            ("position.x", "position"), ("position.y", "position"), ("position.z", "position"), ("position.w", "position"),
            ("texcoord.x", "texcoord"), ("texcoord.y", "texcoord"),
            ("normal.x", "normal"), ("normal.y", "normal"), ("normal.z", "normal"),
        };
        for (var i = 0; i < names.Length; i++)
        {
            data.Columns.Add(new BufferColumn(names[i].Item1, BufferValueKind.Float32, i * 4, names[i].Item2));
        }

        var corners = new[] { (-1, -1, -1), (1, -1, -1), (1, 1, -1), (-1, 1, -1), (-1, -1, 1), (1, -1, 1), (1, 1, 1), (-1, 1, 1) };
        var rows = corners.Select(c => new double[] { c.Item1, c.Item2, c.Item3, 1, 0.5, 0.5, 0, 0, 1 }).ToList();
        rows[2][8] = 2;                                                // 2: 法線の長さが 2
        rows[3][4] = 1.5;                                              // 3: UV が 1 を超える
        rows.Add(new double[9]);                                       // 8: 全部 0
        rows.Add(new double[] { double.NaN, 0, 0, 1, 0, 0, 0, 1, 0 }); // 9: NaN
        data.Values = rows.ToArray();
        return data;
    }

    [Fact]
    public void MarksBrokenRows()
    {
        var report = BufferInspector.Inspect(Cube(), null);

        Assert.Equal(3, report.Rows[9].Level); // NaN
        Assert.Equal(2, report.Rows[8].Level); // 全部 0
        Assert.Equal(2, report.Rows[2].Level); // 法線の長さ
        Assert.Equal(1, report.Rows[3].Level); // UV
        Assert.Equal(0, report.Rows[0].Level);
    }

    [Fact]
    public void FindsThePositionColumns()
    {
        var report = BufferInspector.Inspect(Cube(), null);

        Assert.Equal(new[] { 0, 1, 2 }, report.Position);
    }

    [Fact]
    public void UsesVerticesInOrderWithoutIndices()
    {
        var report = BufferInspector.Inspect(Cube(), null);

        // 10 頂点 → 3 つずつで 3 個の三角形
        Assert.Equal(9, report.Triangles.Length);
    }

    [Fact]
    public void ChecksIndices()
    {
        var indices = new uint[] { 0, 1, 2, 0, 2, 3, 1, 1, 2, 0, 1, 20, 4 };
        var report = BufferInspector.Inspect(Cube(), indices);

        Assert.Contains(2, report.BadTriangles);  // 1,1,2: 面積 0
        Assert.Contains(3, report.BadTriangles);  // 20: 範囲の外
        Assert.DoesNotContain(0, report.BadTriangles);
        Assert.Equal(3, report.IndexNotes.Count); // 範囲の外・3 の倍数でない・面積 0
    }
}
