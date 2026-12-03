// Native SSE2 cell frustum and distance classifier for EngineFixes's StaticLodCuller.
//
// Evaluates every cell bounding sphere against a camera's 4 frustum side planes and computes
// nearest-point distance (distance - radius) and bit flags in one tight SSE2 pass.
//
// x86-64 baseline (SSE2) only: no CPUID check needed. Pure read-only inputs, zero allocations,
// and exact left-to-right IEEE-754 float32 rounding matching StaticLodCuller's managed fallback
// (compiled with -ffp-contract=off).

#include <emmintrin.h>
#include <stddef.h>
#include <stdint.h>

#ifdef _WIN32
#define EXPORT __declspec(dllexport)
#else
#define EXPORT __attribute__((visibility("default")))
#endif

// outFlags bit assignments:
//   bit 0 (0x01): inShowView  - sphere(center, radius + showMargin) inside all 4 planes
//   bit 1 (0x02): inHideView  - sphere(center, radius + hideMargin + hideShare * dist) inside all 4 planes
//   bit 2 (0x04): nearLeKeep  - (dist - radius) <= keepDist
#define LOD_FLAG_IN_SHOW_VIEW 1u
#define LOD_FLAG_IN_HIDE_VIEW 2u
#define LOD_FLAG_NEAR_LE_KEEP 4u

static inline float scalar_sqrtf(float x)
{
    return _mm_cvtss_f32(_mm_sqrt_ss(_mm_set_ss(x)));
}

