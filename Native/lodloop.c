#include <immintrin.h>
#include <stddef.h>
#include <stdint.h>

// Clean-room 1-threaded AVX2 / SSE2 replacement v3 for the perspective loop of
// UnityPlayer!LODGroupManager::CalculateLODMasks (Unity 2022.3.43f1,
// RSDS BD9605D7A8BC4F21AF766D4707334ADC1, RVA 0x4FC7C0 -> resume 0x4FC872).
//
// Key improvements over LodLoopV2:
// 1. Multi-manager safety guard: disables out-of-band forced-cull bitset skipping
//    and passCounter mutation whenever ctx->manager != *(runtime->globalMgrSlot)
//    (protecting secondary Unity Terrain tree LODGroupManagers).
// 2. Cross-chunk active batching + 8-slot continuous lookahead prefetch (3 cache
//    lines [+0x00, +0x40, +0x60] for sparse slots, 2 cache lines [+0x00, +0x40]
//    for contiguous dense runs) via a 3-register LodEvalArgs consumer call
//    (eliminating per-32-slot-chunk call overhead and register spills).
// 3. Zero-spill register-resident per-slot evaluator: checks forceLodMask first
//    (0 FP work on forced slots), computes bit-exact dist2 (-ffp-contract=off)
//    from a single 128-bit load, skips distances[] cleanly on culled slots, and
//    uses branchless 8-lane AVX2 (4+4-lane SSE2) lodDistances[] selection with
//    exact IEEE-754 NaN parity against vanilla comiss/jb.
// 4. Unified branchless None + sqrt-free CrossFade inner-band fast path inlined
//    in the hot loop (zero calls, zero vzeroupper, zero sqrtss, zero divss outside
//    the narrow transition band) plus cold inline-ISA handlers for transition-band
//    CrossFade, SpeedTree (0x80000000), and Animated (0x80000001 / 0x80000003,
//    active & culled), keeping exact fallback to runtime->sqrtNegFn /
//    runtime->maskSlowFn for negative/NaN dist2 or invalid lodCount.
//
// Structured around stateless range helpers ef_lod_process_range_avx2/_sse2(ctx, start, end, ...)
// so optional future multi-threaded work-splitting can call the exact same kernels.

typedef struct {
    float x;                // +0x00
    float y;                // +0x04
    float z;                // +0x08
    float size;             // +0x0C (SpeedTree LOD 0 inner distance)
    float maxDistance;      // +0x10
    uint32_t lodCount;      // +0x14
    float distances[8];     // +0x18..+0x37
    uint32_t fadeInfo[8];   // +0x38..+0x57
    void *owner;            // +0x58
    uint8_t forceLodMask;   // +0x60
    uint8_t pad[7];         // +0x61..+0x67
} LodGroupDesc;

_Static_assert(sizeof(LodGroupDesc) == 0x68, "LodGroupDesc must be 0x68 bytes");
_Static_assert(offsetof(LodGroupDesc, size) == 0x0C, "LodGroupDesc.size offset");
_Static_assert(offsetof(LodGroupDesc, maxDistance) == 0x10, "LodGroupDesc.maxDistance offset");
_Static_assert(offsetof(LodGroupDesc, lodCount) == 0x14, "LodGroupDesc.lodCount offset");
_Static_assert(offsetof(LodGroupDesc, distances) == 0x18, "LodGroupDesc.distances offset");
_Static_assert(offsetof(LodGroupDesc, fadeInfo) == 0x38, "LodGroupDesc.fadeInfo offset");
_Static_assert(offsetof(LodGroupDesc, owner) == 0x58, "LodGroupDesc.owner offset");
_Static_assert(offsetof(LodGroupDesc, forceLodMask) == 0x60, "LodGroupDesc.forceLodMask offset");

typedef struct {
    uint32_t passCounter;       // +0x00 (atomic increment)
    uint32_t bitCapacity;       // +0x04 (slot bits covered by bitsPtr; multiple of 256, 0 = inactive)
    const uint8_t *bitsPtr;     // +0x08 (wait-free never-freed forced-cull bitset)
} LodBitsetControl;

_Static_assert(sizeof(LodBitsetControl) == 16, "LodBitsetControl must be 16 bytes");
_Static_assert(offsetof(LodBitsetControl, passCounter) == 0x00, "passCounter offset");
_Static_assert(offsetof(LodBitsetControl, bitCapacity) == 0x04, "bitCapacity offset");
_Static_assert(offsetof(LodBitsetControl, bitsPtr) == 0x08, "bitsPtr offset");

typedef float (*LodSqrtNegFn)(float x);
typedef void (*LodMaskSlowFn)(
    const void *slot,
    float dist,
    uint32_t maxLod,
    uint8_t maxLodBit,
    float fadeParam,
    uint8_t *outMask,
    float *outFade);

typedef struct {
    LodBitsetControl *bitsetControl;    // +0x00: LodGroupNative BitsetControl*
    const void *const *globalMgrSlot;   // +0x08: UnityPlayer + 0x1CF96A0 (LODGroupManager**)
    LodSqrtNegFn sqrtNegFn;             // +0x10: UnityPlayer + 0x18343FC
    LodMaskSlowFn maskSlowFn;           // +0x18: UnityPlayer + 0x4FC400
} LodLoopV3Runtime;

_Static_assert(sizeof(LodLoopV3Runtime) == 32, "LodLoopV3Runtime must be 32 bytes");
_Static_assert(offsetof(LodLoopV3Runtime, bitsetControl) == 0x00, "bitsetControl offset");
_Static_assert(offsetof(LodLoopV3Runtime, globalMgrSlot) == 0x08, "globalMgrSlot offset");
_Static_assert(offsetof(LodLoopV3Runtime, sqrtNegFn) == 0x10, "sqrtNegFn offset");
_Static_assert(offsetof(LodLoopV3Runtime, maskSlowFn) == 0x18, "maskSlowFn offset");

