using System.Text;
using System.Text.RegularExpressions;
using TaskBoard.Board.Events;
using TaskBoard.Board.Sections;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Models;

namespace TaskBoard.Worker.Processing;

public sealed partial class TaskFileManager(ILogger<TaskFileManager> logger)
{
    private const string TasksRelativePath = ".aiboard/tasks";

    /// <summary>
    /// Writes one task file per card: the brief, then the card's sections (<paramref name="sectionsByCard"/>, keyed by card id;
    /// a card without an entry has none). Task files are read-only for agents: the worker never reads them back into the card.
    /// </summary>
    public async Task WriteAllTaskFilesAsync(
        string workspacePath,
        IReadOnlyList<BoardCard> cards,
        IReadOnlyDictionary<string, IReadOnlyList<CardSection>> sectionsByCard,
        WorkflowConfig workflowConfig,
        ReferenceAnnotationContext? referenceContext = null,
        IReadOnlyDictionary<string, string>? imageMapping = null,
        string? imageTargetCardId = null,
        CancellationToken cancellationToken = default)
    {
        var tasksDir = Path.Combine(workspacePath, TasksRelativePath);
        Directory.CreateDirectory(tasksDir);

        // R1: untrusted sections (workflow keys or row flag) are left out of every task file written here;
        // a step that names one in `reads` gets it later through WriteTaskFileAsync, inside the fence.
        var untrustedKeys = workflowConfig.UntrustedSectionKeys();

        foreach (var card in cards)
        {
            var listName = workflowConfig.ResolveState(card)?.Name ?? "Unknown";
            IReadOnlyList<CardSection> sections = sectionsByCard.TryGetValue(card.Id, out var s)
                ? s.Where(x => !x.Untrusted && !untrustedKeys.Contains(x.Key)).ToList()
                : [];

            var content = BuildTaskFileContent(card, listName, sections, referenceContext, imageMapping, imageTargetCardId);
            var filePath = GetTaskFilePath(workspacePath, card.Id, card.Title);

            await File.WriteAllTextAsync(filePath, content, Encoding.UTF8, cancellationToken);
        }

        logger.LogInformation("Wrote {Count} task files to {Path}", cards.Count, tasksDir);
    }

    /// <summary>
    /// Rewrites one card's task file with exactly <paramref name="sections"/> (the step's visible set), reapplying the
    /// reference and image annotations. Returns the text written, so the caller can tell whether an agent edited the file.
    /// </summary>
    public async Task<string> WriteTaskFileAsync(
        string workspacePath,
        BoardCard card,
        string listName,
        IReadOnlyList<CardSection> sections,
        ReferenceAnnotationContext? referenceContext = null,
        IReadOnlyDictionary<string, string>? imageMapping = null,
        string? imageTargetCardId = null,
        CancellationToken cancellationToken = default,
        IReadOnlySet<string>? untrustedKeys = null)
    {
        var content = BuildTaskFileContent(card, listName, sections, referenceContext, imageMapping, imageTargetCardId, untrustedKeys);
        var filePath = GetTaskFilePath(workspacePath, card.Id, card.Title);
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        await File.WriteAllTextAsync(filePath, content, Encoding.UTF8, cancellationToken);
        return content;
    }

    public async Task<string> ReadTaskFileAsync(
        string workspacePath, string cardId, string? title = null, CancellationToken cancellationToken = default)
    {
        var filePath = GetTaskFilePath(workspacePath, cardId, title);
        return await File.ReadAllTextAsync(filePath, Encoding.UTF8, cancellationToken);
    }

    public static string GetTaskFilePath(string workspacePath, string cardId, string? title = null)
    {
        var fileName = GetTaskFileName(cardId, title);
        return Path.Combine(workspacePath, TasksRelativePath, fileName);
    }

    public static string GetTaskFileName(string cardId, string? title = null)
    {
        var slug = SlugHelper.Sanitize(title);
        return string.IsNullOrEmpty(slug) ? $"{cardId}.md" : $"{cardId}-{slug}.md";
    }

    internal static string BuildTaskFileContent(
        BoardCard card, string listName, IReadOnlyList<CardSection> sections,
        ReferenceAnnotationContext? referenceContext = null,
        IReadOnlyDictionary<string, string>? imageMapping = null, string? imageTargetCardId = null,
        IReadOnlySet<string>? untrustedKeys = null)
    {
        var body = CardDocument.Render(card, sections, untrustedKeys);

        if (referenceContext is not null && card.Id == referenceContext.TargetCardId)
        {
            // Separate text refs (have OriginalText) from non-text refs
            var textRefs = referenceContext.References
                .Where(r => r.OriginalText is not null)
                .ToList();
            var nonTextRefs = referenceContext.References
                .Where(r => r.OriginalText is null)
                .ToList();

            body = AnnotateBodyWithReferences(body, textRefs, referenceContext.CardIdToFilePath);

            var crossRefSection = BuildCrossReferencesSection(nonTextRefs, referenceContext.CardIdToFilePath);
            if (crossRefSection is not null)
                body = body + "\n\n" + crossRefSection;
        }

        if (imageMapping is not null && imageMapping.Count > 0 && card.Id == imageTargetCardId)
        {
            body = AnnotateBodyWithImagePaths(body, imageMapping);
        }

        var sb = new StringBuilder();
        sb.AppendLine("---");
        sb.AppendLine($"id: {card.Id}");
        sb.AppendLine($"title: {EscapeYamlValue(card.Title)}");
        sb.AppendLine($"list: {listName}");
        sb.AppendLine($"list_id: {card.ColumnId}");
        if (!string.IsNullOrEmpty(card.CardType))
            sb.AppendLine($"type: {card.CardType}");
        sb.AppendLine("---");
        sb.AppendLine();
        sb.Append(body);
        return sb.ToString();
    }

