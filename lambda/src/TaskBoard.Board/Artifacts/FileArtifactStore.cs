using System.Security.Cryptography;

namespace TaskBoard.Board.Artifacts;

/// <summary>
/// Content-addressed evidence files: <c>{Root}/{sha[0..2]}/{sha}</c>. Same bytes → same file, so
/// re-uploads are free and a hash in the DB can't silently point at changed content.
/// </summary>
public sealed class FileArtifactStore(string root)
{
    public const string SectionKey = "Artifacts:Root";

    /// <summary>
    /// The artifact folder both the worker (writes) and the API (serves) use: <c>Artifacts:Root</c> when
    /// set, else one per-user folder, so the two processes agree by default wherever they run from.
    /// A relative setting is rejected: it would resolve differently in each process.
    /// </summary>
    public static string ResolveRoot(string? configured)
    {
        if (string.IsNullOrWhiteSpace(configured))
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "aiboard", "artifacts");
        if (!Path.IsPathFullyQualified(configured))
            throw new InvalidOperationException($"{SectionKey} must be an absolute path (got '{configured}'); the worker and the API must use the same folder.");
        return configured;
    }

    public string Root { get; } = Path.GetFullPath(root);

    /// <summary>Copies <paramref name="sourcePath"/> into the store; returns (sha256, bytes).</summary>
    public async Task<(string Sha256, long Bytes)> PutFileAsync(string sourcePath, CancellationToken ct)
    {
        await using var src = File.OpenRead(sourcePath);
        return await PutAsync(src, ct);
    }

    public async Task<(string Sha256, long Bytes)> PutAsync(Stream content, CancellationToken ct)
    {
        Directory.CreateDirectory(Root);
        var tmp = Path.Combine(Root, $".tmp-{Guid.NewGuid():N}");
        string sha;
        long bytes;
        await using (var dst = File.Create(tmp))
        using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            var buf = new byte[81920];
            int n;
            while ((n = await content.ReadAsync(buf, ct)) > 0)
            {
                hash.AppendData(buf, 0, n);
                await dst.WriteAsync(buf.AsMemory(0, n), ct);
            }
            sha = Convert.ToHexStringLower(hash.GetHashAndReset());
            bytes = dst.Length;
        }

        var final = PathFor(sha);
        Directory.CreateDirectory(Path.GetDirectoryName(final)!);
        if (File.Exists(final)) File.Delete(tmp);
        else File.Move(tmp, final);
        return (sha, bytes);
    }

    /// <summary>Opens an artifact by hash, or null. Rejects anything that isn't a 64-char lowercase hex hash.</summary>
    public Stream? OpenRead(string sha256)
    {
        if (!IsSha256(sha256)) return null;
        var path = PathFor(sha256);
        return File.Exists(path) ? File.OpenRead(path) : null;
    }

    public static bool IsSha256(string? s) =>
        s is { Length: 64 } && s.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private string PathFor(string sha) => Path.Combine(Root, sha[..2], sha);
}
