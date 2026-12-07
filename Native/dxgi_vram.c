// dxgi_vram.c - Lightweight DXGI 1.4 IDXGIAdapter3 local/non-local VRAM query for EngineFixes.
//
// Uses dynamic LoadLibraryW(L"dxgi.dll") + manual COM vtable definitions (verified against
// Windows SDK 10.0.26100.0 shared/dxgi.h and dxgi1_4.h) so EngineFixesNative.dll links only
// kernel32.dll with zero extra SDK link libraries and zero msvcrt.dll imports.

#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stdint.h>
#include <string.h>

#define EF_EXPORT __declspec(dllexport)
#define EF_DXGI_ADAPTER_FLAG_REMOTE   0x1u
#define EF_DXGI_ADAPTER_FLAG_SOFTWARE 0x2u
#define EF_DXGI_ADAPTER_FLAG_SKIP     (EF_DXGI_ADAPTER_FLAG_REMOTE | EF_DXGI_ADAPTER_FLAG_SOFTWARE)
#define EF_DXGI_TDR_BACKOFF_MS        5000ULL

typedef struct EfDxgiVideoMemoryInfo {
    uint64_t Budget;
    uint64_t CurrentUsage;
    uint64_t AvailableForReservation;
    uint64_t CurrentReservation;
} EfDxgiVideoMemoryInfo;

typedef struct EfDxgiAdapterDesc1 {
    WCHAR  Description[128];
    UINT   VendorId;
    UINT   DeviceId;
    UINT   SubSysId;
    UINT   Revision;
    SIZE_T DedicatedVideoMemory;
    SIZE_T DedicatedSystemMemory;
    SIZE_T SharedSystemMemory;
    LUID   AdapterLuid;
    UINT   Flags;
} EfDxgiAdapterDesc1;

_Static_assert(sizeof(EfDxgiAdapterDesc1) == 312u, "EfDxgiAdapterDesc1 size mismatch vs x64 DXGI_ADAPTER_DESC1");

typedef struct EfDxgiFactory1Vtbl {
    HRESULT (STDMETHODCALLTYPE *QueryInterface)(void *This, const GUID *riid, void **ppv);
    ULONG   (STDMETHODCALLTYPE *AddRef)(void *This);
    ULONG   (STDMETHODCALLTYPE *Release)(void *This);
    void   *SetPrivateData;
    void   *SetPrivateDataInterface;
    void   *GetPrivateData;
    void   *GetParent;
    void   *EnumAdapters;
    void   *MakeWindowAssociation;
    void   *GetWindowAssociation;
    void   *CreateSwapChain;
    void   *CreateSoftwareAdapter;
    HRESULT (STDMETHODCALLTYPE *EnumAdapters1)(void *This, UINT Adapter, void **ppAdapter);
    BOOL    (STDMETHODCALLTYPE *IsCurrent)(void *This);
} EfDxgiFactory1Vtbl;

typedef struct EfDxgiFactory1 {
    const EfDxgiFactory1Vtbl *lpVtbl;
} EfDxgiFactory1;

typedef struct EfDxgiAdapter1Vtbl {
    HRESULT (STDMETHODCALLTYPE *QueryInterface)(void *This, const GUID *riid, void **ppv);
    ULONG   (STDMETHODCALLTYPE *AddRef)(void *This);
    ULONG   (STDMETHODCALLTYPE *Release)(void *This);
    void   *SetPrivateData;
    void   *SetPrivateDataInterface;
    void   *GetPrivateData;
    void   *GetParent;
    void   *EnumOutputs;
    void   *GetDesc;
    void   *CheckInterfaceSupport;
    HRESULT (STDMETHODCALLTYPE *GetDesc1)(void *This, EfDxgiAdapterDesc1 *pDesc);
} EfDxgiAdapter1Vtbl;

typedef struct EfDxgiAdapter1 {
    const EfDxgiAdapter1Vtbl *lpVtbl;
} EfDxgiAdapter1;

