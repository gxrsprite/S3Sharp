using System.Runtime.InteropServices;

namespace S3Sharp.RustFSRdma;

public enum RdmaMode { Off, Auto, Require }
public enum RdmaBackend { Nixl, CuObject }
public enum TransferPath { Http, NixlHost, NixlCuda, CuObjectHost, CuObjectCuda }

public readonly record struct HostRegistrationProbe(bool Available, string? Failure, string? Detail);

public static class RdmaNative
{
    /// <summary>Register and release a local DRAM page without sending S3 requests.
    /// Success does not establish remote connectivity, RoCE transport or GPU support.</summary>
    public static HostRegistrationProbe ProbeHostRegistration(string ucxDevices = "") =>
        ProbeHostRegistration(RdmaBackend.Nixl, ucxDevices);

    public static HostRegistrationProbe ProbeHostRegistration(RdmaBackend backend, string ucxDevices = "")
    {
        if (!Enum.IsDefined(backend)) throw new ArgumentOutOfRangeException(nameof(backend));
        ArgumentNullException.ThrowIfNull(ucxDevices);
        try
        {
            if (backend == RdmaBackend.CuObject)
            {
                using var cu = new CuObjectWindow(4096);
                try { cu.AcquireToken(0, 4096, true); }
                finally
                {
                    try { cu.ReleaseToken(); }
                    catch { cu.Quarantine(); throw; }
                }
                return new(true, null, null);
            }
            using var window = new NixlWindow(4096, ucxDevices);
            return new(true, null, null);
        }
        catch (Exception e) when (e is NotSupportedException or DllNotFoundException or
            EntryPointNotFoundException or BadImageFormatException or InvalidDataException or IOException)
        {
            return new(false, e.GetType().Name, e.Message);
        }
    }
}

public sealed record RdmaOptions
{
    public RdmaBackend Backend { get; init; } = RdmaBackend.Nixl;
    public RdmaMode Mode { get; init; } = RdmaMode.Off;
    public Uri? TrustedEndpoint { get; init; }
    public bool AllowPlaintext { get; init; }
    public int WindowBytes { get; init; } = 16 * 1024 * 1024;
    public long ThresholdBytes { get; init; } = 1024 * 1024;
    public string UcxDevices { get; init; } = "";
}

public sealed record TransferResult(long Bytes, TransferPath Path, string? ETag,
    string? VersionId = null, string? FallbackReason = null);

public sealed class CommitUnknownException(string uploadId, Exception inner)
    : IOException("Multipart completion was sent. Reconcile the object before retrying.", inner)
{
    public string UploadId { get; } = uploadId;
}

internal interface IWindow : IDisposable
{
    string Agent { get; }
    string Metadata { get; }
    nint Address { get; }
    int Device { get; }
    bool Cuda { get; }
    long Capacity { get; }
    void Store(byte[] source, int count);
    void Load(byte[] destination, int count);
    string AcquireToken(long offset, int size, bool get) => throw new NotSupportedException();
    void ReleaseToken() => throw new NotSupportedException();
    void Quarantine();
}

// No finalizer. An ambiguous exchange must keep the agent and its mapping
// alive even after the client is disposed.
internal sealed partial class NixlWindow : IWindow
{
    private nint handle;
    private readonly object? owner;
    private static readonly System.Collections.Concurrent.ConcurrentBag<NixlWindow> Retained = new();
    public string Agent { get; } = "s3sharp-" + Guid.NewGuid().ToString("N");
    public string Metadata { get; }
    public nint Address { get; }
    public int Device { get; }
    public bool Cuda => owner != null;
    public long Capacity { get; }
    private bool quarantined;

    public NixlWindow(long size, string devices, nint cudaPointer = 0, int device = 0, object? owner = null)
    {
        if (!(OperatingSystem.IsLinux() || OperatingSystem.IsWindows()) || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("The NIXL bridge requires Linux or Windows x64.");
        if (size <= 0 || (cudaPointer == 0) != (owner == null) || device < 0)
            throw new ArgumentException("Invalid NIXL allocation.");
        this.owner = owner;
        Capacity = size;
        Device = device;
        int code = Open(Agent, devices, cudaPointer, size, device, out handle, out var addr,
            out var md, out var length);
        if (code == 7) throw new DllNotFoundException("Cannot load nixl_capi.dll beside s3sharp_nixl.dll. Check its dependencies and the Windows x64 NIXL provider.");
        if (code == 8) throw new EntryPointNotFoundException("nixl_capi.dll lacks required NIXL 1.5.2 exports.");
        if (code != 0) throw new NotSupportedException($"NIXL registration failed at stage {code}.");
        try
        {
            Address = addr;
            if (length is <= 0 or > 1048576 || md == 0 || Address == 0)
                throw new InvalidDataException("Invalid NIXL registration metadata.");
            var bytes = new byte[length];
            Marshal.Copy(md, bytes, 0, length);
            Metadata = Convert.ToBase64String(bytes);
        }
        catch { Dispose(); throw; }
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
        if (Close(handle) != 0)
        {
            Quarantine();
            throw new IOException("NIXL deregistration failed. Allocation quarantined.");
        }
        handle = 0;
        GC.KeepAlive(owner);
    }

    [LibraryImport("s3sharp_nixl", EntryPoint = "s3n_open_v1", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Open(string agent, string devices, nint pointer, long size,
        int device, out nint handle, out nint address, out nint metadata, out int length);
    [LibraryImport("s3sharp_nixl", EntryPoint = "s3n_close_v1")]
    private static partial int Close(nint handle);
}
