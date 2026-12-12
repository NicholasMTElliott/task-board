using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Options;
using TaskBoard.WebReader;

namespace TaskBoard.WebReader.Tests;

public sealed record FakeRequest(string Host, string Path, IReadOnlyDictionary<string, string> Headers);

/// <summary>
/// A one-request-per-connection HTTP/1.1 server on loopback. The reader never reaches it by address: the test connector
/// ignores the address the reader chose and opens this socket, so no internet and no real DNS are involved.
/// </summary>
public sealed class FakeWeb : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly Func<FakeRequest, byte[]> _handler;
    private readonly CancellationTokenSource _stop = new();
    public List<FakeRequest> Requests { get; } = [];
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public FakeWeb(Func<FakeRequest, byte[]> handler)
    {
        _handler = handler;
        _listener.Start();
        _ = Task.Run(AcceptLoop);
    }

    private async Task AcceptLoop()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                _ = Task.Run(() => Serve(client));
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    private async Task Serve(TcpClient client)
    {
        using var _ = client;
        try
        {
            var stream = client.GetStream();
            var head = new StringBuilder();
            var one = new byte[1];
            while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                if (await stream.ReadAsync(one, _stop.Token) == 0) return;
                head.Append((char)one[0]);
            }
            var lines = head.ToString().Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            var path = lines[0].Split(' ')[1];
            var headers = lines.Skip(1).Select(l => l.Split(':', 2)).Where(p => p.Length == 2)
                .ToDictionary(p => p[0].Trim(), p => p[1].Trim(), StringComparer.OrdinalIgnoreCase);
            var request = new FakeRequest(headers.GetValueOrDefault("Host", ""), path, headers);
            lock (Requests) Requests.Add(request);
            var response = _handler(request);
            await stream.WriteAsync(response, _stop.Token);
            await stream.FlushAsync(_stop.Token);
            client.Client.Shutdown(SocketShutdown.Send);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
    }

    public static byte[] Response(int status, string contentType, byte[] body, params (string Name, string Value)[] extra)
    {
        var sb = new StringBuilder($"HTTP/1.1 {status} X\r\n");
        if (contentType.Length > 0) sb.Append($"Content-Type: {contentType}\r\n");
        sb.Append($"Content-Length: {body.Length}\r\nConnection: close\r\n");
        foreach (var (n, v) in extra) sb.Append($"{n}: {v}\r\n");
        sb.Append("\r\n");
        return [.. Encoding.ASCII.GetBytes(sb.ToString()), .. body];
    }

    public static byte[] Text(int status, string contentType, string body, params (string, string)[] extra) =>
        Response(status, contentType, Encoding.UTF8.GetBytes(body), extra);

    public static byte[] Redirect(string location) => Response(302, "", [], ("Location", location));

    public static byte[] Gzip(byte[] raw)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.SmallestSize, leaveOpen: true)) gz.Write(raw);
        return ms.ToArray();
    }
}

/// <summary>A reader wired to a <see cref="FakeWeb"/> with a scripted resolver. Records every address it connected to.</summary>
public sealed class TestReader : IDisposable
{
    public static readonly IPAddress Public = IPAddress.Parse("93.184.216.34");
    public FakeWeb Web { get; }
    public List<IPAddress> Connected { get; } = [];
    public List<string> Resolved { get; } = [];
    public Func<string, int, IPAddress[]> Answers { get; set; } = (_, _) => [Public];
    public PageFetcher Fetcher { get; }
    public SafeConnect Connect { get; }
    public ReaderOptions Options { get; }

    public TestReader(Func<FakeRequest, byte[]> handler, Action<ReaderOptions>? configure = null, IEnumerable<Cidr>? extraBlocked = null)
    {
        Web = new FakeWeb(handler);
        Options = new ReaderOptions();
        configure?.Invoke(Options);
        var calls = new Dictionary<string, int>();
        Connect = new SafeConnect(new AddressFilter(extraBlocked), (host, _) =>
        {
            lock (Resolved) Resolved.Add(host);
            int n;
            lock (calls) n = calls[host] = calls.GetValueOrDefault(host) + 1;
            return Task.FromResult(Answers(host, n));
        }, async (address, port, ct) =>
        {
            lock (Connected) Connected.Add(address);
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, Web.Port), ct);
            return new NetworkStream(socket, ownsSocket: true);
        });
        Fetcher = new PageFetcher(Microsoft.Extensions.Options.Options.Create(Options), Connect);
    }

    public Task<FetchResult> Fetch(string url, int maxChars = 20000, string run = "run1") =>
        Fetcher.FetchAsync(run, url, maxChars, CancellationToken.None);

    public void Dispose() => Web.Dispose();
}
