#include <emmintrin.h>
#include <stddef.h>
#include <stdint.h>

// Clean-room pure-SSE2 + software-prefetched replacement for the renderer-slice loop of
// UnityPlayer!TextureStreamingManager::UpdateRenderers (Unity 2022.3.43f1,
// RSDS BD9605D7A8BC4F21AF766D4707334ADC1, RVA 0x66BA3F -> exit 0x66BC60).
//
// Eliminates vanilla Unity's 5 calls/renderer, 3 redundant GetComponent<Transform> scans,
// 2 redundant TransformHierarchy fence checks, unconditional GetWorldAABB on empty
// renderers, and full CalculateGlobalMatrix hierarchy walks on clean renderers:
// 1. 16-renderer mini-batch staged _mm_prefetch hiding L3/DRAM latency across
//    Renderer -> GameObject -> Transform -> TransformHierarchy -> interest/changeFlags.
// 2. Inline GameObject::IsActive (m_ActiveCached at go+0x57 != 0xFF) and Renderer::GetEnabled
//    (r+0x1B4, verified 0 overrides across all 11 Renderer subclasses).
// 3. Empty-renderer skip: after updating active/dirty bits and dirtyFlagsBuf[], skips
//    GetWorldAABB + scale math whenever (sr->flags & 0x3FFFFFFF) == 0 (0 streaming textures
//    and not dirty).
// 4. Clean UpdateSingleRenderer fast path: verifies exact UpdateSingleRenderer no-op
//    invariant (entry->registered != 0, *h == 0, interest bit set, changeFlags & mask == 0,
//    plus static-batch root guard), copies 24B worldAABB from r+0xC0, and:
//    - STRICTLY gated on (rtype == 1 && staticBatchSubMeshCount == 0) (non-batched
//      MeshRenderer only, protecting SkinnedMeshRenderer rtype == 2 and static batches):
//      reuses m_TransformInfo.transformType (r+0xF4) for unit scale 1.0f or computes
//      exact IEEE-754 scale directly from m_TransformInfo.worldMatrix (r+0x40).
//    - For clean SkinnedMeshRenderer / static-batched MeshRenderer / other subclasses:
//      walks TransformHierarchy localTransformTypes (h+0x68) up parentIndices (h+0x20)
//      for unit scale 1.0f, falling back to CalculateGlobalMatrix only when scaled.
// 5. Dirty/fallback path calls vanilla Renderer::GetWorldAABB + fence ujob_wait_for +
//    CalculateGlobalMatrix with bit-exact IEEE-754 ef_scale_from_cols (-ffp-contract=off).
//
// Pure baseline x86-64 + SSE2 only (zero AVX/AVX2/SSE4/BMI instructions, zero CRT allocs).

#define MIP_BATCH 16

// Verified UnityPlayer.dll (BD9605D7A8BC4F21AF766D4707334ADC1) RVAs
#define RVA_TRANSFORM_TYPE_MIN      0x1BE9310ULL
#define RVA_TRANSFORM_TYPE_RANGE    0x1BE9314ULL
#define RVA_STATIC_BATCH_DEFAULT_TF 0x1CF9578ULL
#define RVA_RENDERER_UPDATE_MGR     0x1CF95D8ULL
#define RVA_JOB_QUEUE               0x1CF9850ULL
#define RVA_CALC_GLOBAL_MATRIX      0x004B650ULL
#define RVA_GAMEOBJECT_IS_ACTIVE    0x0375460ULL
#define RVA_RENDERER_GET_WORLD_AABB 0x0466770ULL
#define RVA_UJOB_WAIT_FOR           0x0579570ULL
#define RVA_SQRTF_NEG               0x18343FCULL

typedef struct {
    float worldAABB[6];             // +0x00..+0x17: m_Center (12B) + m_Extent (12B)
    float worldScale;               // +0x18..+0x1B
    int32_t firstTextureInfoIndex;  // +0x1C..+0x1F
    uint32_t flags;                 // +0x20..+0x23: [0..28] count, [29] dirty, [30] allRes, [31] active
} StreamingRenderer;

_Static_assert(sizeof(StreamingRenderer) == 0x24, "StreamingRenderer must be 36 bytes");
_Static_assert(offsetof(StreamingRenderer, worldScale) == 0x18, "worldScale offset");
_Static_assert(offsetof(StreamingRenderer, flags) == 0x20, "flags offset");

