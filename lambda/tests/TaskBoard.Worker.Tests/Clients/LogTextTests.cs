using TaskBoard.Board;

namespace TaskBoard.Worker.Tests.Clients;

public class LogTextTests
{
    [Theory]
    [InlineData("Ready\r\nfake: admin logged in", "Ready fake: admin logged in")]
    [InlineData("a\nb\rc", "a b c")]
    [InlineData("Plain title", "Plain title")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void Safe_ReplacesLineBreaksWithSpaces(string? input, string expected) =>
        Assert.Equal(expected, LogText.Safe(input));

    [Fact]
    public void Safe_ReplacesUnicodeLineBreaks()
    {
        var input = "a" + (char)0x2028 + "b" + (char)0x2029 + "c" + (char)0x85 + "d";
        Assert.Equal("a b c d", LogText.Safe(input));
    }
}