typedef struct {
    const void *manager;                // +0x00: LODGroupManager* (rsi)
    const void *params;                 // +0x08: LODParameters* (r12)
    uint8_t *masks;                     // +0x10: uint8_t* masks ([entry_rsp+0xA8])
    float *fades;                       // +0x18: float* fades (rbp - 4)
    uint64_t count;                     // +0x20: uint64_t count (r14)
    float distScaleSq;                  // +0x28: float distScaleSq (xmm6)
    float fadeParam;                    // +0x2C: float fadeParam (xmm7)
    uint32_t maxLodBit;                 // +0x30: zero-extended uint8 maxLodBit (r15b)
    uint32_t isPrimary;                 // +0x34: 1 iff manager == *globalMgrSlot, else 0
    const LodLoopV3Runtime *runtime;    // +0x38: LodLoopV3Runtime*
} LodLoopV3Context;

_Static_assert(sizeof(LodLoopV3Context) == 64, "LodLoopV3Context must be 64 bytes");
_Static_assert(offsetof(LodLoopV3Context, manager) == 0x00, "manager offset");
_Static_assert(offsetof(LodLoopV3Context, params) == 0x08, "params offset");
_Static_assert(offsetof(LodLoopV3Context, masks) == 0x10, "masks offset");
_Static_assert(offsetof(LodLoopV3Context, fades) == 0x18, "fades offset");
_Static_assert(offsetof(LodLoopV3Context, count) == 0x20, "count offset");
_Static_assert(offsetof(LodLoopV3Context, distScaleSq) == 0x28, "distScaleSq offset");
_Static_assert(offsetof(LodLoopV3Context, fadeParam) == 0x2C, "fadeParam offset");
_Static_assert(offsetof(LodLoopV3Context, maxLodBit) == 0x30, "maxLodBit offset");
_Static_assert(offsetof(LodLoopV3Context, isPrimary) == 0x34, "isPrimary offset");
_Static_assert(offsetof(LodLoopV3Context, runtime) == 0x38, "runtime offset");

typedef struct {
    const LodGroupDesc *slots;
    uint8_t *masks;
    float *fades;
    const LodLoopV3Runtime *rt;
    uint32_t maxLod;
    uint8_t maxLodBit;
    float fadeParam;
    float distScaleSq;
    float camX;
    float camY;
    float camZ;
} LodEvalArgs;

typedef struct {
    const LodGroupDesc *slots;
    uint32_t maxLod;
    uint32_t refreshBucket;
    uint32_t bitCap;
    const uint8_t *bitsPtr;
    int useBitset;
    float camX;
    float camY;
    float camZ;
} LodRangeSetup;

static inline float ef_u32_to_f32(uint32_t u)
{
    float f;
    __builtin_memcpy(&f, &u, sizeof(f));
    return f;
}

static inline float ef_sqrt_ss_sse2(float x)
{
    return _mm_cvtss_f32(_mm_sqrt_ss(_mm_set_ss(x)));
}

static __attribute__((noinline, cold)) void ef_lod_slow_fallback(
    const LodGroupDesc *s,
    float dist2,
    uint32_t maxLod,
    uint8_t maxLodBit,
    float fadeParam,
    const LodLoopV3Runtime *rt,
    uint8_t *outMask,
    float *outFade)
{
    float dist;
    if (dist2 < 0.0f) {
        dist = (rt && rt->sqrtNegFn) ? rt->sqrtNegFn(dist2) : ef_sqrt_ss_sse2(dist2);
    } else {
        dist = ef_sqrt_ss_sse2(dist2);
    }
    if (rt && rt->maskSlowFn) {
        rt->maskSlowFn(s, dist, maxLod, maxLodBit, fadeParam, outMask, outFade);
    } else {
        *outMask = 0;
        *outFade = 0.0f;
    }
}

// Body macros instantiated in both baseline SSE2 and target("avx2") so GCC keeps
// hot loops 100% free of cross-ISA calls and vzeroupper transitions.
#define EF_LOD_CULLED_ANIM_BODY(s_, fadeParam_, outMask_, outFade_)             \
    do {                                                                        \
        uint8_t dl_ = (uint8_t)(1u << (s_)->lodCount);                          \
        if (!(0.0f >= (fadeParam_))) {                                          \
            uint8_t cur_ = *(outMask_);                                         \
            uint8_t prev_ = (uint8_t)(dl_ >> 1);                                \
            uint8_t both_ = (uint8_t)(prev_ | dl_);                             \
            if (cur_ == prev_) {                                                \
                *(outMask_) = both_;                                            \
                *(outFade_) = 1.0f;                                             \
                return;                                                         \
            }                                                                   \
            if (cur_ == both_) {                                                \
                float nf_ = *(outFade_) - (fadeParam_);                         \
                *(outFade_) = nf_;                                              \
                if (!(0.0f >= nf_)) {                                           \
                    return;                                                     \
                }                                                               \
                *(outMask_) = dl_;                                              \
                *(outFade_) = 0.0f;                                             \
                return;                                                         \
            }                                                                   \
        }                                                                       \
        *(outMask_) = dl_;                                                      \
        *(outFade_) = 0.0f;                                                     \
    } while (0)