EXPORT void EngineFixesClassifyLodCells(
    int32_t cellCount,
    const float *centers,
    const float *radii,
    const float *planes,
    float eyeX, float eyeY, float eyeZ,
    float showMargin, float hideMargin, float hideShare, float keepDist,
    float *outNear,
    uint8_t *outFlags)
{
    if (cellCount <= 0 || centers == NULL || radii == NULL || planes == NULL
        || outNear == NULL || outFlags == NULL)
    {
        return;
    }

    const __m128 ex = _mm_set1_ps(eyeX);
    const __m128 ey = _mm_set1_ps(eyeY);
    const __m128 ez = _mm_set1_ps(eyeZ);

    const __m128 p0x = _mm_set1_ps(planes[0]),  p0y = _mm_set1_ps(planes[1]),  p0z = _mm_set1_ps(planes[2]),  p0w = _mm_set1_ps(planes[3]);
    const __m128 p1x = _mm_set1_ps(planes[4]),  p1y = _mm_set1_ps(planes[5]),  p1z = _mm_set1_ps(planes[6]),  p1w = _mm_set1_ps(planes[7]);
    const __m128 p2x = _mm_set1_ps(planes[8]),  p2y = _mm_set1_ps(planes[9]),  p2z = _mm_set1_ps(planes[10]), p2w = _mm_set1_ps(planes[11]);
    const __m128 p3x = _mm_set1_ps(planes[12]), p3y = _mm_set1_ps(planes[13]), p3z = _mm_set1_ps(planes[14]), p3w = _mm_set1_ps(planes[15]);

    const __m128 vShowMargin = _mm_set1_ps(showMargin);
    const __m128 vHideMargin = _mm_set1_ps(hideMargin);
    const __m128 vHideShare  = _mm_set1_ps(hideShare);
    const __m128 vKeepDist   = _mm_set1_ps(keepDist);
    const __m128 signMask    = _mm_set1_ps(-0.0f);

    int32_t i = 0;
    for (; i + 4 <= cellCount; i += 4)
    {
        const float *c = centers + (size_t)i * 3;
        const __m128 cx = _mm_setr_ps(c[0], c[3], c[6], c[9]);
        const __m128 cy = _mm_setr_ps(c[1], c[4], c[7], c[10]);
        const __m128 cz = _mm_setr_ps(c[2], c[5], c[8], c[11]);
        const __m128 rad = _mm_loadu_ps(radii + i);

        const __m128 dx = _mm_sub_ps(cx, ex);
        const __m128 dy = _mm_sub_ps(cy, ey);
        const __m128 dz = _mm_sub_ps(cz, ez);
        const __m128 dist2 = _mm_add_ps(_mm_add_ps(_mm_mul_ps(dx, dx), _mm_mul_ps(dy, dy)), _mm_mul_ps(dz, dz));
        const __m128 dist = _mm_sqrt_ps(dist2);
        const __m128 near = _mm_sub_ps(dist, rad);
        _mm_storeu_ps(outNear + i, near);

        const __m128 d0 = _mm_add_ps(_mm_add_ps(_mm_add_ps(_mm_mul_ps(p0x, cx), _mm_mul_ps(p0y, cy)), _mm_mul_ps(p0z, cz)), p0w);
        const __m128 d1 = _mm_add_ps(_mm_add_ps(_mm_add_ps(_mm_mul_ps(p1x, cx), _mm_mul_ps(p1y, cy)), _mm_mul_ps(p1z, cz)), p1w);
        const __m128 d2 = _mm_add_ps(_mm_add_ps(_mm_add_ps(_mm_mul_ps(p2x, cx), _mm_mul_ps(p2y, cy)), _mm_mul_ps(p2z, cz)), p2w);
        const __m128 d3 = _mm_add_ps(_mm_add_ps(_mm_add_ps(_mm_mul_ps(p3x, cx), _mm_mul_ps(p3y, cy)), _mm_mul_ps(p3z, cz)), p3w);

        const __m128 negShow = _mm_xor_ps(_mm_add_ps(rad, vShowMargin), signMask);
        const __m128 negHide = _mm_xor_ps(_mm_add_ps(_mm_add_ps(rad, vHideMargin), _mm_mul_ps(vHideShare, dist)), signMask);

        const __m128 showOk = _mm_and_ps(
            _mm_and_ps(_mm_cmpge_ps(d0, negShow), _mm_cmpge_ps(d1, negShow)),
            _mm_and_ps(_mm_cmpge_ps(d2, negShow), _mm_cmpge_ps(d3, negShow)));
        const __m128 hideOk = _mm_and_ps(
            _mm_and_ps(_mm_cmpge_ps(d0, negHide), _mm_cmpge_ps(d1, negHide)),
            _mm_and_ps(_mm_cmpge_ps(d2, negHide), _mm_cmpge_ps(d3, negHide)));
        const __m128 keepOk = _mm_cmple_ps(near, vKeepDist);

        const int mShow = _mm_movemask_ps(showOk);
        const int mHide = _mm_movemask_ps(hideOk);
        const int mKeep = _mm_movemask_ps(keepOk);

        outFlags[i + 0] = (uint8_t)(((mShow >> 0) & 1) | (((mHide >> 0) & 1) << 1) | (((mKeep >> 0) & 1) << 2));
        outFlags[i + 1] = (uint8_t)(((mShow >> 1) & 1) | (((mHide >> 1) & 1) << 1) | (((mKeep >> 1) & 1) << 2));
        outFlags[i + 2] = (uint8_t)(((mShow >> 2) & 1) | (((mHide >> 2) & 1) << 1) | (((mKeep >> 2) & 1) << 2));
        outFlags[i + 3] = (uint8_t)(((mShow >> 3) & 1) | (((mHide >> 3) & 1) << 1) | (((mKeep >> 3) & 1) << 2));
    }

    for (; i < cellCount; i++)
    {
        const float *c = centers + (size_t)i * 3;
        const float cx = c[0], cy = c[1], cz = c[2];
        const float rad = radii[i];
        const float dx = cx - eyeX, dy = cy - eyeY, dz = cz - eyeZ;
        const float dist = scalar_sqrtf((dx * dx + dy * dy) + dz * dz);
        const float near = dist - rad;
        outNear[i] = near;

        const float d0 = ((planes[0]  * cx + planes[1]  * cy) + planes[2]  * cz) + planes[3];
        const float d1 = ((planes[4]  * cx + planes[5]  * cy) + planes[6]  * cz) + planes[7];
        const float d2 = ((planes[8]  * cx + planes[9]  * cy) + planes[10] * cz) + planes[11];
        const float d3 = ((planes[12] * cx + planes[13] * cy) + planes[14] * cz) + planes[15];

        const float negShow = -(rad + showMargin);
        const float negHide = -((rad + hideMargin) + hideShare * dist);

        uint8_t flags = 0;
        if (d0 >= negShow && d1 >= negShow && d2 >= negShow && d3 >= negShow) flags |= LOD_FLAG_IN_SHOW_VIEW;
        if (d0 >= negHide && d1 >= negHide && d2 >= negHide && d3 >= negHide) flags |= LOD_FLAG_IN_HIDE_VIEW;
        if (near <= keepDist) flags |= LOD_FLAG_NEAR_LE_KEEP;
        outFlags[i] = flags;
    }
}

