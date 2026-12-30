using System.Runtime.InteropServices;

namespace S3Sharp.RustFSRdma;

/// <summary>Caller-owned CUDA device memory. Pass a real allocation lease if using a pool.
/// Keep the context, pointer and allocation alive and exclusive until completion.
/// A quarantined buffer must never be freed or reused while the process is alive.</summary>
public sealed class CudaDeviceBuffer
{
    private int state;
    private readonly Func<IDisposable> bindContext;
    private readonly Func<IDisposable> acquireLease;

    public nint Address { get; }
    public long CapacityBytes { get; }
    public int DeviceOrdinal { get; }
    public bool IsQuarantined => Volatile.Read(ref state) == 2;
    public bool IsInUse => Volatile.Read(ref state) != 0;

    public CudaDeviceBuffer(nint address, long capacityBytes, int deviceOrdinal,
        Func<IDisposable> bindContext, Func<IDisposable> acquireLease)
    {
        if (address == 0) throw new ArgumentOutOfRangeException(nameof(address));
        if (capacityBytes <= 0 || (ulong)(capacityBytes - 1) > (ulong)nuint.MaxValue - (ulong)(nuint)address)
            throw new ArgumentOutOfRangeException(nameof(capacityBytes));
        if (deviceOrdinal < 0) throw new ArgumentOutOfRangeException(nameof(deviceOrdinal));
        Address = address;
        CapacityBytes = capacityBytes;
        DeviceOrdinal = deviceOrdinal;
        this.bindContext = bindContext ?? throw new ArgumentNullException(nameof(bindContext));
        this.acquireLease = acquireLease ?? throw new ArgumentNullException(nameof(acquireLease));
    }

    /// <summary>Use a SafeHandle that owns the allocation, not a borrowed pointer wrapper.</summary>
    public static CudaDeviceBuffer FromSafeHandle(nint address, long capacityBytes, int deviceOrdinal,
        Func<IDisposable> bindContext, SafeHandle allocation)
    {
        ArgumentNullException.ThrowIfNull(allocation);
        return new(address, capacityBytes, deviceOrdinal, bindContext, () => new HandleLease(allocation));
    }

    private sealed class HandleLease : IDisposable
    {
        private SafeHandle? handle;
        internal HandleLease(SafeHandle allocation)
        {
            bool acquired = false;
            allocation.DangerousAddRef(ref acquired);
            if (!acquired) throw new ObjectDisposedException(nameof(allocation));
            handle = allocation;
        }
        public void Dispose() => Interlocked.Exchange(ref handle, null)?.DangerousRelease();
    }

    internal nint Slice(long offset, long length)
    {
        if (offset < 0 || offset >= CapacityBytes) throw new ArgumentOutOfRangeException(nameof(offset));
        if (length <= 0 || length > CapacityBytes - offset) throw new ArgumentOutOfRangeException(nameof(length));
        return (nint)checked((nuint)Address + (nuint)offset);
    }

    internal IWindow Register(long offset, long length, string devices, RdmaBackend backend = RdmaBackend.Nixl)
    {
        var pointer = Slice(offset, length);
        if (Interlocked.CompareExchange(ref state, 1, 0) != 0)
            throw new InvalidOperationException("CUDA allocation is busy or quarantined.");
        IDisposable? lease = null;
        RegisteredDevice? registered = null;
        try
        {
            lease = acquireLease() ?? throw new InvalidOperationException("Missing CUDA lease.");
            using var binding = Bind();
            CudaDriver.Validate(pointer, length, DeviceOrdinal);
            registered = new RegisteredDevice(this, lease, pointer, length, devices, backend);
            return registered;
        }
        catch
        {
            if (registered != null) registered.Quarantine();
            else
            {
                try { lease?.Dispose(); }
                finally { Volatile.Write(ref state, 0); }
            }
            throw;
        }
    }

    private IDisposable Bind() => bindContext() ?? throw new InvalidOperationException("Missing CUDA context binding.");

