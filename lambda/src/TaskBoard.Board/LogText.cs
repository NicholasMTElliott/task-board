namespace TaskBoard.Board;

/// <summary>
/// Makes outside text (card titles, column names, CLI ids) safe to put in a log entry:
/// line breaks become spaces so one value can't start a fake log line.
/// </summary>
public static class LogText
{
    private const char NextLine = (char)0x85;
    private const char LineSeparator = (char)0x2028;
    private const char ParagraphSeparator = (char)0x2029;

    // No early return: every path goes through Replace, which CodeQL's cs/log-forging treats as the sanitizer.
    public static string Safe(string? value) =>
        (value ?? "")
            .Replace("\r\n", " ")
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Replace(NextLine, ' ')
            .Replace(LineSeparator, ' ')
            .Replace(ParagraphSeparator, ' ');
}
