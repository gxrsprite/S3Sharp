# S3Sharp.RustFSRdma 和 S3Sharp.RustFSRdma.ILGPU

本扩展实现 [RustFS 1.1.0 的 S3 over RDMA 协议](https://github.com/rustfs/rustfs/blob/1.1.0/docs/operations/nixl-s3-over-rdma.md)。RDMA 模式依赖服务端识别 `x-rustfs-nixl-*` 请求头并返回传输回执。仅支持标准 S3 API 的端点请使用核心库 `S3Sharp`。Auto 只允许在发布内存描述前回退 HTTP，不能用来探测未知服务端。

.NET 8 预览版。S3Sharp.RustFSRdma 依赖同版 S3Sharp。仅使用外部 CUDA 指针时无需 ILGPU。S3Sharp.RustFSRdma.ILGPU 额外引用 ILGPU 1.5.3。普通 HTTP 不加载 NIXL。NIXL 和 CUDA 路径需要 Linux x64、匹配的原生库与支持 RDMA 的 RustFS。主包包含 C++ 桥接源码。仅在打包时找到 libs3sharp_nixl.so 才会附带 Linux x64 二进制库。NIXL、UCX 和 CUDA 由运行环境提供。

## Windows x64 DLL

[NVIDIA NIXL 官方支持范围](https://docs.nvidia.com/nixl/getting-started/quick-start/)目前仅含 Linux。Windows 桥接 DLL 提供实验性的 C ABI 适配，运行真实 RDMA 还需要自行提供兼容的 Windows NIXL 1.5.2 C API 和 UCX 后端。包内没有该后端。仅使用普通 HTTP 或 ILGPU CPU 中转无需安装它。

在仓库根目录运行以下命令，需要 Visual Studio C++ x64 工具和 CMake。

```powershell
cmake -S native/s3sharp_nixl -B artifacts/native/win-x64 -A x64
cmake --build artifacts/native/win-x64 --config Release
dotnet test tests/S3Sharp.RustFSRdma.Tests -c Release -f net8.0
```

打包时从 `artifacts/native/win-x64/Release` 读取 `s3sharp_nixl.dll`，放入 `runtimes/win-x64/native/`。将受信任的 `nixl_capi.dll` 和依赖放在桥接 DLL 同目录。接口依据为 [NIXL 1.5.2 wrapper.h](https://github.com/houseme/nixl/blob/cc636c83f13d692e85b67e55aed092413d16fb41/src/bindings/rust/wrapper.h)，两端须共用动态 CRT（Release /MD）以释放 metadata。Windows CUDA 驱动使用系统的 `nvcuda.dll`，直接写入仍要求后端支持 VRAM 和 GPUDirect。

缺少后端或导出符号时，Require 在发布描述前失败，Auto 的主机内存传输可回退 HTTP。部署后新增后端请重启进程。检查返回的 TransferPath，HTTP 成功不能证明 RDMA 可用。

对照 RdmaSharp（ff848f3c）的 `native/networkdirect_shim`，其 Windows NetworkDirect 接口传递远程内存地址、长度和 token，并管理独立连接。RustFS 需要 NIXL agent 的 metadata，不能直接用 `yrdma_networkdirect.dll` 替换后端。

参考 RdmaSharp 的后端探测方式，可在应用启动时主动注册并注销一页主机内存。探测不发送 S3 请求，也不验证跨机 RoCE、显存或完整窗口容量。注销失败会抛出 IOException，应停止使用该进程。

```csharp
var probe = S3Sharp.RustFSRdma.RdmaNative.ProbeHostRegistration();
if (!probe.Available)
    Console.Error.WriteLine($"{probe.Failure} {probe.Detail}");
```

## 使用已有显卡地址

下面的函数可放进现有 C# 项目。参数 devicePointer 是本进程中的 CUDA device pointer。capacity、destinationOffset、offset、length 全部以字节计。调用方保留显存所有权。

```csharp
using System.Runtime.InteropServices;
using S3Sharp.Options;
using S3Sharp.RustFSRdma;

static async Task<TransferResult> ReceiveImageAsync(
    S3ClientOptions settings, Uri trustedOrigin, nint devicePointer, long capacity,
    int deviceOrdinal, SafeHandle allocationOwner, Func<IDisposable> bindCudaContext,
    string bucket, string key, CancellationToken ct)
{
    await using var client = new RdmaObjectClient(settings, new RdmaOptions
    {
        Mode = RdmaMode.Require,
        TrustedEndpoint = trustedOrigin,
        UcxDevices = "mlx5_0"
    });
    var target = CudaDeviceBuffer.FromSafeHandle(devicePointer, capacity, deviceOrdinal,
        bindCudaContext, allocationOwner);
    return await client.GetToCudaPointerAsync(bucket, key, target,
        destinationOffset: 0, offset: 0, length: null, cancellationToken: ct);
}
```

- trustedOrigin 取自受控配置，必须和 settings.Endpoint 一致，使用根地址和 path-style。默认校验证书。仅在隔离实验网使用 AllowPlaintext=true。禁止把可被任意用户控制的 URL 作为授权目标。
- allocationOwner 必须是真正控制显存生命周期的 SafeHandle。库在注册前 DangerousAddRef，注销后 DangerousRelease。若业务使用池或 C++ 分配器，改用 `new CudaDeviceBuffer(ptr, capacity, ordinal, bindContext, acquireLease)`。acquireLease 返回 IDisposable，在 Dispose 前禁止显存回池、释放、重分配、重置上下文或启动并发读写。调用方从启动异步操作前就要保证地址有效，直到整个 Task 结束。
- bindContext 在执行注册和注销的线程上分别调用，必须将拥有这块显存的 CUDA context 设为 current，返回的 IDisposable 在同一线程恢复原上下文。不要跨 await 假设线程不变。上下文也要由租约保护。普通主机地址、跨进程裸地址、统一内存和无法通过驱动范围检查的分配均不支持。
- 例如读取对象从 1024 起的 4096 字节到显存起点后 256 字节，传 destinationOffset: 256, offset: 1024, length: 4096。长度省略时按 HEAD 的剩余长度检查。先验证声明边界，再核对实际 CUDA 分配、设备及上下文。无效指针在 NIXL 请求发出前失败。
- 成功返回 NixlCuda 表示描述指向 VRAM，已收到回执并对当前 CUDA context 做可见性同步。UCX 内部是否中转仍需硬件计数和跟踪证明。异常时不要消费部分数据。IsQuarantined 为 true 时保留显存、租约和上下文直到进程退出，不得再次使用该分配或手动释放。生产建议在独立进程中管理注册，出现不确定状态后停止新请求并受控重启。
- 传输的是对象原始字节。JPEG、PNG 需要另外解码，原始图像需调用方提供像素格式、行距和尺寸。

## ILGPU 调用

```csharp
using ILGPU;
using ILGPU.Runtime;
using ILGPU.Runtime.Cuda;
using S3Sharp.RustFSRdma;
using S3Sharp.RustFSRdma.ILGPU;

// client 为上述 RdmaObjectClient。上下文必须比所有操作和缓冲区活得更久。
using var context = Context.Create(b => b.Cuda());
using var gpu = context.CreateCudaAccelerator(0);
using var image = await client.GetToCudaDirectAsync("images", "frame.raw", gpu,
    maxBytes: 64L * 1024 * 1024);
var view = image.Buffer.View; // 在 image 释放前提交并完成消费 kernel
```

已有 ILGPU 分配可将 buffer.NativePtr、buffer.LengthInBytes、gpu.DeviceId 传给 CudaDeviceBuffer，绑定使用 () => gpu.BindScoped()，租约由业务内存池提供。需要中转时用 `await client.GetToAcceleratorAsync(bucket, key, buffer)`，按块拷到已有 buffer。Off 模式下只需 HTTP 和 ILGPU。直写方法不自动改成主机中转。

## 流读写

```csharp
await using var client = new RdmaObjectClient(settings, new RdmaOptions
{
    Mode = RdmaMode.Auto, TrustedEndpoint = trustedOrigin, WindowBytes = 16 << 20
});
var put = await client.PutFromAsync(bucket, key, input, input.Length - input.Position);
var get = await client.GetToAsync(bucket, key, output, offset: 0, length: 4096);
Console.WriteLine($"{get.Path} {get.Bytes} {get.FallbackReason}");
```

默认 Off。Auto 在低于阈值或本地原生能力缺失时提前选 HTTP。Require 缺少能力直接失败。NIXL 注册信息一经发送，任何模式都不会重放为 HTTP。一个客户端串行使用一个主机窗口，建议长期复用并 await DisposeAsync。窗口 5 MiB 到 1 GiB，最多 10000 片。RDMA 上传全部使用 multipart。提交结果不明抛 CommitUnknownException，按 UploadId、版本和内容对账。下载异常时流可能已有部分数据，文件应先写临时文件再改名。不要记录 Authorization 和 x-rustfs-nixl-*。NIXL 模式不支持代理、自定义 HTTP 传输或虚拟主机寻址。

## 构建 NIXL 桥

安装与 RustFS 1.1.0 匹配的 NIXL 1.5.2、UCX 和开发头文件。在源码目录执行下列命令。NuGet 解压后将路径 native/s3sharp_nixl 改为 native-source。

```bash
export NIXL_PREFIX=/opt/nvidia/nvda_nixl
lib="$NIXL_PREFIX/lib"
test -f "$lib/libnixl.so" || lib="$lib/x86_64-linux-gnu"
export NIXL_PLUGIN_DIR="$lib/plugins"
src=native/s3sharp_nixl
out=artifacts/native/linux-x64/Release
cmake -S "$src" -B "$out" -DCMAKE_BUILD_TYPE=Release
cmake --build "$out" -j2
export LD_LIBRARY_PATH="$PWD/$out:$lib${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}"
ldd "$out/libs3sharp_nixl.so"
```

检查 libplugin_UCX.so、memlock、NIXL 启用日志及设备。GPU 侧须使用支持 CUDA 的 UCX，不能照抄仅含 rc,self 的 CPU 配置。NIXL 1.5.2 的 [C++ API](https://github.com/houseme/nixl/blob/cc636c83f13d692e85b67e55aed092413d16fb41/src/api/cpp/nixl.h) 与 [RustFS 传输约定](https://github.com/rustfs/rustfs/blob/1.1.0/docs/operations/nixl-s3-over-rdma.md) 是本实现的接口依据。[CUDA Driver API](https://docs.nvidia.com/cuda/cuda-driver-api/group__CUDA__TYPES.html) 定义了指针属性和写入可见性范围。从源码重新打包时，在 Linux 构建后核对 .so 已包含在包的 runtimes/linux-x64/native 中。
