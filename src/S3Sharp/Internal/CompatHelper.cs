using System.Security.Cryptography;

namespace S3Sharp.Internal;

/// <summary>面向 net462 / netstandard2.0 / netstandard2.1 / net6.0 的轻量兼容辅助方法。</summary>
internal static class CompatHelper
{
    public static void ThrowIfNull(object? argument, string? paramName = null)
    {
#if NET6_0_OR_GREATER
        ArgumentNullException.ThrowIfNull(argument, paramName);
#else
        if (argument is null) throw new ArgumentNullException(paramName);
#endif
    }

    public static void ThrowIfDisposed(bool condition, object instance)
    {
#if NET7_0_OR_GREATER
        ObjectDisposedException.ThrowIf(condition, instance);
#else
        if (condition) throw new ObjectDisposedException(instance.GetType().FullName);
#endif
    }

    public static int Clamp(int value, int min, int max)
    {
#if NETSTANDARD2_1_OR_GREATER || NETCOREAPP2_0_OR_GREATER
        return Math.Clamp(value, min, max);
#else
        return value < min ? min : (value > max ? max : value);
#endif
    }

    public static double Clamp(double value, double min, double max)
    {
#if NETSTANDARD2_1_OR_GREATER || NETCOREAPP2_0_OR_GREATER
        return Math.Clamp(value, min, max);
#else
        return value < min ? min : (value > max ? max : value);
#endif
    }

    public static byte[] Sha256HashData(ReadOnlySpan<byte> data)
    {
#if NET5_0_OR_GREATER
        return SHA256.HashData(data);
#else
        using var sha = SHA256.Create();
        return sha.ComputeHash(data.ToArray());
#endif
    }

    public static byte[] Md5HashData(byte[] data)
    {
#if NET5_0_OR_GREATER
        return MD5.HashData(data);
#else
        using var md5 = MD5.Create();
        return md5.ComputeHash(data);
#endif
    }

    public static string ToLowerHex(ReadOnlySpan<byte> bytes)
    {
        const string hex = "0123456789abcdef";
        var chars = new char[bytes.Length * 2];
        for (var i = 0; i < bytes.Length; i++)
        {
            var b = bytes[i];
            chars[i * 2] = hex[b >> 4];
            chars[i * 2 + 1] = hex[b & 0x0F];
        }
        return new string(chars);
    }

    public static void MoveFileOverwrite(string sourceFileName, string destFileName)
    {
#if NETCOREAPP3_0_OR_GREATER
        File.Move(sourceFileName, destFileName, overwrite: true);
#else
        if (File.Exists(destFileName)) File.Delete(destFileName);
        File.Move(sourceFileName, destFileName);
#endif
    }

    public static Task<byte[]> ReadAllBytesAsync(string path, CancellationToken cancellationToken)
    {
#if NETSTANDARD2_1_OR_GREATER || NETCOREAPP2_0_OR_GREATER
        return File.ReadAllBytesAsync(path, cancellationToken);
#else
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(File.ReadAllBytes(path));
#endif
    }

    public static Task WriteAllBytesAsync(string path, byte[] bytes, CancellationToken cancellationToken)
    {
#if NETSTANDARD2_1_OR_GREATER || NETCOREAPP2_0_OR_GREATER
        return File.WriteAllBytesAsync(path, bytes, cancellationToken);
#else
        cancellationToken.ThrowIfCancellationRequested();
        File.WriteAllBytes(path, bytes);
        return Task.CompletedTask;
#endif
    }

    public static async ValueTask<int> ReadStreamAsync(Stream stream, byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
#if NETSTANDARD2_1_OR_GREATER || NETCOREAPP2_1_OR_GREATER
        return await stream.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
#else
        return await stream.ReadAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
#endif
    }

    public static async ValueTask WriteStreamAsync(Stream stream, byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
#if NETSTANDARD2_1_OR_GREATER || NETCOREAPP2_1_OR_GREATER
        await stream.WriteAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
#else
        await stream.WriteAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
#endif
    }

    public static async Task<byte[]> ReadHttpContentBytesAsync(System.Net.Http.HttpContent content, CancellationToken cancellationToken)
    {
#if NET5_0_OR_GREATER
        return await content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
#else
        cancellationToken.ThrowIfCancellationRequested();
        return await content.ReadAsByteArrayAsync().ConfigureAwait(false);
#endif
    }

    public static async Task<Stream> ReadHttpContentStreamAsync(System.Net.Http.HttpContent content, CancellationToken cancellationToken)
    {
#if NET5_0_OR_GREATER
        return await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
#else
        cancellationToken.ThrowIfCancellationRequested();
        return await content.ReadAsStreamAsync().ConfigureAwait(false);
#endif
    }
}
