using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using TaskBoard.Board.Events;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Models;

namespace TaskBoard.Worker.Processing;

/// <summary>
/// Processes update files written by agents to .aiboard/updates/.
/// Handles these file types:
///   new-{slug}.md      — creates a new ticket via ITaskBoardClient.CreateCardAsync
///   {cardId}-comment.md — writes a cross-card note to the target card as a cross_card_notification event
///   relationships.yaml — adds/removes native dependency links between existing cards
///
/// For structured generation steps (generationConfig on a WorkflowStep),
/// the orchestrator applies type/parent/column metadata from the step config.
/// For ad-hoc creation (no generationConfig), agents can optionally specify
/// metadata in the YAML front matter of the update file.
/// </summary>
public sealed class UpdateFileProcessor(
    ITaskBoardClient boardClient,
    WorkflowConfig workflowConfig,
    AgentIdentity agentIdentity,
    ILogger<UpdateFileProcessor> logger,
    ICardDependencyClient? dependencyClient = null,
    // Run-log events: created_ticket_dedupe (replace key per slug) and
    // cross_card_notification (replace key per source card + step). Null drops them.
    ICardEvents? cardEvents = null)
{
    private readonly ICardEvents _events = cardEvents ?? NullCardEvents.Instance;

    private readonly ICardDependencyClient _dependencyClient =
        dependencyClient ?? NullCardDependencyClient.Instance;

    internal const string UpdatesRelativePath = ".aiboard/updates";

    private static readonly Regex NewTicketPattern =
        new(@"^new-(.+)\.md$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CommentPattern =
        new(@"^(\d+)-comment\.md$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ReferencePattern =
        new(@"^(\d+)-reference\.md$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RelationshipsPattern =
        new(@"^relationships\.ya?ml$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Scans the updates directory in the workspace, processes all recognized .md files,
    /// and returns a summary of actions taken.
    /// </summary>
    public async Task<UpdateProcessingResult> ProcessUpdatesAsync(
        string workspacePath,
        string sourceCardId,
        string stepName,
        CancellationToken cancellationToken,
        GenerationConfig? generationConfig = null)
    {
        var updatesDir = Path.Combine(workspacePath, UpdatesRelativePath);
        if (!Directory.Exists(updatesDir))
            return UpdateProcessingResult.Empty;

        // Order is significant: same-batch dependency resolution and cycle
        // detection in TryAddDependencyAsync depend on whichever new-*.md file
        // is processed first "winning" the directional edge. Sort alphabetically
        // so the outcome is deterministic across filesystems (NTFS happens to
        // return name-ordered; ext4 with dir_index does not).
        var files = Directory.GetFiles(updatesDir)
            .Where(f => IsSupportedUpdateFileExtension(Path.GetExtension(f)))
            .ToArray();
        if (files.Length == 0)
            return UpdateProcessingResult.Empty;
        Array.Sort(files, StringComparer.OrdinalIgnoreCase);

        var newTicketFiles = new List<(string FilePath, string Slug)>();
        var relationshipFiles = new List<string>();
        var createdTickets = new List<CreatedTicketInfo>();
        var postedComments = new List<CrossCardCommentInfo>();
        var unrecognizedFiles = new List<UnrecognizedUpdateFile>();
        var appliedDependencyLinks = new List<DependencyLinkInfo>();
        var failedDependencyLinks = new List<DependencyLinkFailure>();
        string? referenceContent = null;

        foreach (var filePath in files)
        {
            try
            {
                var fileName = Path.GetFileName(filePath);

                var newTicketMatch = NewTicketPattern.Match(fileName);
                if (newTicketMatch.Success)
                {
                    newTicketFiles.Add((filePath, newTicketMatch.Groups[1].Value));
                    continue;
                }

                if (RelationshipsPattern.IsMatch(fileName))
                {
                    relationshipFiles.Add(filePath);
                    continue;
                }

                var commentMatch = CommentPattern.Match(fileName);
                if (commentMatch.Success)
                {
                    var result = await ProcessCommentFileAsync(
                        filePath, commentMatch.Groups[1].Value,
                        sourceCardId, stepName, cancellationToken);
                    if (result is not null)
                        postedComments.Add(result);
                    continue;
                }

                var referenceMatch = ReferencePattern.Match(fileName);
                if (referenceMatch.Success)
                {
                    var content = await File.ReadAllTextAsync(filePath, cancellationToken);
                    SecretTripwire.ThrowIfDecodedLeak(content, $".aiboard/updates/{fileName}");
                    File.Delete(filePath);
                    logger.LogInformation("Read reference content from {File} ({Length} chars)",
                        fileName, content.Length);
                    referenceContent = content;
                    continue;
                }

                // Unrecognized .md file. Most common case is a missing `new-`
                // prefix on what was supposed to be a new-ticket file.
                // Detect that case and call it out specifically.
                var likelyMissingNewPrefix = LooksLikeMissingNewPrefix(fileName);
                if (likelyMissingNewPrefix)
                {
                    logger.LogWarning(
                        "Update file '{FileName}' looks like a new-ticket file with the required `new-` prefix missing. " +
                        "The orchestrator only matches files named `new-{{slug}}.md` — rename to `new-{FileName}` to get this " +
                        "ticket created. Skipping.",
                        fileName, fileName);
                }
                else
                {
                    logger.LogWarning(
                        "Unrecognized update file (does not match new-{{slug}}.md, {{cardId}}-comment.md, {{cardId}}-reference.md, or relationships.yaml): {FileName}",
                        fileName);
                }
                unrecognizedFiles.Add(new UnrecognizedUpdateFile(fileName, likelyMissingNewPrefix));
            }
            catch (SecretLeakException) { throw; } // a leaked token in an update file stops the run
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to process update file {File}", Path.GetFileName(filePath));
            }
        }

        if (newTicketFiles.Count > 0)
        {
            var results = await ProcessNewTicketFilesAsync(
                newTicketFiles, sourceCardId, generationConfig, cancellationToken);
            createdTickets.AddRange(results.CreatedTickets);
            appliedDependencyLinks.AddRange(results.AppliedDependencyLinks);
            failedDependencyLinks.AddRange(results.FailedDependencyLinks);
        }

        if (relationshipFiles.Count > 0)
        {
            var slugToId = createdTickets.ToDictionary(
                c => c.Slug, c => c.NewCardId, StringComparer.OrdinalIgnoreCase);
            var results = await ProcessRelationshipFilesAsync(
                relationshipFiles, sourceCardId, slugToId, cancellationToken);
            appliedDependencyLinks.AddRange(results.AppliedDependencyLinks);
            failedDependencyLinks.AddRange(results.FailedDependencyLinks);
        }

        // End-of-loop summary: a single Warning that surfaces the count
        // visibly even when individual file warnings scroll off. Loud-failure
        // mode for the case where EVERY .md file was rejected — that almost
        // always means the agent got the filename convention wrong, and it's
        // a silent-success failure mode if we don't shout about it.
        if (unrecognizedFiles.Count > 0)
        {
            var likelyMissingPrefixCount = unrecognizedFiles.Count(u => u.LikelyMissingNewPrefix);
            if (createdTickets.Count == 0 && postedComments.Count == 0 && referenceContent is null)
            {
                logger.LogWarning(
                    "UpdateFileProcessor scanned {Total} .md file(s) in .aiboard/updates/ for card {CardId} step '{StepName}' " +
                    "and recognized ZERO of them ({MissingPrefixCount} look like new-ticket files missing the `new-` prefix). " +
                    "No tickets were created. The agent likely violated the filename convention — review prompt or model output.",
                    unrecognizedFiles.Count, sourceCardId, stepName, likelyMissingPrefixCount);
            }
            else
            {
                logger.LogWarning(
                    "UpdateFileProcessor for card {CardId} step '{StepName}': {Total} unrecognized .md file(s) skipped " +
                    "({MissingPrefixCount} look like new-ticket files missing the `new-` prefix). Filenames: {Names}",
                    sourceCardId, stepName, unrecognizedFiles.Count, likelyMissingPrefixCount,
                    string.Join(", ", unrecognizedFiles.Select(u => u.FileName)));
            }
        }

        return new UpdateProcessingResult(
            createdTickets, postedComments, referenceContent, unrecognizedFiles,
            appliedDependencyLinks, failedDependencyLinks);
    }

    private static bool IsSupportedUpdateFileExtension(string? extension)
        => extension is not null
           && (extension.Equals(".md", StringComparison.OrdinalIgnoreCase)
               || extension.Equals(".yaml", StringComparison.OrdinalIgnoreCase)
               || extension.Equals(".yml", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Heuristic: a filename "looks like" a new-ticket file with the missing `new-` prefix when
    ///   - it ends in .md
    ///   - it has at least one hyphen (slug shape)
    ///   - it does not match the comment-file (`{N}-comment.md`) or reference-file (`{N}-reference.md`) patterns
    ///   - it doesn't start with a digit (a leading digit is the comment/reference shape)
    /// Conservative: prefers false-negative (silent skip with generic warning) over false-positive
    /// (telling an operator to rename a file that wasn't a new-ticket file).
    /// </summary>
    internal static bool LooksLikeMissingNewPrefix(string fileName)
    {
        if (!fileName.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            return false;
        if (fileName.Length < 4) // ".md" + at least one char
            return false;
        if (CommentPattern.IsMatch(fileName) || ReferencePattern.IsMatch(fileName))
            return false;
        // Already has the prefix — if it does, the regex match would have caught it.
        if (fileName.StartsWith("new-", StringComparison.OrdinalIgnoreCase))
            return false;
        // Comment / reference patterns start with a digit. Don't claim those.
        if (char.IsDigit(fileName[0]))
            return false;
        // A hyphen anywhere suggests slug shape.
        return fileName.IndexOf('-') > 0;
    }

    private async Task<NewTicketProcessingResult> ProcessNewTicketFilesAsync(
        IReadOnlyList<(string FilePath, string Slug)> files,
        string sourceCardId,
        GenerationConfig? generationConfig,
        CancellationToken ct)
    {
        // Events are listed once per call; the slug dedupe reads created_ticket_dedupe entries.
        var sourceEvents = await _events.ListAsync(sourceCardId, ct);
        var pending = new List<PendingTicketCreation>();
        foreach (var (filePath, slug) in files)
        {
            var parsed = await PrepareNewTicketFileAsync(
                filePath, slug, sourceCardId, sourceEvents, generationConfig, ct);
            if (parsed is not null)
                pending.Add(parsed);
        }

        var created = new List<CreatedTicketWithDependencies>();
        foreach (var p in pending)
        {
            try
            {
                var newCardId = await boardClient.CreateCardAsync(p.Request, ct);
                logger.LogInformation(
                    "Created card #{NewCardId} '{Title}' from update file '{Slug}' (parent={Parent}, type={Type}, column={Column})",
                    newCardId, p.Parsed.Title, p.Slug,
                    p.Request.ParentCardId ?? "(none)", p.Request.CardType ?? "(none)",
                    p.Request.TargetColumn ?? "(none)");

                if (generationConfig is null)
                {
                    var commentBody = $"**{agentIdentity.DisplayName}** created #{newCardId}: {p.Parsed.Title}";
                    // created_ticket_dedupe: the slug is the dedupe identity (one entry per slug).
                    // The card already exists: a failed (or cancelled) event write must not lose that fact.
                    // Catch everything, including cancellation, and carry on treating the card as created.
                    try
                    {
                        await _events.AddAsync(new CardEvent(sourceCardId, CardEventKind.CreatedTicketDedupe, commentBody,
                            ReplaceKey: $"{CardEventKind.CreatedTicketDedupe}:{p.Slug}",
                            Data: new Dictionary<string, string> { ["slug"] = p.Slug }), ct);
                    }
                    catch (Exception evEx)
                    {
                        logger.LogWarning(evEx,
                            "Card #{NewCardId} was created for slug '{Slug}' but the created_ticket_dedupe event could not be written; treating it as created",
                            newCardId, p.Slug);
                    }
                }

                File.Delete(p.FilePath);

                // The estimate that was actually sent (validated, rounded, after any setFields override), so a
                // rejected value never reaches the parent's total.
                double? estimateValue = null;
                if (p.Request.FieldValues is { } sent
                    && TryGetMetadataValue(sent, CardFields.Estimate, out var sentEstimate)
                    && double.TryParse(sentEstimate, CultureInfo.InvariantCulture, out var ev))
                    estimateValue = ev;

                created.Add(new CreatedTicketWithDependencies(
                    new CreatedTicketInfo(newCardId, p.Parsed.Title, p.Slug, estimateValue),
                    p.Parsed.BlockedBy ?? [],
                    p.Parsed.Blocks ?? []));
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to create card from update file {File}", Path.GetFileName(p.FilePath));
            }
        }

        var dependencyResult = await ApplyDependencyLinksAsync(sourceCardId, created, ct);
        return new NewTicketProcessingResult(
            created.Select(c => c.Info).ToList(),
            dependencyResult.AppliedDependencyLinks,
            dependencyResult.FailedDependencyLinks);
    }

    private async Task<PendingTicketCreation?> PrepareNewTicketFileAsync(
        string filePath,
        string slug,
        string sourceCardId,
        IReadOnlyList<CardEventRecord> sourceEvents,
        GenerationConfig? generationConfig,
        CancellationToken ct)
    {
        // Dedup check: if a ticket with this slug was already created in a prior step, skip
        if (HasCreatedTicket(sourceEvents, slug))
        {
            logger.LogInformation("Skipping already-created ticket with slug '{Slug}' (created_ticket_dedupe event found)", slug);
            File.Delete(filePath);
            return null;
        }

        var content = await File.ReadAllTextAsync(filePath, ct);
        SecretTripwire.ThrowIfDecodedLeak(content, $".aiboard/updates/{Path.GetFileName(filePath)}");
        var parsed = ParseNewTicketFile(content);
        if (parsed is null)
        {
            logger.LogWarning("Could not parse new-ticket file '{File}' — skipping", filePath);
            return null;
        }

        // AllowedChildren enforcement: when generationConfig is set, verify the parent card's
        // type allows generating the target type. Skips creation with a warning if not allowed.
        if (generationConfig is not null && workflowConfig.CardTypes is not null)
        {
            if (!await IsTargetTypeAllowedAsync(sourceCardId, generationConfig.TargetType, ct))
            {
                File.Delete(filePath);
                return null;
            }
        }

        // Build CreateCardRequest: generationConfig values take precedence, front matter as fallback.
        // The card type is a lower-case key; a value that isn't one of the workflow's cardTypes is dropped
        // (the card is created untyped) with a warning.
        var cardType = await ResolveCardTypeAsync(generationConfig?.TargetType ?? parsed.Type, sourceCardId, "type", ct);
        var parentId = generationConfig?.LinkToParent == true
            ? sourceCardId
            : parsed.Parent;
        var targetColumn = generationConfig?.TargetColumn ?? parsed.TargetColumn;

        // Build field values: copy fields from parent + estimate from front matter
        Dictionary<string, string>? fieldValues = null;
        if (generationConfig?.CopyFields is { Count: > 0 })
        {
            try
            {
                var parentCard = await boardClient.GetCardAsync(sourceCardId, ct);
                if (parentCard.Metadata is not null)
                {
                    foreach (var field in generationConfig.CopyFields)
                    {
                        if (TryGetMetadataValue(parentCard.Metadata, field, out var value) && !string.IsNullOrEmpty(value))
                        {
                            fieldValues ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                            fieldValues[field] = value;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not fetch parent card #{ParentCardId} to copy fields — proceeding without", sourceCardId);
            }
        }

        if (parsed.Estimate is not null)
        {
            fieldValues ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            fieldValues[CardFields.Estimate] = parsed.Estimate;
        }

        // Literal field values from generationConfig.setFields (explicit values win over copyFields).
        if (generationConfig?.SetFields is { Count: > 0 })
        {
            fieldValues ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in generationConfig.SetFields)
                fieldValues[k] = v;
        }

        // Typed attributes (type, priority, estimate) are columns. Check every value before the client does,
        // so one bad value from an agent costs that attribute, not the whole ticket.
        fieldValues = await ValidateTypedFieldValuesAsync(fieldValues, sourceCardId, ct);

        var request = new CreateCardRequest(
            Title: parsed.Title,
            Body: parsed.Body,
            ParentCardId: parentId,
            CardType: cardType,
            TargetColumn: targetColumn,
            FieldValues: fieldValues);

        return new PendingTicketCreation(filePath, slug, parsed, request);
    }

    private async Task<CrossCardCommentInfo?> ProcessCommentFileAsync(
        string filePath, string targetCardId, string sourceCardId, string stepName,
        CancellationToken ct)
    {
        if (targetCardId == sourceCardId)
        {
            logger.LogWarning("Skipping cross-card comment targeting the source card #{CardId} — use the task file instead", targetCardId);
            File.Delete(filePath);
            return null;
        }

        var content = await File.ReadAllTextAsync(filePath, ct);
        SecretTripwire.ThrowIfDecodedLeak(content, $".aiboard/updates/{Path.GetFileName(filePath)}");
        if (string.IsNullOrWhiteSpace(content))
        {
            logger.LogWarning("Empty cross-card comment file for card #{CardId}", targetCardId);
            File.Delete(filePath);
            return null;
        }

        var commentBody = $"**Note from card #{sourceCardId} (step: {stepName}):**\n\n{content}";
        // Each retry of the source step replaces the earlier note and moves it to the bottom
        // of the target card's history.
        await _events.AddAsync(new CardEvent(targetCardId, CardEventKind.CrossCardNotification, commentBody,
            ReplaceKey: $"{CardEventKind.CrossCardNotification}:{sourceCardId}:{stepName}",
            Data: new Dictionary<string, string> { ["source_card"] = sourceCardId, ["source_step"] = stepName }), ct);

        logger.LogInformation("Posted cross-card comment on #{TargetCardId} from #{SourceCardId} step {Step}",
            targetCardId, sourceCardId, stepName);

        File.Delete(filePath);
        return new CrossCardCommentInfo(targetCardId, Path.GetFileName(filePath));
    }

    private async Task<DependencyLinkProcessingResult> ProcessRelationshipFilesAsync(
        IReadOnlyList<string> files,
        string sourceCardId,
        IReadOnlyDictionary<string, string> slugToId,
        CancellationToken ct)
    {
        var applied = new List<DependencyLinkInfo>();
        var failed = new List<DependencyLinkFailure>();
        var plannedEdges = new HashSet<(string Blocked, string Blocker)>();

        foreach (var filePath in files)
        {
            var fileName = Path.GetFileName(filePath);
            IReadOnlyList<RelationshipDirective> directives;
            try
            {
                var content = await File.ReadAllTextAsync(filePath, ct);
                SecretTripwire.ThrowIfDecodedLeak(content, $".aiboard/updates/{fileName}");
                directives = ParseRelationshipUpdateFile(content);
            }
            catch (SecretLeakException) { throw; }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not parse relationship update file '{File}'", fileName);
                failed.Add(new DependencyLinkFailure(
                    "parse", "", "", fileName, ex.Message));
                continue;
            }

            foreach (var directive in directives)
            {
                var blockedId = ResolveDependencyRef(directive.Blocked, sourceCardId, slugToId);
                var blockerId = ResolveDependencyRef(directive.Blocker, sourceCardId, slugToId);
                if (blockedId is null || blockerId is null)
                {
                    logger.LogWarning(
                        "Skipping relationship update from {File}: could not resolve blocked='{Blocked}' blocker='{Blocker}'",
                        fileName, directive.Blocked, directive.Blocker);
                    failed.Add(new DependencyLinkFailure(
                        directive.Operation, directive.Blocked, directive.Blocker, fileName,
                        "Could not resolve blocked or blocker reference."));
                    continue;
                }

                if (string.Equals(directive.Operation, "addBlockedBy", StringComparison.OrdinalIgnoreCase))
                {
                    var outcome = await TryAddDependencyAsync(blockedId, blockerId, plannedEdges, fileName, ct);
                    if (outcome.Applied is not null)
                        applied.Add(outcome.Applied);
                    if (outcome.Failure is not null)
                        failed.Add(outcome.Failure);
                }
                else if (string.Equals(directive.Operation, "removeBlockedBy", StringComparison.OrdinalIgnoreCase))
                {
                    var outcome = await TryRemoveDependencyAsync(blockedId, blockerId, fileName, ct);
                    if (outcome.Applied is not null)
                        applied.Add(outcome.Applied);
                    if (outcome.Failure is not null)
                        failed.Add(outcome.Failure);
                }
            }

            File.Delete(filePath);
        }

        return new DependencyLinkProcessingResult(applied, failed);
    }

    private async Task<DependencyLinkProcessingResult> ApplyDependencyLinksAsync(
        string sourceCardId,
        IReadOnlyList<CreatedTicketWithDependencies> created,
        CancellationToken ct)
    {
        if (created.Count == 0)
            return new DependencyLinkProcessingResult([], []);

        var slugToId = created.ToDictionary(c => c.Info.Slug, c => c.Info.NewCardId, StringComparer.OrdinalIgnoreCase);
        var plannedEdges = new HashSet<(string Blocked, string Blocker)>();
        var applied = new List<DependencyLinkInfo>();
        var failed = new List<DependencyLinkFailure>();

        foreach (var item in created)
        {
            foreach (var depRef in item.BlockedBy)
            {
                var blockerId = ResolveDependencyRef(depRef, sourceCardId, slugToId);
                if (blockerId is null)
                {
                    logger.LogWarning(
                        "Skipping dependency for created card #{CardId}: could not resolve blockedBy '{Ref}'",
                        item.Info.NewCardId, depRef);
                    continue;
                }

                var outcome = await TryAddDependencyAsync(
                    item.Info.NewCardId, blockerId, plannedEdges,
                    $"new-{item.Info.Slug}.md blockedBy", ct);
                if (outcome.Applied is not null)
                    applied.Add(outcome.Applied);
                if (outcome.Failure is not null)
                    failed.Add(outcome.Failure);
            }

            foreach (var depRef in item.Blocks)
            {
                var blockedId = ResolveDependencyRef(depRef, sourceCardId, slugToId);
                if (blockedId is null)
                {
                    logger.LogWarning(
                        "Skipping dependency for created card #{CardId}: could not resolve blocks '{Ref}'",
                        item.Info.NewCardId, depRef);
                    continue;
                }

                var outcome = await TryAddDependencyAsync(
                    blockedId, item.Info.NewCardId, plannedEdges,
                    $"new-{item.Info.Slug}.md blocks", ct);
                if (outcome.Applied is not null)
                    applied.Add(outcome.Applied);
                if (outcome.Failure is not null)
                    failed.Add(outcome.Failure);
            }
        }

        return new DependencyLinkProcessingResult(applied, failed);
    }

    private async Task<DependencyLinkApplyOutcome> TryAddDependencyAsync(
        string blockedCardId,
        string blockerCardId,
        HashSet<(string Blocked, string Blocker)> plannedEdges,
        string source,
        CancellationToken ct)
    {
        if (string.Equals(blockedCardId, blockerCardId, StringComparison.OrdinalIgnoreCase))
        {
            logger.LogWarning("Skipping self-dependency on card #{CardId}", blockedCardId);
            return DependencyLinkApplyOutcome.Empty;
        }

        var edge = (blockedCardId, blockerCardId);
        // Direct A↔B back-references only. Longer cycles (A→B→C→A) are not
        // detected here; the dependency store is the
        // source of truth for deeper cycles.
        if (plannedEdges.Contains((blockerCardId, blockedCardId)))
        {
            logger.LogWarning(
                "Skipping dependency #{Blocked} blocked by #{Blocker}: would create a direct cycle",
                blockedCardId, blockerCardId);
            return DependencyLinkApplyOutcome.Empty;
        }

        if (!plannedEdges.Add(edge))
            return DependencyLinkApplyOutcome.Empty;

        try
        {
            await _dependencyClient.AddBlockedByAsync(blockedCardId, blockerCardId, ct);
            return new DependencyLinkApplyOutcome(
                new DependencyLinkInfo("addBlockedBy", blockedCardId, blockerCardId, source), null);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to add dependency #{Blocked} blocked by #{Blocker}",
                blockedCardId, blockerCardId);
            return new DependencyLinkApplyOutcome(
                null,
                new DependencyLinkFailure("addBlockedBy", blockedCardId, blockerCardId, source, ex.Message));
        }
    }

    private async Task<DependencyLinkApplyOutcome> TryRemoveDependencyAsync(
        string blockedCardId,
        string blockerCardId,
        string source,
        CancellationToken ct)
    {
        if (string.Equals(blockedCardId, blockerCardId, StringComparison.OrdinalIgnoreCase))
        {
            logger.LogWarning("Skipping self-dependency removal on card #{CardId}", blockedCardId);
            return DependencyLinkApplyOutcome.Empty;
        }

        try
        {
            await _dependencyClient.RemoveBlockedByAsync(blockedCardId, blockerCardId, ct);
            return new DependencyLinkApplyOutcome(
                new DependencyLinkInfo("removeBlockedBy", blockedCardId, blockerCardId, source), null);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to remove dependency #{Blocked} blocked by #{Blocker}",
                blockedCardId, blockerCardId);
            return new DependencyLinkApplyOutcome(
                null,
                new DependencyLinkFailure("removeBlockedBy", blockedCardId, blockerCardId, source, ex.Message));
        }
    }

    private static string? ResolveDependencyRef(
        string raw,
        string sourceCardId,
        IReadOnlyDictionary<string, string> slugToId)
    {
        var value = raw.Trim().Trim('"', '\'');
        if (value.Length == 0)
            return null;

        if (string.Equals(value, "current", StringComparison.OrdinalIgnoreCase))
            return sourceCardId;

        if (value.StartsWith('#'))
            value = value[1..].Trim();

        if (value.All(char.IsAsciiDigit))
            return value;

        return slugToId.TryGetValue(value, out var cardId) ? cardId : null;
    }

    /// <summary>
    /// Returns false if the parent card's type explicitly restricts child types and the
    /// requested targetType is not in the allowedChildren list.
    /// Returns true in all other cases (no parent found, no type label, no restriction configured).
    /// </summary>
    private async Task<bool> IsTargetTypeAllowedAsync(string parentCardId, string targetType, CancellationToken ct)
    {
        BoardCard? parentCard;
        try
        {
            parentCard = await boardClient.GetCardAsync(parentCardId, ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not fetch parent card #{ParentCardId} to check allowedChildren — proceeding with creation", parentCardId);
            return true;
        }

        if (parentCard is null || workflowConfig.CardTypes is null)
            return true;

        // The parent's type is a column; an untyped parent (null) puts no restriction on its children.
        var parentTypeKey = parentCard.CardType;

        if (parentTypeKey is null)
            return true; // No type discriminator found — no restriction applies

        if (!workflowConfig.CardTypes.TryGetValue(parentTypeKey, out var parentTypeDef))
            return true;

        if (parentTypeDef.AllowedChildren is null)
            return true; // Null means no restriction defined for this type

        // AllowedChildren is defined (including empty list) — targetType must be explicitly listed
        if (parentTypeDef.AllowedChildren.Contains(targetType, StringComparer.OrdinalIgnoreCase))
            return true;

        logger.LogWarning(
            "Skipping ticket creation: parent card #{ParentCardId} has type '{ParentType}' " +
            "which does not allow child type '{TargetType}'. AllowedChildren: [{Allowed}]",
            parentCardId, parentTypeKey, targetType,
            string.Join(", ", parentTypeDef.AllowedChildren));
        await AddWarningEventAsync(parentCardId,
            $"No `{targetType}` ticket was created: this card's type is `{parentTypeKey}`, which does not allow `{targetType}` children " +
            $"(allowed: {(parentTypeDef.AllowedChildren.Count == 0 ? "none" : string.Join(", ", parentTypeDef.AllowedChildren))}).", ct);
        return false;
    }

    /// <summary>A <c>run</c> event with outcome <c>warning</c> on the source card, so the owner sees what was skipped. Best effort.</summary>
    private async Task AddWarningEventAsync(string cardId, string body, CancellationToken ct)
    {
        try
        {
            await _events.AddAsync(new CardEvent(cardId, CardEventKind.Run, body, Outcome: "warning"), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not record a warning event on card #{CardId}", cardId);
        }
    }

    /// <summary>
    /// The card type for a generated ticket: lower-cased key. A value that isn't valid, or isn't a key in the
    /// workflow's <c>cardTypes</c> (when it declares any), becomes the workflow's default type (its first
    /// <c>cardTypes</c> key) with a warning. An omitted type stays null (untyped); so does a bad one when the
    /// workflow declares no card types.
    /// </summary>
    private async Task<string?> ResolveCardTypeAsync(string? raw, string sourceCardId, string where, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var defaultType = workflowConfig.CardTypes is { Count: > 0 } declared ? declared.Keys.First() : null;
        var outcome = defaultType is null ? "created untyped" : $"created as `{defaultType}`";

        string key;
        try
        {
            key = CardFields.ParseType(raw);
        }
        catch (ArgumentException ex)
        {
            logger.LogWarning("Generated ticket {Where} replaced by the default type: {Message}", where, ex.Message);
            await AddWarningEventAsync(sourceCardId, $"A generated ticket was {outcome}: {ex.Message}", ct);
            return defaultType;
        }

        if (workflowConfig.CardTypes is { Count: > 0 } types && !types.ContainsKey(key))
        {
            logger.LogWarning("Generated ticket type '{Type}' is not a key in cardTypes; using the default '{Default}'", key, defaultType);
            await AddWarningEventAsync(sourceCardId,
                $"A generated ticket was {outcome}: type `{key}` is not one of this workflow's card types ({string.Join(", ", types.Keys)}).", ct);
            return defaultType;
        }

        return key;
    }

    /// <summary>
    /// Checks the typed keys (type, priority, estimate; any case) of a new ticket's field values. A valid value is
    /// normalised (<c>P1</c>, <c>2.5</c>, lower-case type); an invalid one is dropped with a warning.
    /// </summary>
    private async Task<Dictionary<string, string>?> ValidateTypedFieldValuesAsync(
        Dictionary<string, string>? fieldValues, string sourceCardId, CancellationToken ct)
    {
        if (fieldValues is null)
            return null;

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in fieldValues)
        {
            if (!CardFields.IsTyped(key))
            {
                result[key] = value;
                continue;
            }

            try
            {
                if (key.Equals(CardFields.Priority, StringComparison.OrdinalIgnoreCase))
                    result[CardFields.Priority] = CardFields.ParsePriority(value);
                else if (key.Equals(CardFields.Estimate, StringComparison.OrdinalIgnoreCase))
                    result[CardFields.Estimate] = CardFields.FormatEstimate(CardFields.ParseEstimate(value));
                else if (await ResolveCardTypeAsync(value, sourceCardId, "type field", ct) is { } type)
                    result[CardFields.Type] = type;
            }
            catch (ArgumentException ex)
            {
                logger.LogWarning("Generated ticket {Field} dropped: {Message}", key, ex.Message);
                await AddWarningEventAsync(sourceCardId, $"A generated ticket was created without its {key.ToLowerInvariant()}: {ex.Message}", ct);
            }
        }
        return result.Count == 0 ? null : result;
    }

    private static bool TryGetMetadataValue(
        IReadOnlyDictionary<string, string> metadata,
        string fieldName,
        out string value)
    {
        foreach (var (key, candidate) in metadata)
        {
            if (string.Equals(key, fieldName, StringComparison.OrdinalIgnoreCase))
            {
                value = candidate;
                return true;
            }
        }

        value = "";
        return false;
    }


    /// <summary>
    /// Parses a new-ticket update file with optional YAML front matter.
    /// Front matter fields: title (required), type, parent, targetColumn, estimate.
    /// Body is everything after the closing "---".
    /// </summary>
    internal static ParsedNewTicket? ParseNewTicketFile(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
            return null;

        var trimmed = content.TrimStart();

        string? title = null;
        string? type = null;
        string? parent = null;
        string? targetColumn = null;
        string? estimate = null;
        var blockedBy = new List<string>();
        var blocks = new List<string>();
        string body;

        if (trimmed.StartsWith("---", StringComparison.Ordinal))
        {
            // Find closing ---
            var endIdx = trimmed.IndexOf("\n---", 3, StringComparison.Ordinal);
            if (endIdx < 0)
            {
                // No closing front matter — treat whole file as body, extract title from H1
                body = trimmed;
                title = ExtractTitleFromBody(body);
                return string.IsNullOrWhiteSpace(title) ? null : new ParsedNewTicket(title, body);
            }

            var frontMatter = trimmed[3..endIdx];
            body = trimmed[(endIdx + 4)..].TrimStart('\n', '\r');

            string? listKey = null;
            foreach (var line in frontMatter.Split('\n'))
            {
                var l = line.Trim();
                if (l.StartsWith("title:", StringComparison.OrdinalIgnoreCase))
                {
                    title = l["title:".Length..].Trim().Trim('"', '\'');
                    listKey = null;
                }
                else if (l.StartsWith("type:", StringComparison.OrdinalIgnoreCase))
                {
                    type = l["type:".Length..].Trim().Trim('"', '\'');
                    listKey = null;
                }
                else if (l.StartsWith("parent:", StringComparison.OrdinalIgnoreCase))
                {
                    parent = l["parent:".Length..].Trim().Trim('"', '\'');
                    listKey = null;
                }
                else if (l.StartsWith("targetColumn:", StringComparison.OrdinalIgnoreCase))
                {
                    targetColumn = l["targetColumn:".Length..].Trim().Trim('"', '\'');
                    listKey = null;
                }
                else if (l.StartsWith("estimate:", StringComparison.OrdinalIgnoreCase))
                {
                    estimate = l["estimate:".Length..].Trim().Trim('"', '\'');
                    listKey = null;
                }
                else if (l.StartsWith("blockedBy:", StringComparison.OrdinalIgnoreCase))
                {
                    listKey = "blockedBy";
                    AddInlineListValues(l["blockedBy:".Length..], blockedBy);
                }
                else if (l.StartsWith("blocks:", StringComparison.OrdinalIgnoreCase))
                {
                    listKey = "blocks";
                    AddInlineListValues(l["blocks:".Length..], blocks);
                }
                else if (l.StartsWith("- ", StringComparison.Ordinal) && listKey is not null)
                {
                    var value = l[2..].Trim().Trim('"', '\'');
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        if (listKey == "blockedBy")
                            blockedBy.Add(value);
                        else
                            blocks.Add(value);
                    }
                }
                else if (l.Length > 0)
                {
                    listKey = null;
                }
            }
        }
        else
        {
            // No front matter — extract title from first H1
            body = trimmed;
            title = ExtractTitleFromBody(body);
        }

        return string.IsNullOrWhiteSpace(title)
            ? null
            : new ParsedNewTicket(title, body, type, parent, targetColumn, estimate, blockedBy, blocks);
    }

    internal static IReadOnlyList<RelationshipDirective> ParseRelationshipUpdateFile(string content)
    {
        var directives = new List<RelationshipDirective>();
        string? operation = null;
        string? blocked = null;
        string? blocker = null;
        var inItem = false;

        void FlushItem()
        {
            if (!inItem)
                return;

            if (string.IsNullOrWhiteSpace(operation)
                || string.IsNullOrWhiteSpace(blocked)
                || string.IsNullOrWhiteSpace(blocker))
            {
                throw new InvalidOperationException(
                    "Each relationship item must include blocked and blocker under addBlockedBy or removeBlockedBy.");
            }

            directives.Add(new RelationshipDirective(operation!, blocked!, blocker!));
            blocked = null;
            blocker = null;
            inItem = false;
        }

        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line == "---")
                continue;

            if (line.Equals("addBlockedBy:", StringComparison.OrdinalIgnoreCase)
                || line.Equals("removeBlockedBy:", StringComparison.OrdinalIgnoreCase))
            {
                FlushItem();
                operation = line[..^1];
                continue;
            }

            if (operation is null)
                throw new InvalidOperationException("Relationship update file must start with addBlockedBy or removeBlockedBy.");

            if (line.StartsWith("- ", StringComparison.Ordinal))
            {
                FlushItem();
                inItem = true;
                var remainder = line[2..].Trim();
                if (remainder.Length > 0)
                    AssignRelationshipField(remainder, ref blocked, ref blocker);
                continue;
            }

            if (!inItem)
                throw new InvalidOperationException("Relationship field appeared before a list item.");

            AssignRelationshipField(line, ref blocked, ref blocker);
        }

        FlushItem();
        return directives;
    }

    private static void AssignRelationshipField(string line, ref string? blocked, ref string? blocker)
    {
        if (line.StartsWith("blocked:", StringComparison.OrdinalIgnoreCase))
        {
            blocked = line["blocked:".Length..].Trim().Trim('"', '\'');
            return;
        }

        if (line.StartsWith("blocker:", StringComparison.OrdinalIgnoreCase))
        {
            blocker = line["blocker:".Length..].Trim().Trim('"', '\'');
            return;
        }

        throw new InvalidOperationException($"Unsupported relationship field: {line}");
    }

    private static void AddInlineListValues(string raw, List<string> target)
    {
        var value = raw.Trim();
        if (string.IsNullOrWhiteSpace(value))
            return;

        if (value.StartsWith('[') && value.EndsWith(']'))
        {
            foreach (var part in value[1..^1].Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var item = part.Trim().Trim('"', '\'');
                if (!string.IsNullOrWhiteSpace(item))
                    target.Add(item);
            }
            return;
        }

        target.Add(value.Trim('"', '\''));
    }

    private static string? ExtractTitleFromBody(string body)
    {
        foreach (var line in body.Split('\n'))
        {
            var l = line.Trim();
            if (l.StartsWith("# ", StringComparison.Ordinal))
                return l[2..].Trim();
        }
        return null;
    }

    /// <summary>
    /// Returns true if a <c>created_ticket_dedupe</c> event for the given slug exists on the card.
    /// Used to prevent duplicate ticket creation across steps.
    /// </summary>
    internal static bool HasCreatedTicket(IReadOnlyList<CardEventRecord> events, string slug) =>
        events.Any(e => e.Kind == CardEventKind.CreatedTicketDedupe
            && e.Data.TryGetValue("slug", out var s) && s == slug);

    /// <summary>Lists the card's events and checks <see cref="HasCreatedTicket"/>.</summary>
    internal async Task<bool> HasCreatedTicketAsync(string sourceCardId, string slug, CancellationToken ct) =>
        HasCreatedTicket(await _events.ListAsync(sourceCardId, ct), slug);
}

public sealed record UpdateProcessingResult(
    IReadOnlyList<CreatedTicketInfo> CreatedTickets,
    IReadOnlyList<CrossCardCommentInfo> PostedComments,
    string? ReferenceContent = null,
    IReadOnlyList<UnrecognizedUpdateFile>? UnrecognizedFiles = null,
    IReadOnlyList<DependencyLinkInfo>? AppliedDependencyLinks = null,
    IReadOnlyList<DependencyLinkFailure>? FailedDependencyLinks = null)
{
    public static readonly UpdateProcessingResult Empty = new([], []);
    public bool HasUpdates =>
        CreatedTickets.Count > 0
        || PostedComments.Count > 0
        || AppliedDependencyLinksList.Count > 0
        || FailedDependencyLinksList.Count > 0;
    public IReadOnlyList<UnrecognizedUpdateFile> UnrecognizedFilesList =>
        UnrecognizedFiles ?? Array.Empty<UnrecognizedUpdateFile>();
    public IReadOnlyList<DependencyLinkInfo> AppliedDependencyLinksList =>
        AppliedDependencyLinks ?? Array.Empty<DependencyLinkInfo>();
    public IReadOnlyList<DependencyLinkFailure> FailedDependencyLinksList =>
        FailedDependencyLinks ?? Array.Empty<DependencyLinkFailure>();

    /// <summary>
    /// Sum of all created ticket estimates (from front matter). Null if no estimates were provided.
    /// </summary>
    public double? TotalEstimate
    {
        get
        {
            double sum = 0;
            bool any = false;
            foreach (var t in CreatedTickets)
            {
                if (t.Estimate.HasValue)
                {
                    sum += t.Estimate.Value;
                    any = true;
                }
            }
            return any ? sum : null;
        }
    }
}

public sealed record CreatedTicketInfo(string NewCardId, string Title, string Slug, double? Estimate = null);
public sealed record CrossCardCommentInfo(string TargetCardId, string SourceFileName);
public sealed record DependencyLinkInfo(string Operation, string BlockedCardId, string BlockerCardId, string Source);
public sealed record DependencyLinkFailure(string Operation, string BlockedCardId, string BlockerCardId, string Source, string Error);

/// <summary>
/// A `.md` file in `.aiboard/updates/` that did not match any of the recognized
/// patterns (`new-{slug}.md`, `{N}-comment.md`, `{N}-reference.md`). Surfaced
/// in <see cref="UpdateProcessingResult"/> so callers (e.g. gate checks) can
/// see how the agent's output was rejected.
/// </summary>
/// <param name="FileName">Just the filename portion, no path.</param>
/// <param name="LikelyMissingNewPrefix">
/// True when the heuristic in <see cref="UpdateFileProcessor.LooksLikeMissingNewPrefix"/>
/// suggests this is a new-ticket file with the required prefix omitted (the
/// dominant agent-error mode).
/// </param>
public sealed record UnrecognizedUpdateFile(string FileName, bool LikelyMissingNewPrefix);

internal sealed record RelationshipDirective(string Operation, string Blocked, string Blocker);

/// <summary>
/// Represents a parsed new-ticket update file.
/// </summary>
internal sealed record ParsedNewTicket(
    string Title,
    string Body,
    string? Type = null,
    string? Parent = null,
    string? TargetColumn = null,
    string? Estimate = null,
    IReadOnlyList<string>? BlockedBy = null,
    IReadOnlyList<string>? Blocks = null);

internal sealed record PendingTicketCreation(
    string FilePath,
    string Slug,
    ParsedNewTicket Parsed,
    CreateCardRequest Request);

internal sealed record CreatedTicketWithDependencies(
    CreatedTicketInfo Info,
    IReadOnlyList<string> BlockedBy,
    IReadOnlyList<string> Blocks);

internal sealed record NewTicketProcessingResult(
    IReadOnlyList<CreatedTicketInfo> CreatedTickets,
    IReadOnlyList<DependencyLinkInfo> AppliedDependencyLinks,
    IReadOnlyList<DependencyLinkFailure> FailedDependencyLinks);

internal sealed record DependencyLinkProcessingResult(
    IReadOnlyList<DependencyLinkInfo> AppliedDependencyLinks,
    IReadOnlyList<DependencyLinkFailure> FailedDependencyLinks);

internal sealed record DependencyLinkApplyOutcome(
    DependencyLinkInfo? Applied,
    DependencyLinkFailure? Failure)
{
    public static readonly DependencyLinkApplyOutcome Empty = new(null, null);
}
