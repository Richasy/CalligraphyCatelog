// Copyright (c) Richasy. All rights reserved.

using System.IO.Compression;
using System.Security.Cryptography;

namespace Richasy.CalligraphyCatelog.Core.Query;

/// <summary>
/// Supported HTTP response content encodings.
/// </summary>
public enum ResponseEncoding
{
    Identity = 0,
    Gzip = 1,
    Brotli = 2,
}

/// <summary>
/// Pre-encoded HTTP representation (raw bytes + RFC 9110 representation-specific strong ETag).
/// </summary>
public sealed record EncodedRepresentation(
    ReadOnlyMemory<byte> Bytes,
    string StrongETag,
    string? ContentEncodingHeader);

/// <summary>
/// Pre-serialized and pre-compressed immutable UTF-8 payload caching distinct strong ETags
/// for <c>identity</c>, <c>br</c>, and <c>gzip</c> representations (RFC 9110 compliant, zero hot-path compression CPU).
/// </summary>
public sealed class EncodedPayload
{
    public EncodedRepresentation Identity { get; }

    public EncodedRepresentation Brotli { get; }

    public EncodedRepresentation Gzip { get; }

    private EncodedPayload(
        EncodedRepresentation identity,
        EncodedRepresentation brotli,
        EncodedRepresentation gzip)
    {
        Identity = identity;
        Brotli = brotli;
        Gzip = gzip;
    }

    public EncodedRepresentation Select(ResponseEncoding encoding) => encoding switch
    {
        ResponseEncoding.Brotli => Brotli,
        ResponseEncoding.Gzip => Gzip,
        _ => Identity,
    };

    public static EncodedPayload Create(byte[] identityUtf8)
    {
        ArgumentNullException.ThrowIfNull(identityUtf8);
        var idETag = ComputeStrongETag(identityUtf8);

        var brBytes = CompressBrotli(identityUtf8, CompressionLevel.Optimal);
        var brETag = ComputeStrongETag(brBytes);

        var gzBytes = CompressGzip(identityUtf8, CompressionLevel.Optimal);
        var gzETag = ComputeStrongETag(gzBytes);

        return new EncodedPayload(
            new EncodedRepresentation(identityUtf8, idETag, null),
            new EncodedRepresentation(brBytes, brETag, "br"),
            new EncodedRepresentation(gzBytes, gzETag, "gzip"));
    }

    public static EncodedRepresentation CreateSingle(byte[] identityUtf8, ResponseEncoding encoding)
    {
        ArgumentNullException.ThrowIfNull(identityUtf8);
        return encoding switch
        {
            ResponseEncoding.Brotli => CreateCompressed(CompressBrotli(identityUtf8, CompressionLevel.Fastest), "br"),
            ResponseEncoding.Gzip => CreateCompressed(CompressGzip(identityUtf8, CompressionLevel.Fastest), "gzip"),
            _ => new EncodedRepresentation(identityUtf8, ComputeStrongETag(identityUtf8), null),
        };
    }

    public static string ComputeStrongETag(ReadOnlySpan<byte> representationBytes)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(representationBytes, hash);
        return $"\"{Convert.ToHexStringLower(hash[..16])}\"";
    }

    private static EncodedRepresentation CreateCompressed(byte[] compressedBytes, string encodingHeader)
        => new(compressedBytes, ComputeStrongETag(compressedBytes), encodingHeader);

    private static byte[] CompressBrotli(byte[] input, CompressionLevel level)
    {
        using var output = new MemoryStream(Math.Max(64, input.Length / 3));
        using (var brotli = new BrotliStream(output, level, leaveOpen: true))
        {
            brotli.Write(input, 0, input.Length);
        }

        return output.ToArray();
    }

    private static byte[] CompressGzip(byte[] input, CompressionLevel level)
    {
        using var output = new MemoryStream(Math.Max(64, input.Length / 3));
        using (var gzip = new GZipStream(output, level, leaveOpen: true))
        {
            gzip.Write(input, 0, input.Length);
        }

        return output.ToArray();
    }
}