    internal static string AnnotateBodyWithReferences(
        string body,
        IReadOnlyList<CardReference> textReferences,
        IReadOnlyDictionary<string, string> cardIdToFilePath)
    {
        if (string.IsNullOrEmpty(body) || textReferences.Count == 0)
            return body;

        // Collect all (index, length, annotation) tuples, then apply from end to start
        var replacements = new List<(int Index, int Length, string Replacement)>();

        foreach (var textRef in textReferences)
        {
            if (textRef.OriginalText is null)
                continue;
            if (!cardIdToFilePath.TryGetValue(textRef.ReferencedCardId, out var filePath))
                continue;

            var searchFrom = 0;
            while (true)
            {
                var idx = body.IndexOf(textRef.OriginalText, searchFrom, StringComparison.Ordinal);
                if (idx < 0)
                    break;

                // Avoid substring matching: e.g. "#5" should not match inside "#50"
                var afterIdx = idx + textRef.OriginalText.Length;
                if (afterIdx < body.Length && char.IsDigit(body[afterIdx]))
                {
                    searchFrom = afterIdx;
                    continue;
                }

                replacements.Add((idx, textRef.OriginalText.Length,
                    $"{textRef.OriginalText} ( see {filePath} )"));
                searchFrom = afterIdx;
            }
        }

        // Sort by index descending so replacements don't shift earlier indices
        replacements.Sort((a, b) => b.Index.CompareTo(a.Index));

        var sb = new StringBuilder(body);
        foreach (var (index, length, replacement) in replacements)
        {
            sb.Remove(index, length);
            sb.Insert(index, replacement);
        }

        return sb.ToString();
    }

    internal static string? BuildCrossReferencesSection(
        IReadOnlyList<CardReference> references,
        IReadOnlyDictionary<string, string> cardIdToFilePath)
    {
        var resolved = references
            .Where(r => cardIdToFilePath.ContainsKey(r.ReferencedCardId))
            .ToList();

        if (resolved.Count == 0)
            return null;

        var sb = new StringBuilder("## Cross-References\n\n");

        foreach (var r in resolved)
        {
            var filePath = cardIdToFilePath[r.ReferencedCardId];
            var label = FormatReferenceTypeLabel(r.ReferenceType);
            var cardLabel = r.Title is not null
                ? $"#{r.ReferencedCardId} {r.Title}"
                : $"#{r.ReferencedCardId}";
            sb.AppendLine($"- **{label}**: {cardLabel} ( see {filePath} )");
        }

        return sb.ToString();
    }

    /// <summary>
    /// Appends <c>( local image: path )</c> annotations after markdown and HTML image references
    /// whose URLs appear in <paramref name="urlToLocalPath"/>.
    /// </summary>
    internal static string AnnotateBodyWithImagePaths(
        string body, IReadOnlyDictionary<string, string> urlToLocalPath)
    {
        if (string.IsNullOrEmpty(body) || urlToLocalPath.Count == 0)
            return body;

        body = MarkdownImageAnnotationRegex().Replace(body, m =>
        {
            var url = m.Groups[1].Value.Trim();
            return urlToLocalPath.TryGetValue(url, out var localPath)
                ? $"{m.Value} ( local image: {localPath} )"
                : m.Value;
        });

        body = HtmlImgAnnotationRegex().Replace(body, m =>
        {
            var url = m.Groups[1].Value.Trim();
            return urlToLocalPath.TryGetValue(url, out var localPath)
                ? $"{m.Value} ( local image: {localPath} )"
                : m.Value;
        });

        return body;
    }

    private static string FormatReferenceTypeLabel(string referenceType)
    {
        // "sub_item" -> "Sub-item", "parent_item" -> "Parent-item", etc.
        return referenceType.Replace('_', '-') switch
        {
            var s when s.Length > 0 => char.ToUpperInvariant(s[0]) + s[1..],
            _ => referenceType
        };
    }

