#include <immintrin.h>
#include <stddef.h>
#include <stdint.h>

// Clean-room L1-tiled AVX2 / SSE2 replacement for UnityPlayer!TextureStreamingCombineDesiredMipLevels
// Loop 2 (Unity 2022.3.43f1, RSDS BD9605D7A8BC4F21AF766D4707334ADC1, RVA 0x6696FF..0x669922).
//
// Vanilla Unity loops outer-over-batches (up to ~151 camera/slice batches) x inner-over-textures
// (~5,000+ textures), performing scalar/SSE4 read-modify-writes directly on the 12-byte AoS
// finalMipLevels[] array on every batch (5000 * 12B = 60 KB RMW per batch x 151 batches = ~9 MB/frame).
//
// This stateless kernel tiles TILE_TEX (512) textures into a 4 KB 32-byte-aligned stack accumulator
// in the exact 8-byte {float distSq; uint8_t mip; uint8_t pad[3];} layout of each batch array,
// keeping the accumulator resident in L1D across all batches, reducing 4 textures/iter (AVX2) or
// 2 textures/iter (SSE2), and scattering ONLY distSq (+0x00) and calculatedMip (+0x04) back to
// finalMipLevels[] once per tile (leaving desiredMip, targetMip, pad, and sortKey untouched).
//
// IEEE-754 parity:
// Vanilla Loop 2 compares via `comiss(acc.distSq, batch.distSq); cmova(batch)`, which selects
// `batch` iff `batch < acc` and preserves `acc` on `<`, `==` (including +0.0 vs -0.0), or any NaN.
// x86 `vminps(batch, acc)` / `minps(batch, acc)` (batch FIRST, acc SECOND) has identical IEEE-754
// semantics (`(src1 < src2) ? src1 : src2`) for every possible 32-bit float bit pattern.

#define TILE_TEX 512u

typedef struct {
    float distSq;       // +0x00
    uint8_t mip;        // +0x04
    uint8_t pad[3];     // +0x05..+0x07
} BatchEntry;

_Static_assert(sizeof(BatchEntry) == 8, "BatchEntry must be 8 bytes");
_Static_assert(offsetof(BatchEntry, distSq) == 0, "BatchEntry.distSq offset");
_Static_assert(offsetof(BatchEntry, mip) == 4, "BatchEntry.mip offset");

typedef struct {
    const BatchEntry *data; // +0x00
    uint64_t reserved;      // +0x08
    uint64_t size;          // +0x10
    uint64_t capacity;      // +0x18
} BatchVec;

_Static_assert(sizeof(BatchVec) == 0x20, "BatchVec must be 32 bytes");
_Static_assert(offsetof(BatchVec, data) == 0x00, "BatchVec.data offset");
_Static_assert(offsetof(BatchVec, size) == 0x10, "BatchVec.size offset");

typedef struct {
    float distSq;           // +0x00
    uint8_t calculatedMip;  // +0x04
    uint8_t desiredMip;     // +0x05
    uint8_t targetMip;      // +0x06
    uint8_t pad;            // +0x07
    uint32_t sortKey;       // +0x08
} FinalMipEntry;

_Static_assert(sizeof(FinalMipEntry) == 12, "FinalMipEntry must be 12 bytes");
_Static_assert(offsetof(FinalMipEntry, distSq) == 0, "FinalMipEntry.distSq offset");
_Static_assert(offsetof(FinalMipEntry, calculatedMip) == 4, "FinalMipEntry.calculatedMip offset");

static inline void ef_reduce_scalar(BatchEntry *acc, const BatchEntry *src, uint32_t i, uint32_t limit)
{
    for (; i < limit; i++) {
        float bDist = src[i].distSq;
        if (bDist < acc[i].distSq) {
            acc[i].distSq = bDist;
        }
        uint8_t bMip = src[i].mip;
        if (bMip < acc[i].mip) {
            acc[i].mip = bMip;
        }
    }
}

