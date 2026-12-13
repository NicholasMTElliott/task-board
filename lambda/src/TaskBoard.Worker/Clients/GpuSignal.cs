using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using TaskBoard.Board.Resources;

namespace TaskBoard.Worker.Clients;

// The GPU's "someone outside the board is using it" signal (P4-4, plan section 5).
//
// SAFETY: the GPU is shared with other programs the owner runs. Everything in this file is passive. It reads one hold file and runs
// the vendor's read-only query tool on the worker's own machine, and it writes rows in the board's own database. It does not call
// any container tool, does not send any network request, and does not name, probe or control any other stack. A guard test
// (ResourceGpuGuardTests) fails the build if this file or its constructor dependencies grow such a call.

/// <summary>One reading of the GPU: utilisation in percent, video memory in MiB.</summary>
public sealed record GpuSample(int UtilizationPercent, long MemoryUsedMiB, long MemoryTotalMiB)
{
    public long MemoryFreeMiB => Math.Max(0, MemoryTotalMiB - MemoryUsedMiB);
}

/// <summary>Reads the GPU once. Null = unknown (no tool, a failed call, unreadable output): never "busy".</summary>
public interface IGpuUsageReader
{
    Task<GpuSample?> ReadAsync(CancellationToken ct);
}

/// <summary>Parses <c>--format=csv,noheader,nounits</c> output: one line per GPU, "util, used, total". Several GPUs: the busiest line.</summary>
public static class GpuCsv
{
    public static GpuSample? Parse(string? stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout)) return null;
        GpuSample? best = null;
        foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length != 3) return null; // unexpected shape: do not guess
            if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var util)
                || !long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var used)
                || !long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var total)
                || util is < 0 or > 100 || used < 0 || total <= 0 || used > total)
                return null;
            var s = new GpuSample(util, used, total);
            if (best is null || s.UtilizationPercent > best.UtilizationPercent) best = s;
        }
        return best;
    }
}

/// <summary>
/// The vendor's read-only query tool, fixed arguments, no shell, one call, 5 s limit. A missing binary or a bad answer is unknown
/// (logged once per process); such a machine uses the hold file.
/// </summary>
public sealed class NvidiaSmiReader(ILogger<NvidiaSmiReader> logger, string executable = "nvidia-smi") : IGpuUsageReader
{
    private static readonly TimeSpan CallLimit = TimeSpan.FromSeconds(5);
    private int _warned;

    public async Task<GpuSample?> ReadAsync(CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo(executable)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            psi.ArgumentList.Add("--query-gpu=utilization.gpu,memory.used,memory.total");
            psi.ArgumentList.Add("--format=csv,noheader,nounits");
            using var process = Process.Start(psi);
            if (process is null) return Unknown("could not start");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(CallLimit);
            try
            {
                var outTask = process.StandardOutput.ReadToEndAsync(cts.Token);
                var errTask = process.StandardError.ReadToEndAsync(cts.Token);
                await process.WaitForExitAsync(cts.Token);
                var stdout = await outTask;
                await errTask;
                if (process.ExitCode != 0) return Unknown($"exit code {process.ExitCode}");
                return GpuCsv.Parse(stdout) ?? Unknown("unreadable output");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
                return Unknown("timed out");
            }
        }
        catch (Win32Exception ex)
        {
            return Unknown(ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Unknown(ex.Message);
        }
    }

    private GpuSample? Unknown(string why)
    {
        if (Interlocked.Exchange(ref _warned, 1) == 0)
            logger.LogInformation("GPU usage is unknown on this machine ({Why}); only the hold file will mark the GPU busy", why);
        return null;
    }
}

/// <summary>The owner's hold file (default <c>~/.aiboard/gpu-hold</c>, <c>AIBOARD_GPU_HOLD_FILE</c> overrides): present = the GPU is held.</summary>
public static class GpuHoldFile
{
    public const int MaxReasonLength = 80;

    public static string DefaultPath() =>
        Environment.GetEnvironmentVariable("AIBOARD_GPU_HOLD_FILE") is { Length: > 0 } p
            ? p
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".aiboard", "gpu-hold");

    /// <summary>
    /// The first line (control characters stripped, 80 characters at most), "" when the file is empty. Null when the file does not
    /// exist. A folder, an unreadable file or any read error counts as held with no reason: an owner who put something there meant it.
    /// </summary>
    public static string? Read(string path)
    {
        try
        {
            if (Directory.Exists(path)) return "";
            if (!File.Exists(path)) return null;
            using var reader = new StreamReader(path, Encoding.UTF8, true);
            var buffer = new char[512];
            var n = reader.Read(buffer, 0, buffer.Length);
            var text = new string(buffer, 0, Math.Max(0, n));
            var first = text.Split('\n')[0];
            var clean = new string(first.Where(c => !char.IsControl(c)).ToArray()).Trim();
            return clean.Length > MaxReasonLength ? clean[..MaxReasonLength] : clean;
        }
        catch (Exception)
        {
            return "";
        }
    }
}

/// <summary>The utilisation rule, pure: busy when the mean of the samples reaches the threshold and the load is not ours.</summary>
public static class GpuBusyRule
{
    /// <param name="samples">Valid readings only.</param>
    /// <param name="ownLeaseLive">A lease on the GPU or the local model is live on this host: the load is probably ours.</param>
    /// <param name="inGraceAfterOwnLease">One of our leases ended moments ago: utilisation lags behind it.</param>
    public static bool IsBusy(IReadOnlyList<GpuSample> samples, int thresholdPercent, bool ownLeaseLive, bool inGraceAfterOwnLease)
    {
        if (samples.Count == 0 || ownLeaseLive || inGraceAfterOwnLease) return false;
        return samples.Average(s => s.UtilizationPercent) >= thresholdPercent;
    }
}