#define EF_LOD_FADE_COLD_BODY(s_, dist2_, lodIdx_, lodMask_, fadeBits_, fadeParam_, outMask_, outFade_) \
    do {                                                                        \
        if ((int32_t)(fadeBits_) >= 0) {                                        \
            if ((fadeBits_) != 0u) {                                            \
                float fw_ = ef_u32_to_f32((fadeBits_));                         \
                if (fw_ > 0.0f) {                                               \
                    float dist_ = _mm_cvtss_f32(_mm_sqrt_ss(_mm_set_ss((dist2_)))); \
                    float rem_ = (s_)->distances[(lodIdx_)] - dist_;            \
                    if (fw_ > rem_) {                                           \
                        *(outMask_) = (uint8_t)(((lodMask_) << 1) | (lodMask_));\
                        *(outFade_) = rem_ / fw_;                               \
                        return;                                                 \
                    }                                                           \
                }                                                               \
            }                                                                   \
            *(outMask_) = (lodMask_);                                           \
            *(outFade_) = 0.0f;                                                 \
            return;                                                             \
        }                                                                       \
        if ((fadeBits_) == 0x80000000u) {                                       \
            float dist_ = _mm_cvtss_f32(_mm_sqrt_ss(_mm_set_ss((dist2_))));     \
            float prevD_ = ((lodIdx_) >= 1u) ? (s_)->distances[(lodIdx_) - 1u] : (s_)->size; \
            float num_ = dist_ - prevD_;                                        \
            float den_ = (s_)->distances[(lodIdx_)] - prevD_;                   \
            float mx_ = (0.0f > num_) ? 0.0f : num_;                            \
            *(outMask_) = (lodMask_);                                           \
            *(outFade_) = mx_ / den_;                                           \
            return;                                                             \
        }                                                                       \
        if (((fadeBits_) & ~2u) == 0x80000001u) {                               \
            if (!(0.0f >= (fadeParam_))) {                                      \
                if ((fadeBits_) & 2u) {                                         \
                    uint8_t cur_ = *(outMask_);                                 \
                    uint8_t prev_ = (uint8_t)((lodMask_) >> 1);                 \
                    uint8_t both_ = (uint8_t)(prev_ | (lodMask_));              \
                    if (cur_ == prev_) {                                        \
                        *(outMask_) = both_;                                    \
                        *(outFade_) = 1.0f;                                     \
                        return;                                                 \
                    }                                                           \
                    if (cur_ == both_) {                                        \
                        float nf_ = *(outFade_) - (fadeParam_);                 \
                        *(outFade_) = nf_;                                      \
                        if (!(0.0f >= nf_)) {                                   \
                            return;                                             \
                        }                                                       \
                        *(outMask_) = (lodMask_);                               \
                        *(outFade_) = 0.0f;                                     \
                        return;                                                 \
                    }                                                           \
                }                                                               \
                if ((lodMask_) < 0x80u) {                                       \
                    uint8_t cur_ = *(outMask_);                                 \
                    uint8_t nxt_ = (uint8_t)((lodMask_) << 1);                  \
                    uint8_t both_ = (uint8_t)(nxt_ | (lodMask_));               \
                    if (cur_ == nxt_) {                                         \
                        *(outMask_) = both_;                                    \
                        *(outFade_) = 0.0f;                                     \
                        return;                                                 \
                    }                                                           \
                    if (cur_ == both_) {                                        \
                        float nf_ = *(outFade_) + (fadeParam_);                 \
                        *(outFade_) = nf_;                                      \
                        if (!(nf_ >= 1.0f)) {                                   \
                            return;                                             \
                        }                                                       \
                        *(outMask_) = (lodMask_);                               \
                        *(outFade_) = 0.0f;                                     \
                        return;                                                 \
                    }                                                           \
                }                                                               \
            }                                                                   \
        }                                                                       \
        *(outMask_) = (lodMask_);                                               \
        *(outFade_) = 0.0f;                                                     \
    } while (0)

static inline int ef_lod_prepare_setup(const LodLoopV3Context *ctx, LodRangeSetup *out)
{
    if (!ctx || !ctx->manager || !ctx->params || !ctx->masks || !ctx->fades) {
        return 0;
    }

    const LodLoopV3Runtime *rt = ctx->runtime;
    int isPrimary = (ctx->isPrimary != 0u)
        && rt != NULL
        && rt->globalMgrSlot != NULL
        && (ctx->manager == *rt->globalMgrSlot);

    out->useBitset = 0;
    out->refreshBucket = 0;
    out->bitCap = 0;
    out->bitsPtr = NULL;

    if (isPrimary && rt->bitsetControl != NULL) {
        LodBitsetControl *ctrl = rt->bitsetControl;
        uint32_t nextPass = __sync_add_and_fetch(&ctrl->passCounter, 1u);
        out->refreshBucket = nextPass & 255u;

        // Acquire-ordered snapshot matching LodGroupNative.EnsureBitCapacity publish order:
        // writer sets bitCapacity=0 -> barrier -> bitsPtr=newBuf -> barrier -> bitCapacity=newCap.
        uint32_t cap = *(const volatile uint32_t *)&ctrl->bitCapacity;
        __asm__ __volatile__("" ::: "memory");
        const uint8_t *bits = *(const uint8_t *const volatile *)&ctrl->bitsPtr;
        if (cap > 0u && bits != NULL) {
            out->bitCap = cap;
            out->bitsPtr = bits;
            out->useBitset = 1;
        }
    }

    if (ctx->count <= 1ULL) {
        return 0;
    }

    const uint8_t *mgr = (const uint8_t *)ctx->manager;
    const LodGroupDesc *slots = *(const LodGroupDesc *const *)(mgr + 0x08);
    if (!slots) {
        return 0;
    }

    const uint8_t *prm = (const uint8_t *)ctx->params;
    out->slots = slots;
    out->maxLod = *(const uint32_t *)(mgr + 0x2C);
    out->camX = *(const float *)(prm + 0x04);
    out->camY = *(const float *)(prm + 0x08);
    out->camZ = *(const float *)(prm + 0x0C);
    return 1;
}