EXPORT void EngineFixesClassifyOpticCells(
    int32_t cellCount,
    const float *centers,
    const float *radii,
    const float *planes,
    float eyeX, float eyeY, float eyeZ,
    float scopeMargin, float shadowKeepDist,
    float *outNear,
    uint8_t *outFlags)
{
    if (cellCount <= 0 || centers == NULL || radii == NULL || planes == NULL
        || outNear == NULL || outFlags == NULL)
    {
        return;
    }

    const __m128 ex = _mm_set1_ps(eyeX);
    const __m128 ey = _mm_set1_ps(eyeY);
    const __m128 ez = _mm_set1_ps(eyeZ);

    const __m128 p0x = _mm_set1_ps(planes[0]),  p0y = _mm_set1_ps(planes[1]),  p0z = _mm_set1_ps(planes[2]),  p0w = _mm_set1_ps(planes[3]);
    const __m128 p1x = _mm_set1_ps(planes[4]),  p1y = _mm_set1_ps(planes[5]),  p1z = _mm_set1_ps(planes[6]),  p1w = _mm_set1_ps(planes[7]);
    const __m128 p2x = _mm_set1_ps(planes[8]),  p2y = _mm_set1_ps(planes[9]),  p2z = _mm_set1_ps(planes[10]), p2w = _mm_set1_ps(planes[11]);
    const __m128 p3x = _mm_set1_ps(planes[12]), p3y = _mm_set1_ps(planes[13]), p3z = _mm_set1_ps(planes[14]), p3w = _mm_set1_ps(planes[15]);

    const __m128 vScopeMargin = _mm_set1_ps(scopeMargin);
    const __m128 vKeepDist    = _mm_set1_ps(shadowKeepDist);
    const __m128 signMask     = _mm_set1_ps(-0.0f);

    int32_t i = 0;
    for (; i + 4 <= cellCount; i += 4)
    {
        const float *c = centers + (size_t)i * 3;
        const __m128 cx = _mm_setr_ps(c[0], c[3], c[6], c[9]);
        const __m128 cy = _mm_setr_ps(c[1], c[4], c[7], c[10]);
        const __m128 cz = _mm_setr_ps(c[2], c[5], c[8], c[11]);
        const __m128 rad = _mm_loadu_ps(radii + i);

        const __m128 dx = _mm_sub_ps(cx, ex);
        const __m128 dy = _mm_sub_ps(cy, ey);
        const __m128 dz = _mm_sub_ps(cz, ez);
        const __m128 dist2 = _mm_add_ps(_mm_add_ps(_mm_mul_ps(dx, dx), _mm_mul_ps(dy, dy)), _mm_mul_ps(dz, dz));
        const __m128 dist = _mm_sqrt_ps(dist2);
        const __m128 near = _mm_sub_ps(dist, rad);
        _mm_storeu_ps(outNear + i, near);

        const __m128 d0 = _mm_add_ps(_mm_add_ps(_mm_add_ps(_mm_mul_ps(p0x, cx), _mm_mul_ps(p0y, cy)), _mm_mul_ps(p0z, cz)), p0w);
        const __m128 d1 = _mm_add_ps(_mm_add_ps(_mm_add_ps(_mm_mul_ps(p1x, cx), _mm_mul_ps(p1y, cy)), _mm_mul_ps(p1z, cz)), p1w);
        const __m128 d2 = _mm_add_ps(_mm_add_ps(_mm_add_ps(_mm_mul_ps(p2x, cx), _mm_mul_ps(p2y, cy)), _mm_mul_ps(p2z, cz)), p2w);
        const __m128 d3 = _mm_add_ps(_mm_add_ps(_mm_add_ps(_mm_mul_ps(p3x, cx), _mm_mul_ps(p3y, cy)), _mm_mul_ps(p3z, cz)), p3w);

        const __m128 negScope = _mm_xor_ps(_mm_add_ps(rad, vScopeMargin), signMask);

        const __m128 scopeOk = _mm_and_ps(
            _mm_and_ps(_mm_cmpge_ps(d0, negScope), _mm_cmpge_ps(d1, negScope)),
            _mm_and_ps(_mm_cmpge_ps(d2, negScope), _mm_cmpge_ps(d3, negScope)));
        const __m128 keepOk = _mm_cmple_ps(near, vKeepDist);

        const int mScope = _mm_movemask_ps(scopeOk);
        const int mKeep  = _mm_movemask_ps(keepOk);

        outFlags[i + 0] = (uint8_t)(((mScope >> 0) & 1) | (((mKeep >> 0) & 1) << 2));
        outFlags[i + 1] = (uint8_t)(((mScope >> 1) & 1) | (((mKeep >> 1) & 1) << 2));
        outFlags[i + 2] = (uint8_t)(((mScope >> 2) & 1) | (((mKeep >> 2) & 1) << 2));
        outFlags[i + 3] = (uint8_t)(((mScope >> 3) & 1) | (((mKeep >> 3) & 1) << 2));
    }

    for (; i < cellCount; i++)
    {
        const float *c = centers + (size_t)i * 3;
        const float cx = c[0], cy = c[1], cz = c[2];
        const float rad = radii[i];
        const float dx = cx - eyeX, dy = cy - eyeY, dz = cz - eyeZ;
        const float dist = scalar_sqrtf((dx * dx + dy * dy) + dz * dz);
        const float near = dist - rad;
        outNear[i] = near;

        const float d0 = ((planes[0]  * cx + planes[1]  * cy) + planes[2]  * cz) + planes[3];
        const float d1 = ((planes[4]  * cx + planes[5]  * cy) + planes[6]  * cz) + planes[7];
        const float d2 = ((planes[8]  * cx + planes[9]  * cy) + planes[10] * cz) + planes[11];
        const float d3 = ((planes[12] * cx + planes[13] * cy) + planes[14] * cz) + planes[15];

        const float negScope = -(rad + scopeMargin);

        uint8_t flags = 0;
        if (d0 >= negScope && d1 >= negScope && d2 >= negScope && d3 >= negScope) flags |= LOD_FLAG_IN_SHOW_VIEW;
        if (near <= shadowKeepDist) flags |= LOD_FLAG_NEAR_LE_KEEP;
        outFlags[i] = flags;
    }
}