typedef struct EfDxgiAdapter3Vtbl {
    HRESULT (STDMETHODCALLTYPE *QueryInterface)(void *This, const GUID *riid, void **ppv);
    ULONG   (STDMETHODCALLTYPE *AddRef)(void *This);
    ULONG   (STDMETHODCALLTYPE *Release)(void *This);
    void   *SetPrivateData;
    void   *SetPrivateDataInterface;
    void   *GetPrivateData;
    void   *GetParent;
    void   *EnumOutputs;
    void   *GetDesc;
    void   *CheckInterfaceSupport;
    HRESULT (STDMETHODCALLTYPE *GetDesc1)(void *This, EfDxgiAdapterDesc1 *pDesc);
    void   *GetDesc2;
    void   *RegisterHardwareContentProtectionTeardownStatusEvent;
    void   *UnregisterHardwareContentProtectionTeardownStatus;
    HRESULT (STDMETHODCALLTYPE *QueryVideoMemoryInfo)(
        void *This,
        UINT node_index,
        UINT segment_group,
        EfDxgiVideoMemoryInfo *memory_info);
} EfDxgiAdapter3Vtbl;

typedef struct EfDxgiAdapter3 {
    const EfDxgiAdapter3Vtbl *lpVtbl;
} EfDxgiAdapter3;

typedef HRESULT (WINAPI *ef_CreateDXGIFactory1_t)(const GUID *riid, void **ppFactory);

static const GUID kEfIID_IDXGIFactory1 = {
    0x770aae78u, 0xf26fu, 0x4dbau, { 0xa8u, 0x29u, 0x25u, 0x3cu, 0x83u, 0xd1u, 0xb3u, 0x87u }
};
static const GUID kEfIID_IDXGIAdapter3 = {
    0x645967a4u, 0x1392u, 0x4310u, { 0xa7u, 0x98u, 0x80u, 0x53u, 0xceu, 0x3eu, 0x93u, 0xfdu }
};

static SRWLOCK         g_ef_dxgi_lock           = SRWLOCK_INIT;
static HMODULE         g_ef_dxgi_mod            = NULL;
static EfDxgiAdapter3 *g_ef_dxgi_adapter        = NULL;
static uint64_t        g_ef_dedicated_vram      = 0u;
static uint32_t        g_ef_cached_vendor_id    = 0u;
static uint32_t        g_ef_cached_device_id    = 0u;
static int             g_ef_dxgi_unavail_global = 0;
static int             g_ef_dxgi_unavail_target = 0;
static uint32_t        g_ef_unavail_vendor_id   = 0u;
static uint32_t        g_ef_unavail_device_id   = 0u;
static ULONGLONG       g_ef_dxgi_backoff_until  = 0ULL;