#define EF_PREFETCH_SLOT_3CL(s_)                                                \
    do {                                                                        \
        const char *pfp_ = (const char *)(s_);                                  \
        _mm_prefetch(pfp_ + 0x00, _MM_HINT_T0);                                 \
        _mm_prefetch(pfp_ + 0x40, _MM_HINT_T0);                                 \
        _mm_prefetch(pfp_ + 0x60, _MM_HINT_T0);                                 \
    } while (0)

#define EF_PREFETCH_DENSE_2CL(s_)                                               \
    do {                                                                        \
        const char *pfp_ = (const char *)(s_);                                  \
        _mm_prefetch(pfp_ + 0x00, _MM_HINT_T0);                                 \
        _mm_prefetch(pfp_ + 0x40, _MM_HINT_T0);                                 \
    } while (0)

#define EF_SHOULD_SKIP_SCALAR(idx_, masks_, st_)                                \
    ((st_)->useBitset                                                           \
        && (masks_)[(idx_)] == 0x80u                                            \
        && ((((uint32_t)((idx_) >> 13)) & 255u) != (st_)->refreshBucket)        \
        && ((idx_) < (uint64_t)(st_)->bitCap)                                   \
        && ((((st_)->bitsPtr[(idx_) >> 3] >> ((idx_) & 7u)) & 1u) != 0u))

// ==============================================================================
// AVX2 Kernel: 32-slot chunk classifier + cross-chunk batching + 8-lane distances
// ==============================================================================

__attribute__((target("avx2"), noinline, cold))
static void ef_lod_culled_anim_avx2(
    const LodGroupDesc *s,
    float fadeParam,
    uint8_t *outMask,
    float *outFade)
{
    EF_LOD_CULLED_ANIM_BODY(s, fadeParam, outMask, outFade);
}

__attribute__((target("avx2"), noinline, cold))
static void ef_lod_fade_cold_avx2(
    const LodGroupDesc *s,
    float dist2,
    uint32_t lodIdx,
    uint8_t lodMask,
    uint32_t fadeBits,
    float fadeParam,
    uint8_t *outMask,
    float *outFade)
{
    EF_LOD_FADE_COLD_BODY(s, dist2, lodIdx, lodMask, fadeBits, fadeParam, outMask, outFade);
}

__attribute__((target("avx2"), always_inline))
static inline void ef_lod_eval_one_avx2(
    const LodGroupDesc *s,
    uint8_t *outMask,
    float *outFade,
    uint32_t maxLod,
    uint8_t maxLodBit,
    float fadeParam,
    float distScaleSq,
    __m128 vCam,
    const LodLoopV3Runtime *rt,
    __m256 vZero256)
{
    uint8_t forced = s->forceLodMask;
    if (__builtin_expect(forced != 0u, 0)) {
        *outMask = forced;
        *outFade = 0.0f;
        return;
    }

    __m128 p = _mm_sub_ps(_mm_loadu_ps(&s->x), vCam);
    p = _mm_mul_ps(p, p);
    float vx = _mm_cvtss_f32(p);
    float vy = _mm_cvtss_f32(_mm_shuffle_ps(p, p, 1));
    float vz = _mm_cvtss_f32(_mm_movehl_ps(p, p));
    float dist2 = ((vx + vy) + vz) * distScaleSq;

    if (__builtin_expect(!(dist2 >= 0.0f), 0)) {
        ef_lod_slow_fallback(s, dist2, maxLod, maxLodBit, fadeParam, rt, outMask, outFade);
        return;
    }

    uint32_t lodCount = s->lodCount;
    if (__builtin_expect(lodCount > 8u, 0)) {
        float maxD = s->maxDistance;
        if ((maxD <= 0.0f) || (dist2 >= maxD * maxD) || (maxLod >= lodCount)) {
            *outMask = 0;
            *outFade = 0.0f;
        } else {
            ef_lod_slow_fallback(s, dist2, maxLod, maxLodBit, fadeParam, rt, outMask, outFade);
        }
        return;
    }

    float maxD = s->maxDistance;
    int isActive = (!(maxD <= 0.0f)) & (!(dist2 >= maxD * maxD)) & (maxLod < lodCount);
    uint32_t validMask = isActive ? (((1u << lodCount) - 1u) & (~0u << (maxLod & 7u))) : 0u;

    __m256 vd = _mm256_loadu_ps(s->distances);
    __m256 vdsq = _mm256_mul_ps(vd, vd);
    __m256 vd2 = _mm256_set1_ps(dist2);
    __m256 vpos = _mm256_cmp_ps(vd, vZero256, _CMP_NLE_UQ);
    __m256 vlt = _mm256_cmp_ps(vd2, vdsq, _CMP_NGE_UQ);
    uint32_t hit = (uint32_t)_mm256_movemask_ps(_mm256_and_ps(vpos, vlt)) & validMask;

    uint32_t hitIdx = (uint32_t)__builtin_ctz(hit | 0x100u);
    uint32_t checkIdx = (hit != 0u) ? hitIdx : ((lodCount - 1u) & 7u);
    uint8_t outM = (hit != 0u) ? (uint8_t)((uint32_t)maxLodBit << ((hitIdx - maxLod) & 7u)) : 0u;

    uint32_t fadeBits = s->fadeInfo[checkIdx];
    if (__builtin_expect(fadeBits == 0u, 1)) {
        *outMask = outM;
        *outFade = 0.0f;
        return;
    }

    if (hit == 0u) {
        if (__builtin_expect((!isActive) & ((lodCount - 1u) < 7u) & ((fadeBits & ~2u) == 0x80000001u), 0)) {
            ef_lod_culled_anim_avx2(s, fadeParam, outMask, outFade);
        } else {
            *outMask = 0;
            *outFade = 0.0f;
        }
        return;
    }

    // Check integer sign before converting fadeBits to float so Animated CrossFade sentinels
    // (0x80000001 / 0x80000003, IEEE-754 negative subnormals) never hit vsubss FP microcode assists on Intel.
    if (__builtin_expect((int32_t)fadeBits > 0, 1)) {
        float fadeWidth = ef_u32_to_f32(fadeBits);
        float lodDist = s->distances[checkIdx];
        float innerSafe = (lodDist - fadeWidth) - (lodDist * 1e-6f + 1e-30f);
        // (innerSafe > 0.0f) ? innerSafe : 0.0f compiles to vmaxss(innerSafe, 0.0f); yields 0.0f on <= 0 or NaN.
        float clamped = (innerSafe > 0.0f) ? innerSafe : 0.0f;
        if (__builtin_expect(dist2 < clamped * clamped, 1)) {
            *outMask = outM;
            *outFade = 0.0f;
            return;
        }
    }

    ef_lod_fade_cold_avx2(s, dist2, hitIdx, outM, fadeBits, fadeParam, outMask, outFade);
}

