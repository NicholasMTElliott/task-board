using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using TaskBoard.Board.Sections;

namespace TaskBoard.Worker.Processing;

/// <summary>
/// Pure helpers for the deterministic-skip cache. Composes a step's input hash from the owner's brief
/// (title, type, body), the people's comments, the hashes of the card sections the step reads, and the
/// workflow / prompt configuration. Version 2: the hash text starts with <c>v2</c>, so every v1 hash misses once.
///
/// <para>
/// Normalization (same for every text slot, see <see cref="SectionText.Canonicalize"/>): CRLF to LF, NFC,
/// trailing whitespace stripped per line, one trailing newline. UTF-8 bytes hashed with SHA-256, hex-lower.
/// </para>
/// </summary>
internal static class RerunHashBuilder
{
    /// <summary>
    /// The brief as hashed: title, type and body. Priority and estimate are not part of it: agents don't see
    /// them, and reprioritising must not re-run work.
    /// </summary>
    internal static string BuildBrief(string title, string? cardType, string? body) =>
        $"{title}\n{cardType ?? ""}\n{body ?? ""}";

    internal static string ComputeInputHash(InputHashInputs inputs)
    {
        var sb = new StringBuilder();
        sb.Append("v2\n");

        sb.Append("brief:\n");
        sb.Append(SectionText.Canonicalize(inputs.Brief));
        sb.Append("\n---\n");

        sb.Append("comments:\n");
        foreach (var c in inputs.Comments)
        {
            sb.Append(SectionText.Canonicalize(c));
            sb.Append("\n--\n");
        }
        sb.Append("\n---\n");

        // Sorted by key, so the order the caller lists them in never matters.
        sb.Append("sections:\n");
        foreach (var (key, hash) in inputs.Sections.OrderBy(s => s.Key, StringComparer.Ordinal))
        {
            sb.Append(key).Append('=').Append(hash is null ? "absent" : hash.Trim().ToLowerInvariant()).Append('\n');
        }
        sb.Append("\n---\n");

        sb.Append("step_config:\n");
        sb.Append(SectionText.Canonicalize(inputs.StepConfigJson));
        sb.Append("\n---\n");

        sb.Append("system_prompt:\n");
        sb.Append(SectionText.Canonicalize(inputs.SystemPrompt));
        sb.Append("\n---\n");

        sb.Append("task_prompt:\n");
        sb.Append(SectionText.Canonicalize(inputs.TaskPrompt));
        sb.Append("\n---\n");

        return Sha256Hex(sb.ToString());
    }

    private static string Sha256Hex(string s)
    {
        var bytes = Encoding.UTF8.GetBytes(s);
        var hash = SHA256.HashData(bytes);
        var sb = new StringBuilder(hash.Length * 2);
        foreach (var b in hash)
            sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
        return sb.ToString();
    }
}

/// <summary>
/// Input bundle for <see cref="RerunHashBuilder.ComputeInputHash"/>. Text fields are canonicalized inside the builder.
/// <paramref name="Sections"/>: (key, content hash) of the sections the step reads; a null hash means the key is declared
/// but has no row yet, hashed as <c>absent</c> so a later write invalidates.
/// </summary>
public sealed record InputHashInputs(
    string Brief,
    IReadOnlyList<string> Comments,
    IReadOnlyList<(string Key, string? Hash)> Sections,
    string StepConfigJson,
    string SystemPrompt,
    string TaskPrompt);
