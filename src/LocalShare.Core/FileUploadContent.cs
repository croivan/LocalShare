using System.Buffers;
using System.Net;
using System.Security.Cryptography;

namespace LocalShare.Core;

/// <summary>Tijelo zahtjeva: sadržaj datoteke u dijelovima, a na kraju 32 bajta SHA-256 zbroja.</summary>
internal sealed class FileUploadContent(FileStream file, long size, Action<long> progress) : HttpContent
{
    public const int BufferSize = 256 * 1024;

    /// <summary>Greška čitanja s našeg diska, da je razlikujemo od prekida mreže.</summary>
    public Exception? ReadError { get; private set; }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            for (var left = size; left > 0;)
            {
                int n;
                try
                {
                    n = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(BufferSize, left)), ct);
                    if (n == 0) throw new EndOfStreamException("Datoteka se skratila tijekom slanja.");
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    ReadError = e;
                    throw;
                }
                hash.AppendData(buffer, 0, n);
                await stream.WriteAsync(buffer.AsMemory(0, n), ct);
                left -= n;
                progress(n);
            }
            await stream.WriteAsync(hash.GetHashAndReset(), ct);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    protected override bool TryComputeLength(out long length)
    {
        length = size + SHA256.HashSizeInBytes;
        return true;
    }
}
