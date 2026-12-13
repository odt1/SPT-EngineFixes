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
// 2. 3rd-cache-line prefetch: prefetches [desc+0x00], [desc+0x40], AND [desc+0x60]
//    (eliminating the 50% unprefetched CL2 miss on forceLodMask at +0x60).
// 3. Dense-chunk fast path (activeMask == 0xFFFFFFFF / 0xFFFF): steps directly by
//    +4 descriptors with zero bsf/imul and linear 64B cache-line streaming prefetch.
// 4. 4-wide bit-exact dist2 + maxDistance SIMD evaluation (-ffp-contract=off).
// 5. Branchless 8-lane AVX2 (or 4+4-lane SSE2) lodDistances[] selection with exact
//    IEEE-754 NaN parity against vanilla comiss/jb.
// 6. Unified sqrt-free CrossFade + None fast path inlined in the hot loop (zero
//    calls, zero vzeroupper, zero sqrtss, zero divss outside the narrow transition
//    band) plus cold inline-ISA handlers for transition-band CrossFade, SpeedTree
//    (0x80000000), and Animated (0x80000001 / 0x80000003, active & culled), keeping
//    exact fallback to runtime->sqrtNegFn / runtime->maskSlowFn for negative/NaN
//    dist2 or invalid lodCount.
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
            float mx_ = (0.0f > num_) ? 0.0f : num_; \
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

#define EF_PREFETCH_DENSE4(s_)                                                  \
    do {                                                                        \
        const char *pfp_ = (const char *)(s_);                                  \
        _mm_prefetch(pfp_ + 0x000, _MM_HINT_T0);                                \
        _mm_prefetch(pfp_ + 0x040, _MM_HINT_T0);                                \
        _mm_prefetch(pfp_ + 0x080, _MM_HINT_T0);                                \
        _mm_prefetch(pfp_ + 0x0C0, _MM_HINT_T0);                                \
        _mm_prefetch(pfp_ + 0x100, _MM_HINT_T0);                                \
        _mm_prefetch(pfp_ + 0x140, _MM_HINT_T0);                                \
        _mm_prefetch(pfp_ + 0x180, _MM_HINT_T0);                                \
    } while (0)

#define EF_SHOULD_SKIP_SCALAR(idx_, masks_, st_)                                \
    ((st_)->useBitset                                                           \
        && (masks_)[(idx_)] == 0x80u                                            \
        && ((((uint32_t)((idx_) >> 13)) & 255u) != (st_)->refreshBucket)        \
        && ((idx_) < (uint64_t)(st_)->bitCap)                                   \
        && ((((st_)->bitsPtr[(idx_) >> 3] >> ((idx_) & 7u)) & 1u) != 0u))

// ==============================================================================
// AVX2 Kernel: 32-slot chunk classifier + 4-wide dist2 + 8-lane AVX2 distances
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
static inline void ef_lod_handle_culled_avx2(
    const LodGroupDesc *s,
    float fadeParam,
    uint8_t *outMask,
    float *outFade)
{
    uint32_t lodCount = s->lodCount;
    if (lodCount != 0u && lodCount < 8u
        && __builtin_expect((s->fadeInfo[lodCount - 1u] & ~2u) == 0x80000001u, 0))
    {
        ef_lod_culled_anim_avx2(s, fadeParam, outMask, outFade);
        return;
    }
    *outMask = 0;
    *outFade = 0.0f;
}

__attribute__((target("avx2"), always_inline))
static inline void ef_lod_handle_fade_avx2(
    const LodGroupDesc *s,
    float dist2,
    uint32_t lodIdx,
    uint8_t lodMask,
    float fadeParam,
    uint8_t *outMask,
    float *outFade)
{
    uint32_t fadeBits = s->fadeInfo[lodIdx];
    if (__builtin_expect((int32_t)fadeBits >= 0, 1)) {
        float fadeWidth = ef_u32_to_f32(fadeBits);
        float lodDist = s->distances[lodIdx];
        float innerSafe = (lodDist - fadeWidth) - (lodDist * 1e-6f + 1e-30f);
        // (innerSafe > 0.0f) ? innerSafe : 0.0f compiles to vmaxss/maxss(innerSafe, 0.0f); yields 0.0f on <= 0 or NaN.
        float clamped = (innerSafe > 0.0f) ? innerSafe : 0.0f;
        if (__builtin_expect(dist2 < clamped * clamped, 1)) {
            *outMask = lodMask;
            *outFade = 0.0f;
            return;
        }
    }
    ef_lod_fade_cold_avx2(s, dist2, lodIdx, lodMask, fadeBits, fadeParam, outMask, outFade);
}