typedef struct {
    uint32_t classId;               // +0x00
    uint32_t pad;                   // +0x04
    uint8_t *ptr;                   // +0x08
} ComponentPair;

_Static_assert(sizeof(ComponentPair) == 16, "ComponentPair must be 16 bytes");
_Static_assert(offsetof(ComponentPair, ptr) == 8, "ComponentPair.ptr offset");

typedef struct {
    uint8_t *hierarchy;             // +0x00 (Transform+0x38)
    uint32_t index;                 // +0x08 (Transform+0x40)
    uint32_t pad;                   // +0x0C
} TransformAccess;

_Static_assert(sizeof(TransformAccess) == 16, "TransformAccess must be 16 bytes");

typedef uint8_t (*MipIsActiveFn)(void *go);
typedef void (*MipGetWorldAabbFn)(void *renderer, float *outAabb);
typedef float *(*MipCalcGlobalMatrixFn)(float *outMat, const TransformAccess *ta);
typedef void (*MipUjobWaitForFn)(void *ctrl, uint64_t jobHandle, int32_t mode);
typedef float (*MipSqrtNegFn)(float x);

static inline void ef_copy_aabb_24(float *dst, const uint8_t *src)
{
    __m128 lo = _mm_loadu_ps((const float *)(src + 0x00));
    __m128d hi = _mm_load_sd((const double *)(src + 0x10));
    _mm_storeu_ps(dst, lo);
    _mm_store_sd((double *)(dst + 4), hi);
}

static inline float ef_scale_from_cols(const float *m, MipSqrtNegFn fnSqrtNeg)
{
    // Bit-exact IEEE-754 parity with UpdateRenderers (0x66BB8A..0x66BC46, -ffp-contract=off):
    // m[0..2] = col0, m[4..6] = col1, m[8..10] = col2 (stride 4 floats = 16B).
    float c0 = (m[1] * m[1] + m[0] * m[0]) + m[2] * m[2];
    float c1 = (m[5] * m[5] + m[4] * m[4]) + m[6] * m[6];
    float c2 = (m[9] * m[9] + m[8] * m[8]) + m[10] * m[10];

    float prod;
    if (c0 > c1) {
        prod = (c1 > c2) ? (c1 * c0) : (c2 * c0);
    } else {
        prod = (c2 > c0) ? (c2 * c1) : (c1 * c0);
    }

    if (__builtin_expect(prod < 0.0f, 0)) {
        return fnSqrtNeg(prod);
    }
    return _mm_cvtss_f32(_mm_sqrt_ss(_mm_set_ss(prod)));
}

static inline int ef_hierarchy_is_unit_scale(const uint8_t *h, uint32_t hIdx)
{
    const int32_t *parents = *(const int32_t *const *)(h + 0x20);
    const uint8_t *localTypes = *(const uint8_t *const *)(h + 0x68);
    if (!parents || !localTypes) {
        return 0;
    }

    int32_t cur = (int32_t)hIdx;
    uint8_t scaleBits = 0u;
    int depth = 0;
    while (cur >= 0 && depth < 256) {
        scaleBits |= localTypes[cur];
        if ((scaleBits & 3u) != 0u) {
            return 0;
        }
        cur = parents[cur];
        depth++;
    }
    return cur < 0;
}

static void ef_zero_bytes(uint8_t *dst, size_t n)
{
    for (size_t i = 0; i < n; i++) {
        dst[i] = 0;
        __asm__ __volatile__("" : : "r"(dst) : "memory");
    }
}