__attribute__((target("avx2"), noinline))
static void ef_lod_drain_sparse_avx2(const uint64_t *act, uint32_t nAct, const LodEvalArgs *a)
{
    const LodGroupDesc *slots = a->slots;
    uint8_t *masks = a->masks;
    float *fades = a->fades;
    const uint32_t maxLod = a->maxLod;
    const uint8_t maxLodBit = a->maxLodBit;
    const float fadeParam = a->fadeParam;
    const float distScaleSq = a->distScaleSq;
    const LodLoopV3Runtime *rt = a->rt;
    const __m128 vCam = _mm_set_ps(0.0f, a->camZ, a->camY, a->camX);
    const __m256 vZero256 = _mm256_setzero_ps();

    enum { PF = 8 };
    uint32_t pfInit = (nAct < PF) ? nAct : PF;
    for (uint32_t p = 0; p < pfInit; p++) {
        EF_PREFETCH_SLOT_3CL(slots + act[p]);
    }
    uint32_t k = 0;
    if (nAct > PF) {
        uint32_t mainEnd = nAct - PF;
        for (; k < mainEnd; k++) {
            EF_PREFETCH_SLOT_3CL(slots + act[k + PF]);
            uint64_t idx = act[k];
            ef_lod_eval_one_avx2(
                slots + idx, masks + idx, fades + idx,
                maxLod, maxLodBit, fadeParam, distScaleSq, vCam, rt, vZero256);
        }
    }
    for (; k < nAct; k++) {
        uint64_t idx = act[k];
        ef_lod_eval_one_avx2(
            slots + idx, masks + idx, fades + idx,
            maxLod, maxLodBit, fadeParam, distScaleSq, vCam, rt, vZero256);
    }
}

__attribute__((target("avx2"), noinline))
static void ef_lod_drain_dense_avx2(uint64_t startIdx, uint64_t runLen, const LodEvalArgs *a)
{
    const LodGroupDesc *p = a->slots + startIdx;
    uint8_t *pm = a->masks + startIdx;
    float *pf = a->fades + startIdx;
    const uint32_t maxLod = a->maxLod;
    const uint8_t maxLodBit = a->maxLodBit;
    const float fadeParam = a->fadeParam;
    const float distScaleSq = a->distScaleSq;
    const LodLoopV3Runtime *rt = a->rt;
    const __m128 vCam = _mm_set_ps(0.0f, a->camZ, a->camY, a->camX);
    const __m256 vZero256 = _mm256_setzero_ps();

    enum { PF = 8 };
    uint64_t pfInit = (runLen < PF) ? runLen : PF;
    for (uint64_t i = 0; i < pfInit; i++) {
        EF_PREFETCH_DENSE_2CL(p + i);
    }
    uint64_t k = 0;
    if (runLen > PF) {
        uint64_t mainEnd = runLen - PF;
        for (; k < mainEnd; k++, p++, pm++, pf++) {
            EF_PREFETCH_DENSE_2CL(p + PF);
            ef_lod_eval_one_avx2(
                p, pm, pf, maxLod, maxLodBit, fadeParam, distScaleSq, vCam, rt, vZero256);
        }
    }
    for (; k < runLen; k++, p++, pm++, pf++) {
        ef_lod_eval_one_avx2(
            p, pm, pf, maxLod, maxLodBit, fadeParam, distScaleSq, vCam, rt, vZero256);
    }
}

__attribute__((target("avx2"), always_inline))
static inline uint32_t ef_chunk_active_mask_avx2(
    uint64_t idx,
    const uint8_t *masks,
    const LodRangeSetup *st,
    __m256i v80_256)
{
    if (st->useBitset
        && ((((uint32_t)(idx >> 13)) & 255u) != st->refreshBucket)
        && (idx + 32ULL <= (uint64_t)st->bitCap))
    {
        uint32_t fbits;
        __builtin_memcpy(&fbits, st->bitsPtr + (idx >> 3), 4);
        if (fbits != 0u) {
            __m256i m = _mm256_loadu_si256((const __m256i *)(masks + idx));
            uint32_t is80 = (uint32_t)_mm256_movemask_epi8(_mm256_cmpeq_epi8(m, v80_256));
            return ~(is80 & fbits);
        }
    }
    return 0xFFFFFFFFu;
}