__attribute__((target("avx2"), always_inline))
static inline void ef_lod_eval_active_avx2(
    const LodGroupDesc *s,
    float dist2,
    uint32_t maxLod,
    uint8_t maxLodBit,
    float fadeParam,
    const LodLoopV3Runtime *rt,
    uint8_t *outMask,
    float *outFade,
    __m256 vZero256)
{
    uint32_t lodCount = s->lodCount;
    if (__builtin_expect(lodCount > 8u, 0)) {
        ef_lod_slow_fallback(s, dist2, maxLod, maxLodBit, fadeParam, rt, outMask, outFade);
        return;
    }
    uint32_t validMask = ((1u << lodCount) - 1u) & (~0u << maxLod);
    __m256 vd = _mm256_loadu_ps(s->distances);
    __m256 vdsq = _mm256_mul_ps(vd, vd);
    __m256 vd2 = _mm256_set1_ps(dist2);
    __m256 vpos = _mm256_cmp_ps(vd, vZero256, _CMP_NLE_UQ);
    __m256 vlt = _mm256_cmp_ps(vd2, vdsq, _CMP_NGE_UQ);
    uint32_t hit = (uint32_t)_mm256_movemask_ps(_mm256_and_ps(vpos, vlt)) & validMask;
    if (hit == 0u) {
        *outMask = 0;
        *outFade = 0.0f;
        return;
    }
    uint32_t lodIdx = (uint32_t)__builtin_ctz(hit);
    uint8_t lodMask = (uint8_t)((uint32_t)maxLodBit << (lodIdx - maxLod));
    ef_lod_handle_fade_avx2(s, dist2, lodIdx, lodMask, fadeParam, outMask, outFade);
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
    float camX,
    float camY,
    float camZ,
    const LodLoopV3Runtime *rt,
    __m256 vZero256)
{
    uint8_t forced = s->forceLodMask;
    if (__builtin_expect(forced != 0u, 0)) {
        *outMask = forced;
        *outFade = 0.0f;
        return;
    }

    float dx = s->x - camX;
    float dy = s->y - camY;
    float dz = s->z - camZ;
    float dist2 = ((dx * dx + dy * dy) + dz * dz) * distScaleSq;

    if (__builtin_expect(!(dist2 >= 0.0f), 0)) {
        ef_lod_slow_fallback(s, dist2, maxLod, maxLodBit, fadeParam, rt, outMask, outFade);
        return;
    }

    float maxD = s->maxDistance;
    int culledByMax = (maxD <= 0.0f) || (dist2 >= maxD * maxD);
    if (culledByMax || maxLod >= s->lodCount) {
        ef_lod_handle_culled_avx2(s, fadeParam, outMask, outFade);
        return;
    }

    ef_lod_eval_active_avx2(s, dist2, maxLod, maxLodBit, fadeParam, rt, outMask, outFade, vZero256);
}