static int ef_acquire_dxgi_adapter_locked(uint32_t target_vendor_id, uint32_t target_device_id) {
    if (g_ef_dxgi_unavail_global)
        return 0;

    if (g_ef_dxgi_adapter) {
        if (g_ef_cached_vendor_id == target_vendor_id && g_ef_cached_device_id == target_device_id)
            return 1;
        g_ef_dxgi_adapter->lpVtbl->Release(g_ef_dxgi_adapter);
        g_ef_dxgi_adapter = NULL;
        g_ef_dedicated_vram = 0u;
        g_ef_cached_vendor_id = 0u;
        g_ef_cached_device_id = 0u;
    }

    if (g_ef_dxgi_unavail_target
        && g_ef_unavail_vendor_id == target_vendor_id
        && g_ef_unavail_device_id == target_device_id)
    {
        return 0;
    }

    ULONGLONG now_ms = GetTickCount64();
    if (g_ef_dxgi_backoff_until != 0ULL && now_ms < g_ef_dxgi_backoff_until)
        return 0;

    if (!g_ef_dxgi_mod) {
        g_ef_dxgi_mod = LoadLibraryW(L"dxgi.dll");
        if (!g_ef_dxgi_mod) {
            g_ef_dxgi_unavail_global = 1;
            return 0;
        }
    }

    ef_CreateDXGIFactory1_t pCreateFactory1 =
        (ef_CreateDXGIFactory1_t)(void *)GetProcAddress(g_ef_dxgi_mod, "CreateDXGIFactory1");
    if (!pCreateFactory1) {
        g_ef_dxgi_unavail_global = 1;
        return 0;
    }

    EfDxgiFactory1 *factory = NULL;
    HRESULT hr = pCreateFactory1(&kEfIID_IDXGIFactory1, (void **)&factory);
    if (FAILED(hr) || !factory) {
        g_ef_dxgi_backoff_until = now_ms + EF_DXGI_TDR_BACKOFF_MS;
        return 0;
    }

    const int filter_by_id = (target_vendor_id != 0u && target_device_id != 0u);
    EfDxgiAdapter3 *best_adapter = NULL;
    uint64_t best_usage = 0u;
    uint64_t best_vram = 0u;
    int any_dxgi3 = 0;

    for (UINT i = 0u; i < 64u; ++i) {
        EfDxgiAdapter1 *cand = NULL;
        HRESULT ehr = factory->lpVtbl->EnumAdapters1(factory, i, (void **)&cand);
        if (FAILED(ehr) || !cand)
            break;

        EfDxgiAdapterDesc1 desc;
        memset(&desc, 0, sizeof(desc));
        HRESULT dhr = cand->lpVtbl->GetDesc1(cand, &desc);
        if (FAILED(dhr) || (desc.Flags & EF_DXGI_ADAPTER_FLAG_SKIP) != 0u) {
            cand->lpVtbl->Release(cand);
            continue;
        }

        if (filter_by_id && (desc.VendorId != target_vendor_id || desc.DeviceId != target_device_id)) {
            cand->lpVtbl->Release(cand);
            continue;
        }

        EfDxgiAdapter3 *cand3 = NULL;
        HRESULT qhr = cand->lpVtbl->QueryInterface(cand, &kEfIID_IDXGIAdapter3, (void **)&cand3);
        cand->lpVtbl->Release(cand);
        if (FAILED(qhr) || !cand3)
            continue;

        any_dxgi3 = 1;

        // Probe live per-process local VRAM usage to disambiguate identical multi-GPU setups
        // (or wildcard selection) toward the adapter actively backing this process's D3D11 device.
        EfDxgiVideoMemoryInfo probe;
        memset(&probe, 0, sizeof(probe));
        uint64_t usage = 0u;
        if (SUCCEEDED(cand3->lpVtbl->QueryVideoMemoryInfo(cand3, 0u, 0u, &probe)))
            usage = probe.CurrentUsage;

        uint64_t vram = (uint64_t)desc.DedicatedVideoMemory;
        int better = 0;
        if (!best_adapter) {
            better = 1;
        } else if (usage > best_usage) {
            better = 1;
        } else if (usage == best_usage && !filter_by_id && vram > best_vram) {
            better = 1;
        }

        if (better) {
            if (best_adapter)
                best_adapter->lpVtbl->Release(best_adapter);
            best_adapter = cand3;
            best_usage = usage;
            best_vram = vram;
        } else {
            cand3->lpVtbl->Release(cand3);
        }
    }

    factory->lpVtbl->Release(factory);
    if (!best_adapter) {
        // Fail closed: never guess an unrelated GPU when a specific VendorId/DeviceId did not match,
        // and latch unavailability for this target so 1 Hz callers never churn CreateDXGIFactory1.
        if (!filter_by_id && !any_dxgi3) {
            g_ef_dxgi_unavail_global = 1;
        } else {
            g_ef_dxgi_unavail_target = 1;
            g_ef_unavail_vendor_id = target_vendor_id;
            g_ef_unavail_device_id = target_device_id;
        }
        return 0;
    }

    g_ef_dxgi_adapter = best_adapter;
    g_ef_dedicated_vram = best_vram;
    g_ef_cached_vendor_id = target_vendor_id;
    g_ef_cached_device_id = target_device_id;
    g_ef_dxgi_unavail_target = 0;
    g_ef_dxgi_backoff_until = 0ULL;
    return 1;
}

