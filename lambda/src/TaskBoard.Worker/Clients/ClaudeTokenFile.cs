using System.Text;
using System.Text.RegularExpressions;

namespace TaskBoard.Worker.Clients;

/// <summary>
/// How a run signs in to Claude: with the setup token (<see cref="IsToken"/>) or with a copy of the host login.
/// Resolved once per run by <see cref="ClaudeTokenFile.Resolve"/> and handed to the mount builder.
/// </summary>
public sealed record ClaudeAuth(string? Path, string? Token)
{
    public bool IsToken => Token is not null;
    public static ClaudeAuth HostLogin { get; } = new(null, null);

    // A record prints its members; never let the token reach a log through ToString.
    public override string ToString() => IsToken ? $"ClaudeAuth(token file {Path})" : "ClaudeAuth(host login)";
}

/// <summary>
/// Reads the Claude setup token from <c>%USERPROFILE%\.aiboard\claude.env</c> (or the path in
/// <see cref="DockerClaudeAgentOptions.TokenFile"/>) and keeps the token out of everything the
/// worker writes. See docs/DockerSandbox.md, "Sign in with a setup token".
/// </summary>
/// <remarks>
/// The format is strict. A file that does not match is refused, and the error names the path and
/// the broken rule, never any file content.
/// </remarks>
internal static partial class ClaudeTokenFile
{
    internal const string KeyName = "CLAUDE_CODE_OAUTH_TOKEN";
    internal const int MaxFileBytes = 4096;

    [GeneratedRegex("^[A-Za-z0-9._-]{20,512}$")]
    private static partial Regex ValuePattern();

    /// <summary>
    /// Test seam: when set, replaces the default token file path. A test assembly sets it once at
    /// load so no test ever touches the owner's real file.
    /// </summary>
    internal static string? DefaultPathOverride { get; set; }

    /// <summary>The default token file: <c>{UserProfile}/.aiboard/claude.env</c>.</summary>
    internal static string DefaultPath() =>
        DefaultPathOverride
        ?? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".aiboard", "claude.env");

    /// <summary>
    /// Decides the sign-in for one run and loads the token if there is one. <c>TokenFile = ""</c> is the explicit
    /// "host login". Otherwise the file at the configured (or default) path is used. Only genuine absence (no such
    /// file or directory) means host login; a directory at the path, an unreadable file or a broken file throws
    /// <see cref="ClaudeTokenUnavailableException"/>.
    /// </summary>
    internal static ClaudeAuth Resolve(DockerClaudeAgentOptions options)
    {
        if (options.TokenFile is { Length: 0 }) return ClaudeAuth.HostLogin;
        var path = options.TokenFile ?? DefaultPath();
        var token = LoadCore(path, out var absent);
        return absent ? ClaudeAuth.HostLogin : new ClaudeAuth(path, token);
    }

    /// <summary>Directory for per-run env files when none is configured: <c>%LOCALAPPDATA%\aiboard\run-secrets</c>.</summary>
    internal static string RunSecretsRoot() =>
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "aiboard", "run-secrets");

    /// <summary>
    /// Parses the file and registers the token with <see cref="SecretRedactor"/>.
    /// Throws <see cref="ClaudeTokenUnavailableException"/> (path + rule, no content) when it is unusable or missing.
    /// </summary>
    internal static string Load(string path)
    {
        var token = LoadCore(path, out var absent);
        if (absent || token is null) throw Refuse(path, "the file does not exist");
        return token;
    }

    private static string? LoadCore(string path, out bool absent)
    {
        absent = false;
        byte[] bytes;
        try
        {
            if (Directory.Exists(path)) throw Refuse(path, "the path is a directory, not a file");

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            // Read at most one byte past the limit: enough to know it is too big, never more.
            var buffer = new byte[MaxFileBytes + 1];
            var total = 0;
            while (total < buffer.Length)
            {
                var read = stream.Read(buffer, total, buffer.Length - total);
                if (read == 0) break;
                total += read;
            }
            if (total > MaxFileBytes) throw Refuse(path, $"the file is larger than {MaxFileBytes} bytes");
            bytes = buffer[..total];
        }
        catch (ClaudeTokenUnavailableException) { throw; }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            absent = true;
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException) // the last two: invalid path syntax
        {
            throw Refuse(path, "the file cannot be read (" + ex.GetType().Name + ")");
        }

        string text;
        try
        {
            text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            throw Refuse(path, "the file is not valid UTF-8");
        }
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
                throw Refuse(path, $"line {n} is a second setting; the file must hold exactly one {KeyName} line");

            var eq = line.IndexOf('=');
            if (eq < 0)
                throw Refuse(path, $"line {n} is not in the form {KeyName}=<value>");
            if (!string.Equals(line[..eq], KeyName, StringComparison.Ordinal))
                throw Refuse(path, $"line {n} has a key other than {KeyName}");

            var candidate = line[(eq + 1)..];
            if (!ValuePattern().IsMatch(candidate))
                throw Refuse(path, $"the value on line {n} must be 20 to 512 characters from A-Z a-z 0-9 . _ - (no quotes or spaces)");
            value = candidate;
        }

        if (value is null)
            throw Refuse(path, $"the file has no {KeyName}=<value> line");

        SecretRedactor.Register(value);
        return value;
    }

    /// <summary>Deletes crash leftovers: run-secrets subdirectories older than <paramref name="maxAge"/>. Best effort.</summary>
    internal static void SweepRunSecrets(TimeSpan maxAge, string? root = null)
    {
        var cutoff = DateTime.UtcNow - maxAge;
        try
        {
            root ??= RunSecretsRoot();
            if (!Directory.Exists(root)) return;
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                try
                {
                    if (Directory.GetCreationTimeUtc(dir) < cutoff)
                        Directory.Delete(dir, recursive: true);
                }
                catch
                {
                    // Best effort: a locked directory is retried by the next sweep.
                }
            }
        }
        catch
        {
            // Best effort.
        }
    }

    private static ClaudeTokenUnavailableException Refuse(string path, string rule) =>
        new($"Claude token file '{path}' cannot be used: {rule}. " +
            "See docs/DockerSandbox.md, \"Sign in with a setup token\".");
}