__attribute__((target("avx2"), always_inline))
static inline void ef_lod_eval_4_avx2(
    const LodGroupDesc *s0,
    const LodGroupDesc *s1,
    const LodGroupDesc *s2,
    const LodGroupDesc *s3,
    uint8_t *m0, uint8_t *m1, uint8_t *m2, uint8_t *m3,
    float *f0, float *f1, float *f2, float *f3,
    uint32_t maxLod,
    uint8_t maxLodBit,
    float fadeParam,
    const LodLoopV3Runtime *rt,
    __m128 vCam,
    __m128 vScale2,
    __m128 vZero128,
    __m256 vZero256)
{
    uint32_t anyForced = (uint32_t)s0->forceLodMask
        | (uint32_t)s1->forceLodMask
        | (uint32_t)s2->forceLodMask
        | (uint32_t)s3->forceLodMask;

    __m128 p0 = _mm_sub_ps(_mm_loadu_ps(&s0->x), vCam);
    __m128 p1 = _mm_sub_ps(_mm_loadu_ps(&s1->x), vCam);
    __m128 p2 = _mm_sub_ps(_mm_loadu_ps(&s2->x), vCam);
    __m128 p3 = _mm_sub_ps(_mm_loadu_ps(&s3->x), vCam);
    p0 = _mm_mul_ps(p0, p0);
    p1 = _mm_mul_ps(p1, p1);
    p2 = _mm_mul_ps(p2, p2);
    p3 = _mm_mul_ps(p3, p3);

    __m128 t0 = _mm_unpacklo_ps(p0, p1);
    __m128 t1 = _mm_unpacklo_ps(p2, p3);
    __m128 t2 = _mm_unpackhi_ps(p0, p1);
    __m128 t3 = _mm_unpackhi_ps(p2, p3);

    __m128 vx = _mm_movelh_ps(t0, t1);
    __m128 vy = _mm_movehl_ps(t1, t0);
    __m128 vz = _mm_movelh_ps(t2, t3);

    __m128 vdist2 = _mm_mul_ps(_mm_add_ps(_mm_add_ps(vx, vy), vz), vScale2);
    __m128 vmaxD = _mm_set_ps(s3->maxDistance, s2->maxDistance, s1->maxDistance, s0->maxDistance);
    __m128 vmaxD2 = _mm_mul_ps(vmaxD, vmaxD);

    uint32_t validDistMask = (uint32_t)_mm_movemask_ps(_mm_cmpge_ps(vdist2, vZero128));
    uint32_t activeMaxMask = (uint32_t)_mm_movemask_ps(_mm_and_ps(
        _mm_cmpnle_ps(vmaxD, vZero128),
        _mm_cmpnge_ps(vdist2, vmaxD2)));

    if (__builtin_expect(anyForced == 0u && validDistMask == 0xFu && activeMaxMask == 0u, 0)) {
        ef_lod_handle_culled_avx2(s0, fadeParam, m0, f0);
        ef_lod_handle_culled_avx2(s1, fadeParam, m1, f1);
        ef_lod_handle_culled_avx2(s2, fadeParam, m2, f2);
        ef_lod_handle_culled_avx2(s3, fadeParam, m3, f3);
        return;
    }

    float d2[4];
    _mm_storeu_ps(d2, vdist2);

    const LodGroupDesc *ss[4] = { s0, s1, s2, s3 };
    uint8_t *ms[4] = { m0, m1, m2, m3 };
    float *fs[4] = { f0, f1, f2, f3 };

    for (uint32_t j = 0; j < 4u; j++) {
        const LodGroupDesc *s = ss[j];
        if (__builtin_expect(anyForced != 0u && s->forceLodMask != 0u, 0)) {
            *ms[j] = s->forceLodMask;
            *fs[j] = 0.0f;
            continue;
        }
        uint32_t bit = 1u << j;
        if (__builtin_expect((validDistMask & bit) == 0u, 0)) {
            ef_lod_slow_fallback(s, d2[j], maxLod, maxLodBit, fadeParam, rt, ms[j], fs[j]);
            continue;
        }
        if ((activeMaxMask & bit) == 0u || maxLod >= s->lodCount) {
            ef_lod_handle_culled_avx2(s, fadeParam, ms[j], fs[j]);
            continue;
        }
        ef_lod_eval_active_avx2(s, d2[j], maxLod, maxLodBit, fadeParam, rt, ms[j], fs[j], vZero256);
    }
}

__attribute__((target("avx2"), noinline))
static void ef_lod_eval_list_avx2(
    const uint64_t *act,
    uint32_t nAct,
    const LodGroupDesc *slots,
    uint8_t *masks,
    float *fades,
    uint32_t maxLod,
    uint8_t maxLodBit,
    float fadeParam,
    float distScaleSq,
    float camX,
    float camY,
    float camZ,
    const LodLoopV3Runtime *rt)
{
    const __m128 vCam = _mm_set_ps(0.0f, camZ, camY, camX);
    const __m128 vScale2 = _mm_set1_ps(distScaleSq);
    const __m128 vZero128 = _mm_setzero_ps();
    const __m256 vZero256 = _mm256_setzero_ps();

    uint32_t pfInit = (nAct < 4u) ? nAct : 4u;
    for (uint32_t p = 0; p < pfInit; p++) {
        EF_PREFETCH_SLOT_3CL(&slots[act[p]]);
    }

    uint32_t k = 0;
    for (; k + 4u <= nAct; k += 4u) {
        for (uint32_t p = 0; p < 4u && (k + 4u + p) < nAct; p++) {
            EF_PREFETCH_SLOT_3CL(&slots[act[k + 4u + p]]);
        }
        uint64_t i0 = act[k + 0u];
        uint64_t i1 = act[k + 1u];
        uint64_t i2 = act[k + 2u];
        uint64_t i3 = act[k + 3u];
        ef_lod_eval_4_avx2(
            &slots[i0], &slots[i1], &slots[i2], &slots[i3],
            &masks[i0], &masks[i1], &masks[i2], &masks[i3],
            &fades[i0], &fades[i1], &fades[i2], &fades[i3],
            maxLod, maxLodBit, fadeParam, rt,
            vCam, vScale2, vZero128, vZero256);
    }
    for (; k < nAct; k++) {
        uint64_t idx = act[k];
        ef_lod_eval_one_avx2(
            &slots[idx], &masks[idx], &fades[idx],
            maxLod, maxLodBit, fadeParam, distScaleSq,
            camX, camY, camZ, rt, vZero256);
    }
}