__declspec(dllexport)
__attribute__((target("avx2")))
void EngineFixesCombineMipBatchesAvx2(
    const void *resultsPtr,
    uint64_t batchCount,
    uint64_t texCount)
{
    if (!resultsPtr || batchCount == 0 || texCount == 0) {
        return;
    }

    const uint8_t *res = (const uint8_t *)resultsPtr;
    const BatchVec *batches = *(const BatchVec *const *)(res + 0x10);
    FinalMipEntry *finalMip = *(FinalMipEntry *const *)(res + 0x50);
    uint64_t finalCount = *(const uint64_t *)(res + 0x60);

    if (!batches || !finalMip || finalCount == 0) {
        return;
    }

    uint64_t totalTex = (texCount < finalCount) ? texCount : finalCount;
    if (totalTex > 0x7FFFFFFFULL) {
        totalTex = 0x7FFFFFFFULL;
    }

    __attribute__((aligned(32))) BatchEntry acc[TILE_TEX];

    for (uint64_t base = 0; base < totalTex; base += TILE_TEX) {
        uint64_t rem = totalTex - base;
        uint32_t tileLen = (rem < TILE_TEX) ? (uint32_t)rem : TILE_TEX;
        FinalMipEntry *tileFinal = finalMip + base;

        // Gather distSq + calculatedMip once per tile from 12B AoS into compact 8B L1 tile.
        for (uint32_t i = 0; i < tileLen; i++) {
            acc[i].distSq = tileFinal[i].distSq;
            acc[i].mip = tileFinal[i].calculatedMip;
            acc[i].pad[0] = 0;
            acc[i].pad[1] = 0;
            acc[i].pad[2] = 0;
        }

        // Reduce all batches against the L1-resident tile.
        for (uint64_t b = 0; b < batchCount; b++) {
            const BatchEntry *bData = batches[b].data;
            uint64_t bSize = batches[b].size;
            if (!bData || bSize <= base) {
                continue;
            }

            uint64_t bRem = bSize - base;
            uint32_t limit = (bRem < (uint64_t)tileLen) ? (uint32_t)bRem : tileLen;
            const BatchEntry *src = bData + base;

            uint32_t i = 0;
            for (; i + 8u <= limit; i += 8u) {
                __m256i a0 = _mm256_load_si256((const __m256i *)(acc + i));
                __m256i s0 = _mm256_loadu_si256((const __m256i *)(src + i));
                __m256 d0 = _mm256_min_ps(_mm256_castsi256_ps(s0), _mm256_castsi256_ps(a0));
                __m256i m0 = _mm256_min_epu8(a0, s0);
                __m256i r0 = _mm256_blend_epi32(_mm256_castps_si256(d0), m0, 0xAA);
                _mm256_store_si256((__m256i *)(acc + i), r0);

                __m256i a1 = _mm256_load_si256((const __m256i *)(acc + i + 4u));
                __m256i s1 = _mm256_loadu_si256((const __m256i *)(src + i + 4u));
                __m256 d1 = _mm256_min_ps(_mm256_castsi256_ps(s1), _mm256_castsi256_ps(a1));
                __m256i m1 = _mm256_min_epu8(a1, s1);
                __m256i r1 = _mm256_blend_epi32(_mm256_castps_si256(d1), m1, 0xAA);
                _mm256_store_si256((__m256i *)(acc + i + 4u), r1);
            }
            if (i + 4u <= limit) {
                __m256i a0 = _mm256_load_si256((const __m256i *)(acc + i));
                __m256i s0 = _mm256_loadu_si256((const __m256i *)(src + i));
                __m256 d0 = _mm256_min_ps(_mm256_castsi256_ps(s0), _mm256_castsi256_ps(a0));
                __m256i m0 = _mm256_min_epu8(a0, s0);
                __m256i r0 = _mm256_blend_epi32(_mm256_castps_si256(d0), m0, 0xAA);
                _mm256_store_si256((__m256i *)(acc + i), r0);
                i += 4u;
            }
            if (i < limit) {
                ef_reduce_scalar(acc, src, i, limit);
            }
        }

        // Scatter ONLY distSq and calculatedMip back; desiredMip/targetMip/pad/sortKey stay untouched.
        for (uint32_t i = 0; i < tileLen; i++) {
            tileFinal[i].distSq = acc[i].distSq;
            tileFinal[i].calculatedMip = acc[i].mip;
        }
    }
}

