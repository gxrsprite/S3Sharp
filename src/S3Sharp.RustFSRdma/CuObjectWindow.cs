using System.Runtime.InteropServices;

namespace S3Sharp.RustFSRdma;

// Register only the active slice. The full object may exceed both Int32 and the SDK registration limit.
internal sealed unsafe partial class CuObjectWindow : IWindow
{
    private static readonly System.Collections.Concurrent.ConcurrentBag<CuObjectWindow> Retained = new();
    private readonly object? owner;
    private nint handle;
    private bool quarantined;
    public string Agent => throw new NotSupportedException();
    public string Metadata => throw new NotSupportedException();
    public nint Address { get; }
    public long Capacity { get; }
    public bool Cuda => owner != null;
    public int Device { get; }

    public CuObjectWindow(long size, nint pointer = 0, int device = 0, object? owner = null)
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("cuObject requires Linux x64.");
        if (size <= 0 || (pointer == 0) != (owner == null)) throw new ArgumentException("Invalid allocation.");
        this.owner = owner;
        Capacity = size;
        Device = device;
        if (Open(out handle) != 0) throw new NotSupportedException("cuObject SDK initialization failed.");
        try { Address = Cuda ? pointer : (nint)NativeMemory.AlignedAlloc((nuint)size, 4096); }
        catch { Close(handle); throw; }
    }

    public string AcquireToken(long offset, int size, bool get)
    {
        if (handle == 0 || quarantined || offset < 0 || size <= 0 || size > Capacity - offset)
            throw new InvalidOperationException("Invalid cuObject window.");
        var address = (nint)checked((nuint)Address + (nuint)offset);
        int status = Acquire(handle, address, (nuint)size, get ? 1 : 0, out var token, out var length);
        if (status != 0 || token == 0 || length is 0 or > 8192)
            throw new InvalidDataException($"cuObject registration or token failure at stage {status}.");
        return Marshal.PtrToStringUTF8(token, (int)length)!;
    }

    public void ReleaseToken()
    {
        if (Release(handle) != 0) throw new IOException("cuObject deregistration failed.");
    }

    public void Store(byte[] source, int count) => Marshal.Copy(source, 0, Address, count);
    public void Load(byte[] destination, int count) => Marshal.Copy(Address, destination, 0, count);
    public void Quarantine()
    {
        if (quarantined) return;
        quarantined = true;
        Retained.Add(this);
    }

    public void Dispose()
    {
        if (quarantined || handle == 0) return;
        Close(handle);
        handle = 0;
        if (!Cuda) NativeMemory.AlignedFree((void*)Address);
        GC.KeepAlive(owner);
    }

    [LibraryImport("s3sharp_cuobject", EntryPoint = "cuo_open")]
    private static partial int Open(out nint handle);
    [LibraryImport("s3sharp_cuobject", EntryPoint = "cuo_acquire")]
    private static partial int Acquire(nint handle, nint address, nuint size, int get, out nint token, out nuint length);
    [LibraryImport("s3sharp_cuobject", EntryPoint = "cuo_release")]
    private static partial int Release(nint handle);
    [LibraryImport("s3sharp_cuobject", EntryPoint = "cuo_close")]
    private static partial void Close(nint handle);
}
