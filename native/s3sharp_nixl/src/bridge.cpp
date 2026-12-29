#include <nixl.h>
#include <cstdlib>
#include <cstdint>
#include <climits>
#include <memory>

namespace {
struct Window {
    std::unique_ptr<void, decltype(&std::free)> host{nullptr, &std::free};
    nixl_reg_dlist_t list;
    nixl_opt_args_t args{};
    nixl_blob_t metadata;
    nixlAgent agent;

    static nixlAgentConfig config() {
        nixlAgentConfig c{};
        c.useProgThread = true;
        c.pthrDelay = 50;
        c.syncMode = nixl_thread_sync_t::NIXL_THREAD_SYNC_STRICT;
        return c;
    }
    Window(const char* name, bool cuda)
        : list(cuda ? VRAM_SEG : DRAM_SEG), agent(name, config()) {}
};
}

// The caller binds the CUDA context and retains the allocation throughout.
extern "C" int s3n_open_v1(const char* name, const char* devices, void* cuda,
    int64_t size, int device, void** out, void** address, const char** md, int* length) noexcept {
    if (!name || !devices || !out || !address || !md || !length || size <= 0 || device < 0) return 1;
    *out = nullptr;
    try {
        auto w = std::make_unique<Window>(name, cuda != nullptr);
        nixl_b_params_t params;
        if (*devices) params["device_list"] = devices;
        nixlBackendH* backend = nullptr;
        if (w->agent.createBackend("UCX", params, backend) != NIXL_SUCCESS) return 2;
        w->args.backends.push_back(backend);
        void* ptr = cuda;
        if (!ptr) {
            if (posix_memalign(&ptr, 4096, size)) return 3;
            w->host.reset(ptr);
        }
        w->list.addDesc(nixlBlobDesc(reinterpret_cast<uintptr_t>(ptr), size, device, ""));
        if (w->agent.registerMem(w->list, &w->args) != NIXL_SUCCESS) return 4;
        if (w->agent.getLocalMD(w->metadata) != NIXL_SUCCESS ||
            w->metadata.empty() || w->metadata.size() > INT_MAX) {
            w->agent.deregisterMem(w->list, &w->args);
            return 5;
        }
        *address = ptr;
        *md = w->metadata.data();
        *length = static_cast<int>(w->metadata.size());
        *out = w.release();
        return 0;
    } catch (...) { return 6; }
}

extern "C" int s3n_close_v1(void* handle) noexcept {
    try {
        auto w = static_cast<Window*>(handle);
        if (!w || w->agent.deregisterMem(w->list, &w->args) != NIXL_SUCCESS) return 1;
        delete w;
        return 0;
    } catch (...) { return 2; }
}
