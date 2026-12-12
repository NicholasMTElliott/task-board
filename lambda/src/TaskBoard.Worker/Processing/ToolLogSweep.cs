using System.Globalization;
using TaskBoard.Board.Events;
using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Processing;

/// <summary>
/// At agent and polling startup: collects the call logs the tool gateway still holds for containers whose worker died before it
/// could (P3-3, B5). Each is ingested by the run, card and project in its own lines, one <c>tool</c> event goes on that card, and
/// the gateway is told to forget it. Best effort and never fatal: a log of another project is left for that project's worker.
/// </summary>
public sealed class ToolLogSweep(
    ToolGatewayClient gateway, ToolCallIngest ingest, ICardEvents events, ProjectKey project, ILogger<ToolLogSweep> logger)
{
    /// <summary>A log written to within this long may belong to a run still going; it is left alone.</summary>
    public static readonly TimeSpan MinAge = TimeSpan.FromMinutes(10);

    /// <summary>Returns how many container logs were collected.</summary>
    public async Task<int> RunAsync(CancellationToken ct)
    {
        var collected = 0;
        foreach (var container in await gateway.ListUnackedAsync(MinAge, ct))
        {
            try
            {
                var export = await gateway.ExportAsync(container, ct);
                var first = export.Calls.FirstOrDefault();
                if (first is null)
                {
                    await gateway.AckAsync(container, ct); // nothing was called: nothing to keep
                    continue;
                }
                if (!string.Equals(first.Project, project.Id, StringComparison.Ordinal)) continue;

                var card = first.Card.ToString(CultureInfo.InvariantCulture);
                var run = new ToolRun(first.Run, project.Id, first.Card, [], 0, 0, []);
                run.AddExport(export);
                var result = await ingest.IngestAsync(run, card, ct); // acks the container
                var body = "Web tools: calls of a run whose worker stopped before it could collect them (collected at the next start).\n"
                           + (result.Summary ?? "No calls were recorded.")
                           + (result.Warning is null ? "" : "\nWarning: " + result.Warning);
                await events.AddAsync(new CardEvent(card, CardEventKind.Tool, body,
                    RunId: first.Run, Outcome: result.Leaked ? "leak" : "warning", Data: result.SeedData, Untrusted: true), ct);
                collected++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Could not collect the leftover call log of {Container}", container);
            }
        }
        if (collected > 0) logger.LogInformation("Collected {Count} leftover tool call log(s) from the tool gateway", collected);
        return collected;
    }
}
