using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text;

namespace TaskBoard.WebReader;

/// <summary>A stream that refuses to hand out more than <c>cap</c> bytes of its inner stream.</summary>
internal sealed class CapStream(Stream inner, long cap) : Stream
{
    private long _total;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }

    private int Count(int read)
    {
        _total += read;
        if (_total > cap) throw new ReaderException("page is too large");
        return read;
    }

    public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));
    public override int Read(Span<byte> buffer) => Count(inner.Read(buffer));

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        Count(await inner.ReadAsync(buffer, cancellationToken));

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>Reads a response body with a cap on the compressed and on the decompressed size, and decodes it to text.</summary>
public static class BodyReader
{
    private static readonly string[] AllowedCharsets = ["utf-8", "windows-1252", "iso-8859-1", "utf-16"];

    static BodyReader() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public static async Task<byte[]> ReadAsync(HttpContent content, int cap, CancellationToken ct)
    {
        var encoding = content.Headers.ContentEncoding.Count == 0 ? "" : string.Join(",", content.Headers.ContentEncoding).Trim().ToLowerInvariant();
        var gzip = encoding is "gzip" or "x-gzip";
        if (encoding.Length != 0 && encoding != "identity" && !gzip) throw new ReaderException("unsupported content encoding");
        if (content.Headers.ContentLength is { } length && length > cap) throw new ReaderException("page is too large");

        await using var raw = await content.ReadAsStreamAsync(ct);
        await using var compressed = new CapStream(raw, cap);
        Stream source = gzip ? new GZipStream(compressed, CompressionMode.Decompress) : compressed;
        try
        {
            var result = new MemoryStream();
            var buffer = new byte[16 * 1024];
            while (true)
            {
                var read = await source.ReadAsync(buffer, ct);
                if (read == 0) break;
                if (result.Length + read > cap) throw new ReaderException("page is too large");
                result.Write(buffer, 0, read);
            }
            return result.ToArray();
        }
        catch (InvalidDataException) { throw new ReaderException("response body is not valid gzip"); }
        finally { if (gzip) await source.DisposeAsync(); }
    }

    /// <summary>The media type in lower case, or empty.</summary>
    public static string MediaType(MediaTypeHeaderValue? type) => type?.MediaType?.ToLowerInvariant() ?? "";

    public static string Decode(byte[] bytes, string? charset)
    {
        var name = (charset ?? "utf-8").Trim('"', ' ').ToLowerInvariant();
        if (name is "latin1" or "latin-1" or "iso_8859-1") name = "iso-8859-1";
        if (name is "utf16" or "utf-16le") name = "utf-16";
        if (!AllowedCharsets.Contains(name)) name = "utf-8";
        Encoding enc = name switch
        {
            "windows-1252" => Encoding.GetEncoding(1252),
            "iso-8859-1" => Encoding.Latin1,
            "utf-16" => Encoding.Unicode,
            _ => new UTF8Encoding(false),
        };
        var text = enc.GetString(bytes);
        if (text.Length > 0 && text[0] == '﻿') text = text[1..];
        return text;
    }
}
