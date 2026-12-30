# S3Sharp.RustFSRdma 和 S3Sharp.RustFSRdma.ILGPU

**RustFS RDMA is supported on Linux x64 only.** Targets .NET 8, 9, 10 and 11. Choose NIXL/UCX or NVIDIA cuObject to match the RustFS server build. Windows and macOS do not support this RDMA path. Direct CUDA downloads are experimental.

**RustFS RDMA 仅支持 Linux x64。** 两个包均分别编译为 `net8.0`、`net9.0`、`net10.0` 和 `net11.0`。Windows 和 macOS 可使用 `S3Sharp` 的普通 HTTP 传输。仓库内的 Windows 实验桥仅供开发测试，正式 NuGet 包不提供 Windows RDMA 支持。

## 安装与运行条件

| NuGet 包 | 版本 | 用途 |
|---|---|---|
| [`S3Sharp`](https://www.nuget.org/packages/S3Sharp/) | 1.1.0 | 核心 S3 客户端和签名 |
| [`S3Sharp.RustFSRdma`](https://www.nuget.org/packages/S3Sharp.RustFSRdma/) | 1.2.0 | 主机内存传输和外部 CUDA 缓冲区 |
| [`S3Sharp.RustFSRdma.ILGPU`](https://www.nuget.org/packages/S3Sharp.RustFSRdma.ILGPU/) | 1.2.0 | ILGPU 中转和实验性显存直写 |

仅使用主机内存或外部 CUDA 指针时安装 RDMA 主包。

```bash
dotnet add package S3Sharp.RustFSRdma --version 1.2.0
```

使用 ILGPU 时只需安装下面的适配器，它会引入主包和 [ILGPU 1.5.3](https://www.nuget.org/packages/ILGPU/)。

```bash
dotnet add package S3Sharp.RustFSRdma.ILGPU --version 1.2.0
```

## 后端选择与大文件

1.2.0 新增 NVIDIA cuObject 和超过 4 GiB 的流式分片上传。两个扩展使用同一个 `RdmaObjectClient`。先确认服务端构建和运行时配置，再选择后端。预编译的 RustFS 如果已包含所需功能，无需自行重编。

| 传输 | Mode | Backend | 依赖和回执 |
|---|---|---|---|
| 普通 HTTP | `Off`（默认） | 忽略 | 无需原生桥 |
| RustFS NIXL | `Require` 或 `Auto` | `Nixl`（默认） | [NIXL](https://github.com/rustfs/rustfs/blob/1.1.0/docs/operations/nixl-s3-over-rdma.md)、UCX 和插件，使用 `x-rustfs-nixl-*` |
| RustFS cuObject | `Require` 或 `Auto` | `CuObject` | 服务端 [libcuobjserver.so.2](https://developer.download.nvidia.com/compute/cuda/repos/ubuntu2204/x86_64/)，使用 `x-amz-rdma-token` |

```csharp
// settings 使用可信的路径式端点，禁用代理。明文 HTTP 仅限隔离实验环境。
await using var client = new RdmaObjectClient(settings, new RdmaOptions
{
    Mode = RdmaMode.Require,
    Backend = RdmaBackend.CuObject,
    TrustedEndpoint = settings.Endpoint,
    WindowBytes = 64 * 1024 * 1024
});
await using var input = File.OpenRead(sourceFile);
await client.PutFromAsync(bucket, key, input, input.Length);
await using var output = File.Create(temporaryFile);
var result = await client.GetToAsync(bucket, key, output);
```

模式和后端在构造客户端时确定。同一请求不会混用或轮询两种后端。通过 `result.Path` 和 `FallbackReason` 判断实际传输路径。验收使用 `Require`。两种 RDMA 都校验服务端的状态和传输字节数。cuObject 只注册当前窗口，收到确认后归还令牌并注销。回执不明确时隔离窗口并停用该客户端，不重放请求。

文件长度、Range 和显存偏移使用 64 位字节数。HTTP 超过窗口时也分片上传。默认 16 MiB 窗口最多上传 156.25 GiB，64 MiB 对应 625 GiB，仍受服务端限制。大文件应使用流，下载到临时文件，关闭并校验后再改名。

## 构建和部署 cuObject

Linux x64 客户端需安装 `libcuobjclient.so.1`、`libcufile.so.0`、`libcufile_rdma.so.1`、RDMA 驱动及相应 provider。验证环境使用 cuObject client 1.4.0.109、cuFile 1.20.1.14 和 CUDA 13.5.76 头文件。设置 `CUDA_HOME` 指向含 cuobjclient.h、cufile.h、cuda.h 和客户端库的 SDK，分开安装时用 `-DCMAKE_PREFIX_PATH="/prefix1;/prefix2"` 指定多个前缀。

```bash
cmake -S native/s3sharp_cuobject -B artifacts/native/linux-x64/cuobject -DCMAKE_BUILD_TYPE=Release
cmake --build artifacts/native/linux-x64/cuobject
export CUOBJ_ENV_PATH_JSON=/etc/cuobject/client.json
```

启动进程前将配置文件中的示例地址换成本机 RDMA IP，并检查 DC 支持、锁页额度和设备权限。

```json
{"properties":{"rdma_dev_addr_list":["192.0.2.10"],"rdma_peer_type":"dmabuf"}}
```

打包前至少构建一个 Linux 桥。可通过 `-p:CuObjectBridge=...`、`-p:NixlBridge=...` 指定文件，核对主包 `runtimes/linux-x64/native/` 下有需要的 `libs3sharp_cuobject.so` 或 `libs3sharp_nixl.so`。第三方运行库需另行安装。HTTP 和 NIXL 不加载 cuObject SDK。

## 1.2.0 验证范围

Linux x64、.NET 8 和 RoCE 环境下，使用本次发布前的覆盖版源码构建 Smoke。每种模式分别上传 4 GiB 加 4093 字节的随机文件，64 MiB 窗口共 65 片。整对象读回校验 SHA-256，另在 2 GiB 和 4 GiB 边界各跨界读取 17 字节。

| 传输模式 | 上传、下载与 Range | ILGPU CPU 中转下载 |
|---|---|---|
| HTTP（Off） | 通过 | 未运行 |
| NIXL/UCX（Require） | 通过 | 通过 |
| cuObject（Require） | 通过 | 通过 |

两条 RDMA 路径均观察到网卡硬件计数增长。此次验证不涉及吞吐对比、生产并发或 GPU 显存直传。RustFS 后台曾报告临时桶的 heal 任务失败，原因待查。

## 1.1.0 验证范围

Linux x64、.NET 8、RustFS 1.1.0、NIXL 1.5.2 和 UCX 1.23.0 环境下，源码和独立 NuGet 消费项目均通过主机内存 RoCE v2 及 ILGPU CPU 中转测试，覆盖分片上传、完整下载和 Range 下载。CUDA 显存直写尚未经 GPU 实机验证。

## 检查本机注册能力

探测会注册并注销一页主机内存，不发送 S3 请求。成功仅说明本机能注册内存，跨机 RoCE 还需检查 UCX 传输路径及网卡计数。注销失败时应停止使用该进程。探测 cuObject 请传入 RdmaBackend.CuObject。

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
- 例如读取对象从 1024 起的 4096 字节到显存起点后 256 字节，传 destinationOffset: 256, offset: 1024, length: 4096。长度省略时按 HEAD 的剩余长度检查。先验证声明边界，再核对实际 CUDA 分配、设备及上下文。无效指针在 RDMA 请求发出前失败。
- 成功返回 NixlCuda 或 CuObjectCuda 表示描述指向 VRAM，已收到回执并对当前 CUDA context 做可见性同步。底层是否中转仍需硬件计数和跟踪证明。异常时不要消费部分数据。IsQuarantined 为 true 时保留显存、租约和上下文直到进程退出，不得再次使用该分配或手动释放。生产建议在独立进程中管理注册，出现不确定状态后停止新请求并受控重启。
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

默认 Off。Auto 在低于阈值或本地原生能力缺失时提前选 HTTP。Require 缺少能力直接失败。RDMA 注册信息或令牌一经发送，任何模式都不会重放为 HTTP。一个客户端串行使用一个主机窗口，建议长期复用并 await DisposeAsync。窗口 5 MiB 到 1 GiB，最多 10000 片。RDMA 上传全部使用 multipart。提交结果不明抛 CommitUnknownException，按 UploadId、版本和内容对账。下载异常时流可能已有部分数据，文件应先写临时文件再改名。不要记录 Authorization、x-amz-rdma-token 和 x-rustfs-nixl-*。RDMA 模式不支持代理、自定义 HTTP 传输或虚拟主机寻址。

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