__declspec(dllexport)
void EngineFixesUpdateStreamingRenderers(
    void *mgrPtr,
    void *dataPtr,
    int64_t startIdx,
    int64_t endIdx,
    uint8_t *dirtyFlagsBuf,
    uintptr_t unityBase)
{
    if (!dirtyFlagsBuf || startIdx < 0 || startIdx >= endIdx) {
        return;
    }

    const int64_t origEnd = endIdx;
    if (!mgrPtr || !dataPtr || !unityBase) {
        ef_zero_bytes(dirtyFlagsBuf, (size_t)(origEnd - startIdx));
        return;
    }

    const uint8_t *mgr = (const uint8_t *)mgrPtr;
    uint8_t *const *renderers = *(uint8_t *const *const *)(mgr + 0x168);
    uint64_t rendererCount = *(const uint64_t *)(mgr + 0x178);

    const uint8_t *data = (const uint8_t *)dataPtr;
    StreamingRenderer *srArr = *(StreamingRenderer *const *)(data + 0x28);
    uint64_t srCount = *(const uint64_t *)(data + 0x38);

    if (!renderers || !srArr) {
        ef_zero_bytes(dirtyFlagsBuf, (size_t)(origEnd - startIdx));
        return;
    }

    uint64_t limit = (rendererCount < srCount) ? rendererCount : srCount;
    if ((uint64_t)endIdx > limit) {
        endIdx = (int64_t)limit;
    }
    if (startIdx >= endIdx) {
        ef_zero_bytes(dirtyFlagsBuf, (size_t)(origEnd - startIdx));
        return;
    }
    if (endIdx < origEnd) {
        ef_zero_bytes(dirtyFlagsBuf + (endIdx - startIdx), (size_t)(origEnd - endIdx));
    }

    const uint8_t *rum = *(const uint8_t *const *)(unityBase + RVA_RENDERER_UPDATE_MGR);
    const uint32_t tfTypeMin = *(const uint32_t *)(unityBase + RVA_TRANSFORM_TYPE_MIN);
    const uint32_t tfTypeRange = *(const uint32_t *)(unityBase + RVA_TRANSFORM_TYPE_RANGE);
    const uint8_t *defaultStaticTf = *(const uint8_t *const *)(unityBase + RVA_STATIC_BATCH_DEFAULT_TF);
    uint8_t *const *jobQueueSlot = (uint8_t *const *)(unityBase + RVA_JOB_QUEUE);

    const MipIsActiveFn fnIsActive = (MipIsActiveFn)(unityBase + RVA_GAMEOBJECT_IS_ACTIVE);
    const MipGetWorldAabbFn fnGetWorldAABB = (MipGetWorldAabbFn)(unityBase + RVA_RENDERER_GET_WORLD_AABB);
    const MipCalcGlobalMatrixFn fnCalcGlobalMatrix = (MipCalcGlobalMatrixFn)(unityBase + RVA_CALC_GLOBAL_MATRIX);
    const MipUjobWaitForFn fnUjobWaitFor = (MipUjobWaitForFn)(unityBase + RVA_UJOB_WAIT_FOR);
    const MipSqrtNegFn fnSqrtNeg = (MipSqrtNegFn)(unityBase + RVA_SQRTF_NEG);

    uint8_t *rBuf[MIP_BATCH];
    uint8_t *goBuf[MIP_BATCH];
    uint8_t *tfBuf[MIP_BATCH];
    uint8_t *hBuf[MIP_BATCH];
    uint32_t hIdxBuf[MIP_BATCH];
    uint8_t workBuf[MIP_BATCH];

    for (int64_t base = startIdx; base < endIdx; base += MIP_BATCH) {
        int64_t rem = endIdx - base;
        int n = (rem < MIP_BATCH) ? (int)rem : MIP_BATCH;

        // Stage 1: Load Renderer* pointers and prefetch hot Renderer cache lines.
        for (int k = 0; k < n; k++) {
            uint8_t *r = renderers[base + k];
            rBuf[k] = r;
            if (__builtin_expect(r != NULL, 1)) {
                _mm_prefetch((const char *)(r + 0x30), _MM_HINT_T0);
                _mm_prefetch((const char *)(r + 0xC0), _MM_HINT_T0);
                _mm_prefetch((const char *)(r + 0x128), _MM_HINT_T0);
                _mm_prefetch((const char *)(r + 0x1B0), _MM_HINT_T0);
            }
        }

        // Stage 2: Load GameObject* and prefetch go+0x30 (covers m_Components + m_ActiveCached).
        for (int k = 0; k < n; k++) {
            uint8_t *r = rBuf[k];
            uint8_t *go = r ? *(uint8_t *const *)(r + 0x30) : NULL;
            goBuf[k] = go;
            if (__builtin_expect(go != NULL, 1)) {
                _mm_prefetch((const char *)(go + 0x30), _MM_HINT_T0);
            }
        }

        // Stage 3: Update active/dirty flags, write dirtyFlagsBuf, skip empty renderers,
        //          and resolve Transform* in a single GetComponent<Transform> scan.
        int anyWork = 0;
        for (int k = 0; k < n; k++) {
            uint8_t *r = rBuf[k];
            if (__builtin_expect(!r, 0)) {
                dirtyFlagsBuf[(base - startIdx) + k] = 0u;
                workBuf[k] = 0u;
                continue;
            }

            uint8_t *go = goBuf[k];
            StreamingRenderer *sr = &srArr[base + k];

            int active = 0;
            if (__builtin_expect(go != NULL, 1)) {
                uint8_t cached = go[0x57];
                int goActive = (cached != 0xFFu) ? (cached != 0u) : (fnIsActive(go) != 0u);
                if (goActive && r[0x1B4] != 0u) {
                    active = 1;
                }
            }

            uint32_t flags = sr->flags;
            if (active) {
                if ((flags >> 31) == 0u) {
                    flags |= 0x20000000u; // bit 29: m_Dirty on 0 -> 1 active transition
                }
                flags |= 0x80000000u;     // bit 31: m_Active
            } else {
                flags &= 0x7FFFFFFFu;
            }
            sr->flags = flags;
            dirtyFlagsBuf[(base - startIdx) + k] = (uint8_t)((flags >> 29) & 1u);

            // Empty-renderer skip: 0 streaming textures AND not dirty -> worldAABB/scale unread.
            if ((flags & 0x3FFFFFFFu) == 0u || go == NULL) {
                workBuf[k] = 0u;
                continue;
            }

            const ComponentPair *comps = *(const ComponentPair *const *)(go + 0x30);
            uint64_t compCount = *(const uint64_t *)(go + 0x40);
            uint8_t *tf = NULL;
            if (__builtin_expect(comps != NULL, 1)) {
                for (uint64_t ci = 0; ci < compCount; ci++) {
                    if ((uint32_t)(comps[ci].classId - tfTypeMin) < tfTypeRange) {
                        tf = comps[ci].ptr;
                        break;
                    }
                }
            }

            tfBuf[k] = tf;
            workBuf[k] = 1u;
            anyWork = 1;
            if (__builtin_expect(tf != NULL, 1)) {
                _mm_prefetch((const char *)(tf + 0x38), _MM_HINT_T0);
            }
        }

        if (!anyWork) {
            continue;
        }

        // Stage 4: Load TransformAccess (hierarchy, index) and prefetch TransformHierarchy headers.
        for (int k = 0; k < n; k++) {
            if (!workBuf[k]) {
                continue;
            }
            uint8_t *tf = tfBuf[k];
            if (__builtin_expect(tf != NULL, 1)) {
                uint8_t *h = *(uint8_t *const *)(tf + 0x38);
                uint32_t hIdx = *(const uint32_t *)(tf + 0x40);
                hBuf[k] = h;
                hIdxBuf[k] = hIdx;
                if (__builtin_expect(h != NULL, 1)) {
                    _mm_prefetch((const char *)(h + 0x00), _MM_HINT_T0);
                    _mm_prefetch((const char *)(h + 0x48), _MM_HINT_T0);
                }
            } else {
                hBuf[k] = NULL;
                hIdxBuf[k] = 0u;
            }
        }

        // Stage 5: Prefetch per-node interest[] and changeFlags[] entries when fence is clear.
        for (int k = 0; k < n; k++) {
            if (!workBuf[k]) {
                continue;
            }
            uint8_t *h = hBuf[k];
            if (__builtin_expect(h != NULL && *(const uint64_t *)h == 0ULL, 1)) {
                const uint64_t *interestArr = *(const uint64_t *const *)(h + 0x50);
                const uint64_t *changeArr = *(const uint64_t *const *)(h + 0x48);
                uint32_t hIdx = hIdxBuf[k];
                if (__builtin_expect(interestArr != NULL, 1)) {
                    _mm_prefetch((const char *)(interestArr + hIdx), _MM_HINT_T0);
                }
                if (__builtin_expect(changeArr != NULL, 1)) {
                    _mm_prefetch((const char *)(changeArr + hIdx), _MM_HINT_T0);
                }
            }
        }

        // Stage 6: Resolve worldAABB and worldScale (clean fast path vs vanilla fallback).
        for (int k = 0; k < n; k++) {
            if (!workBuf[k]) {
                continue;
            }

            uint8_t *r = rBuf[k];
            StreamingRenderer *sr = &srArr[base + k];
            uint8_t *tf = tfBuf[k];
            uint8_t *h = hBuf[k];
            uint32_t hIdx = hIdxBuf[k];

            uint32_t rtype = *(const uint32_t *)(r + 0x128) & 0x3Fu;
            uint16_t sbCount = *(const uint16_t *)(r + 0xFA);

            int clean = 0;
            if (__builtin_expect(rum != NULL && h != NULL && *(const uint64_t *)h == 0ULL, 1)) {
                const uint8_t *entry = rum + ((size_t)rtype * 0x48u);
                if (__builtin_expect(entry[0] != 0u, 1)) {
                    int sbOk = (sbCount == 0u)
                        || (*(const int32_t *)(r + 0x190) == 0
                            && defaultStaticTf != NULL
                            && *(void *const *)(defaultStaticTf + 0x38) != NULL);
                    if (sbOk) {
                        const uint64_t *interestArr = *(const uint64_t *const *)(h + 0x50);
                        const uint64_t *changeArr = *(const uint64_t *const *)(h + 0x48);
                        if (__builtin_expect(interestArr != NULL && changeArr != NULL, 1)) {
                            uint32_t slotBit = *(const uint32_t *)(entry + 0x10);
                            uint64_t dirtyMask = *(const uint64_t *)(entry + 0x18);
                            if ((((interestArr[hIdx] >> (slotBit & 63u)) & 1ULL) != 0ULL)
                                && ((changeArr[hIdx] & dirtyMask) == 0ULL))
                            {
                                clean = 1;
                            }
                        }
                    }
                }
            }

            if (__builtin_expect(clean, 1)) {
                ef_copy_aabb_24(sr->worldAABB, r + 0xC0);

                // STRICT gate: m_TransformInfo (r+0x40 worldMatrix, r+0xF4 transformType) is
                // exact for r->m_GameObject->Transform ONLY on non-static-batched MeshRenderer
                // (rtype == 1 && sbCount == 0). Protects SkinnedMeshRenderer (rtype == 2,
                // scale-stripped bone matrix) and static batches (root-based transform).
                if (rtype == 1u && sbCount == 0u) {
                    uint8_t tt = *(const uint8_t *)(r + 0xF4);
                    if (__builtin_expect((tt & 3u) == 0u, 1)) {
                        sr->worldScale = 1.0f;
                    } else {
                        sr->worldScale = ef_scale_from_cols((const float *)(r + 0x40), fnSqrtNeg);
                    }
                    continue;
                }

                // Clean non-MeshRenderer (e.g. SkinnedMeshRenderer) or static-batched MeshRenderer:
                // check ancestor TransformTypes for unit scale before calling CalculateGlobalMatrix.
                if (ef_hierarchy_is_unit_scale(h, hIdx)) {
                    sr->worldScale = 1.0f;
                } else {
                    __attribute__((aligned(16))) TransformAccess ta;
                    __builtin_memcpy(&ta, tf + 0x38, sizeof(ta));
                    __attribute__((aligned(16))) float mat[16];
                    fnCalcGlobalMatrix(mat, &ta);
                    sr->worldScale = ef_scale_from_cols(mat, fnSqrtNeg);
                }
                continue;
            }

            // Dirty / fallback path: 100% vanilla-equivalent.
            fnGetWorldAABB(r, sr->worldAABB);
            if (__builtin_expect(tf != NULL, 1)) {
                uint8_t *h2 = *(uint8_t *const *)(tf + 0x38);
                if (__builtin_expect(h2 != NULL, 1)) {
                    uint64_t fenceJob = *(const uint64_t *)h2;
                    if (__builtin_expect(fenceJob != 0ULL, 0)) {
                        uint8_t *jq = *jobQueueSlot;
                        if (jq != NULL) {
                            void *ctrl = *(void *const *)(jq + 0x20);
                            fnUjobWaitFor(ctrl, fenceJob, 1);
                        }
                        *(uint64_t *)h2 = 0ULL;
                        *(uint32_t *)(h2 + 0x08) = 0u;
                    }
                    __attribute__((aligned(16))) TransformAccess ta;
                    __builtin_memcpy(&ta, tf + 0x38, sizeof(ta));
                    __attribute__((aligned(16))) float mat[16];
                    fnCalcGlobalMatrix(mat, &ta);
                    sr->worldScale = ef_scale_from_cols(mat, fnSqrtNeg);
                }
            }
        }
    }
}