    /// <summary>
    /// Extracts the body content from a task file, stripping the YAML front matter.
    /// </summary>
    public static string ExtractBodyFromTaskFile(string taskFileContent)
    {
        if (!taskFileContent.StartsWith("---"))
            return taskFileContent;

        // Find the closing "---" of the front matter (skip the opening "---")
        var endOfFrontMatter = taskFileContent.IndexOf("---", 3, StringComparison.Ordinal);
        if (endOfFrontMatter < 0)
            return taskFileContent;

        var afterFrontMatter = taskFileContent[(endOfFrontMatter + 3)..];

        // Strip the leading newline(s) between front matter and body
        return afterFrontMatter.TrimStart('\r', '\n');
    }

    public static string GetCommentsFilePath(string workspacePath, string cardId, string? title = null)
    {
        var taskFilePath = GetTaskFilePath(workspacePath, cardId, title);
        return Path.ChangeExtension(taskFilePath, null) + "-comments.md";
    }

    /// <summary>
    /// Writes <c>.aiboard/tasks/{id}-comments.md</c>. "Reviewer Directives" are the board's human
    /// comments, kept verbatim (HTML comments included, so the reviewer's words reach the agent as
    /// written). "Agent History" is the run-log events minus candidate output, with HTML comments and
    /// the conversation-log block stripped.
    /// </summary>
    public async Task WriteCommentsFileAsync(
        string workspacePath,
        string cardId,
        string? title,
        IReadOnlyList<CardComment> comments,
        IReadOnlyList<CardEventRecord> events,
        CancellationToken cancellationToken)
    {
        var humanComments = new List<CardComment>();
        foreach (var comment in comments.OrderBy(c => c.CreatedAt))
        {
            var body = comment.Body.Trim();
            if (body.Length > 0)
                humanComments.Add(comment with { Body = body });
        }

        var agentComments = new List<CardComment>();
        foreach (var e in events.OrderBy(e => e.CreatedAt).ThenBy(e => e.Id))
        {
            // Candidate output never reaches a later agent; neither does anything an untrusted step's run wrote (R1).
            if (e.Kind == CardEventKind.Candidate || e.Untrusted)
                continue;

            var stripped = StripHtmlMarkers(e.Body);
            if (string.IsNullOrWhiteSpace(stripped))
                continue;

            var withoutLog = StripConversationLog(stripped);
            if (!string.IsNullOrWhiteSpace(withoutLog))
                agentComments.Add(new CardComment(e.Author, withoutLog, e.CreatedAt));
        }

        if (humanComments.Count == 0 && agentComments.Count == 0)
        {
            logger.LogDebug("No comments to write for card {CardId} after filtering", cardId);
            return;
        }

        var filePath = GetCommentsFilePath(workspacePath, cardId, title);
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        var sb = new StringBuilder();
        sb.AppendLine("---");
        sb.AppendLine("type: comments");
        sb.AppendLine($"card_id: {cardId}");
        sb.AppendLine("note: \"READ-ONLY. Do not modify this file.\"");
        sb.AppendLine("---");

        if (humanComments.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("# Reviewer Directives");
            sb.AppendLine();
            sb.AppendLine("_These comments are from the human project operator and are authoritative._");
            AppendComments(sb, humanComments);
        }

        if (agentComments.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("# Agent History");
            AppendComments(sb, agentComments);
        }

        await File.WriteAllTextAsync(filePath, sb.ToString(), Encoding.UTF8, cancellationToken);
        logger.LogInformation(
            "Wrote comments file for card {CardId}: {HumanCount} reviewer, {AgentCount} agent",
            cardId, humanComments.Count, agentComments.Count);
    }

    private static void AppendComments(StringBuilder sb, List<CardComment> comments)
    {
        foreach (var comment in comments)
        {
            sb.AppendLine();
            sb.AppendLine($"### {comment.Author} — {comment.CreatedAt:yyyy-MM-dd HH:mm} UTC");
            sb.AppendLine();
            sb.AppendLine(comment.Body);
            sb.AppendLine();
            sb.AppendLine("---");
        }
    }

    private static string StripHtmlMarkers(string body)
        => Regex.Replace(body, @"<!--.*?-->", "", RegexOptions.Singleline).Trim();

    private static string StripConversationLog(string body)
        => Regex.Replace(
            body,
            @"<details>\s*<summary>Agent conversation log</summary>[\s\S]*?</details>",
            "",
            RegexOptions.None).Trim();

    internal static string EscapeYamlValue(string value)
    {
        if (string.IsNullOrEmpty(value))
            return "\"\"";

        // Quote if value contains characters that could confuse YAML parsers
        if (value.Contains(':') || value.Contains('#') || value.Contains('"')
            || value.Contains('\'') || value.Contains('\n')
            || value.StartsWith(' ') || value.EndsWith(' '))
        {
            return "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        }

        return value;
    }

    [GeneratedRegex(@"!\[[^\]]*\]\((https?://[^\)]+)\)", RegexOptions.IgnoreCase)]
    private static partial Regex MarkdownImageAnnotationRegex();

    [GeneratedRegex(@"<img[^>]*?\bsrc=[""'](https?://[^""']+)[""'][^>]*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HtmlImgAnnotationRegex();
}
