using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace TaskBoard.RunTokens;

/// <summary>An owner file is missing or breaks its format. Names the path and the broken rule, never any content.</summary>
public sealed class OwnerFileException(string path, string rule, bool missing = false)
    : InvalidOperationException($"'{path}' cannot be used: {rule}.")
{
    public string FilePath { get; } = path;
    public string Rule { get; } = rule;
    public bool Missing { get; } = missing;
}

internal static class OwnerFileReader
{
    /// <summary>Reads at most <paramref name="max"/> bytes; a longer file is refused. Absence sets <c>missing</c>.</summary>
    internal static byte[] ReadBounded(string path, int max)
    {
        try
        {
            if (Directory.Exists(path)) throw new OwnerFileException(path, "the path is a directory, not a file");
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[max + 1];
            var total = 0;
            while (total < buffer.Length)
            {
                var read = stream.Read(buffer, total, buffer.Length - total);
                if (read == 0) break;
                total += read;
            }
            if (total > max) throw new OwnerFileException(path, $"the file is larger than {max} bytes");
            return buffer[..total];
        }
        catch (OwnerFileException) { throw; }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new OwnerFileException(path, "the file does not exist", missing: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new OwnerFileException(path, "the file cannot be read (" + ex.GetType().Name + ")");
        }
    }
}

/// <summary>
/// The Claude setup-token file (<c>claude.env</c>). One strict parser for the worker (startup check, redaction) and the
/// model gateway (the real credential). At most 4096 bytes, valid UTF-8 (a BOM is stripped), blank and <c>#</c> lines
/// skipped, exactly one <c>CLAUDE_CODE_OAUTH_TOKEN=&lt;value&gt;</c> line, value 20 to 512 characters of A-Z a-z 0-9 . _ -.
/// </summary>
public static partial class ClaudeEnvFile
{
    public const string KeyName = "CLAUDE_CODE_OAUTH_TOKEN";
    public const int MaxFileBytes = 4096;

    [GeneratedRegex(@"\A[A-Za-z0-9._-]{20,512}\z")]
    private static partial Regex ValuePattern();

    /// <summary>Returns the value. Throws <see cref="OwnerFileException"/> (path + rule) when unusable; <c>Missing</c> when absent.</summary>
    public static string Read(string path)
    {
        var bytes = OwnerFileReader.ReadBounded(path, MaxFileBytes);
        string text;
        try { text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes); }
        catch (DecoderFallbackException) { throw new OwnerFileException(path, "the file is not valid UTF-8"); }
        if (text.Length > 0 && text[0] == '﻿') text = text[1..];

        string? value = null;
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            // Strip exactly one CR (a CRLF line end). Any other CR stays and fails the value rule.
            var line = lines[i].EndsWith('\r') ? lines[i][..^1] : lines[i];
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#')) continue;

            var n = i + 1;
            if (value is not null)
                throw new OwnerFileException(path, $"line {n} is a second setting; the file must hold exactly one {KeyName} line");
            var eq = line.IndexOf('=');
            if (eq < 0)
                throw new OwnerFileException(path, $"line {n} is not in the form {KeyName}=<value>");
            if (!string.Equals(line[..eq], KeyName, StringComparison.Ordinal))
                throw new OwnerFileException(path, $"line {n} has a key other than {KeyName}");
            var candidate = line[(eq + 1)..];
            if (!ValuePattern().IsMatch(candidate))
                throw new OwnerFileException(path, $"the value on line {n} must be 20 to 512 characters from A-Z a-z 0-9 . _ - (no quotes or spaces)");
            value = candidate;
        }
        return value ?? throw new OwnerFileException(path, $"the file has no {KeyName}=<value> line");
    }
}

/// <summary>
/// The run-token signing key file: exactly 43 base64url characters (32 random bytes), no BOM, no line end.
/// </summary>
public static partial class RunTokenKeyFile
{
    public const int FileChars = 43;

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{43}\z")]
    private static partial Regex FilePattern();

    public static byte[] Read(string path)
    {
        var bytes = OwnerFileReader.ReadBounded(path, 64);
        string text;
        try { text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes); }
        catch (DecoderFallbackException) { throw new OwnerFileException(path, "the file is not valid UTF-8"); }
        if (!FilePattern().IsMatch(text))
            throw new OwnerFileException(path, $"the file must hold exactly {FileChars} characters from A-Z a-z 0-9 _ - and nothing else (no BOM, no line end)");
        try
        {
            var key = Base64Url.DecodeFromChars(text);
            if (key.Length != RunToken.KeyBytes) throw new FormatException();
            return key;
        }
        catch (FormatException) { throw new OwnerFileException(path, "the file is not a valid 32-byte base64url key"); }
    }

    /// <summary>A new random key in file form (43 characters).</summary>
    public static string Generate() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(RunToken.KeyBytes));
}
