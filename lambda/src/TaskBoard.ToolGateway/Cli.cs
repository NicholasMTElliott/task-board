using System.Text;
using Microsoft.Extensions.Configuration;

namespace TaskBoard.ToolGateway;

/// <summary>
/// The worker's side door, run with <c>docker exec</c> against the gateway container:
/// <c>seed &lt;container&gt;</c> (seed URLs on stdin, prints the sha), <c>export &lt;container&gt;</c> (framed log and page
/// texts on stdout) and <c>export --ack &lt;container&gt;</c> (delete that container's files). Exit 0 ok, 2 bad use.
/// </summary>
public static class Cli
{
    public static readonly string[] Commands = ["seed", "export", "list"];

    public static bool IsCommand(string[] args) => args.Length > 0 && Commands.Contains(args[0]);

    public static int Run(string[] args, TextReader input, Stream output, TextWriter error, string? logDir = null)
    {
        logDir ??= new ConfigurationBuilder().AddEnvironmentVariables().Build()["ToolGateway:LogDir"] ?? new GatewayOptions().LogDir;
        var store = new ToolStore(logDir);
        var rest = args.Skip(1).ToList();
        try
        {
            switch (args[0])
            {
                case "seed":
                {
                    if (rest.Count != 1 || !ToolStore.ValidContainer(rest[0])) { error.WriteLine("usage: seed <container>"); return 2; }
                    var text = ReadBounded(input, 64 * 1024);
                    var all = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    // An optional "MODELTOKEN <token>" line carries the run's model token (stdin only) so the call scan knows it too.
                    var modelLine = all.FirstOrDefault(l => l.StartsWith(ToolStore.ModelTokenPrefix, StringComparison.Ordinal));
                    if (modelLine is not null) store.WriteModelToken(rest[0], modelLine[ToolStore.ModelTokenPrefix.Length..].Trim());
                    var lines = all.Where(l => !l.StartsWith(ToolStore.ModelTokenPrefix, StringComparison.Ordinal)
                                               && l.Length <= TaskBoard.RunTokens.UrlCanonical.MaxLength);
                    var sha = store.WriteSeeds(rest[0], lines);
                    output.Write(Encoding.ASCII.GetBytes(sha + "\n"));
                    output.Flush();
                    return 0;
                }
                case "export":
                {
                    var ack = rest.Remove("--ack");
                    if (rest.Count != 1 || !ToolStore.ValidContainer(rest[0])) { error.WriteLine("usage: export [--ack] <container>"); return 2; }
                    if (ack) store.Ack(rest[0]); else store.Export(rest[0], output);
                    return 0;
                }
                case "list":
                {
                    // list [minutes]: containers with an unacknowledged log not written for that long (default 10), one per line.
                    var minutes = rest.Count == 1 && int.TryParse(rest[0], out var m) && m >= 0 ? m : 10;
                    foreach (var name in store.ListUnacked(TimeSpan.FromMinutes(minutes), DateTimeOffset.UtcNow))
                        output.Write(Encoding.ASCII.GetBytes(name + "\n"));
                    output.Flush();
                    return 0;
                }
                default:
                    return 2;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            error.WriteLine("failed: " + ex.GetType().Name);
            return 1;
        }
    }

    private static string ReadBounded(TextReader input, int max)
    {
        var sb = new StringBuilder();
        var buffer = new char[4096];
        int n;
        while (sb.Length < max && (n = input.Read(buffer, 0, buffer.Length)) > 0) sb.Append(buffer, 0, n);
        return sb.Length > max ? sb.ToString(0, max) : sb.ToString();
    }
}
