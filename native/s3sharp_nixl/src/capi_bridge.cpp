// NIXL 1.5.2 ABI: houseme/nixl cc636c83, src/bindings/rust/wrapper.h.
// The provider and this bridge must use the same dynamic CRT (metadata uses malloc).
#include <cstdint>
#include <cstdlib>
#include <climits>
#include <memory>
#ifdef _WIN32
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <string>
#define EXPORT extern "C" __declspec(dllexport)
#else
#include <dlfcn.h>
#define EXPORT extern "C"
#endif

namespace {
struct Config {
    bool progress = true, listen = false;
    int port = 0, sync = 1; // strict
    unsigned workers = 1;
    uint64_t progressDelay = 50, listenDelay = 100000;
    bool telemetry = false;
};
static_assert(sizeof(Config) == 40 && sizeof(void*) == 8);

#ifdef _WIN32
HMODULE provider() {
    // Resolve dependencies relative to this DLL, never the current directory.
    HMODULE self{};
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS |
            GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
            reinterpret_cast<LPCWSTR>(&provider), &self)) return nullptr;
    std::wstring path(32768, 0);
    auto n = GetModuleFileNameW(self, path.data(), static_cast<DWORD>(path.size()));
    if (!n || n >= path.size()) return nullptr;
    path.resize(n);
    path.replace(path.find_last_of(L'\\') + 1, std::wstring::npos, L"nixl_capi.dll");
    return LoadLibraryExW(path.c_str(), nullptr,
        LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
}
#else
// Exercise this ABI against the official Linux runtime in integration tests.
void* provider() { return dlopen("libnixl_capi.so", RTLD_NOW | RTLD_LOCAL); }
#endif

struct Api {
    decltype(provider()) module = provider();
    template<class F> F resolve(const char* name) {
#ifdef _WIN32
        return module ? reinterpret_cast<F>(GetProcAddress(module, name)) : nullptr;
#else
        return module ? reinterpret_cast<F>(dlsym(module, name)) : nullptr;
#endif
    }
#define ENTRY(name, ...) int (*name)(__VA_ARGS__) = resolve<decltype(name)>("nixl_capi_" #name)
    ENTRY(create_configured_agent, const char*, const Config*, void**);
    ENTRY(destroy_agent, void*);
    ENTRY(create_params, void**);
    ENTRY(params_add, void*, const char*, const char*);
    ENTRY(destroy_params, void*);
    ENTRY(create_backend, void*, const char*, void*, void**);
    ENTRY(destroy_backend, void*);
    ENTRY(create_opt_args, void**);
    ENTRY(opt_args_add_backend, void*, void*);
    ENTRY(destroy_opt_args, void*);
    ENTRY(create_reg_dlist, int, void**);
    ENTRY(reg_dlist_add_desc, void*, uintptr_t, size_t, uint64_t, const void*, size_t);
    ENTRY(destroy_reg_dlist, void*);
    ENTRY(register_mem, void*, void*, void*);
    ENTRY(deregister_mem, void*, void*, void*);
    ENTRY(get_local_md, void*, void**, size_t*);
#undef ENTRY
    bool ready() const {
        return create_configured_agent && destroy_agent && create_params && params_add &&
            destroy_params && create_backend && destroy_backend && create_opt_args &&
            opt_args_add_backend && destroy_opt_args && create_reg_dlist && reg_dlist_add_desc &&
            destroy_reg_dlist && register_mem && deregister_mem && get_local_md;
    }
};

struct Window {
    const Api& api;
    void *agent{}, *params{}, *backend{}, *args{}, *list{}, *host{}, *metadata{};
    explicit Window(const Api& a) : api(a) {}
    ~Window() {
        if (list) api.destroy_reg_dlist(list);
        if (args) api.destroy_opt_args(args);
        if (backend) api.destroy_backend(backend);
        if (params) api.destroy_params(params);
        if (agent) api.destroy_agent(agent);
        std::free(metadata);
#ifdef _WIN32
        _aligned_free(host);
#else
        std::free(host);
#endif
    }
};
}

EXPORT int s3n_open_v1(const char* name, const char* devices, void* cuda, int64_t size,
    int device, void** out, void** address, const char** md, int* length) noexcept {
    if (!out || !address || !md || !length) return 1;
    *out = *address = nullptr;
    *md = nullptr;
    *length = 0;
    if (!name || !devices || size <= 0 || device < 0) return 1;
    try {
        static const Api api;
        if (!api.module) return 7;
        if (!api.ready()) return 8;
        auto w = std::make_unique<Window>(api);
        Config config;
        if (api.create_configured_agent(name, &config, &w->agent) ||
            api.create_params(&w->params) ||
            (*devices && api.params_add(w->params, "device_list", devices)) ||
            api.create_backend(w->agent, "UCX", w->params, &w->backend) ||
            api.create_opt_args(&w->args) || api.opt_args_add_backend(w->args, w->backend))
            return 2;
        if (!cuda) {
#ifdef _WIN32
            w->host = _aligned_malloc(size, 4096);
            if (!w->host) return 3;
#else
            if (posix_memalign(&w->host, 4096, size)) return 3;
#endif
        }
        void* ptr = cuda ? cuda : w->host;
        if (api.create_reg_dlist(cuda ? 1 : 0, &w->list) ||
            api.reg_dlist_add_desc(w->list, reinterpret_cast<uintptr_t>(ptr), size, device, nullptr, 0) ||
            api.register_mem(w->agent, w->list, w->args)) return 4;
        size_t bytes = 0;
        if (api.get_local_md(w->agent, &w->metadata, &bytes) || !w->metadata || !bytes || bytes > INT_MAX) {
            api.deregister_mem(w->agent, w->list, w->args);
            return 5;
        }
        *md = static_cast<const char*>(w->metadata);
        *length = static_cast<int>(bytes);
        *address = ptr;
        *out = w.release();
        return 0;
    } catch (...) { return 6; }
}

EXPORT int s3n_close_v1(void* handle) noexcept {
    auto w = static_cast<Window*>(handle);
    if (!w || w->api.deregister_mem(w->agent, w->list, w->args)) return 1;
    delete w;
    return 0;
}