    private sealed class RegisteredDevice : IWindow
    {
        private readonly CudaDeviceBuffer buffer;
        private readonly IDisposable lease;
        private readonly IWindow native;
        private bool closed;
        public RegisteredDevice(CudaDeviceBuffer buffer, IDisposable lease, nint pointer, long length, string devices, RdmaBackend backend = RdmaBackend.Nixl)
        {
            this.buffer = buffer;
            this.lease = lease;
            native = backend == RdmaBackend.CuObject
                ? new CuObjectWindow(length, pointer, buffer.DeviceOrdinal, this)
                : new NixlWindow(length, devices, pointer, buffer.DeviceOrdinal, this);
        }
        public string Agent => native.Agent;
        public string Metadata => native.Metadata;
        public nint Address => native.Address;
        public int Device => native.Device;
        public bool Cuda => true;
        public long Capacity => native.Capacity;
        public void Load(byte[] data, int count) => throw new NotSupportedException();
        public void Store(byte[] data, int count) => throw new NotSupportedException();
        public string AcquireToken(long offset, int size, bool get)
        {
            using var binding = buffer.Bind();
            return native.AcquireToken(offset, size, get);
        }
        public void ReleaseToken()
        {
            using var binding = buffer.Bind();
            CudaDriver.Visible();
            native.ReleaseToken();
        }
        public void Quarantine()
        {
            Volatile.Write(ref buffer.state, 2);
            native.Quarantine();
        }
        public void Dispose()
        {
            if (closed || buffer.IsQuarantined) return;
            closed = true;
            try
            {
                using var binding = buffer.Bind();
                CudaDriver.Visible();
                native.Dispose();
            }
            catch { Quarantine(); throw; }
            try { lease.Dispose(); }
            finally { Volatile.Write(ref buffer.state, 0); }
        }
    }
}

internal static partial class CudaDriver
{
    private const string Library = "libcuda.so.1";
    static CudaDriver()
    {
        if (OperatingSystem.IsWindows())
            NativeLibrary.SetDllImportResolver(typeof(CudaDriver).Assembly, (name, assembly, _) =>
                name == Library ? NativeLibrary.Load("nvcuda.dll", assembly, DllImportSearchPath.System32) : 0);
    }
    [LibraryImport(Library, EntryPoint = "cuPointerGetAttribute")]
    private static partial int Attribute(out int value, int attribute, nint address);
    [LibraryImport(Library, EntryPoint = "cuPointerGetAttribute")]
    private static partial int Context(out nint value, int attribute, nint address);
    [LibraryImport(Library, EntryPoint = "cuCtxGetCurrent")]
    private static partial int Current(out nint context);
    [LibraryImport(Library, EntryPoint = "cuMemGetAddressRange_v2")]
    private static partial int Range(out nuint start, out nuint length, nint address);
    [LibraryImport(Library, EntryPoint = "cuCtxSynchronize")]
    private static partial int Synchronize();
    [LibraryImport(Library, EntryPoint = "cuFlushGPUDirectRDMAWrites")]
    private static partial int Flush(int target, int scope);

    internal static void Validate(nint address, long length, int device)
    {
        if (!(OperatingSystem.IsLinux() || OperatingSystem.IsWindows()) || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("CUDA requires Linux or Windows x64.");
        // CUDA driver pointer attributes: context, memory type, managed allocation, device ordinal.
        if (Current(out var current) != 0 || current == 0 ||
            Context(out var owner, 1, address) != 0 || owner != current ||
            Attribute(out var type, 2, address) != 0 || type != 2 ||
            Attribute(out var managed, 8, address) != 0 || managed != 0 ||
            Attribute(out var ordinal, 9, address) != 0 || ordinal != device ||
            Range(out var start, out var capacity, address) != 0 ||
            (nuint)address < start || (nuint)address - start >= capacity ||
            (ulong)length > capacity - ((nuint)address - start))
            throw new ArgumentException("CUDA memory, context, device or allocation extent mismatch.");
        Visible();
    }

    internal static void Visible()
    {
        // CU_FLUSH_GPU_DIRECT_RDMA_WRITES_TARGET_CURRENT_CTX, ..._TO_OWNER.
        if (Flush(0, 100) != 0 || Synchronize() != 0)
            throw new IOException("Unable to establish CUDA GPUDirect memory visibility.");
    }
}
