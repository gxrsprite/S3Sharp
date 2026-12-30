#include <cuobjclient.h>
#include <sys/mman.h>
#include <cstring>
#include <memory>

namespace {
struct Window {
    CUObjOps_t ops{};
    cuObjClient client{ops, CUOBJ_PROTO_RDMA_DC_V1};
    void* registered = nullptr;
    char* token = nullptr;
};
}

// The caller serializes operations and retains the mapping until release succeeds.
extern "C" int cuo_open(Window** out) noexcept {
    *out = nullptr;
    try { *out = new Window; return 0; }
    catch (...) { return 1; }
}

extern "C" int cuo_acquire(Window* w, void* address, size_t size, int get,
                            const char** token, size_t* length) noexcept {
    *token = nullptr;
    *length = 0;
    if (!w || !address || !size || w->registered) return 1;
    try {
        if (w->client.cuMemObjGetDescriptor(address, size) != CU_OBJ_SUCCESS) return 2;
        w->registered = address;
        if (w->client.cuMemObjGetRDMAToken(address, size, 0, get ? CUOBJ_GET : CUOBJ_PUT,
                                          &w->token) != CU_OBJ_SUCCESS || !w->token) return 3;
        *token = w->token;
        *length = std::strlen(w->token);
        return 0;
    } catch (...) { return 4; }
}

extern "C" int cuo_release(Window* w) noexcept {
    try {
        if (w->token && w->client.cuMemObjPutRDMAToken(w->token) != CU_OBJ_SUCCESS) return 1;
        w->token = nullptr;
        if (w->registered && w->client.cuMemObjPutDescriptor(w->registered) != CU_OBJ_SUCCESS) return 2;
        w->registered = nullptr;
        return 0;
    } catch (...) { return 3; }
}

extern "C" void cuo_close(Window* w) noexcept { delete w; }