__attribute__((target("avx2")))
static void ef_lod_process_range_avx2(
    const LodLoopV3Context *ctx,
    uint64_t start,
    uint64_t end,
    const LodRangeSetup *st)
{
    uint8_t *masks = ctx->masks;
    const LodEvalArgs evalArgs = {
        st->slots, masks, ctx->fades, ctx->runtime,
        st->maxLod, (uint8_t)ctx->maxLodBit, ctx->fadeParam, ctx->distScaleSq,
        st->camX, st->camY, st->camZ
    };
    const __m256i v80_256 = _mm256_set1_epi8((char)0x80);

    // Bounded capacity: nAct is strictly < 128 before any chunk or tail adds <= 31 indices (max 158 < 160).
    uint64_t act[160];
    uint32_t nAct = 0;
    uint64_t idx = start;

    // 1. Unaligned prefix up to next 32-slot boundary (never straddles 8192-slot refresh blocks).
    if (idx < end && (idx & 31ULL) != 0ULL) {
        uint64_t alignedEnd = (idx + 31ULL) & ~31ULL;
        if (alignedEnd > end) {
            alignedEnd = end;
        }
        for (; idx < alignedEnd; idx++) {
            if (!EF_SHOULD_SKIP_SCALAR(idx, masks, st)) {
                act[nAct++] = idx;
            }
        }
    }

    // 2. Aligned 32-slot chunks with cross-chunk sparse batching and contiguous dense-run merging.
    while (idx + 32ULL <= end) {
        uint32_t activeMask = ef_chunk_active_mask_avx2(idx, masks, st, v80_256);
        if (activeMask == 0u) {
            idx += 32ULL;
            continue;
        }

        if (activeMask == 0xFFFFFFFFu) {
            if (nAct > 0u) {
                ef_lod_drain_sparse_avx2(act, nAct, &evalArgs);
                nAct = 0u;
            }
            uint64_t denseStart = idx;
            idx += 32ULL;
            while (idx + 32ULL <= end
                && ef_chunk_active_mask_avx2(idx, masks, st, v80_256) == 0xFFFFFFFFu)
            {
                idx += 32ULL;
            }
            ef_lod_drain_dense_avx2(denseStart, idx - denseStart, &evalArgs);
            continue;
        }

        uint32_t m = activeMask;
        while (m != 0u) {
            uint32_t bit = (uint32_t)__builtin_ctz(m);
            m &= m - 1u;
            act[nAct++] = idx + (uint64_t)bit;
        }
        idx += 32ULL;

        if (nAct >= 128u) {
            ef_lod_drain_sparse_avx2(act, nAct, &evalArgs);
            nAct = 0u;
        }
    }

    // 3. Trailing slots (< 32).
    if (idx < end) {
        for (; idx < end; idx++) {
            if (!EF_SHOULD_SKIP_SCALAR(idx, masks, st)) {
                act[nAct++] = idx;
            }
        }
    }

    if (nAct > 0u) {
        ef_lod_drain_sparse_avx2(act, nAct, &evalArgs);
    }
}

__declspec(dllexport)
__attribute__((target("avx2")))
void EngineFixesLodLoopV3Avx2(const LodLoopV3Context *ctx)
{
    LodRangeSetup st;
    if (!ef_lod_prepare_setup(ctx, &st)) {
        return;
    }
    ef_lod_process_range_avx2(ctx, 1ULL, ctx->count, &st);
}

// ==============================================================================
// Baseline SSE2 Kernel: 16-slot chunk classifier + cross-chunk batching + 4+4 distances
// (Zero AVX/AVX2/VEX/SSE3/SSSE3/SSE4/BMI/POPCNT instructions)
// ==============================================================================

__attribute__((noinline, cold))
static void ef_lod_culled_anim_sse2(
    const LodGroupDesc *s,
    float fadeParam,
    uint8_t *outMask,
    float *outFade)
{
    EF_LOD_CULLED_ANIM_BODY(s, fadeParam, outMask, outFade);
}

__attribute__((noinline, cold))
static void ef_lod_fade_cold_sse2(
    const LodGroupDesc *s,
    float dist2,
    uint32_t lodIdx,
    uint8_t lodMask,
    uint32_t fadeBits,
    float fadeParam,
    uint8_t *outMask,
    float *outFade)
{
    EF_LOD_FADE_COLD_BODY(s, dist2, lodIdx, lodMask, fadeBits, fadeParam, outMask, outFade);
}

