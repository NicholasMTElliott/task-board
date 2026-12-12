using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Npgsql;
using TaskBoard.Api.Auth;

namespace TaskBoard.Api.Live;

/// <summary>
/// <c>GET /api/projects/{project}/live</c>: a Server-Sent Events stream of "something changed" hints. Frames carry
/// card ids only, never content; the client refetches through the normal API. Events:
/// <c>hello</c> (first frame; the client reconciles fully), <c>change</c> {list:[ids], detail:[ids]}, <c>reset</c>
/// (too many changes or listener gap: reconcile fully), <c>down</c> (server listener lost: poll), <c>ping</c>
/// (heartbeat), <c>bye</c> {reason: auth|age|shutdown}. No replay: every connection starts with <c>hello</c>.
/// </summary>
public static class LiveApi
{
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(10);

    public static void Map(IEndpointRouteBuilder api) => api.MapGet("/projects/{project}/live", StreamAsync);

    private static async Task<IResult> StreamAsync(string project, HttpContext ctx, NpgsqlDataSource db, LiveHub hub,
        IOptions<LiveOptions> options, TimeProvider time, IHostApplicationLifetime lifetime)
    {
        var o = options.Value;
        if (!TaskBoard.Board.ProjectSlug.IsValid(project)) return Results.NotFound();
        await using (var cmd = db.CreateCommand("SELECT 1 FROM board_project WHERE project_id = $1"))
        {
            cmd.Parameters.AddWithValue(project);
            if (await cmd.ExecuteScalarAsync(ctx.RequestAborted) is null) return Results.NotFound();
        }
        if (!o.Enabled) return Results.NotFound();

        var now = time.GetUtcNow();
        DateTimeOffset? exp = long.TryParse(ctx.User.FindFirst(AccessAuthenticationHandler.ExpClaim)?.Value,
            NumberStyles.None, CultureInfo.InvariantCulture, out var secs) ? DateTimeOffset.FromUnixTimeSeconds(secs) : null;
        if (exp is { } e0 && e0 - now < TimeSpan.FromSeconds(o.MinStreamSeconds))
            return Results.NoContent(); // EventSource stops on 204; the client backs off

        var sub = hub.TryOpen(project);
        if (sub is null)
            return Results.Json(new { error = "Too many live connections." }, statusCode: StatusCodes.Status503ServiceUnavailable);

        try
        {
            await RunAsync(ctx, sub, hub, o, time, lifetime, now, exp);
        }
        finally
        {
            hub.Close(sub);
        }
        return Results.Empty;
    }

    private static async Task RunAsync(HttpContext ctx, LiveSubscriber sub, LiveHub hub, LiveOptions o, TimeProvider time,
        IHostApplicationLifetime lifetime, DateTimeOffset start, DateTimeOffset? exp)
    {
        var res = ctx.Response;
        res.ContentType = "text/event-stream";
        res.Headers.CacheControl = "no-cache, no-transform";
        res.Headers["X-Accel-Buffering"] = "no";
        ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>()?.DisableBuffering();

        // The stream ends at the earlier of the token's exp and the age limit.
        var age = TimeSpan.FromMinutes(o.MaxStreamMinutes) * (0.9 + Random.Shared.NextDouble() * 0.2);
        var endAt = start + age;
        var endReason = "age";
        if (exp is { } x && x <= endAt) { endAt = x; endReason = "auth"; }
        var remaining = endAt - start;
        if (remaining < TimeSpan.FromMilliseconds(1)) remaining = TimeSpan.FromMilliseconds(1);

        using var endCts = new CancellationTokenSource(remaining, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, lifetime.ApplicationStopping, endCts.Token);
        var ct = linked.Token;
        var heartbeat = TimeSpan.FromSeconds(Math.Max(1, o.HeartbeatSeconds));
        var coalesce = TimeSpan.FromMilliseconds(Math.Max(0, o.CoalesceMs));

        try
        {
            await res.StartAsync(ct);
            await WriteAsync(res, $"retry: {o.RetryMs}\n\n", ct);
            await WriteAsync(res, Frame("hello", JsonSerializer.Serialize(new { serverTime = time.GetUtcNow().ToString("O"), live = hub.Listening, heartbeat = (int)heartbeat.TotalSeconds })), ct);
            var nextPing = time.GetUtcNow() + heartbeat;

            while (true)
            {
                var signaled = sub.Signaled;
                var wait = nextPing - time.GetUtcNow();
                if (wait < TimeSpan.Zero) wait = TimeSpan.Zero;
                using (var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    var delay = Task.Delay(wait, time, delayCts.Token);
                    await Task.WhenAny(signaled, delay);
                    await delayCts.CancelAsync();
                }
                ct.ThrowIfCancellationRequested();

                if (signaled.IsCompleted)
                {
                    if (sub.OnlyIds && coalesce > TimeSpan.Zero) await Task.Delay(coalesce, time, ct);
                    var (down, reset, list, detail, workers, quota) = sub.Drain();
                    // Data first, health last: a reset queued before the listener died must not bring the client back to "live".
                    if (reset) await WriteAsync(res, Frame("reset", "{}"), ct);
                    if (down) await WriteAsync(res, Frame("down", "{}"), ct);
                    // A change that only touches the workers list or the quota state (no card ids) is still a frame.
                    if (list.Length + detail.Length > 0 || workers || quota)
                        await WriteAsync(res, Frame("change", JsonSerializer.Serialize(new
                        {
                            list = list.Select(i => i.ToString(CultureInfo.InvariantCulture)),
                            detail = detail.Select(i => i.ToString(CultureInfo.InvariantCulture)),
                            workers,
                            // P4-3: the quota state changed; clients refetch the card list (cards waiting for a provider).
                            quota,
                        })), ct);
                }
                else
                {
                    await WriteAsync(res, Frame("ping", "{}"), ct);
                }
                nextPing = time.GetUtcNow() + heartbeat;
            }
        }
        catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
        {
            return; // the client went away
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            var reason = lifetime.ApplicationStopping.IsCancellationRequested ? "shutdown" : endReason;
            try
            {
                using var byeCts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
                byeCts.CancelAfter(TimeSpan.FromSeconds(2));
                await WriteAsync(res, Frame("bye", JsonSerializer.Serialize(new { reason })), byeCts.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException) { }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            // A broken pipe or a response that can no longer be written: drop the stream.
        }
    }

    private static string Frame(string name, string data) => $"event: {name}\ndata: {data}\n\n";

    private static async Task WriteAsync(HttpResponse res, string text, CancellationToken ct)
    {
        // A client slower than the write timeout is dropped (the cancel surfaces as the stream's own token).
        using var wcts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wcts.CancelAfter(WriteTimeout);
        try
        {
            await res.Body.WriteAsync(Encoding.UTF8.GetBytes(text), wcts.Token);
            await res.Body.FlushAsync(wcts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IOException("Live stream write timed out.");
        }
    }
}