__declspec(dllexport)
void EngineFixesCombineMipBatchesSse2(
    const void *resultsPtr,
    uint64_t batchCount,
    uint64_t texCount)
{
    if (!resultsPtr || batchCount == 0 || texCount == 0) {
        return;
    }

    const uint8_t *res = (const uint8_t *)resultsPtr;
    const BatchVec *batches = *(const BatchVec *const *)(res + 0x10);
    FinalMipEntry *finalMip = *(FinalMipEntry *const *)(res + 0x50);
    uint64_t finalCount = *(const uint64_t *)(res + 0x60);

    if (!batches || !finalMip || finalCount == 0) {
        return;
    }

    uint64_t totalTex = (texCount < finalCount) ? texCount : finalCount;
    if (totalTex > 0x7FFFFFFFULL) {
        totalTex = 0x7FFFFFFFULL;
    }

    __attribute__((aligned(16))) BatchEntry acc[TILE_TEX];
    const __m128i maskDist = _mm_set_epi32(0, -1, 0, -1);

    for (uint64_t base = 0; base < totalTex; base += TILE_TEX) {
        uint64_t rem = totalTex - base;
        uint32_t tileLen = (rem < TILE_TEX) ? (uint32_t)rem : TILE_TEX;
        FinalMipEntry *tileFinal = finalMip + base;

        for (uint32_t i = 0; i < tileLen; i++) {
            acc[i].distSq = tileFinal[i].distSq;
            acc[i].mip = tileFinal[i].calculatedMip;
            acc[i].pad[0] = 0;
            acc[i].pad[1] = 0;
            acc[i].pad[2] = 0;
        }

        for (uint64_t b = 0; b < batchCount; b++) {
            const BatchEntry *bData = batches[b].data;
            uint64_t bSize = batches[b].size;
            if (!bData || bSize <= base) {
                continue;
            }

            uint64_t bRem = bSize - base;
            uint32_t limit = (bRem < (uint64_t)tileLen) ? (uint32_t)bRem : tileLen;
            const BatchEntry *src = bData + base;

            uint32_t i = 0;
            for (; i + 4u <= limit; i += 4u) {
                __m128i a0 = _mm_load_si128((const __m128i *)(acc + i));
                __m128i s0 = _mm_loadu_si128((const __m128i *)(src + i));
                __m128 d0 = _mm_min_ps(_mm_castsi128_ps(s0), _mm_castsi128_ps(a0));
                __m128i m0 = _mm_min_epu8(a0, s0);
                __m128i r0 = _mm_or_si128(
                    _mm_and_si128(_mm_castps_si128(d0), maskDist),
                    _mm_andnot_si128(maskDist, m0));
                _mm_store_si128((__m128i *)(acc + i), r0);

                __m128i a1 = _mm_load_si128((const __m128i *)(acc + i + 2u));
                __m128i s1 = _mm_loadu_si128((const __m128i *)(src + i + 2u));
                __m128 d1 = _mm_min_ps(_mm_castsi128_ps(s1), _mm_castsi128_ps(a1));
                __m128i m1 = _mm_min_epu8(a1, s1);
                __m128i r1 = _mm_or_si128(
                    _mm_and_si128(_mm_castps_si128(d1), maskDist),
                    _mm_andnot_si128(maskDist, m1));
                _mm_store_si128((__m128i *)(acc + i + 2u), r1);
            }
            if (i + 2u <= limit) {
                __m128i a0 = _mm_load_si128((const __m128i *)(acc + i));
                __m128i s0 = _mm_loadu_si128((const __m128i *)(src + i));
                __m128 d0 = _mm_min_ps(_mm_castsi128_ps(s0), _mm_castsi128_ps(a0));
                __m128i m0 = _mm_min_epu8(a0, s0);
                __m128i r0 = _mm_or_si128(
                    _mm_and_si128(_mm_castps_si128(d0), maskDist),
                    _mm_andnot_si128(maskDist, m0));
                _mm_store_si128((__m128i *)(acc + i), r0);
                i += 2u;
            }
            if (i < limit) {
                ef_reduce_scalar(acc, src, i, limit);
            }
        }

        for (uint32_t i = 0; i < tileLen; i++) {
            tileFinal[i].distSq = acc[i].distSq;
            tileFinal[i].calculatedMip = acc[i].mip;
        }
    }
}
