using ILGPU;
using ILGPU.Runtime;
using ILGPU.Runtime.Cuda;

namespace S3Sharp.RustFSRdma.ILGPU;

public sealed record CudaDownload(MemoryBuffer1D<byte, Stride1D.Dense> Buffer,
    TransferResult Transfer) : IDisposable
{
    public void Dispose() => Buffer.Dispose();
}

public static class AcceleratorTransfers
{
    /// <summary>Copies object bytes through bounded host memory into an existing accelerator allocation.</summary>
    public static async Task<TransferResult> GetToAcceleratorAsync(this RdmaObjectClient client,
        string bucket, string key, MemoryBuffer1D<byte, Stride1D.Dense> destination,
        long destinationOffset = 0, long offset = 0, long? length = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (destinationOffset < 0 || destinationOffset > destination.Length || length > destination.Length - destinationOffset)
            throw new ArgumentOutOfRangeException(nameof(destinationOffset));
        using var stream = new AcceleratorStreamSink(destination, destinationOffset);
        var result = await client.GetToAsync(bucket, key, stream, offset, length, cancellationToken).ConfigureAwait(false);
        if (stream.Position != result.Bytes) throw new InvalidDataException("Accelerator download length mismatch.");
        return result;
    }

    /// <summary>Allocate dedicated CUDA memory and register its native address with the selected RDMA backend.
    /// Keep the accelerator alive for this operation and for the returned buffer's lifetime.</summary>
    public static async Task<CudaDownload> GetToCudaDirectAsync(this RdmaObjectClient client,
        string bucket, string key, CudaAccelerator accelerator, long maxBytes,
        long offset = 0, long? length = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(accelerator);
        if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        MemoryBuffer1D<byte, Stride1D.Dense>? buffer = null;
        CudaDeviceBuffer? registration = null;
        try
        {
            var result = await client.GetCudaAsync(bucket, key, offset, length, (count, devices) =>
            {
                if (count > maxBytes) throw new ArgumentOutOfRangeException(nameof(maxBytes));
                buffer = accelerator.Allocate1D<byte>(count);
                registration = new CudaDeviceBuffer(buffer.NativePtr, buffer.LengthInBytes, accelerator.DeviceId,
                    () => accelerator.BindScoped(), () => new AllocationLease(buffer));
                return registration.Register(0, count, devices, client.Backend);
            }, cancellationToken).ConfigureAwait(false);
            return new CudaDownload(buffer!, result);
        }
        catch
        {
            if (registration?.IsQuarantined != true) buffer?.Dispose();
            throw;
        }
    }

    private sealed class AllocationLease(MemoryBuffer allocation) : IDisposable
    {
        public void Dispose() => GC.KeepAlive(allocation);
    }

    private sealed class AcceleratorStreamSink(MemoryBuffer1D<byte, Stride1D.Dense> target, long start) : Stream
    {
        private long written;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => written;
        public override long Position { get => written; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (buffer.Length > target.Length - start - written)
                throw new IOException("Accelerator destination is too small.");
            if (buffer.IsEmpty) return;
            using var binding = target.Accelerator.BindScoped();
            target.View.SubView(start + written, buffer.Length).CopyFromCPU(target.Accelerator.DefaultStream, buffer);
            written += buffer.Length;
        }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