__attribute__((target("avx2")))
static void ef_lod_process_range_avx2(
    const LodLoopV3Context *ctx,
    uint64_t start,
    uint64_t end,
    const LodRangeSetup *st)
{
    const LodGroupDesc *slots = st->slots;
    uint8_t *masks = ctx->masks;
    float *fades = ctx->fades;
    const uint32_t maxLod = st->maxLod;
    const uint8_t maxLodBit = (uint8_t)ctx->maxLodBit;
    const float fadeParam = ctx->fadeParam;
    const float distScaleSq = ctx->distScaleSq;
    const float camX = st->camX;
    const float camY = st->camY;
    const float camZ = st->camZ;
    const LodLoopV3Runtime *rt = ctx->runtime;

    const __m128 vCam = _mm_set_ps(0.0f, camZ, camY, camX);
    const __m128 vScale2 = _mm_set1_ps(distScaleSq);
    const __m128 vZero128 = _mm_setzero_ps();
    const __m256 vZero256 = _mm256_setzero_ps();
    const __m256i v80_256 = _mm256_set1_epi8((char)0x80);

    uint64_t act[32];
    uint64_t idx = start;

    // 1. Unaligned prefix up to next 32-slot boundary (never straddles 8192-slot refresh blocks).
    if (idx < end && (idx & 31ULL) != 0ULL) {
        uint64_t alignedEnd = (idx + 31ULL) & ~31ULL;
        if (alignedEnd > end) {
            alignedEnd = end;
        }
        uint32_t nAct = 0;
        for (; idx < alignedEnd; idx++) {
            if (!EF_SHOULD_SKIP_SCALAR(idx, masks, st)) {
                act[nAct++] = idx;
            }
        }
        if (nAct > 0u) {
            ef_lod_eval_list_avx2(
                act, nAct, slots, masks, fades,
                maxLod, maxLodBit, fadeParam, distScaleSq,
                camX, camY, camZ, rt);
        }
    }

    // 2. Aligned 32-slot chunks.
    for (; idx + 32ULL <= end; idx += 32ULL) {
        uint32_t activeMask = 0xFFFFFFFFu;
        if (st->useBitset
            && ((((uint32_t)(idx >> 13)) & 255u) != st->refreshBucket)
            && (idx + 32ULL <= (uint64_t)st->bitCap))
        {
            uint32_t fbits;
            __builtin_memcpy(&fbits, st->bitsPtr + (idx >> 3), 4);
            if (fbits != 0u) {
                __m256i m = _mm256_loadu_si256((const __m256i *)(masks + idx));
                uint32_t is80 = (uint32_t)_mm256_movemask_epi8(_mm256_cmpeq_epi8(m, v80_256));
                activeMask = ~(is80 & fbits);
            }
        }

        if (activeMask == 0u) {
            continue;
        }

        if (activeMask == 0xFFFFFFFFu) {
            const LodGroupDesc *p = slots + idx;
            uint8_t *pm = masks + idx;
            float *pf = fades + idx;
            EF_PREFETCH_DENSE4(p);
            EF_PREFETCH_DENSE4(p + 4);
            for (uint32_t k = 0; k < 32u; k += 4u) {
                if (k + 8u < 32u) {
                    EF_PREFETCH_DENSE4(p + k + 8u);
                }
                ef_lod_eval_4_avx2(
                    p + k + 0u, p + k + 1u, p + k + 2u, p + k + 3u,
                    pm + k + 0u, pm + k + 1u, pm + k + 2u, pm + k + 3u,
                    pf + k + 0u, pf + k + 1u, pf + k + 2u, pf + k + 3u,
                    maxLod, maxLodBit, fadeParam, rt,
                    vCam, vScale2, vZero128, vZero256);
            }
            continue;
        }

        uint32_t nAct = 0;
        uint32_t m = activeMask;
        while (m != 0u) {
            uint32_t bit = (uint32_t)__builtin_ctz(m);
            m &= m - 1u;
            act[nAct++] = idx + (uint64_t)bit;
        }
        ef_lod_eval_list_avx2(
            act, nAct, slots, masks, fades,
            maxLod, maxLodBit, fadeParam, distScaleSq,
            camX, camY, camZ, rt);
    }

    // 3. Trailing slots (< 32).
    if (idx < end) {
        uint32_t nAct = 0;
        for (; idx < end; idx++) {
            if (!EF_SHOULD_SKIP_SCALAR(idx, masks, st)) {
                act[nAct++] = idx;
            }
        }
        if (nAct > 0u) {
            ef_lod_eval_list_avx2(
                act, nAct, slots, masks, fades,
                maxLod, maxLodBit, fadeParam, distScaleSq,
                camX, camY, camZ, rt);
        }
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
// Baseline SSE2 Kernel: 16-slot chunk classifier + 4-wide dist2 + 4+4 SSE2 distances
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
static inline void ef_lod_handle_culled_sse2(
    const LodGroupDesc *s,
    float fadeParam,
    uint8_t *outMask,
    float *outFade)
{
    uint32_t lodCount = s->lodCount;
    if (lodCount != 0u && lodCount < 8u
        && __builtin_expect((s->fadeInfo[lodCount - 1u] & ~2u) == 0x80000001u, 0))
    {
        ef_lod_culled_anim_sse2(s, fadeParam, outMask, outFade);
        return;
    }
    *outMask = 0;
    *outFade = 0.0f;
}

__attribute__((always_inline))
static inline void ef_lod_handle_fade_sse2(
    const LodGroupDesc *s,
    float dist2,
    uint32_t lodIdx,
    uint8_t lodMask,
    float fadeParam,
    uint8_t *outMask,
    float *outFade)
{
    uint32_t fadeBits = s->fadeInfo[lodIdx];
    if (__builtin_expect((int32_t)fadeBits >= 0, 1)) {
        float fadeWidth = ef_u32_to_f32(fadeBits);
        float lodDist = s->distances[lodIdx];
        float innerSafe = (lodDist - fadeWidth) - (lodDist * 1e-6f + 1e-30f);
        float clamped = (innerSafe > 0.0f) ? innerSafe : 0.0f;
        if (__builtin_expect(dist2 < clamped * clamped, 1)) {
            *outMask = lodMask;
            *outFade = 0.0f;
            return;
        }
    }
    ef_lod_fade_cold_sse2(s, dist2, lodIdx, lodMask, fadeBits, fadeParam, outMask, outFade);
}

__attribute__((always_inline))
static inline void ef_lod_eval_active_sse2(
    const LodGroupDesc *s,
    float dist2,
    uint32_t maxLod,
    uint8_t maxLodBit,
    float fadeParam,
    const LodLoopV3Runtime *rt,
    uint8_t *outMask,
    float *outFade,
    __m128 vZero128)
{
    uint32_t lodCount = s->lodCount;
    if (__builtin_expect(lodCount > 8u, 0)) {
        ef_lod_slow_fallback(s, dist2, maxLod, maxLodBit, fadeParam, rt, outMask, outFade);
        return;
    }
    uint32_t validMask = ((1u << lodCount) - 1u) & (~0u << maxLod);
    __m128 vd2 = _mm_set1_ps(dist2);
    uint32_t hit = 0u;

    if ((validMask & 0xFu) != 0u) {
        __m128 vd0 = _mm_loadu_ps(&s->distances[0]);
        __m128 vdsq0 = _mm_mul_ps(vd0, vd0);
        __m128 vpos0 = _mm_cmpnle_ps(vd0, vZero128);
        __m128 vlt0 = _mm_cmpnge_ps(vd2, vdsq0);
        hit = (uint32_t)_mm_movemask_ps(_mm_and_ps(vpos0, vlt0)) & (validMask & 0xFu);
    }

    if (hit == 0u && (validMask & 0xF0u) != 0u) {
        __m128 vd1 = _mm_loadu_ps(&s->distances[4]);
        __m128 vdsq1 = _mm_mul_ps(vd1, vd1);
        __m128 vpos1 = _mm_cmpnle_ps(vd1, vZero128);
        __m128 vlt1 = _mm_cmpnge_ps(vd2, vdsq1);
        hit = (((uint32_t)_mm_movemask_ps(_mm_and_ps(vpos1, vlt1))) << 4) & validMask;
    }

    if (hit == 0u) {
        *outMask = 0;
        *outFade = 0.0f;
        return;
    }
    uint32_t lodIdx = (uint32_t)__builtin_ctz(hit);
    uint8_t lodMask = (uint8_t)((uint32_t)maxLodBit << (lodIdx - maxLod));
    ef_lod_handle_fade_sse2(s, dist2, lodIdx, lodMask, fadeParam, outMask, outFade);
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
    float camX,
    float camY,
    float camZ,
    const LodLoopV3Runtime *rt,
    __m128 vZero128)
{
    uint8_t forced = s->forceLodMask;
    if (__builtin_expect(forced != 0u, 0)) {
        *outMask = forced;
        *outFade = 0.0f;
        return;
    }

    float dx = s->x - camX;
    float dy = s->y - camY;
    float dz = s->z - camZ;
    float dist2 = ((dx * dx + dy * dy) + dz * dz) * distScaleSq;

    if (__builtin_expect(!(dist2 >= 0.0f), 0)) {
        ef_lod_slow_fallback(s, dist2, maxLod, maxLodBit, fadeParam, rt, outMask, outFade);
        return;
    }

    float maxD = s->maxDistance;
    int culledByMax = (maxD <= 0.0f) || (dist2 >= maxD * maxD);
    if (culledByMax || maxLod >= s->lodCount) {
        ef_lod_handle_culled_sse2(s, fadeParam, outMask, outFade);
        return;
    }

    ef_lod_eval_active_sse2(s, dist2, maxLod, maxLodBit, fadeParam, rt, outMask, outFade, vZero128);
}

__attribute__((always_inline))
static inline void ef_lod_eval_4_sse2(
    const LodGroupDesc *s0,
    const LodGroupDesc *s1,
    const LodGroupDesc *s2,
    const LodGroupDesc *s3,
    uint8_t *m0, uint8_t *m1, uint8_t *m2, uint8_t *m3,
    float *f0, float *f1, float *f2, float *f3,
    uint32_t maxLod,
    uint8_t maxLodBit,
    float fadeParam,
    const LodLoopV3Runtime *rt,
    __m128 vCam,
    __m128 vScale2,
    __m128 vZero128)
{
    uint32_t anyForced = (uint32_t)s0->forceLodMask
        | (uint32_t)s1->forceLodMask
        | (uint32_t)s2->forceLodMask
        | (uint32_t)s3->forceLodMask;

    __m128 p0 = _mm_sub_ps(_mm_loadu_ps(&s0->x), vCam);
    __m128 p1 = _mm_sub_ps(_mm_loadu_ps(&s1->x), vCam);
    __m128 p2 = _mm_sub_ps(_mm_loadu_ps(&s2->x), vCam);
    __m128 p3 = _mm_sub_ps(_mm_loadu_ps(&s3->x), vCam);
    p0 = _mm_mul_ps(p0, p0);
    p1 = _mm_mul_ps(p1, p1);
    p2 = _mm_mul_ps(p2, p2);
    p3 = _mm_mul_ps(p3, p3);

    __m128 t0 = _mm_unpacklo_ps(p0, p1);
    __m128 t1 = _mm_unpacklo_ps(p2, p3);
    __m128 t2 = _mm_unpackhi_ps(p0, p1);
    __m128 t3 = _mm_unpackhi_ps(p2, p3);

    __m128 vx = _mm_movelh_ps(t0, t1);
    __m128 vy = _mm_movehl_ps(t1, t0);
    __m128 vz = _mm_movelh_ps(t2, t3);

    __m128 vdist2 = _mm_mul_ps(_mm_add_ps(_mm_add_ps(vx, vy), vz), vScale2);
    __m128 vmaxD = _mm_set_ps(s3->maxDistance, s2->maxDistance, s1->maxDistance, s0->maxDistance);
    __m128 vmaxD2 = _mm_mul_ps(vmaxD, vmaxD);

    uint32_t validDistMask = (uint32_t)_mm_movemask_ps(_mm_cmpge_ps(vdist2, vZero128));
    uint32_t activeMaxMask = (uint32_t)_mm_movemask_ps(_mm_and_ps(
        _mm_cmpnle_ps(vmaxD, vZero128),
        _mm_cmpnge_ps(vdist2, vmaxD2)));

    if (__builtin_expect(anyForced == 0u && validDistMask == 0xFu && activeMaxMask == 0u, 0)) {
        ef_lod_handle_culled_sse2(s0, fadeParam, m0, f0);
        ef_lod_handle_culled_sse2(s1, fadeParam, m1, f1);
        ef_lod_handle_culled_sse2(s2, fadeParam, m2, f2);
        ef_lod_handle_culled_sse2(s3, fadeParam, m3, f3);
        return;
    }

    float d2[4];
    _mm_storeu_ps(d2, vdist2);

    const LodGroupDesc *ss[4] = { s0, s1, s2, s3 };
    uint8_t *ms[4] = { m0, m1, m2, m3 };
    float *fs[4] = { f0, f1, f2, f3 };

    for (uint32_t j = 0; j < 4u; j++) {
        const LodGroupDesc *s = ss[j];
        if (__builtin_expect(anyForced != 0u && s->forceLodMask != 0u, 0)) {
            *ms[j] = s->forceLodMask;
            *fs[j] = 0.0f;
            continue;
        }
        uint32_t bit = 1u << j;
        if (__builtin_expect((validDistMask & bit) == 0u, 0)) {
            ef_lod_slow_fallback(s, d2[j], maxLod, maxLodBit, fadeParam, rt, ms[j], fs[j]);
            continue;
        }
        if ((activeMaxMask & bit) == 0u || maxLod >= s->lodCount) {
            ef_lod_handle_culled_sse2(s, fadeParam, ms[j], fs[j]);
            continue;
        }
        ef_lod_eval_active_sse2(s, d2[j], maxLod, maxLodBit, fadeParam, rt, ms[j], fs[j], vZero128);
    }
}

__attribute__((noinline))
static void ef_lod_eval_list_sse2(
    const uint64_t *act,
    uint32_t nAct,
    const LodGroupDesc *slots,
    uint8_t *masks,
    float *fades,
    uint32_t maxLod,
    uint8_t maxLodBit,
    float fadeParam,
    float distScaleSq,
    float camX,
    float camY,
    float camZ,
    const LodLoopV3Runtime *rt)
{
    const __m128 vCam = _mm_set_ps(0.0f, camZ, camY, camX);
    const __m128 vScale2 = _mm_set1_ps(distScaleSq);
    const __m128 vZero128 = _mm_setzero_ps();

    uint32_t pfInit = (nAct < 4u) ? nAct : 4u;
    for (uint32_t p = 0; p < pfInit; p++) {
        EF_PREFETCH_SLOT_3CL(&slots[act[p]]);
    }

    uint32_t k = 0;
    for (; k + 4u <= nAct; k += 4u) {
        for (uint32_t p = 0; p < 4u && (k + 4u + p) < nAct; p++) {
            EF_PREFETCH_SLOT_3CL(&slots[act[k + 4u + p]]);
        }
        uint64_t i0 = act[k + 0u];
        uint64_t i1 = act[k + 1u];
        uint64_t i2 = act[k + 2u];
        uint64_t i3 = act[k + 3u];
        ef_lod_eval_4_sse2(
            &slots[i0], &slots[i1], &slots[i2], &slots[i3],
            &masks[i0], &masks[i1], &masks[i2], &masks[i3],
            &fades[i0], &fades[i1], &fades[i2], &fades[i3],
            maxLod, maxLodBit, fadeParam, rt,
            vCam, vScale2, vZero128);
    }
    for (; k < nAct; k++) {
        uint64_t idx = act[k];
        ef_lod_eval_one_sse2(
            &slots[idx], &masks[idx], &fades[idx],
            maxLod, maxLodBit, fadeParam, distScaleSq,
            camX, camY, camZ, rt, vZero128);
    }
}

static void ef_lod_process_range_sse2(
    const LodLoopV3Context *ctx,
    uint64_t start,
    uint64_t end,
    const LodRangeSetup *st)
{
    const LodGroupDesc *slots = st->slots;
    uint8_t *masks = ctx->masks;
    float *fades = ctx->fades;
    const uint32_t maxLod = st->maxLod;
    const uint8_t maxLodBit = (uint8_t)ctx->maxLodBit;
    const float fadeParam = ctx->fadeParam;
    const float distScaleSq = ctx->distScaleSq;
    const float camX = st->camX;
    const float camY = st->camY;
    const float camZ = st->camZ;
    const LodLoopV3Runtime *rt = ctx->runtime;

    const __m128 vCam = _mm_set_ps(0.0f, camZ, camY, camX);
    const __m128 vScale2 = _mm_set1_ps(distScaleSq);
    const __m128 vZero128 = _mm_setzero_ps();
    const __m128i v80_128 = _mm_set1_epi8((char)0x80);

    uint64_t act[16];
    uint64_t idx = start;

    // 1. Unaligned prefix up to next 16-slot boundary.
    if (idx < end && (idx & 15ULL) != 0ULL) {
        uint64_t alignedEnd = (idx + 15ULL) & ~15ULL;
        if (alignedEnd > end) {
            alignedEnd = end;
        }
        uint32_t nAct = 0;
        for (; idx < alignedEnd; idx++) {
            if (!EF_SHOULD_SKIP_SCALAR(idx, masks, st)) {
                act[nAct++] = idx;
            }
        }
        if (nAct > 0u) {
            ef_lod_eval_list_sse2(
                act, nAct, slots, masks, fades,
                maxLod, maxLodBit, fadeParam, distScaleSq,
                camX, camY, camZ, rt);
        }
    }

    // 2. Aligned 16-slot chunks.
    for (; idx + 16ULL <= end; idx += 16ULL) {
        uint32_t activeMask = 0xFFFFu;
        if (st->useBitset
            && ((((uint32_t)(idx >> 13)) & 255u) != st->refreshBucket)
            && (idx + 16ULL <= (uint64_t)st->bitCap))
        {
            uint16_t fbits;
            __builtin_memcpy(&fbits, st->bitsPtr + (idx >> 3), 2);
            if (fbits != 0u) {
                __m128i m = _mm_loadu_si128((const __m128i *)(masks + idx));
                uint32_t is80 = (uint32_t)_mm_movemask_epi8(_mm_cmpeq_epi8(m, v80_128));
                activeMask = (~(is80 & (uint32_t)fbits)) & 0xFFFFu;
            }
        }

        if (activeMask == 0u) {
            continue;
        }

        if (activeMask == 0xFFFFu) {
            const LodGroupDesc *p = slots + idx;
            uint8_t *pm = masks + idx;
            float *pf = fades + idx;
            EF_PREFETCH_DENSE4(p);
            EF_PREFETCH_DENSE4(p + 4);
            for (uint32_t k = 0; k < 16u; k += 4u) {
                if (k + 8u < 16u) {
                    EF_PREFETCH_DENSE4(p + k + 8u);
                }
                ef_lod_eval_4_sse2(
                    p + k + 0u, p + k + 1u, p + k + 2u, p + k + 3u,
                    pm + k + 0u, pm + k + 1u, pm + k + 2u, pm + k + 3u,
                    pf + k + 0u, pf + k + 1u, pf + k + 2u, pf + k + 3u,
                    maxLod, maxLodBit, fadeParam, rt,
                    vCam, vScale2, vZero128);
            }
            continue;
        }

        uint32_t nAct = 0;
        uint32_t m = activeMask;
        while (m != 0u) {
            uint32_t bit = (uint32_t)__builtin_ctz(m);
            m &= m - 1u;
            act[nAct++] = idx + (uint64_t)bit;
        }
        ef_lod_eval_list_sse2(
            act, nAct, slots, masks, fades,
            maxLod, maxLodBit, fadeParam, distScaleSq,
            camX, camY, camZ, rt);
    }

    // 3. Trailing slots (< 16).
    if (idx < end) {
        uint32_t nAct = 0;
        for (; idx < end; idx++) {
            if (!EF_SHOULD_SKIP_SCALAR(idx, masks, st)) {
                act[nAct++] = idx;
            }
        }
        if (nAct > 0u) {
            ef_lod_eval_list_sse2(
                act, nAct, slots, masks, fades,
                maxLod, maxLodBit, fadeParam, distScaleSq,
                camX, camY, camZ, rt);
        }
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