__attribute__((always_inline))
static inline void ef_lod_eval_one_sse2(
    const LodGroupDesc *s,
    uint8_t *outMask,
    float *outFade,
    uint32_t maxLod,
    uint8_t maxLodBit,
    float fadeParam,
    float distScaleSq,
    __m128 vCam,
    const LodLoopV3Runtime *rt,
    __m128 vZero128)
{
    uint8_t forced = s->forceLodMask;
    if (__builtin_expect(forced != 0u, 0)) {
        *outMask = forced;
        *outFade = 0.0f;
        return;
    }

    __m128 p = _mm_sub_ps(_mm_loadu_ps(&s->x), vCam);
    p = _mm_mul_ps(p, p);
    float vx = _mm_cvtss_f32(p);
    float vy = _mm_cvtss_f32(_mm_shuffle_ps(p, p, 1));
    float vz = _mm_cvtss_f32(_mm_movehl_ps(p, p));
    float dist2 = ((vx + vy) + vz) * distScaleSq;

    if (__builtin_expect(!(dist2 >= 0.0f), 0)) {
        ef_lod_slow_fallback(s, dist2, maxLod, maxLodBit, fadeParam, rt, outMask, outFade);
        return;
    }

    uint32_t lodCount = s->lodCount;
    if (__builtin_expect(lodCount > 8u, 0)) {
        float maxD = s->maxDistance;
        if ((maxD <= 0.0f) || (dist2 >= maxD * maxD) || (maxLod >= lodCount)) {
            *outMask = 0;
            *outFade = 0.0f;
        } else {
            ef_lod_slow_fallback(s, dist2, maxLod, maxLodBit, fadeParam, rt, outMask, outFade);
        }
        return;
    }

    float maxD = s->maxDistance;
    int isActive = (!(maxD <= 0.0f)) & (!(dist2 >= maxD * maxD)) & (maxLod < lodCount);
    uint32_t validMask = isActive ? (((1u << lodCount) - 1u) & (~0u << (maxLod & 7u))) : 0u;

    __m128 vd2 = _mm_set1_ps(dist2);
    __m128 vd0 = _mm_loadu_ps(&s->distances[0]);
    __m128 vdsq0 = _mm_mul_ps(vd0, vd0);
    __m128 vpos0 = _mm_cmpnle_ps(vd0, vZero128);
    __m128 vlt0 = _mm_cmpnge_ps(vd2, vdsq0);
    uint32_t hit = (uint32_t)_mm_movemask_ps(_mm_and_ps(vpos0, vlt0));
    if (__builtin_expect((validMask & 0xF0u) != 0u, 0)) {
        __m128 vd1 = _mm_loadu_ps(&s->distances[4]);
        __m128 vdsq1 = _mm_mul_ps(vd1, vd1);
        __m128 vpos1 = _mm_cmpnle_ps(vd1, vZero128);
        __m128 vlt1 = _mm_cmpnge_ps(vd2, vdsq1);
        hit |= ((uint32_t)_mm_movemask_ps(_mm_and_ps(vpos1, vlt1))) << 4;
    }
    hit &= validMask;

    uint32_t hitIdx = (uint32_t)__builtin_ctz(hit | 0x100u);
    uint32_t checkIdx = (hit != 0u) ? hitIdx : ((lodCount - 1u) & 7u);
    uint8_t outM = (hit != 0u) ? (uint8_t)((uint32_t)maxLodBit << ((hitIdx - maxLod) & 7u)) : 0u;

    uint32_t fadeBits = s->fadeInfo[checkIdx];
    if (__builtin_expect(fadeBits == 0u, 1)) {
        *outMask = outM;
        *outFade = 0.0f;
        return;
    }

    if (hit == 0u) {
        if (__builtin_expect((!isActive) & ((lodCount - 1u) < 7u) & ((fadeBits & ~2u) == 0x80000001u), 0)) {
            ef_lod_culled_anim_sse2(s, fadeParam, outMask, outFade);
        } else {
            *outMask = 0;
            *outFade = 0.0f;
        }
        return;
    }

    // Check integer sign before converting fadeBits to float so Animated CrossFade sentinels
    // (0x80000001 / 0x80000003, IEEE-754 negative subnormals) never hit subss FP microcode assists on Intel.
    if (__builtin_expect((int32_t)fadeBits > 0, 1)) {
        float fadeWidth = ef_u32_to_f32(fadeBits);
        float lodDist = s->distances[checkIdx];
        float innerSafe = (lodDist - fadeWidth) - (lodDist * 1e-6f + 1e-30f);
        float clamped = (innerSafe > 0.0f) ? innerSafe : 0.0f;
        if (__builtin_expect(dist2 < clamped * clamped, 1)) {
            *outMask = outM;
            *outFade = 0.0f;
            return;
        }
    }

    ef_lod_fade_cold_sse2(s, dist2, hitIdx, outM, fadeBits, fadeParam, outMask, outFade);
}

__attribute__((noinline))
static void ef_lod_drain_sparse_sse2(const uint64_t *act, uint32_t nAct, const LodEvalArgs *a)
{
    const LodGroupDesc *slots = a->slots;
    uint8_t *masks = a->masks;
    float *fades = a->fades;
    const uint32_t maxLod = a->maxLod;
    const uint8_t maxLodBit = a->maxLodBit;
    const float fadeParam = a->fadeParam;
    const float distScaleSq = a->distScaleSq;
    const LodLoopV3Runtime *rt = a->rt;
    const __m128 vCam = _mm_set_ps(0.0f, a->camZ, a->camY, a->camX);
    const __m128 vZero128 = _mm_setzero_ps();

    enum { PF = 8 };
    uint32_t pfInit = (nAct < PF) ? nAct : PF;
    for (uint32_t p = 0; p < pfInit; p++) {
        EF_PREFETCH_SLOT_3CL(slots + act[p]);
    }
    uint32_t k = 0;
    if (nAct > PF) {
        uint32_t mainEnd = nAct - PF;
        for (; k < mainEnd; k++) {
            EF_PREFETCH_SLOT_3CL(slots + act[k + PF]);
            uint64_t idx = act[k];
            ef_lod_eval_one_sse2(
                slots + idx, masks + idx, fades + idx,
                maxLod, maxLodBit, fadeParam, distScaleSq, vCam, rt, vZero128);
        }
    }
    for (; k < nAct; k++) {
        uint64_t idx = act[k];
        ef_lod_eval_one_sse2(
            slots + idx, masks + idx, fades + idx,
            maxLod, maxLodBit, fadeParam, distScaleSq, vCam, rt, vZero128);
    }
}

