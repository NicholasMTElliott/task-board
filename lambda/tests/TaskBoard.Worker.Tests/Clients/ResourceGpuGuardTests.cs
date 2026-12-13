using System.Reflection;
using Microsoft.Extensions.Logging;
using TaskBoard.Board.Resources;
using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Tests.Clients;

/// <summary>
/// P4-4 exit row: the GPU signal never calls a container tool, never sends a request to the owner's model servers and never
/// reaches any stack but the board's own database. Two guards: what the types can reach (constructor dependencies), and what the
/// source file says. The words are spelled out here so the production file does not need to contain them.
/// </summary>
public class ResourceGpuGuardTests
{
    private static readonly string[] Forbidden =
    [
        "docker", "llm-proxy", "llama-server", "llm-net", "HttpClient", "WebRequest", "TcpClient", "Socket", "ProcessRunner",
        "IContainerReaper", "ContainerReaper", "ToolGateway", "ModelGateway",
    ];

    private static readonly Type[] Allowed =
    [
        typeof(IResourceStore), typeof(IGpuUsageReader), typeof(GpuSignalOptions), typeof(string), typeof(TimeProvider),
        typeof(ILogger<GpuSignalPublisher>), typeof(ILogger<NvidiaSmiReader>),
    ];

    [Fact]
    public void TheSignalTypes_DependOnlyOnTheStoreAReaderOptionsAndALogger()
    {
        foreach (var type in new[] { typeof(GpuSignalPublisher), typeof(NvidiaSmiReader) })
        {
            var ctors = type.GetConstructors();
            Assert.Single(ctors);
            foreach (var p in ctors[0].GetParameters())
                Assert.True(Allowed.Contains(p.ParameterType), $"{type.Name} takes a {p.ParameterType.FullName}; the GPU signal may not reach anything beyond the store, a reader and a logger");

            // Fields as well: nothing hidden behind the constructor.
            foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public))
            {
                var t = field.FieldType;
                Assert.False(t.Namespace?.StartsWith("System.Net") == true, $"{type.Name}.{field.Name} is a {t.FullName}");
            }
        }
    }

    [Fact]
    public void TheSourceFile_NamesNoContainerToolNetworkClientOrModelServer()
    {
        var path = FindSource("lambda/src/TaskBoard.Worker/Clients/GpuSignal.cs");
        var text = File.ReadAllText(path);
        foreach (var word in Forbidden)
            Assert.False(text.Contains(word, StringComparison.OrdinalIgnoreCase), $"GpuSignal.cs mentions '{word}'");
    }

    [Fact]
    public void TheOnlyProgramItRuns_IsTheVendorQueryToolWithFixedReadOnlyArguments()
    {
        var text = File.ReadAllText(FindSource("lambda/src/TaskBoard.Worker/Clients/GpuSignal.cs"));
        Assert.Equal(1, System.Text.RegularExpressions.Regex.Matches(text, @"new ProcessStartInfo\(").Count);
        Assert.Contains("--query-gpu=utilization.gpu,memory.used,memory.total", text);
        Assert.Contains("--format=csv,noheader,nounits", text);
        Assert.Contains("UseShellExecute = false", text);
        Assert.DoesNotContain("--gpu-reset", text);
        Assert.DoesNotContain("--persistence-mode", text);
        Assert.DoesNotContain("--compute-mode", text);
    }

    private static string FindSource(string relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, relative.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException("Could not find " + relative + " above " + AppContext.BaseDirectory);
    }
}
