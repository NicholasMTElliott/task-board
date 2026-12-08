using TaskBoard.Board.Events;
using TaskBoard.Board.Steps;

namespace TaskBoard.Api.Board;

/// <summary>
/// What the board knows about the merge of a finished card. <c>Status</c> is <c>recorded</c> or <c>unavailable</c>.
/// <c>Reason</c> (unavailable only): <c>no_receipt</c> (the merge ran but left none), <c>older_tip</c> (the receipt is for older work,
/// or the accepted steps can't be matched to one) or <c>not_merged</c> (no merge was ever run for this card, for example a story
/// that finished through Waiting for Tasks, or a card moved to Done by hand).
/// </summary>
public sealed record MergeReceiptDto(string Status, string? Reason, string? Branch, string? MergedSha, string? AcceptedSha, DateTimeOffset? RecordedAt);

/// <summary>
/// Reads the merge receipt the worker wrote (<c>MergeRunner.WriteReceiptAsync</c>: a <c>run</c> event with
/// <c>data.merge_receipt = "true"</c> and <c>merged_sha</c>). It never runs git: the worker verified the commit before it moved
/// the card to Done. For a card with steps the receipt must name the accepted tip (<c>expected_sha</c>), as the worker requires.
/// </summary>
public static class MergeReceiptView
{
    /// <summary>Null unless <paramref name="column"/> is a terminal column.</summary>
    public static MergeReceiptDto? Resolve(WorkflowColumns wf, string column, IReadOnlyList<CardEventRecord> events, MergeExpectation plan)
    {
        if (!wf.TerminalColumns.Contains(column)) return null;

        var receipts = events.Where(e => string.Equals(e.Kind, CardEventKind.Run, StringComparison.OrdinalIgnoreCase)
            && e.Data.TryGetValue("merge_receipt", out var r) && r == "true" && e.Data.ContainsKey("merged_sha")).ToList();

        // Mirrors MergeRunner.ReceiptExpectationAsync: no step rows = no expectation; step rows but no live, fully accepted,
        // valid chain = no receipt can be trusted.
        var stepCard = plan.HasStepRows;
        var expected = stepCard && plan.HasLiveSteps && plan.UnacceptedLabel is null && plan.Problem is null ? plan.ExpectedSha : null;

        CardEventRecord? receipt = null;
        if (!stepCard) receipt = receipts.LastOrDefault();
        else if (expected is not null)
            receipt = receipts.LastOrDefault(e => e.Data.TryGetValue("expected_sha", out var tip)
                && string.Equals(tip, expected, StringComparison.OrdinalIgnoreCase));

        if (receipt is not null)
            return new MergeReceiptDto("recorded", null, receipt.Data.GetValueOrDefault("branch"), receipt.Data["merged_sha"],
                receipt.Data.GetValueOrDefault("expected_sha"), receipt.CreatedAt);

        if (receipts.Count > 0) return Unavailable("older_tip");
        var mergeStates = wf.States.Where(s => s.GateType == "system_merge").ToList();
        var merged = events.Any(e => e.State is not null && mergeStates.Any(s =>
            string.Equals(e.State, s.Name, StringComparison.OrdinalIgnoreCase) || string.Equals(e.State, s.Key, StringComparison.OrdinalIgnoreCase)));
        return Unavailable(merged ? "no_receipt" : "not_merged");
    }

    private static MergeReceiptDto Unavailable(string reason) => new("unavailable", reason, null, null, null, null);
}
