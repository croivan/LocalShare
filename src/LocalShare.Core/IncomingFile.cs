using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace LocalShare.Core;

/// <summary>Zapisuje tijelo zahtjeva (sadržaj + 32 bajta zbroja) u privremenu datoteku.</summary>
internal static class IncomingFile
{
    /// <summary>Vraća SHA-256 zapisanog sadržaja ili null ako se ne slaže sa zbrojem koji je poslan.</summary>
    public static async Task<string?> WriteAsync(string part, long size, Stream body, Action<long> progress, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(FileUploadContent.BufferSize);
        try
        {
            await using (var file = new FileStream(part, new FileStreamOptions
            {
                Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None,
                Options = FileOptions.Asynchronous, BufferSize = 0, PreallocationSize = size,
            }))
            {
                for (var left = size; left > 0;)
                {
                    int n;
                    try
                    {
                        n = await body.ReadAsync(buffer.AsMemory(0, (int)Math.Min(FileUploadContent.BufferSize, left)), ct);
                    }
                    catch (IOException e)
                    {
                        throw new ConnectionLostException(e);
                    }
                    if (n == 0) throw new ConnectionLostException(null);
                    hash.AppendData(buffer, 0, n);
                    await file.WriteAsync(buffer.AsMemory(0, n), ct);
                    left -= n;
                    progress(n);
                }
            }

            var expected = new byte[SHA256.HashSizeInBytes];
            try
            {
                await body.ReadExactlyAsync(expected, ct);
            }
            catch (IOException e)
            {
                throw new ConnectionLostException(e);
            }
            var actual = hash.GetHashAndReset();
            return CryptographicOperations.FixedTimeEquals(expected, actual) ? Convert.ToHexStringLower(actual) : null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public static void SetModified(string file, DateTime utc)
    {
        try { if (utc.Year is > 1980 and < 2100) File.SetLastWriteTimeUtc(file, DateTime.SpecifyKind(utc, DateTimeKind.Utc)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
    }

    /// <summary>
    /// Na Macu vraća dozvolu za pokretanje, koju Windows ne poznaje pa se kroz njega izgubi: programima unutar aplikacija (.app)
    /// i datotekama koje su je na ovom računalu već imale. Bez nje macOS javi samo da se aplikacija ne može otvoriti.
    /// </summary>
    public static void RestoreExecutable(string part, string path, string? replaced = null)
    {
        if (OperatingSystem.IsWindows()) return;
        const UnixFileMode execute = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
        try
        {
            var had = File.Exists(replaced) ? File.GetUnixFileMode(replaced) & execute : 0;
            if (had == 0 && path.Contains(".app/Contents/", StringComparison.OrdinalIgnoreCase) && IsProgram(part)) had = execute;
            if (had != 0) File.SetUnixFileMode(part, File.GetUnixFileMode(part) | had);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Mach-O (obični i za više procesora) ili skripta.</summary>
    internal static bool IsProgram(string file)
    {
        Span<byte> start = stackalloc byte[4];
        using var stream = File.OpenRead(file);
        if (stream.ReadAtLeast(start, 4, throwOnEndOfStream: false) < 4) return false;
        return start is [(byte)'#', (byte)'!', ..]
            || BinaryPrimitives.ReadUInt32BigEndian(start) is 0xCFFAEDFE or 0xCEFAEDFE or 0xCAFEBABE or 0xCAFEBABF;
    }

    public static void TryDelete(string file)
    {
        try { File.Delete(file); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

internal sealed class ConnectionLostException(Exception? inner) : Exception("Veza je prekinuta.", inner);
