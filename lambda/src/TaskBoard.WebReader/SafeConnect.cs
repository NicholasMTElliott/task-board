using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace TaskBoard.WebReader;

/// <summary>Resolves a host name to every A and AAAA answer.</summary>
public delegate Task<IPAddress[]> HostResolver(string host, CancellationToken ct);

/// <summary>Opens a stream to an address the filter has already approved.</summary>
public delegate Task<Stream> ConnectFunc(IPAddress address, int port, CancellationToken ct);

/// <summary>
/// The only place the reader resolves and connects. Resolves once, refuses the host when any answer is blocked, and
/// connects to the checked IPv4 address itself, so a DNS answer that changes later has no effect.
/// </summary>
public sealed class SafeConnect(AddressFilter filter, HostResolver resolver, ConnectFunc connector)
{
    public static HostResolver SystemResolver { get; } = async (host, ct) => await Dns.GetHostAddressesAsync(host, ct);

    public static ConnectFunc SystemConnector { get; } = async (address, port, ct) =>
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    };

    /// <summary>The handler for one fetch: no proxy, no cookies, no redirects, no decompression, HTTP/1.1 only.</summary>
    public SocketsHttpHandler CreateHandler(TimeSpan connectTimeout) => new()
    {
        UseProxy = false,
        Proxy = null,
        UseCookies = false,
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.None,
        MaxResponseHeadersLength = 64, // KB
        ConnectTimeout = connectTimeout,
        ConnectCallback = ConnectAsync,
        EnableMultipleHttp2Connections = false,
        PooledConnectionLifetime = TimeSpan.FromSeconds(60),
    };

    public async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var host = context.DnsEndPoint.Host;
        var port = context.DnsEndPoint.Port;
        if (port is not (80 or 443)) throw new ReaderException("port not allowed");
        if (HostRules.RefuseHost(host) is { } hostProblem) throw new ReaderException(hostProblem);

        IPAddress[] answers;
        try { answers = await resolver(host, ct); }
        catch (SocketException) { throw new ReaderException("host does not resolve"); }

        var (targets, error) = filter.Check(answers);
        if (error is not null) throw new ReaderException(error);

        Exception? last = null;
        foreach (var address in targets)
        {
            try { return await connector(address, port, ct); }
            catch (Exception ex) when (ex is SocketException or IOException) { last = ex; }
        }
        throw new ReaderException("connection failed" + (last is null ? "" : " (" + last.GetType().Name + ")"));
    }

    /// <summary>The blocked subnets read from this machine's own interfaces (the Docker networks it sits on).</summary>
    public static IEnumerable<Cidr> OwnSubnets()
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            foreach (var u in nic.GetIPProperties().UnicastAddresses)
            {
                var ip = u.Address;
                if (ip.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)) continue;
                if (u.PrefixLength <= 0 || IPAddress.IsLoopback(ip)) continue;
                yield return new Cidr(Mask(ip, u.PrefixLength), u.PrefixLength);
            }
        }
    }

    internal static IPAddress Mask(IPAddress ip, int prefix)
    {
        var b = ip.GetAddressBytes();
        for (var i = 0; i < b.Length; i++)
        {
            var bits = Math.Clamp(prefix - i * 8, 0, 8);
            b[i] &= (byte)(0xFF << (8 - bits));
        }
        return new IPAddress(b);
    }
}

/// <summary>A refusal the reader reports as an error value, never as an exception to the gateway.</summary>
public sealed class ReaderException(string message) : Exception(message);