// Queries live WDDM DXGI 1.4 local & non-local GPU memory usage and OS budget (in bytes)
// on the hardware adapter matching (target_vendor_id, target_device_id), breaking ties on
// identical GPUs by highest per-process CurrentUsage. Passing 0/0 falls back to highest
// CurrentUsage then largest DedicatedVideoMemory. Fails closed (returns 0) when non-zero
// IDs match no non-software/non-remote DXGI 1.4 adapter.
EF_EXPORT int32_t EngineFixesQueryVramInfoForAdapter(
    uint32_t target_vendor_id,
    uint32_t target_device_id,
    uint64_t *out_local_usage,
    uint64_t *out_local_budget,
    uint64_t *out_nonlocal_usage,
    uint64_t *out_nonlocal_budget,
    uint64_t *out_dedicated_vram)
{
    if (out_local_usage) *out_local_usage = 0u;
    if (out_local_budget) *out_local_budget = 0u;
    if (out_nonlocal_usage) *out_nonlocal_usage = 0u;
    if (out_nonlocal_budget) *out_nonlocal_budget = 0u;
    if (out_dedicated_vram) *out_dedicated_vram = 0u;

    AcquireSRWLockExclusive(&g_ef_dxgi_lock);

    if (!ef_acquire_dxgi_adapter_locked(target_vendor_id, target_device_id)) {
        ReleaseSRWLockExclusive(&g_ef_dxgi_lock);
        return 0;
    }

    EfDxgiVideoMemoryInfo local_info;
    memset(&local_info, 0, sizeof(local_info));
    // DXGI_MEMORY_SEGMENT_GROUP_LOCAL = 0
    HRESULT hr_local = g_ef_dxgi_adapter->lpVtbl->QueryVideoMemoryInfo(
        g_ef_dxgi_adapter, 0u, 0u, &local_info);
    if (FAILED(hr_local)) {
        // Adapter may have been lost/reset (e.g. TDR); release cached pointer and back off
        // before re-enumerating so 1 Hz callers never spin CreateDXGIFactory1.
        g_ef_dxgi_adapter->lpVtbl->Release(g_ef_dxgi_adapter);
        g_ef_dxgi_adapter = NULL;
        g_ef_dedicated_vram = 0u;
        g_ef_cached_vendor_id = 0u;
        g_ef_cached_device_id = 0u;
        g_ef_dxgi_backoff_until = GetTickCount64() + EF_DXGI_TDR_BACKOFF_MS;
        ReleaseSRWLockExclusive(&g_ef_dxgi_lock);
        return 0;
    }

    EfDxgiVideoMemoryInfo nonlocal_info;
    memset(&nonlocal_info, 0, sizeof(nonlocal_info));
    // DXGI_MEMORY_SEGMENT_GROUP_NON_LOCAL = 1 (optional on integrated GPUs)
    HRESULT hr_nonlocal = g_ef_dxgi_adapter->lpVtbl->QueryVideoMemoryInfo(
        g_ef_dxgi_adapter, 0u, 1u, &nonlocal_info);

    uint64_t dedicated = g_ef_dedicated_vram;
    ReleaseSRWLockExclusive(&g_ef_dxgi_lock);

    if (out_local_usage) *out_local_usage = local_info.CurrentUsage;
    if (out_local_budget) *out_local_budget = local_info.Budget;
    if (out_nonlocal_usage) *out_nonlocal_usage = SUCCEEDED(hr_nonlocal) ? nonlocal_info.CurrentUsage : 0u;
    if (out_nonlocal_budget) *out_nonlocal_budget = SUCCEEDED(hr_nonlocal) ? nonlocal_info.Budget : 0u;
    if (out_dedicated_vram) *out_dedicated_vram = dedicated;
    return 1;
}

// Backwards-compatible wildcard entry point (selects active/largest hardware adapter).
EF_EXPORT int32_t EngineFixesQueryVramInfo(
    uint64_t *out_local_usage,
    uint64_t *out_local_budget,
    uint64_t *out_nonlocal_usage,
    uint64_t *out_nonlocal_budget,
    uint64_t *out_dedicated_vram)
{
    return EngineFixesQueryVramInfoForAdapter(
        0u,
        0u,
        out_local_usage,
        out_local_budget,
        out_nonlocal_usage,
        out_nonlocal_budget,
        out_dedicated_vram);
}