__attribute__((noinline))
static void ef_lod_drain_dense_sse2(uint64_t startIdx, uint64_t runLen, const LodEvalArgs *a)
{
    const LodGroupDesc *p = a->slots + startIdx;
    uint8_t *pm = a->masks + startIdx;
    float *pf = a->fades + startIdx;
    const uint32_t maxLod = a->maxLod;
    const uint8_t maxLodBit = a->maxLodBit;
    const float fadeParam = a->fadeParam;
    const float distScaleSq = a->distScaleSq;
    const LodLoopV3Runtime *rt = a->rt;
    const __m128 vCam = _mm_set_ps(0.0f, a->camZ, a->camY, a->camX);
    const __m128 vZero128 = _mm_setzero_ps();

    enum { PF = 8 };
    uint64_t pfInit = (runLen < PF) ? runLen : PF;
    for (uint64_t i = 0; i < pfInit; i++) {
        EF_PREFETCH_DENSE_2CL(p + i);
    }
    uint64_t k = 0;
    if (runLen > PF) {
        uint64_t mainEnd = runLen - PF;
        for (; k < mainEnd; k++, p++, pm++, pf++) {
            EF_PREFETCH_DENSE_2CL(p + PF);
            ef_lod_eval_one_sse2(
                p, pm, pf, maxLod, maxLodBit, fadeParam, distScaleSq, vCam, rt, vZero128);
        }
    }
    for (; k < runLen; k++, p++, pm++, pf++) {
        ef_lod_eval_one_sse2(
            p, pm, pf, maxLod, maxLodBit, fadeParam, distScaleSq, vCam, rt, vZero128);
    }
}

__attribute__((always_inline))
static inline uint32_t ef_chunk_active_mask_sse2(
    uint64_t idx,
    const uint8_t *masks,
    const LodRangeSetup *st,
    __m128i v80_128)
{
    if (st->useBitset
        && ((((uint32_t)(idx >> 13)) & 255u) != st->refreshBucket)
        && (idx + 16ULL <= (uint64_t)st->bitCap))
    {
        uint16_t fbits;
        __builtin_memcpy(&fbits, st->bitsPtr + (idx >> 3), 2);
        if (fbits != 0u) {
            __m128i m = _mm_loadu_si128((const __m128i *)(masks + idx));
            uint32_t is80 = (uint32_t)_mm_movemask_epi8(_mm_cmpeq_epi8(m, v80_128));
            return (~(is80 & (uint32_t)fbits)) & 0xFFFFu;
        }
    }
    return 0xFFFFu;
}

static void ef_lod_process_range_sse2(
    const LodLoopV3Context *ctx,
    uint64_t start,
    uint64_t end,
    const LodRangeSetup *st)
{
    uint8_t *masks = ctx->masks;
    const LodEvalArgs evalArgs = {
        st->slots, masks, ctx->fades, ctx->runtime,
        st->maxLod, (uint8_t)ctx->maxLodBit, ctx->fadeParam, ctx->distScaleSq,
        st->camX, st->camY, st->camZ
    };
    const __m128i v80_128 = _mm_set1_epi8((char)0x80);

    // Bounded capacity: nAct is strictly < 128 before any chunk or tail adds <= 15 indices (max 142 < 160).
    uint64_t act[160];
    uint32_t nAct = 0;
    uint64_t idx = start;

    // 1. Unaligned prefix up to next 16-slot boundary.
    if (idx < end && (idx & 15ULL) != 0ULL) {
        uint64_t alignedEnd = (idx + 15ULL) & ~15ULL;
        if (alignedEnd > end) {
            alignedEnd = end;
        }
        for (; idx < alignedEnd; idx++) {
            if (!EF_SHOULD_SKIP_SCALAR(idx, masks, st)) {
                act[nAct++] = idx;
            }
        }
    }

    // 2. Aligned 16-slot chunks with cross-chunk sparse batching and contiguous dense-run merging.
    while (idx + 16ULL <= end) {
        uint32_t activeMask = ef_chunk_active_mask_sse2(idx, masks, st, v80_128);
        if (activeMask == 0u) {
            idx += 16ULL;
            continue;
        }

        if (activeMask == 0xFFFFu) {
            if (nAct > 0u) {
                ef_lod_drain_sparse_sse2(act, nAct, &evalArgs);
                nAct = 0u;
            }
            uint64_t denseStart = idx;
            idx += 16ULL;
            while (idx + 16ULL <= end
                && ef_chunk_active_mask_sse2(idx, masks, st, v80_128) == 0xFFFFu)
            {
                idx += 16ULL;
            }
            ef_lod_drain_dense_sse2(denseStart, idx - denseStart, &evalArgs);
            continue;
        }

        uint32_t m = activeMask;
        while (m != 0u) {
            uint32_t bit = (uint32_t)__builtin_ctz(m);
            m &= m - 1u;
            act[nAct++] = idx + (uint64_t)bit;
        }
        idx += 16ULL;

        if (nAct >= 128u) {
            ef_lod_drain_sparse_sse2(act, nAct, &evalArgs);
            nAct = 0u;
        }
    }

    // 3. Trailing slots (< 16).
    if (idx < end) {
        for (; idx < end; idx++) {
            if (!EF_SHOULD_SKIP_SCALAR(idx, masks, st)) {
                act[nAct++] = idx;
            }
        }
    }

    if (nAct > 0u) {
        ef_lod_drain_sparse_sse2(act, nAct, &evalArgs);
    }
}

__declspec(dllexport)
void EngineFixesLodLoopV3Sse2(const LodLoopV3Context *ctx)
{
    LodRangeSetup st;
    if (!ef_lod_prepare_setup(ctx, &st)) {
        return;
    }
    ef_lod_process_range_sse2(ctx, 1ULL, ctx->count, &st);
}
