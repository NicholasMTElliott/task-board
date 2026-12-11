using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Options;
using TaskBoard.RunTokens;

namespace TaskBoard.ModelGateway;

/// <summary>
/// <c>POST /v1/messages</c>: authenticate the run token, validate headers and body against <see cref="RequestPolicy"/>,
/// swap in the real Claude token and stream the answer back. Every gateway-made error is Anthropic-shaped with the
/// type <c>aiboard_gateway</c> and <c>x-should-retry: false</c> so the worker can recognise it.
/// </summary>
public sealed class MessagesHandler(
    IOptions<GatewayOptions> options, Credentials credentials, GatewayLog log, HttpClient upstream, TimeProvider clock)
{
    private static readonly string[] ForwardedRequestHeaders =
        ["anthropic-version", "anthropic-beta", "accept", "user-agent", "x-app", "x-claude-code-session-id"];

    private static readonly string[] ForwardedResponseHeaders = ["request-id", "retry-after", "x-should-retry"];

    private readonly GatewayOptions _options = options.Value;
    private readonly SemaphoreSlim _inFlight = new(options.Value.MaxConcurrent, options.Value.MaxConcurrent);

    public async Task HandleAsync(HttpContext context)
    {
        var started = Stopwatch.GetTimestamp();
        var request = context.Request;
        RunClaims? claims = null;
        string? model = null;
        long requestBytes = 0, responseBytes = 0;
        var status = 0;
        var verdict = "forwarded";
        string? reason = null;

        async Task Refuse(Refusal r)
        {
            status = r.Status;
            verdict = r.Verdict;
            reason = r.Message;
            await WriteGatewayErrorAsync(context.Response, r.Status, r.Message);
        }

        var entered = false;
        PooledBody? body = null;
        try
        {
            if (!credentials.Ready)
            {
                await Refuse(new Refusal(503, "unavailable", "the model gateway has no usable Claude token or signing key"));
                return;
            }

            var (authClaims, authReason) = Authenticate(request, credentials.Key!, clock.GetUtcNow());
            if (authClaims is null)
            {
                await Refuse(new Refusal(401, "refused-auth", "unauthorized: " + authReason));
                return;
            }
            claims = authClaims;

            if (!_inFlight.Wait(0))
            {
                await Refuse(new Refusal(429, "refused-limit", "too many requests in flight"));
                return;
            }
            entered = true;

            if (RequestPolicy.CheckHeaders(request) is { } headerRefusal) { await Refuse(headerRefusal); return; }

            if (request.ContentLength is { } declared && declared > _options.MaxBodyBytes)
            {
                await Refuse(new Refusal(413, "refused-body", "the body is larger than the limit"));
                return;
            }
            body = await PooledBody.ReadAsync(request.Body, _options.MaxBodyBytes, context.RequestAborted);
            if (body is null)
            {
                await Refuse(new Refusal(413, "refused-body", "the body is larger than the limit"));
                return;
            }
            requestBytes = body.Length;

            if (RequestPolicy.CheckBody(body.Memory, out model) is { } bodyRefusal) { await Refuse(bodyRefusal); return; }

            using var forward = new HttpRequestMessage(HttpMethod.Post, UpstreamUri(request.QueryString.Value));
            forward.Content = new ReadOnlyMemoryContent(body.Memory);
            forward.Content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/json");
            CopyRequestHeaders(request, forward);
            forward.Headers.TryAddWithoutValidation("Authorization", "Bearer " + credentials.ClaudeToken);
            AddOauthBeta(forward, request);

            HttpResponseMessage response;
            try
            {
                response = await upstream.SendAsync(forward, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                status = 499; verdict = "client-closed";
                return;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
            {
                await Refuse(new Refusal(502, "upstream-error", "the upstream request failed (" + ex.GetType().Name + ")"));
                return;
            }

            using (response)
            {
                status = (int)response.StatusCode;
                context.Response.StatusCode = status;
                if (response.Content.Headers.ContentType is { } ct) context.Response.ContentType = ct.ToString();
                foreach (var name in ForwardedResponseHeaders)
                    if (response.Headers.TryGetValues(name, out var v)) context.Response.Headers[name] = v.ToArray();
                foreach (var h in response.Headers)
                    if (h.Key.StartsWith("anthropic-ratelimit-", StringComparison.OrdinalIgnoreCase))
                        context.Response.Headers[h.Key] = h.Value.ToArray();
                // SSE must not be buffered or compressed by anything between us and the CLI.
                context.Response.Headers["Cache-Control"] = "no-cache, no-transform";
                await context.Response.StartAsync(context.RequestAborted);

                responseBytes = await CopyStreamAsync(response, context);
                if (status >= 400) { verdict = "forwarded"; reason = "upstream status " + status; }
            }
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            verdict = "client-closed";
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or TimeoutException)
        {
            // Mid-stream failure: the status line is long gone. Drop the connection so the CLI sees a broken stream.
            verdict = "upstream-error";
            reason = ex.GetType().Name;
            if (context.Response.HasStarted) context.Abort();
            else await WriteGatewayErrorAsync(context.Response, 502, "the upstream request failed");
        }
        finally
        {
            if (entered) _inFlight.Release();
            body?.Dispose();
            log.Write(new LogEntry(verdict, reason, status == 0 ? context.Response.StatusCode : status, request.Method,
                request.Path.Value ?? "", claims?.Run, claims?.Card, claims?.Project, model,
                requestBytes, responseBytes, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds));
        }
    }

    private async Task<long> CopyStreamAsync(HttpResponseMessage response, HttpContext context)
    {
        await using var source = await response.Content.ReadAsStreamAsync(context.RequestAborted);
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        long total = 0;
        try
        {
            while (true)
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                idle.CancelAfter(TimeSpan.FromSeconds(_options.IdleTimeoutSeconds));
                int read;
                try { read = await source.ReadAsync(buffer, idle.Token); }
                catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
                {
                    throw new TimeoutException("upstream idle");
                }
                if (read == 0) break;
                await context.Response.Body.WriteAsync(buffer.AsMemory(0, read), context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);
                total += read;
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
        return total;
    }

    private Uri UpstreamUri(string? query) =>
        new(_options.AnthropicUpstream.TrimEnd('/') + "/v1/messages" + (query ?? ""));

    private static void CopyRequestHeaders(HttpRequest request, HttpRequestMessage forward)
    {
        foreach (var name in ForwardedRequestHeaders)
        {
            // The beta header is rebuilt by AddOauthBeta from the values already checked.
            if (name == "anthropic-beta") continue;
            if (request.Headers.TryGetValue(name, out var values))
                forward.Headers.TryAddWithoutValidation(name, values.ToArray());
        }
        foreach (var header in request.Headers)
            if (header.Key.StartsWith("x-stainless-", StringComparison.OrdinalIgnoreCase))
                forward.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
    }

    /// <summary>Passes the checked beta values and always includes <c>oauth-2025-04-20</c> (the real token is an OAuth token).</summary>
    private static void AddOauthBeta(HttpRequestMessage forward, HttpRequest request)
    {
        var values = new List<string>();
        foreach (var header in request.Headers["anthropic-beta"])
            foreach (var raw in (header ?? "").Split(','))
                if (raw.Trim() is { Length: > 0 } v && !values.Contains(v)) values.Add(v);
        if (!values.Contains("oauth-2025-04-20")) values.Add("oauth-2025-04-20");
        forward.Headers.TryAddWithoutValidation("anthropic-beta", string.Join(",", values));
    }

    /// <summary>The run token from <c>Authorization: Bearer</c>; exactly one, no <c>x-api-key</c>, audience model, provider claude.</summary>
    internal static (RunClaims? Claims, string Reason) Authenticate(HttpRequest request, byte[] key, DateTimeOffset now)
    {
        if (request.Headers.ContainsKey("x-api-key")) return (null, "x-api-key-not-allowed");
        var auth = request.Headers.Authorization;
        if (auth.Count == 0) return (null, "missing");
        if (auth.Count > 1) return (null, "multiple");
        var value = auth[0] ?? "";
        const string scheme = "Bearer ";
        if (!value.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)) return (null, "scheme");
        var verdict = RunToken.Verify(key, value[scheme.Length..].Trim(), RunClaims.ModelAudience, now);
        if (!verdict.Ok) return (null, verdict.Reason);
        if (!string.Equals(verdict.Claims!.Provider, "claude", StringComparison.Ordinal)) return (null, "wrong-provider");
        return (verdict.Claims, "ok");
    }

    internal static async Task WriteGatewayErrorAsync(HttpResponse response, int status, string message)
    {
        if (response.HasStarted) return;
        response.StatusCode = status;
        response.ContentType = "application/json";
        response.Headers["x-should-retry"] = "false";
        await response.WriteAsync(JsonSerializer.Serialize(new
        {
            type = "error",
            error = new { type = "aiboard_gateway", message },
        }));
    }
}

/// <summary>The request body in one pooled buffer, capped. Dispose returns the buffer.</summary>
internal sealed class PooledBody : IDisposable
{
    private byte[] _buffer;
    private PooledBody(byte[] buffer, int length) { _buffer = buffer; Length = length; }

    public int Length { get; }
    public ReadOnlyMemory<byte> Memory => _buffer.AsMemory(0, Length);

    /// <summary>Null when the body is longer than <paramref name="max"/>.</summary>
    public static async Task<PooledBody?> ReadAsync(Stream stream, int max, CancellationToken ct)
    {
        // Read at most max + 1 bytes: the extra byte is how "too large" is told from "exactly the limit".
        var cap = (long)max + 1;
        byte[]? buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        var length = 0;
        try
        {
            while (true)
            {
                if (length == buffer.Length && buffer.Length < cap)
                {
                    var bigger = ArrayPool<byte>.Shared.Rent((int)Math.Min((long)buffer.Length * 2, cap));
                    Buffer.BlockCopy(buffer, 0, bigger, 0, length);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = bigger;
                }
                var room = (int)Math.Min(buffer.Length, cap) - length;
                if (room == 0) break;
                var read = await stream.ReadAsync(buffer.AsMemory(length, room), ct);
                if (read == 0) break;
                length += read;
            }
            if (length > max) return null;
            var result = new PooledBody(buffer, length);
            buffer = null;
            return result;
        }
        finally
        {
            if (buffer is not null) ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public void Dispose()
    {
        var b = _buffer;
        _buffer = null!;
        if (b is not null) ArrayPool<byte>.Shared.Return(b);
    }
}
