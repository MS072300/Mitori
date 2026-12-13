using Mitori.Debugging;

namespace Mitori.Tests;

/// <summary>「メモリリーク」タブ: 出力ウィンドウの CRT のリークの一覧を読む。</summary>
public sealed class CrtLeakParserTests
{
    private const string Dump = """
        'Game.exe' (Win32): Loaded 'C:\Windows\System32\kernel32.dll'.
        Detected memory leaks!
        Dumping objects ->
        C:\src\Enemy.cpp(42) : {1234} normal block at 0x000002A1B2C3D4E0, 24 bytes long.
         Data: <                > CD CD CD CD CD CD CD CD CD CD CD CD CD CD CD CD 
        {1240} normal block at 0x000002A1B2C3D5E0, 16 bytes long.
         Data: <player.png      > 70 6C 61 79 65 72 2E 70 6E 67 00 CD CD CD CD CD 
        {1301} normal block at 0x000002A1B2C3D6E0, 12 bytes long.
         Data: <   ?   @  @@> 00 00 80 3F 00 00 00 40 00 00 40 40 
        {88} client block at 0x000002A1B2C3D7E0, subtype 0, 8 bytes long.
         Data: <        > 00 00 00 00 00 00 00 00 
        Object dump complete.
        The program '[1234] Game.exe' has exited with code 0 (0x0).
        """;

    [Fact]
    public void ReadsEveryLeak()
    {
        var leaks = CrtLeakParser.Parse(Dump, out var found);

        Assert.True(found);
        Assert.Equal(new long[] { 1234, 1240, 1301, 88 }, leaks.Select(l => l.Number));
        Assert.Equal(new long[] { 24, 16, 12, 8 }, leaks.Select(l => l.Bytes));
        Assert.Equal(new[] { "normal", "normal", "normal", "client" }, leaks.Select(l => l.Kind));
    }

    [Fact]
    public void ReadsTheAllocatingLine()
    {
        var first = CrtLeakParser.Parse(Dump, out _)[0];

        Assert.Equal(@"C:\src\Enemy.cpp", first.File);
        Assert.Equal(42, first.Line);
    }

    [Fact]
    public void ReadsTheDataBytes()
    {
        var leaks = CrtLeakParser.Parse(Dump, out _);

        Assert.Equal(16, leaks[0].Data.Length);
        Assert.Equal(0x70, leaks[1].Data[0]);
        Assert.Equal(12, leaks[2].Data.Length);
    }

    [Theory]
    [InlineData(0, "CD")]   // 確保しただけ
    [InlineData(1, "player.png")]
    [InlineData(2, "1, 2, 3")] // 小数 1.0・2.0・3.0
    [InlineData(3, "0")]    // 全部 0
    public void GuessesWhatTheMemoryWas(int index, string expected)
    {
        var leak = CrtLeakParser.Parse(Dump, out _)[index];

        Assert.Contains(expected, CrtLeakParser.Guess(leak));
    }

    [Fact]
    public void UsesTheLastDumpWhenThereAreSeveral()
    {
        var twice = Dump + "\n" + """
            Detected memory leaks!
            Dumping objects ->
            {7} normal block at 0x0000000000000010, 4 bytes long.
             Data: <    > 01 02 03 04 
            Object dump complete.
            """;

        var leak = Assert.Single(CrtLeakParser.Parse(twice, out _));
        Assert.Equal(7, leak.Number);
    }

    [Fact]
    public void ReportsWhenThereIsNoDump()
    {
        var leaks = CrtLeakParser.Parse("The program '[1234] Game.exe' has exited with code 0 (0x0).", out var found);

        Assert.False(found);
        Assert.Empty(leaks);
    }
}