public sealed record GpuSignalOptions
{
    public int BusyUtilizationPercent { get; init; } = ResourceConfig.DefaultBusyUtilizationPercent;
    public int Samples { get; init; } = 3;
    public TimeSpan SampleInterval { get; init; } = TimeSpan.FromSeconds(1);
    /// <summary>One reading per process per this long.</summary>
    public TimeSpan CacheFor { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>Utilisation is ignored this long after this process's own lease on the GPU or the local model ended.</summary>
    public TimeSpan GraceAfterOwnLease { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>A published mark lasts this long; a worker that stops looking lets it run out.</summary>
    public TimeSpan PublishFor { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>A live mark is rewritten when less than this is left.</summary>
    public TimeSpan RepublishWhenLeft { get; init; } = TimeSpan.FromSeconds(10);
    public string HoldFilePath { get; init; } = GpuHoldFile.DefaultPath();
}

/// <summary>
/// Reads the two signals (hold file, utilisation) and publishes "held outside the board" on the GPU-gated resources of this host
/// (<c>gpu</c> and <c>local-llm</c>) so every worker on the host honours it when taking a lease. Called only by a worker that has an
/// acquire waiting on one of them, never on a timer and never during a run, and cached for a few seconds. A run that already holds a
/// lease is never touched by it.
/// </summary>
public sealed class GpuSignalPublisher(
    IResourceStore store,
    IGpuUsageReader reader,
    GpuSignalOptions options,
    string host,
    string updatedBy,
    ILogger<GpuSignalPublisher> logger,
    TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private long _lastRead;
    private bool _everRead;
    private long _lastOwnLeaseEnd;
    private bool _ownLeaseEnded;
    private (string Reason, string? Detail, long At)? _published;
    private long _lastFreeMiB = -1;

    /// <summary>Free video memory (MiB) at the last sample, or null when unknown (no sample yet, no tool, or a hold file decided).</summary>
    public long? LastFreeMiB => Volatile.Read(ref _lastFreeMiB) is var v and >= 0 ? v : null;

    /// <summary>The resource names whose leases need the GPU to be free of outside use.</summary>
    public static readonly IReadOnlyList<string> GatedResources = [ResourceConfig.Gpu, ResourceConfig.LocalLlm];

    public static bool IsGated(string resourceName) => GatedResources.Contains(resourceName, StringComparer.Ordinal);

    private IEnumerable<string> Keys => GatedResources.Select(n => ResourceKeys.For(n, ResourceKeys.ScopeHost, host));

    /// <summary>The decorator calls this when one of this process's leases on a gated resource ended (utilisation lags behind it).</summary>
    public void NoteOwnLeaseEnded()
    {
        Volatile.Write(ref _lastOwnLeaseEnd, _clock.GetTimestamp());
        Volatile.Write(ref _ownLeaseEnded, true);
    }

    public async Task RefreshAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_everRead && _clock.GetElapsedTime(_lastRead) < options.CacheFor) return;
            _lastRead = _clock.GetTimestamp();
            _everRead = true;

            string? reason = null;
            string? detail = null;

            var hold = GpuHoldFile.Read(options.HoldFilePath);
            if (hold is not null)
            {
                reason = "hold-file";
                detail = hold.Length == 0 ? null : hold;
            }
            else
            {
                var samples = new List<GpuSample>(options.Samples);
                for (var i = 0; i < options.Samples; i++)
                {
                    if (i > 0 && options.SampleInterval > TimeSpan.Zero) await Task.Delay(options.SampleInterval, _clock, ct);
                    if (await reader.ReadAsync(ct) is { } sample) samples.Add(sample);
                }

                Volatile.Write(ref _lastFreeMiB, samples.Count > 0 ? samples.Min(s => s.MemoryFreeMiB) : -1L);
                var ownLive = samples.Count > 0 && (await store.PeekAsync(GatedResources, host, ct)).Any(u => u.Held > 0);
                var grace = Volatile.Read(ref _ownLeaseEnded)
                    && _clock.GetElapsedTime(Volatile.Read(ref _lastOwnLeaseEnd)) < options.GraceAfterOwnLease;
                if (GpuBusyRule.IsBusy(samples, options.BusyUtilizationPercent, ownLive, grace)) reason = "gpu-utilization";
            }

            await PublishAsync(reason, detail, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task PublishAsync(string? reason, string? detail, CancellationToken ct)
    {
        if (reason is null)
        {
            if (_published is null) return;
            foreach (var key in Keys) await store.ClearExternalAsync(key, ct);
            _published = null;
            logger.LogInformation("The GPU is no longer in use outside the board");
            return;
        }

        var changed = _published is not { } p || p.Reason != reason || p.Detail != detail;
        var runningOut = _published is { } q && options.PublishFor - _clock.GetElapsedTime(q.At) < options.RepublishWhenLeft;
        if (!changed && !runningOut) return;

        foreach (var key in Keys) await store.SetExternalAsync(key, options.PublishFor, reason, detail, updatedBy, ct);
        if (changed) logger.LogInformation("The GPU is in use outside the board ({Reason}); new GPU leases wait", reason);
        _published = (reason, detail, _clock.GetTimestamp());
    }
}
