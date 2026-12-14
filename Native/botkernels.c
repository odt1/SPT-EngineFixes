#include <immintrin.h>
#include <stddef.h>
#include <stdint.h>

// Clean-room 100% bit-exact native bot-scaling kernels for UnityPlayer.dll
// (Unity 2022.3.43f1, RSDS BD9605D7A8BC4F21AF766D4707334ADC1):
//
// 4A (Settings.FastUnityPlayableTraversal):
//   - EngineFixesPlayableTraverse (PreOrderPlayableTraverser::Traverse, RVA 0x768160):
//     Fuses RecursiveVisit + CreateNewVisitorInfo + PrepareFrameVisitor with 4-ahead
//     child prefetching, AnimationClipPlayable leaf fast path, skip of proven no-op
//     vtable stubs (0x51E20), and dirty-avoiding HandleNode+0x28 writes.
//   - EngineFixesPreProcessAnimation (AnimationPlayable::PreProcessAnimation, RVA 0xB46C20):
//     Skips null input slots without NextByType, prefetches inputs[i+4], inlines 0-input
//     AnimationPlayable/AnimationClipPlayable leaves, and recurses directly on non-leaves.
//
// 4B (Settings.FastUnityPhysxShapeChange):
//   - EngineFixesShapeSimOnVolumeOrTransformChange (physx::Sc::ShapeSim::onVolumeOrTransformChange,
//     RVA 0x147C990): Fuses ElementInteractionIterator::getNext (0x15140B0) directly into the
//     loop with 5-ahead software prefetching on actorInteractions[i + 5].
//
// 4D (Settings.FastUnityAnimatorBehaviours):
//   - EngineFixesAnimatorFireBehaviours (Animator::FireBehaviours, RVA 0xB19570):
//     Zero-heap 8-slot stack copy of m_ControllerPlayables (Unity core::vector fallback > 8),
//     flattened stateMachine x layer iteration (O(1) on identity maps / single targetLayer),
//     SMB range + method-slot pre-check before GetAnimatorStateInfo and ScriptingWrapperFor,
//     and lazy once-per-Animator ScriptingWrapperFor caching across layers.
//   - EngineFixesGetActiveChildCountSse2 / EngineFixesGetActiveChildCountAvx2
//     (mecanim::statemachine::GetActiveChildCount, RVA 0xB8C350):
//     Vectorized 4-wide SSE2 / 8-wide AVX2 non-zero weight counting with bit-exact NaN and
//     -0.0f parity against vanilla ucomiss/jpe/je.
//
// Zero CRT imports, zero hardcoded image bases (ASLR & FIKA Headless low-32-bit safe),
// pure baseline x86-64 + SSE2 everywhere except EngineFixesGetActiveChildCountAvx2.

// ==============================================================================
// Verified UnityPlayer.dll (BD9605D7A8BC4F21AF766D4707334ADC1) RVAs
// ==============================================================================

// 4A: PlayableGraph / AnimationPlayable
#define RVA_NOOP_STUB                   0x0051E20ULL
#define RVA_ATOMIC_STACK_POP            0x06B6700ULL
#define RVA_PLAYABLE_ON_ADVANCE_TIME    0x0765B90ULL
#define RVA_PLAYABLE_PREPARE_DATA       0x07667D0ULL
#define RVA_PLAYABLE_PROCESS_PLAY_STATE 0x0766DC0ULL
#define RVA_PREPARE_FRAME_VISITOR       0x0767420ULL
#define RVA_DIRECTOR_CREATE_NODE        0x076C320ULL
#define RVA_ANIM_PLAYABLE_PREPROCESS    0x0B46C20ULL
#define RVA_ANIM_CLIP_ON_ADVANCE_TIME   0x0B4A470ULL
#define RVA_FMOD                        0x1833970ULL
#define RVA_ANIM_CLIP_PLAYABLE_VFTABLE  0x1A071B0ULL
#define RVA_DIRECTOR_MANAGER_PTR        0x1C0A180ULL

// 4B: PhysX ShapeSim
#define RVA_PHYSX_MARK_BOUNDS           0x147C270ULL
#define RVA_PHYSX_NOTIFY_ACTIVATED      0x147C440ULL
#define RVA_PHYSX_ON_SHAPE_SLEEPING     0x1496260ULL
#define RVA_PHYSX_RESET_CACHED_STATE    0x1497D30ULL

// 4D: Animator::FireBehaviours
#define RVA_CORE_VEC_DESTROY            0x0151C30ULL
#define RVA_ID_TO_PTR_LOOKUP            0x01558B0ULL
#define RVA_CORE_VEC_RESIZE_NOCHECK     0x037A1D0ULL
#define RVA_SCRIPTING_WRAPPER_FOR       0x078BD10ULL
#define RVA_FIND_SMB_RANGE              0x0AFBFE0ULL
#define RVA_SMB_FIRE_BEHAVIOUR          0x0B11140ULL
#define RVA_ACP_VALIDATE_LAYER          0x0B52EB0ULL
#define RVA_ACP_GET_STATE_INFO          0x0B547C0ULL
#define RVA_OBJECT_ID_TO_PTR            0x1CF93C8ULL
#define RVA_MONO_WBARRIER_SET_FIELD     0x1CFA8F0ULL

static uintptr_t g_unity_base = 0;

__declspec(dllexport)
void EngineFixesBotKernelsInit(uintptr_t unityBase)
{
    __atomic_store_n(&g_unity_base, unityBase, __ATOMIC_RELEASE);
}

static inline uintptr_t ef_get_unity_base(void)
{
    return __atomic_load_n(&g_unity_base, __ATOMIC_ACQUIRE);
}

static inline double ef_u64_to_f64(uint64_t u)
{
    double d;
    __builtin_memcpy(&d, &u, sizeof(d));
    return d;
}

static inline uint64_t ef_f64_to_u64(double d)
{
    uint64_t u;
    __builtin_memcpy(&u, &d, sizeof(u));
    return u;
}

static inline double ef_fabs_d(double d)
{
    return ef_u64_to_f64(ef_f64_to_u64(d) & 0x7FFFFFFFFFFFFFFFULL);
}

// ==============================================================================
// 4A: PreOrderPlayableTraverser::Traverse & AnimationPlayable::PreProcessAnimation
// ==============================================================================

typedef struct {
    uint64_t frameId;                // +0x00
    double deltaTime;                // +0x08
    uint8_t pad_10[0x0C];            // +0x10..+0x1B
    float baseSpeed;                 // +0x1C
    uint8_t pad_20[0x08];            // +0x20..+0x27
    float effectiveWeight;           // +0x28
    float weight;                    // +0x2C
    double effectiveParentDelay;     // +0x30
    float effectiveParentSpeed;      // +0x38
    uint32_t effectiveParentPlayState; // +0x3C
    float effectiveSpeed;            // +0x40
    uint32_t effectivePlayState;     // +0x44
    uint32_t evaluationType;         // +0x48
    uint32_t earlyOutFlag;           // +0x4C
} PlayableFrameData;

_Static_assert(offsetof(PlayableFrameData, baseSpeed) == 0x1C, "baseSpeed");
_Static_assert(offsetof(PlayableFrameData, effectiveWeight) == 0x28, "effectiveWeight");
_Static_assert(offsetof(PlayableFrameData, effectiveParentDelay) == 0x30, "effectiveParentDelay");
_Static_assert(offsetof(PlayableFrameData, effectiveParentSpeed) == 0x38, "effectiveParentSpeed");
_Static_assert(offsetof(PlayableFrameData, effectiveParentPlayState) == 0x3C, "effectiveParentPlayState");
_Static_assert(offsetof(PlayableFrameData, effectiveSpeed) == 0x40, "effectiveSpeed");
_Static_assert(offsetof(PlayableFrameData, effectivePlayState) == 0x44, "effectivePlayState");
_Static_assert(offsetof(PlayableFrameData, evaluationType) == 0x48, "evaluationType");
_Static_assert(offsetof(PlayableFrameData, earlyOutFlag) == 0x4C, "earlyOutFlag");

typedef struct {
    PlayableFrameData *frameData;    // +0x00
    uint8_t *playable;               // +0x08
    uint8_t *parent;                 // +0x10
    int32_t outputPort;              // +0x18
    uint32_t pad_1C;                 // +0x1C
    uint64_t pad_20;                 // +0x20
    double deltaTime;                // +0x28
    float weight;                    // +0x30
    uint8_t timeIsDirty;             // +0x34
    uint8_t pad_35[3];               // +0x35..+0x37
} DirectorVisitorInfo;

_Static_assert(sizeof(DirectorVisitorInfo) == 0x38, "DirectorVisitorInfo size");
_Static_assert(offsetof(DirectorVisitorInfo, playable) == 0x08, "playable");
_Static_assert(offsetof(DirectorVisitorInfo, parent) == 0x10, "parent");
_Static_assert(offsetof(DirectorVisitorInfo, outputPort) == 0x18, "outputPort");
_Static_assert(offsetof(DirectorVisitorInfo, deltaTime) == 0x28, "deltaTime");
_Static_assert(offsetof(DirectorVisitorInfo, weight) == 0x30, "weight");
_Static_assert(offsetof(DirectorVisitorInfo, timeIsDirty) == 0x34, "timeIsDirty");

typedef struct {
    uint8_t *playable;               // +0x00
    float weight;                    // +0x08
    int32_t outputPort;              // +0x0C
} PlayableInputConn;

_Static_assert(sizeof(PlayableInputConn) == 16, "PlayableInputConn size");

typedef uint8_t (*PlayableVisitorFn)(DirectorVisitorInfo *);
typedef void *(*AtomicStackPopFn)(void *);
typedef void *(*DirectorCreateNodeFn)(void);
typedef void (*PlayableOnAdvanceTimeFn)(uint8_t *, double);
typedef void (*PlayableProcessPlayStateFn)(uint8_t *, DirectorVisitorInfo *);
typedef void (*PlayablePrepareFrameFn)(uint8_t *, DirectorVisitorInfo *);
typedef void (*PlayablePrepareDataFn)(uint8_t *, DirectorVisitorInfo *);
typedef double (*UnityFmodFn)(double, double);
typedef void (*PreProcessAnimFn)(uint8_t *, void *, const void *);

static __attribute__((noinline, cold)) uint8_t *ef_alloc_playable_handle_node(uintptr_t unityBase)
{
    uint8_t *dirMgr = *(uint8_t *const *)(unityBase + RVA_DIRECTOR_MANAGER_PTR);
    void *stack = *(void *const *)(dirMgr + 0x478);
    AtomicStackPopFn fnPop = (AtomicStackPopFn)(unityBase + RVA_ATOMIC_STACK_POP);
    uint8_t *node = (uint8_t *)fnPop(stack);
    if (node == NULL) {
        DirectorCreateNodeFn fnCreate = (DirectorCreateNodeFn)(unityBase + RVA_DIRECTOR_CREATE_NODE);
        node = (uint8_t *)fnCreate();
    }
    return node;
}

static inline void ef_ensure_handle_node(uint8_t *p, uintptr_t unityBase)
{
    uint8_t *hNode = *(uint8_t **)(p + 0x28);
    if (__builtin_expect(hNode == NULL, 0)) {
        hNode = ef_alloc_playable_handle_node(unityBase);
        *(uint8_t **)(p + 0x28) = hNode;
    }
    if (__builtin_expect(*(uint8_t **)(hNode + 0x28) != p, 0)) {
        *(uint8_t **)(hNode + 0x28) = p;
    }
}

static inline void ef_playable_on_advance_time(
    uint8_t *p,
    double dt,
    int isClipPlayable,
    UnityFmodFn fnFmod)
{
    uint32_t flags = *(uint32_t *)(p + 0x38);
    if (isClipPlayable && ((flags >> 2) & 1u) == 0u) {
        *(double *)(p + 0x178) = *(double *)(p + 0x60);
    }

    uint32_t esi = flags & ~(1u << 9);
    uint32_t edx = esi & ~(1u << 10);
    *(uint32_t *)(p + 0x38) = edx;

    if (((edx >> 2) & 1u) == 0u) {
        double prevTime = *(double *)(p + 0x60);
        *(double *)(p + 0x68) = prevTime;
        *(uint8_t *)(p + 0xAA) = 0u;

        double newTime = prevTime + dt;
        uint32_t wrap = *(uint32_t *)(p + 0x40);
        double duration = *(double *)(p + 0x70);

        if (wrap == 2u) {
            // Exact comisd duration, newTime; cmovbe -> duration if !(duration > newTime), else newTime
            double chosen = (duration > newTime) ? newTime : duration;
            *(double *)(p + 0x60) = chosen;
            double diff = ef_fabs_d(prevTime - duration);
            // Exact constant 0x39B4484BFEEBC2A0 (1e-30); comisd + cmovae => ordered 1e-30 >= diff
            double eps30 = ef_u64_to_f64(0x39B4484BFEEBC2A0ULL);
            uint32_t doneBit = (eps30 >= diff) ? 0x40u : 0u;
            *(uint32_t *)(p + 0x38) = edx | doneBit;
        } else {
            uint32_t reachBit = 0u;
            if (wrap == 0u) {
                // Exact SSE2 minsd(dst=duration, src=newTime): preserves -0.0 and NaN parity!
                newTime = _mm_cvtsd_f64(_mm_min_sd(_mm_set_sd(duration), _mm_set_sd(newTime)));
                edx = esi & 0xFFFFF9FFu;
                // Ordered equality ucomisd; jpe skip; jne skip
                if (newTime == duration) {
                    reachBit = 0x400u;
                }
            } else if (wrap == 1u) {
                uint32_t loopFlag = 0u;
                // comisd newTime, duration; jb skip -> enters iff ordered newTime >= duration
                if (newTime >= duration) {
                    double absDur = ef_fabs_d(duration - 0.0);
                    // Exact constant 0x3EB0C6F7A0B5ED8D (1e-6); comisd 1e-6, absDur; jb call_fmod
                    double eps6 = ef_u64_to_f64(0x3EB0C6F7A0B5ED8DULL);
                    if (!(eps6 >= absDur)) {
                        newTime = fnFmod(newTime, duration);
                    } else {
                        newTime = 0.0;
                    }
                    loopFlag = 1u;
                }
                edx = (esi & 0xFFFFF9FFu) | (loopFlag << 9);
            }
            *(double *)(p + 0x60) = newTime;
            *(uint32_t *)(p + 0x38) = edx | reachBit;
        }
    }

    uint32_t cur = *(uint32_t *)(p + 0x38);
    uint32_t bit7 = ((~(cur >> 2)) & 1u) << 7;
    *(uint32_t *)(p + 0x38) = (cur & 0xFFFFFF7Bu) | bit7;
}

static inline uint32_t ef_compute_child_playstate(uint32_t parentPs, const uint8_t *p)
{
    double delay = *(const double *)(p + 0x58);
    if (parentPs == 0u) {
        return (delay > 0.0) ? 2u : 0u;
    }
    if (parentPs == 1u) {
        if (delay > 0.0) {
            return 2u;
        }
        return (*(const uint32_t *)(p + 0x84) == 0u) ? 0u : 1u;
    }
    return parentPs;
}

static uint8_t ef_prepare_frame_visitor_fast(
    DirectorVisitorInfo *info,
    uintptr_t unityBase,
    uint8_t *hNode,
    uint32_t savedVersion)
{
    PlayableFrameData *fd = info->frameData;
    uint8_t *p = info->playable;
    uint64_t frameId = fd->frameId;
    if (*(uint64_t *)(p + 0x50) == frameId) {
        return 0u;
    }

    uint32_t evalType = fd->evaluationType;
    uint32_t parentPs = fd->effectiveParentPlayState;
    double delay = *(double *)(p + 0x58);

    // Cold cases (evalType != 0, delayed parent/node): delegate straight to unpatched vanilla visitor!
    if (__builtin_expect(evalType != 0u || parentPs == 2u || delay > 0.0, 0)) {
        PlayableVisitorFn fnVanilla = (PlayableVisitorFn)(unityBase + RVA_PREPARE_FRAME_VISITOR);
        return fnVanilla(info);
    }

    // Hot path: evalType == 0, parentPs != 2, !(delay > 0.0)
    uint32_t effPs = fd->effectivePlayState;
    if (__builtin_expect(effPs == 1u, 1)) {
        void *const *vtbl = *(void *const *const *)p;
        uintptr_t onAdv = (uintptr_t)vtbl[0x60 / 8];
        double dt = (double)fd->effectiveSpeed * info->deltaTime;
        UnityFmodFn fnFmod = (UnityFmodFn)(unityBase + RVA_FMOD);

        if (onAdv == unityBase + RVA_ANIM_CLIP_ON_ADVANCE_TIME) {
            ef_playable_on_advance_time(p, dt, 1, fnFmod);
        } else if (onAdv == unityBase + RVA_PLAYABLE_ON_ADVANCE_TIME) {
            ef_playable_on_advance_time(p, dt, 0, fnFmod);
        } else {
            ((PlayableOnAdvanceTimeFn)onAdv)(p, dt);
        }

        // Inline steady-state ProcessPlayState no-op check (evalType == 0 -> eff == playState == 1)
        uint8_t *pAfter = info->playable;
        if (__builtin_expect((int32_t)(*(int8_t *)(pAfter + 0x88)) != 1
            || (int32_t)(*(int8_t *)(pAfter + 0x89)) != 1, 0))
        {
            PlayableProcessPlayStateFn fnProc = (PlayableProcessPlayStateFn)(unityBase + RVA_PLAYABLE_PROCESS_PLAY_STATE);
            fnProc(pAfter, info);
        }

        uint8_t *pPrep = info->playable;
        void *const *vtbl2 = *(void *const *const *)pPrep;
        uintptr_t prepFn = (uintptr_t)vtbl2[0x18 / 8];
        if (prepFn != unityBase + RVA_NOOP_STUB) {
            ((PlayablePrepareFrameFn)prepFn)(pPrep, info);
        }
    } else {
        // effPs != 1 (e.g. Paused): only ProcessPlayState runs (inline no-op if unchanged)
        if (__builtin_expect((int32_t)(*(int8_t *)(p + 0x88)) != (int32_t)effPs
            || (int32_t)(*(int8_t *)(p + 0x89)) != (int32_t)effPs, 0))
        {
            PlayableProcessPlayStateFn fnProc = (PlayableProcessPlayStateFn)(unityBase + RVA_PLAYABLE_PROCESS_PLAY_STATE);
            fnProc(p, info);
        }
    }

    if (hNode != NULL && *(uint32_t *)(hNode + 0x20) == (savedVersion & 0xFFFFFFFEu)) {
        uint8_t *curP = info->playable;
        uint32_t fl = *(uint32_t *)(curP + 0x38);
        if (__builtin_expect((fl & 0x100u) != 0u, 0)) {
            info->timeIsDirty = 1u;
            *(uint32_t *)(curP + 0x38) = fl & ~0x100u;
        }
    }

    *(uint64_t *)(info->playable + 0x50) = info->frameData->frameId;
    return 1u;
}

static void ef_traverse_impl(
    uint8_t *traverser,
    DirectorVisitorInfo *info,
    uintptr_t unityBase,
    PlayableVisitorFn visitor,
    int isPrepareFrame)
{
    uint8_t *p = info->playable;
    if (__builtin_expect(p == NULL, 0)) {
        return;
    }

    PlayableFrameData *fd = info->frameData;
    if (info->parent == NULL) {
        traverser[0x08] = 1u;
        fd->effectiveWeight = info->weight;
        fd->weight = info->weight;
        fd->effectiveParentDelay = 0.0;
        fd->effectiveParentSpeed = fd->baseSpeed;
        fd->effectivePlayState = ef_compute_child_playstate(fd->effectivePlayState, p);
        fd->effectiveSpeed = (float)((double)fd->baseSpeed * *(const double *)(p + 0x78));
    }

    uint32_t flags = *(uint32_t *)(p + 0x38);
    uint8_t simple = ((flags & 1u) != 0u && *(int16_t *)(p + 0xA8) == 0) ? 1u : 0u;
    traverser[0x08] &= simple;

    if (fd->earlyOutFlag != 0u && traverser[0x08] == 0u) {
        return;
    }

    uint8_t singleInput = (uint8_t)((flags >> 11) & 1u);
    ef_ensure_handle_node(p, unityBase);
    uint8_t *hNode = *(uint8_t **)(p + 0x28);
    uint32_t savedVersion = *(uint32_t *)(hNode + 0x20);

    uint8_t visited = isPrepareFrame
        ? ef_prepare_frame_visitor_fast(info, unityBase, hNode, savedVersion)
        : visitor(info);

    if ((visited == 0u && singleInput == 0u)
        || hNode == NULL
        || *(uint32_t *)(hNode + 0x20) != (savedVersion & 0xFFFFFFFEu))
    {
        return;
    }

    uint8_t *livePlayable = *(uint8_t **)(hNode + 0x28);
    if (__builtin_expect(livePlayable == NULL, 0)) {
        return;
    }

    fd = info->frameData;
    float savedEffSpeed = fd->effectiveSpeed;
    uint32_t savedEffPlayState = fd->effectivePlayState;
    float savedEffWeight = fd->effectiveWeight;
    double parentTotalDelay = (double)savedEffSpeed * *(const double *)(livePlayable + 0x58)
        + fd->effectiveParentDelay;

    uint8_t *conn = *(uint8_t **)(livePlayable + 0x30);
    uint64_t inputCount = *(uint64_t *)(conn + 0x30);
    if (inputCount == 0ULL) {
        return;
    }

    if (__builtin_expect(singleInput != 0u, 0)) {
        int32_t port = info->outputPort;
        uint64_t idx = (port < 0 || (uint64_t)(int64_t)port >= inputCount) ? 0ULL : (uint64_t)(uint32_t)port;
        const PlayableInputConn *inputs = *(const PlayableInputConn *const *)(conn + 0x20);
        uint8_t *child = inputs[idx].playable;
        if (child != NULL) {
            DirectorVisitorInfo childInfo = *info;
            childInfo.playable = child;
            childInfo.parent = info->playable;
            childInfo.outputPort = inputs[idx].outputPort;
            childInfo.weight = inputs[idx].weight;
            fd->effectiveWeight = inputs[idx].weight * savedEffWeight;
            fd->weight = inputs[idx].weight;
            fd->effectiveParentDelay = parentTotalDelay;
            fd->effectiveParentPlayState = savedEffPlayState;
            fd->effectiveParentSpeed = savedEffSpeed;
            fd->effectivePlayState = ef_compute_child_playstate(savedEffPlayState, child);
            fd->effectiveSpeed = (float)((double)savedEffSpeed * *(const double *)(child + 0x78));

            ef_traverse_impl(traverser, &childInfo, unityBase, visitor, isPrepareFrame);
            info->timeIsDirty |= childInfo.timeIsDirty;
        }
        return;
    }

    const uintptr_t clipVtbl = unityBase + RVA_ANIM_CLIP_PLAYABLE_VFTABLE;
    const UnityFmodFn fnFmod = (UnityFmodFn)(unityBase + RVA_FMOD);
    const int fastEligibleBase = isPrepareFrame
        && (fd->evaluationType == 0u)
        && (savedEffPlayState == 1u);

    for (uint64_t i = 0; ; ) {
        const PlayableInputConn *inputs = *(const PlayableInputConn *const *)(conn + 0x20);
        uint64_t curCount = *(const uint64_t *)(conn + 0x30);

        if (i + 4ULL < curCount) {
            const uint8_t *pf4 = inputs[i + 4ULL].playable;
            if (pf4 != NULL) {
                _mm_prefetch((const char *)(pf4 + 0x00), _MM_HINT_T0);
                _mm_prefetch((const char *)(pf4 + 0x40), _MM_HINT_T0);
                _mm_prefetch((const char *)(pf4 + 0x80), _MM_HINT_T0);
            }
        }
        if (i + 2ULL < curCount) {
            const uint8_t *pf2 = inputs[i + 2ULL].playable;
            if (pf2 != NULL) {
                const uint8_t *pf2Conn = *(const uint8_t *const *)(pf2 + 0x30);
                if (pf2Conn != NULL) {
                    _mm_prefetch((const char *)pf2Conn, _MM_HINT_T0);
                }
            }
        }

        uint8_t *child = inputs[i].playable;
        if (child != NULL) {
            float connWeight = inputs[i].weight;
            int32_t connPort = inputs[i].outputPort;

            // Fast path: leaf AnimationClipPlayable in steady Playing state
            if (__builtin_expect(fastEligibleBase
                && (uintptr_t)(*(void *const *)child) == clipVtbl, 1))
            {
                uint32_t cFlags = *(uint32_t *)(child + 0x38);
                uint8_t *cHandle = *(uint8_t **)(child + 0x28);
                uint8_t *cConn = *(uint8_t **)(child + 0x30);
                if (__builtin_expect(
                    (cFlags & 0x901u) == 0x001u
                    && *(int16_t *)(child + 0xA8) == 0
                    && !(*(double *)(child + 0x58) > 0.0)
                    && *(uint32_t *)(child + 0x84) == 1u
                    && *(int8_t *)(child + 0x88) == 1
                    && *(int8_t *)(child + 0x89) == 1
                    && cHandle != NULL
                    && cConn != NULL
                    && *(uint64_t *)(cConn + 0x30) == 0ULL
                    && (fd->earlyOutFlag == 0u || traverser[0x08] != 0u), 1))
                {
                    float childEffSpeed = (float)((double)savedEffSpeed * *(const double *)(child + 0x78));
                    fd->effectiveWeight = connWeight * savedEffWeight;
                    fd->weight = connWeight;
                    fd->effectiveParentDelay = parentTotalDelay;
                    fd->effectiveParentPlayState = 1u;
                    fd->effectiveParentSpeed = savedEffSpeed;
                    fd->effectivePlayState = 1u;
                    fd->effectiveSpeed = childEffSpeed;

                    if (__builtin_expect(*(uint8_t **)(cHandle + 0x28) != child, 0)) {
                        *(uint8_t **)(cHandle + 0x28) = child;
                    }

                    uint64_t frameId = fd->frameId;
                    if (__builtin_expect(*(uint64_t *)(child + 0x50) != frameId, 1)) {
                        ef_playable_on_advance_time(
                            child,
                            (double)childEffSpeed * info->deltaTime,
                            1,
                            fnFmod);
                        *(uint64_t *)(child + 0x50) = frameId;
                    }
                    goto next_child;
                }
            }

            // General fused recursive traversal (zero RecursiveVisit/CreateNewVisitorInfo call overhead)
            DirectorVisitorInfo childInfo = *info;
            childInfo.playable = child;
            childInfo.parent = info->playable;
            childInfo.outputPort = connPort;
            childInfo.weight = connWeight;
            fd->effectiveWeight = connWeight * savedEffWeight;
            fd->weight = connWeight;
            fd->effectiveParentDelay = parentTotalDelay;
            fd->effectiveParentPlayState = savedEffPlayState;
            fd->effectiveParentSpeed = savedEffSpeed;
            fd->effectivePlayState = ef_compute_child_playstate(savedEffPlayState, child);
            fd->effectiveSpeed = (float)((double)savedEffSpeed * *(const double *)(child + 0x78));

            ef_traverse_impl(traverser, &childInfo, unityBase, visitor, isPrepareFrame);
            info->timeIsDirty |= childInfo.timeIsDirty;
        }

    next_child:
        i++;
        if (i >= *(const uint64_t *)(conn + 0x30)) {
            break;
        }
    }
}

__declspec(dllexport)
void EngineFixesPlayableTraverse(uint8_t *traverser, DirectorVisitorInfo *info)
{
    if (__builtin_expect(traverser == NULL || info == NULL || info->playable == NULL, 0)) {
        return;
    }

    uintptr_t unityBase = ef_get_unity_base();
    PlayableVisitorFn visitor = *(PlayableVisitorFn const *)traverser;
    int isPrepareFrame = (unityBase != 0 && (uintptr_t)visitor == unityBase + RVA_PREPARE_FRAME_VISITOR);
    ef_traverse_impl(traverser, info, unityBase, visitor, isPrepareFrame);
}

static void ef_preprocess_anim_impl(
    uint8_t *self,
    void *animData,
    const void *animNodeState,
    uintptr_t clipVtbl,
    uintptr_t animPreProc)
{
    uint8_t *conn = *(uint8_t **)(self + 0x30);
    *(uint8_t *)(self + 0x100) = 0u;
    int64_t initialCount = (int64_t)(*(const int32_t *)(conn + 0x30));
    if (initialCount <= 0) {
        return;
    }

    for (int64_t i = 0; i < initialCount; i++) {
        uint8_t *curConn = *(uint8_t **)(self + 0x30);
        uint64_t curCount = *(const uint64_t *)(curConn + 0x30);
        if ((uint64_t)i >= curCount) {
            continue;
        }

        const PlayableInputConn *inputs = *(const PlayableInputConn *const *)(curConn + 0x20);
        if ((uint64_t)(i + 4) < curCount) {
            const uint8_t *pf = inputs[i + 4].playable;
            if (pf != NULL) {
                _mm_prefetch((const char *)(pf + 0x00), _MM_HINT_T0);
                _mm_prefetch((const char *)(pf + 0x100), _MM_HINT_T0);
            }
        }

        uint8_t *child = inputs[i].playable;
        if (child == NULL) {
            continue;
        }

        if (__builtin_expect(*(const int32_t *)(child + 0x18) != 0, 0)) {
            // Inline PlayableTraverser::NextByType(child, outputPort)
            int64_t port = (int64_t)inputs[i].outputPort;
            while (child != NULL) {
                uint8_t *cc = *(uint8_t **)(child + 0x30);
                if ((uint64_t)port >= *(const uint64_t *)(cc + 0x30)) {
                    child = NULL;
                    break;
                }
                const PlayableInputConn *ci = *(const PlayableInputConn *const *)(cc + 0x20);
                child = ci[port].playable;
                if (child != NULL && *(const int32_t *)(child + 0x18) == 0) {
                    break;
                }
                port = (int64_t)ci[port].outputPort;
            }
            if (child == NULL) {
                continue;
            }
        }

        void *const *vtbl = *(void *const *const *)child;
        uintptr_t target = (uintptr_t)vtbl[0x90 / 8];
        if (target == animPreProc || (uintptr_t)vtbl == clipVtbl) {
            uint8_t *childConn = *(uint8_t **)(child + 0x30);
            if (*(const int32_t *)(childConn + 0x30) <= 0) {
                *(uint8_t *)(child + 0x100) = 0u;
                continue;
            }
            ef_preprocess_anim_impl(child, animData, animNodeState, clipVtbl, animPreProc);
            continue;
        }

        ((PreProcessAnimFn)target)(child, animData, animNodeState);
    }
}

__declspec(dllexport)
void EngineFixesPreProcessAnimation(uint8_t *self, void *animData, const void *animNodeState)
{
    uintptr_t unityBase = ef_get_unity_base();
    ef_preprocess_anim_impl(
        self,
        animData,
        animNodeState,
        unityBase + RVA_ANIM_CLIP_PLAYABLE_VFTABLE,
        unityBase + RVA_ANIM_PLAYABLE_PREPROCESS);
}

// ==============================================================================
// 4B: physx::Sc::ShapeSim::onVolumeOrTransformChange (RVA 0x147C990)
// ==============================================================================

typedef void (*PhysxResetCachedFn)(void *);
typedef void (*PhysxOnSleepingFn)(void *, uint8_t);
typedef void (*PhysxNotifyActivatedFn)(void *, void *);
typedef void (*PhysxMarkBoundsFn)(void *, uint8_t);

__declspec(dllexport)
void EngineFixesShapeSimOnVolumeOrTransformChange(uint8_t *shapeSim, uint8_t isDynamic)
{
    uintptr_t unityBase = ef_get_unity_base();

    uint8_t *actorSim = *(uint8_t **)(shapeSim + 0x08);
    void *scene = *(void **)(actorSim + 0x48);
    uint8_t *actorCore = *(uint8_t **)(actorSim + 0x50);
    uint8_t actorType = *(uint8_t *)(actorCore + 0x0D);

    uint8_t *bodySim = (actorType == 1u || actorType == 2u) ? actorSim : NULL;
    uint8_t isBody = (bodySim != NULL) ? 1u : 0u;
    uint8_t isSleepingOrStatic = (bodySim == NULL)
        ? 1u
        : ((*(uint32_t *)(bodySim + 0xBC) >= 0xFFFFFFFEu) ? 1u : 0u);

    uint8_t *const *interactions = *(uint8_t *const *const *)(actorSim + 0x28);
    uint32_t count = *(const uint32_t *)(actorSim + 0x34);

    if (count != 0u) {
        const PhysxResetCachedFn fnReset = (PhysxResetCachedFn)(unityBase + RVA_PHYSX_RESET_CACHED_STATE);
        const PhysxOnSleepingFn fnSleeping = (PhysxOnSleepingFn)(unityBase + RVA_PHYSX_ON_SHAPE_SLEEPING);
        const PhysxNotifyActivatedFn fnNotify = (PhysxNotifyActivatedFn)(unityBase + RVA_PHYSX_NOTIFY_ACTIVATED);

        for (uint32_t i = 0; i < count; i++) {
            if ((uint64_t)i + 5ULL < (uint64_t)count) {
                const uint8_t *pf = interactions[(uint64_t)i + 5ULL];
                if (__builtin_expect(pf != NULL, 1)) {
                    _mm_prefetch((const char *)pf, _MM_HINT_T0);
                }
            }

            uint8_t *inter = interactions[i];
            // Fused ElementInteractionIterator::getNext (0x15140B0)
            if ((*(const uint8_t *)(inter + 0x1D) & 1u) == 0u) {
                continue;
            }
            uint8_t *elemInter = inter - 8;
            if (*(void *const *)(elemInter + 0x28) != shapeSim
                && *(void *const *)(elemInter + 0x30) != shapeSim)
            {
                continue;
            }

            uint8_t interType = *(const uint8_t *)(inter + 0x1C);
            if (interType == 0u) {
                fnReset(elemInter);
                if (isSleepingOrStatic != 0u) {
                    fnSleeping(elemInter, isBody);
                }
            } else if (interType == 1u) {
                *(uint16_t *)(elemInter + 0x50) |= 0x20u;
                if ((*(uint8_t *)(elemInter + 0x25) & 0x20u) == 0u) {
                    *(uint8_t *)(elemInter + 0x25) |= 0x20u;
                    fnNotify(scene, inter);
                }
            }
        }
    }

    PhysxMarkBoundsFn fnMarkBounds = (PhysxMarkBoundsFn)(unityBase + RVA_PHYSX_MARK_BOUNDS);
    fnMarkBounds(shapeSim, isDynamic);
}

// ==============================================================================
// 4D: Animator::FireBehaviours (RVA 0xB19570) & GetActiveChildCount (RVA 0xB8C350)
// ==============================================================================

typedef struct {
    uint8_t *node;
    uint32_t version;
    uint32_t pad;
} PlayableHandle;

_Static_assert(sizeof(PlayableHandle) == 16, "PlayableHandle size");

typedef struct {
    PlayableHandle *data;     // +0x00
    uint32_t memLabel;        // +0x08
    uint32_t pad0;            // +0x0C
    int64_t size;             // +0x10
    uint64_t capacityAndFlag; // +0x18
} UnityHandleVec;

_Static_assert(sizeof(UnityHandleVec) == 32, "UnityHandleVec size");

typedef struct {
    uint32_t fullPathHash;
    int32_t layerIndex;
} SmbKey;

_Static_assert(sizeof(SmbKey) == 8, "SmbKey size");

typedef struct {
    uint32_t hash;
    int32_t layer;
    uint32_t start;
    uint32_t count;
} SmbRangeEntry;

_Static_assert(sizeof(SmbRangeEntry) == 16, "SmbRangeEntry size");

typedef struct {
    uint64_t storage[12];     // +0x00..+0x5F
    void *ptrs[12];           // +0x60..+0xBF
    int32_t types[12];        // +0xC0..+0xEF
    int32_t count;            // +0xF0
    int32_t pad;              // +0xF4
} UnityScriptingArgs;

_Static_assert(offsetof(UnityScriptingArgs, ptrs) == 0x60, "ptrs");
_Static_assert(offsetof(UnityScriptingArgs, types) == 0xC0, "types");
_Static_assert(offsetof(UnityScriptingArgs, count) == 0xF0, "count");

typedef struct {
    int32_t data[9];          // 0x24 bytes (36 bytes)
} AnimatorStateInfoRaw;

_Static_assert(sizeof(AnimatorStateInfoRaw) == 0x24, "AnimatorStateInfoRaw size");

typedef void (*UnityVecResizeFn)(UnityHandleVec *, int64_t);
typedef void (*UnityVecDestroyFn)(UnityHandleVec *);
typedef uint8_t (*SenderBoolFn)(void *);
typedef void *(*SenderPtrFn)(void *);
typedef void *(*FindSmbRangeFn)(uint64_t *, const SmbKey *, const void *);
typedef uint8_t *(*IdToPtrLookupFn)(void *, const int32_t *);
typedef uint8_t (*AcpValidateLayerFn)(uint8_t *, int32_t);
typedef uint8_t (*AcpGetStateInfoFn)(uint8_t *, int32_t, int32_t, AnimatorStateInfoRaw *);
typedef void **(*ScriptingWrapperForFn)(void **, void *);
typedef void (*MonoWbarrierSetFieldFn)(void *, void *, void *);
typedef uint8_t (*SmbFireBehaviourFn)(void *, const SmbKey *, UnityScriptingArgs *, uint32_t, uint8_t);

static inline int ef_animator_is_initialized(const uint8_t *animJob)
{
    const uint8_t *p68 = *(const uint8_t *const *)(animJob + 0x68);
    if (p68[0x39] == 0u) {
        return 0;
    }
    const uint64_t *p70 = *(const uint64_t *const *)(animJob + 0x70);
    return (*p70 != 0ULL) ? 1 : 0;
}

static inline int ef_handle_valid(const PlayableHandle *h)
{
    const uint8_t *node = h->node;
    return node != NULL && *(const uint32_t *)(node + 0x20) == (h->version & 0xFFFFFFFEu);
}

static inline uint32_t ef_layer_to_sm(const uint8_t *ctrlConst, uint32_t layer)
{
    const uint8_t *elem = ctrlConst + ((uint64_t)layer + 1ULL) * 8ULL + *(const int64_t *)(ctrlConst + 8);
    return *(const uint32_t *)(elem + *(const int64_t *)elem);
}

static inline const uint8_t *ef_get_sm_const(const uint8_t *ctrlConst, uint32_t smIdx)
{
    const uint8_t *base = ctrlConst + 0x18;
    const uint8_t *slot = base + *(const int64_t *)base + ((uint64_t)smIdx << 3);
    int64_t off = *(const int64_t *)slot;
    return (off != 0) ? (slot + off) : NULL;
}

static inline const uint8_t *ef_get_sm_mem(const uint8_t *ctrlMem, uint32_t smIdx)
{
    const uint8_t *base = ctrlMem + 0x08;
    const uint8_t *slot = base + *(const int64_t *)base + ((uint64_t)smIdx << 3);
    int64_t off = *(const int64_t *)slot;
    return (off != 0) ? (slot + off) : NULL;
}

static inline uint64_t ef_find_smb_range_packed(
    const uint8_t *desc,
    uint32_t hash,
    int32_t layer,
    FindSmbRangeFn fnFallback)
{
    if (__builtin_expect(*(void *const *)(desc + 0x38) != NULL, 0)) {
        SmbKey key = { hash, layer };
        uint64_t out = 0ULL;
        fnFallback(&out, &key, desc);
        return out;
    }

    const SmbRangeEntry *lo = *(const SmbRangeEntry *const *)(desc + 0x48);
    const SmbRangeEntry *hi = *(const SmbRangeEntry *const *)(desc + 0x50);
    int64_t n = hi - lo;
    const SmbRangeEntry *cur = lo;
    while (n > 0) {
        int64_t half = n >> 1;
        const SmbRangeEntry *mid = cur + half;
        int less = (mid->hash == hash) ? (mid->layer < layer) : (mid->hash < hash);
        if (less) {
            cur = mid + 1;
            n -= half + 1;
        } else {
            n = half;
        }
    }
    if (cur == hi) {
        return 0ULL;
    }
    int keyLess = (hash == cur->hash) ? (layer < cur->layer) : (hash < cur->hash);
    if (keyLess) {
        return 0ULL;
    }
    return (uint64_t)cur->start | ((uint64_t)cur->count << 32);
}

static inline uint32_t ef_smb_msg_to_slot(uint32_t msg)
{
    switch (msg) {
    case 0x01u: return 0x14u;
    case 0x02u: return 0x15u;
    case 0x04u: return 0x16u;
    case 0x08u: return 0x17u;
    case 0x10u: return 0x18u;
    case 0x20u: return 0x19u;
    case 0x40u: return 0x1Au;
    default:    return 0x1Bu;
    }
}

static int ef_any_smb_handles_msg(
    uintptr_t unityBase,
    const uint8_t *behVec,
    const uint8_t *desc,
    uint32_t fullPathHash,
    int32_t layer,
    uint32_t activeMsg)
{
    if (__builtin_expect(behVec == NULL || desc == NULL, 0)) {
        return 0;
    }
    FindSmbRangeFn fnRange = (FindSmbRangeFn)(unityBase + RVA_FIND_SMB_RANGE);
    uint64_t packed = ef_find_smb_range_packed(desc, fullPathHash, layer, fnRange);
    uint32_t start = (uint32_t)packed;
    uint32_t count = (uint32_t)(packed >> 32);
    uint32_t end = start + count;
    if (start >= end) {
        return 0;
    }

    uint32_t slot = ef_smb_msg_to_slot(activeMsg);
    if (__builtin_expect(slot == 0x1Bu, 0)) {
        // Invalid message mask -> let vanilla FireBehaviour log the error if any SMB is live
        return 1;
    }

    uint8_t *ht = *(uint8_t **)(unityBase + RVA_OBJECT_ID_TO_PTR);
    if (__builtin_expect(ht == NULL, 0)) {
        return 1;
    }

    const uint32_t *indices = *(const uint32_t *const *)(desc + 0x60);
    const int32_t *behIds = *(const int32_t *const *)behVec;
    uint64_t behCount = *(const uint64_t *)(behVec + 0x10);
    uint8_t *htBuckets = *(uint8_t **)ht;
    uint8_t *htEnd = htBuckets + ((uint64_t)(*(const uint32_t *)(ht + 8)) + 8ULL) * 3ULL;
    IdToPtrLookupFn fnLookup = (IdToPtrLookupFn)(unityBase + RVA_ID_TO_PTR_LOOKUP);

    for (uint32_t k = start; k < end; k++) {
        uint32_t bi = indices[k];
        if ((uint64_t)bi >= behCount) {
            continue;
        }
        int32_t instId = behIds[bi];
        if (instId == 0) {
            continue;
        }
        uint8_t *node = fnLookup(ht, &instId);
        while (node < htEnd && *(const uint32_t *)node >= 0xFFFFFFFEu) {
            node += 0x18;
        }
        if (node >= htEnd) {
            return 1; // PersistentManager fallback
        }
        uint8_t *smb = *(uint8_t **)(node + 0x10);
        if (smb == NULL) {
            return 1; // PersistentManager fallback
        }
        void *const *methods = *(void *const *const *)(smb + 0x108);
        if (methods != NULL && methods[slot] != NULL) {
            return 1;
        }
    }
    return 0;
}

typedef struct {
    void *animObj;
    void *wrapperObj;
    int valid;
} WrapperCache;

static uint8_t ef_try_fire_slot(
    uintptr_t unityBase,
    uint8_t *acp,
    uint32_t smIdx,
    int32_t layer,
    int32_t stateInfoIdx,
    uint32_t activeMsg,
    const uint8_t **ioBehVec,
    const uint8_t **ioDesc,
    int *ioNeedReload,
    WrapperCache *wCache)
{
    void *sender = *(void **)(acp + 0x180);
    if (__builtin_expect(*ioNeedReload != 0, 0)) {
        void *const *senderVtbl = *(void *const *const *)sender;
        *ioBehVec = (const uint8_t *)((SenderPtrFn)senderVtbl[2])(sender);
        *ioDesc = (const uint8_t *)((SenderPtrFn)senderVtbl[3])(sender);
        *ioNeedReload = 0;
    }

    void *acpSenderSub = acp + 0x110;
    SenderBoolFn fnAcpInit = (SenderBoolFn)(*(void *const *const *)acpSenderSub)[0];
    uint8_t acpInit = fnAcpInit(acpSenderSub);

    const uint8_t *ctrlConst = *(const uint8_t *const *)(acp + 0x128);
    const uint8_t *ctrlMem = *(const uint8_t *const *)(acp + 0x138);
    if (__builtin_expect(acpInit != 0u && ctrlConst != NULL && ctrlMem != NULL && (uint32_t)layer < *(const uint32_t *)ctrlConst, 1)) {
        // Fast path: resolve fullPathHash directly from current controller before GetAnimatorStateInfo & ScriptingWrapperFor!
        uint32_t curSmIdx = ef_layer_to_sm(ctrlConst, (uint32_t)layer);
        if (__builtin_expect(curSmIdx >= *(const uint32_t *)(ctrlConst + 0x10), 0)) {
            return 0u;
        }
        (void)smIdx;
        const uint8_t *smConst = ef_get_sm_const(ctrlConst, curSmIdx);
        const uint8_t *smMem = ef_get_sm_mem(ctrlMem, curSmIdx);
        if (__builtin_expect(smConst == NULL || smMem == NULL, 0)) {
            return 0u;
        }
        uint32_t stateIdx;
        if (stateInfoIdx == 0) {
            stateIdx = *(const uint32_t *)(smMem + 0x18);
        } else if (stateInfoIdx == 1) {
            stateIdx = (*(const uint8_t *)(smMem + 0x79) != 0u)
                ? *(const uint32_t *)(smMem + 0x1C)
                : 0xFFFFFFFFu;
        } else if (stateInfoIdx == 2) {
            stateIdx = *(const uint32_t *)(smMem + 0x20);
        } else if (stateInfoIdx == 3) {
            stateIdx = *(const uint32_t *)(smMem + 0x24);
        } else {
            stateIdx = 0xFFFFFFFFu;
        }

        if (stateIdx >= *(const uint32_t *)smConst) {
            return 0u;
        }

        const uint8_t *statesBase = smConst + 0x08;
        const uint8_t *stateSlot = statesBase + *(const int64_t *)statesBase + ((uint64_t)stateIdx << 3);
        int64_t stateOff = *(const int64_t *)stateSlot;
        if (__builtin_expect(stateOff == 0, 0)) {
            return 0u;
        }
        const uint8_t *stateConst = stateSlot + stateOff;
        uint32_t fullPathHash = *(const uint32_t *)(stateConst + 0x38);

        if (!ef_any_smb_handles_msg(unityBase, *ioBehVec, *ioDesc, fullPathHash, layer, activeMsg)) {
            return 0u;
        }
    } else {
        // Invalid layer / uninitialized controller: run vanilla ValidateLayerIndex for exact error logging
        AcpValidateLayerFn fnVal = (AcpValidateLayerFn)(unityBase + RVA_ACP_VALIDATE_LAYER);
        if (fnVal(acp, layer) == 0u) {
            return 0u;
        }
    }

    AnimatorStateInfoRaw stateInfo;
    __builtin_memset(&stateInfo, 0, sizeof(stateInfo));
    AcpGetStateInfoFn fnGetInfo = (AcpGetStateInfoFn)(unityBase + RVA_ACP_GET_STATE_INFO);
    if (fnGetInfo(acp, layer, stateInfoIdx, &stateInfo) == 0u) {
        return 0u;
    }

    uint8_t *player = acp + 0x170;
    void *animObj = *(void **)player;
    int cacheHit = wCache->valid && (wCache->animObj == animObj);
    if (cacheHit && animObj != NULL) {
        // Lock-free freshness check: fail closed unless Unity still holds the same non-null direct wrapper (type==2)
        if (*(const uint32_t *)((const uint8_t *)animObj + 0x20) != 2u
            || *(void *const *)((const uint8_t *)animObj + 0x28) != wCache->wrapperObj
            || wCache->wrapperObj == NULL)
        {
            cacheHit = 0;
        }
    }
    if (!cacheHit) {
        void *outWrapper = NULL;
        ScriptingWrapperForFn fnWrap = (ScriptingWrapperForFn)(unityBase + RVA_SCRIPTING_WRAPPER_FOR);
        fnWrap(&outWrapper, animObj);
        wCache->animObj = animObj;
        wCache->wrapperObj = outWrapper;
        wCache->valid = 1;
    }

    UnityScriptingArgs args;
    __builtin_memset(&args.ptrs, 0, sizeof(args.ptrs));
    args.count = 0;

    MonoWbarrierSetFieldFn fnWbarrier = *(MonoWbarrierSetFieldFn const *)(unityBase + RVA_MONO_WBARRIER_SET_FIELD);
    fnWbarrier(NULL, &args.ptrs[0], wCache->wrapperObj);
    args.types[0] = 5;

    args.ptrs[1] = &stateInfo;
    args.types[1] = 6;

    args.storage[2] = (uint64_t)(uint32_t)layer;
    args.ptrs[2] = &args.storage[2];
    args.types[2] = 1;
    args.count = 3;

    SmbKey key;
    key.fullPathHash = (uint32_t)stateInfo.data[2];
    key.layerIndex = layer;

    SmbFireBehaviourFn fnFire = (SmbFireBehaviourFn)(unityBase + RVA_SMB_FIRE_BEHAVIOUR);
    uint8_t fired = fnFire(player, &key, &args, activeMsg, 1u);

    // Defer reloading behVec/desc until AFTER caller re-verifies IsInitialized & handle validity!
    *ioNeedReload = 1;
    return fired;
}

__declspec(dllexport)
uint8_t EngineFixesAnimatorFireBehaviours(
    uint8_t *self,
    uint32_t msg,
    uint8_t *animJob,
    int32_t targetLayer)
{
    if (*(const uint8_t *)(self + 0x491) == 0u) {
        return 0u;
    }

    uintptr_t unityBase = ef_get_unity_base();
    *(uint32_t *)(self + 0x194) |= 0x80u;

    const PlayableHandle *srcHandles = *(const PlayableHandle *const *)(self + 0x498);
    int64_t count = (int64_t)((*(const uint64_t *)(self + 0x4A8)) << 4) >> 4;

    PlayableHandle stackBuf[8];
    UnityHandleVec heapVec;
    heapVec.data = NULL;
    heapVec.memLabel = 1u;
    heapVec.pad0 = 0u;
    heapVec.size = 0;
    heapVec.capacityAndFlag = 1ULL;

    PlayableHandle *handles = stackBuf;
    int usedHeap = 0;
    if (count > 0) {
        if (__builtin_expect(count > 8, 0)) {
            UnityVecResizeFn fnResize = (UnityVecResizeFn)(unityBase + RVA_CORE_VEC_RESIZE_NOCHECK);
            fnResize(&heapVec, count);
            handles = heapVec.data;
            usedHeap = 1;
            if (__builtin_expect(handles == NULL, 0)) {
                heapVec.size = 0;
                count = 0;
            } else {
                heapVec.size = count;
            }
        }
        if (__builtin_expect(handles != NULL, 1)) {
            for (int64_t i = 0; i < count; i++) {
                handles[i].node = srcHandles[i].node;
                handles[i].version = srcHandles[i].version;
            }
        }
    }

    uint8_t anyFired = 0u;
    WrapperCache wCache = { NULL, NULL, 0 };

    for (int64_t hi = 0; hi < count; hi++) {
        PlayableHandle *h = &handles[hi];
        uint8_t *acp = ef_handle_valid(h) ? *(uint8_t **)(h->node + 0x28) : NULL;
        if (__builtin_expect(acp == NULL, 0)) {
            continue;
        }

        uint8_t *ctrlConst = *(uint8_t **)(acp + 0x128);
        uint8_t *smOutputs = *(uint8_t **)(acp + 0x140);
        uint8_t *ctrlMem = *(uint8_t **)(acp + 0x138);
        if (*(const double *)(acp + 0x58) > 0.0
            || *(const uint32_t *)(acp + 0x84) != 1u
            || ctrlConst == NULL)
        {
            continue;
        }

        void *sender = *(void **)(acp + 0x180);
        void *const *senderVtbl = *(void *const *const *)sender;
        if (((SenderBoolFn)senderVtbl[1])(sender) == 0u) {
            continue;
        }
        if (*(const uint32_t *)(ctrlMem + 0x28) == 0u) {
            continue;
        }

        if (!ef_animator_is_initialized(animJob)) {
            continue;
        }

        const uint8_t *behVec = (const uint8_t *)((SenderPtrFn)senderVtbl[2])(sender);
        const uint8_t *desc = (const uint8_t *)((SenderPtrFn)senderVtbl[3])(sender);
        int needReload = 0;

        uint32_t layerCount = *(const uint32_t *)ctrlConst;
        uint32_t smCount = *(const uint32_t *)(ctrlConst + 0x10);
        if (smCount == 0u || smOutputs == NULL) {
            continue;
        }
        uint32_t *const *smOutArr = *(uint32_t *const *const *)(smOutputs + 0x08);

        // Check if layer -> stateMachine is a 1:1 identity mapping (eliminates O(SM * Layer) scan)
        int isIdentity = (layerCount == smCount && layerCount <= 64u);
        if (isIdentity) {
            for (uint32_t li = 0; li < layerCount; li++) {
                if (ef_layer_to_sm(ctrlConst, li) != li) {
                    isIdentity = 0;
                    break;
                }
            }
        }

        if (targetLayer != -1) {
            // Only one specific layer can match!
            if (!ef_handle_valid(h)) {
                continue;
            }
            if ((uint32_t)targetLayer < layerCount) {
                uint32_t smIdx = ef_layer_to_sm(ctrlConst, (uint32_t)targetLayer);
                if (smIdx < smCount) {
                    uint32_t *smOut = smOutArr[smIdx];
                    if (((smOut[0] | smOut[1] | smOut[2]) & msg) != 0u) {
                        uint8_t isBlending = *((const uint8_t *)smOut + 0x1B);
                        int32_t idx0 = (isBlending != 0u) ? 2 : 0;
                        int32_t idx1 = (isBlending == 0u) ? 1 : 0;
                        uint8_t did0 = 1u;
                        uint8_t did2 = 0u;
                        uint8_t did1 = 0u;

                        uint32_t m0 = smOut[0] & msg;
                        if (m0 != 0u) {
                            anyFired |= ef_try_fire_slot(unityBase, acp, smIdx, targetLayer, idx0, m0, &behVec, &desc, &needReload, &wCache);
                        }
                        if (ef_animator_is_initialized(animJob) && ef_handle_valid(h)) {
                            did2 = 1u;
                            uint32_t m2 = smOut[2] & msg;
                            if (m2 != 0u) {
                                anyFired |= ef_try_fire_slot(unityBase, acp, smIdx, targetLayer, 3, m2, &behVec, &desc, &needReload, &wCache);
                            }
                            if (ef_animator_is_initialized(animJob) && ef_handle_valid(h)) {
                                did1 = 1u;
                                uint32_t m1 = smOut[1] & msg;
                                if (m1 != 0u) {
                                    anyFired |= ef_try_fire_slot(unityBase, acp, smIdx, targetLayer, idx1, m1, &behVec, &desc, &needReload, &wCache);
                                }
                            }
                        }

                        if (did0) smOut[0] &= ~msg;
                        if (did2) smOut[2] &= ~msg;
                        if (did1) smOut[1] &= ~msg;
                    }
                }
            }
            continue;
        }

        // targetLayer == -1: iterate all state machines in exact ascending order 0..smCount-1
        for (uint32_t smIdx = 0; smIdx < smCount; smIdx++) {
            if (!ef_handle_valid(h)) {
                break;
            }
            uint32_t *smOut = smOutArr[smIdx];
            if (((smOut[0] | smOut[1] | smOut[2]) & msg) == 0u) {
                continue;
            }

            uint8_t did0 = 0u;
            uint8_t did2 = 0u;
            uint8_t did1 = 0u;

            if (isIdentity) {
                // Exactly one layer (layer == smIdx) matches this state machine
                if (ef_animator_is_initialized(animJob) && ef_handle_valid(h)) {
                    uint8_t isBlending = *((const uint8_t *)smOut + 0x1B);
                    int32_t idx0 = (isBlending != 0u) ? 2 : 0;
                    int32_t idx1 = (isBlending == 0u) ? 1 : 0;
                    did0 = 1u;
                    uint32_t m0 = smOut[0] & msg;
                    if (m0 != 0u) {
                        anyFired |= ef_try_fire_slot(unityBase, acp, smIdx, (int32_t)smIdx, idx0, m0, &behVec, &desc, &needReload, &wCache);
                    }
                    if (ef_animator_is_initialized(animJob) && ef_handle_valid(h)) {
                        did2 = 1u;
                        uint32_t m2 = smOut[2] & msg;
                        if (m2 != 0u) {
                            anyFired |= ef_try_fire_slot(unityBase, acp, smIdx, (int32_t)smIdx, 3, m2, &behVec, &desc, &needReload, &wCache);
                        }
                        if (ef_animator_is_initialized(animJob) && ef_handle_valid(h)) {
                            did1 = 1u;
                            uint32_t m1 = smOut[1] & msg;
                            if (m1 != 0u) {
                                anyFired |= ef_try_fire_slot(unityBase, acp, smIdx, (int32_t)smIdx, idx1, m1, &behVec, &desc, &needReload, &wCache);
                            }
                        }
                    }
                }
            } else {
                // Synced or non-identity layers: scan layers 0..layerCount-1 in exact ascending order
                for (uint32_t li = 0; li < layerCount; li++) {
                    if (!ef_animator_is_initialized(animJob) || !ef_handle_valid(h)) {
                        break;
                    }
                    if (ef_layer_to_sm(ctrlConst, li) != smIdx) {
                        continue;
                    }
                    uint8_t isBlending = *((const uint8_t *)smOut + 0x1B);
                    int32_t idx0 = (isBlending != 0u) ? 2 : 0;
                    int32_t idx1 = (isBlending == 0u) ? 1 : 0;
                    did0 = 1u;
                    uint32_t m0 = smOut[0] & msg;
                    if (m0 != 0u) {
                        anyFired |= ef_try_fire_slot(unityBase, acp, smIdx, (int32_t)li, idx0, m0, &behVec, &desc, &needReload, &wCache);
                    }
                    if (!ef_animator_is_initialized(animJob) || !ef_handle_valid(h)) {
                        break;
                    }
                    did2 = 1u;
                    uint32_t m2 = smOut[2] & msg;
                    if (m2 != 0u) {
                        anyFired |= ef_try_fire_slot(unityBase, acp, smIdx, (int32_t)li, 3, m2, &behVec, &desc, &needReload, &wCache);
                    }
                    if (!ef_animator_is_initialized(animJob) || !ef_handle_valid(h)) {
                        break;
                    }
                    did1 = 1u;
                    uint32_t m1 = smOut[1] & msg;
                    if (m1 != 0u) {
                        anyFired |= ef_try_fire_slot(unityBase, acp, smIdx, (int32_t)li, idx1, m1, &behVec, &desc, &needReload, &wCache);
                    }
                }
            }

            if (did0) smOut[0] &= ~msg;
            if (did2) smOut[2] &= ~msg;
            if (did1) smOut[1] &= ~msg;

            if (!ef_animator_is_initialized(animJob)) {
                break;
            }
        }
    }

    if (__builtin_expect(usedHeap, 0)) {
        UnityVecDestroyFn fnDestroy = (UnityVecDestroyFn)(unityBase + RVA_CORE_VEC_DESTROY);
        fnDestroy(&heapVec);
    }

    *(uint32_t *)(self + 0x194) &= ~0x80u;
    return anyFired;
}

// ==============================================================================
// 4D-2: mecanim::statemachine::GetActiveChildCount (RVA 0xB8C350)
// Pure baseline SSE2 + AVX2 (gated on NativeBridge.HasAvx2; zero POPCNT required)
// Exact IEEE-754 parity with vanilla ucomiss/jpe/je:
//   - +0.0f / -0.0f -> inactive (0)
//   - any non-zero float OR NaN -> active (1)
// ==============================================================================

static inline const uint8_t *ef_resolve_active_child_conn(
    const void *evalCtx,
    const void *smMem,
    uint32_t layerOrIdx,
    uint8_t isTransition,
    uint32_t *outEarlyRet)
{
    if (isTransition != 0u && *(const uint8_t *)((const uint8_t *)smMem + 0x78) != 0u) {
        *outEarlyRet = 1u;
        return NULL;
    }
    const uint8_t *p0 = *(const uint8_t *const *)((const uint8_t *)evalCtx + 0x10);
    const uint8_t *p1 = *(const uint8_t *const *)p0;
    const uint8_t *p2 = *(const uint8_t *const *)(p1 + ((uint64_t)layerOrIdx << 3));
    const uint8_t *p3 = *(const uint8_t *const *)(p2 + 0x30);
    const uint8_t *p4 = *(const uint8_t *const *)(p3 + 0x20);
    uint64_t slot = ((uint64_t)isTransition ^ 1ULL) * 16ULL;
    const uint8_t *childPlayable = *(const uint8_t *const *)(p4 + slot);
    if (childPlayable == NULL) {
        *outEarlyRet = 0u;
        return NULL;
    }
    const uint8_t *conn = *(const uint8_t *const *)(childPlayable + 0x30);
    if (*(const uint32_t *)(conn + 0x30) == 0u) {
        *outEarlyRet = 0u;
        return NULL;
    }
    return conn;
}

__declspec(dllexport)
uint32_t EngineFixesGetActiveChildCountSse2(
    const void *evalCtx,
    const void *smMem,
    uint32_t layerOrIdx,
    uint8_t isTransition)
{
    uint32_t earlyRet = 0u;
    const uint8_t *conn = ef_resolve_active_child_conn(evalCtx, smMem, layerOrIdx, isTransition, &earlyRet);
    if (conn == NULL) {
        return earlyRet;
    }

    uint32_t count = *(const uint32_t *)(conn + 0x30);
    uint64_t fullCount = *(const uint64_t *)(conn + 0x30);
    const uint8_t *inputs = *(const uint8_t *const *)(conn + 0x20);

    uint32_t result = 0u;
    uint32_t i = 0u;
    if (__builtin_expect((uint64_t)count <= fullCount && count < 0x80000000u, 1)) {
        const __m128 vZero = _mm_setzero_ps();
        __m128i acc = _mm_setzero_si128();

        for (; i + 4u <= count; i += 4u) {
            const float *p = (const float *)(inputs + ((uint64_t)i << 4));
            __m128 c0 = _mm_loadu_ps(p + 0);
            __m128 c1 = _mm_loadu_ps(p + 4);
            __m128 c2 = _mm_loadu_ps(p + 8);
            __m128 c3 = _mm_loadu_ps(p + 12);
            __m128 t01 = _mm_shuffle_ps(c0, c1, _MM_SHUFFLE(2, 2, 2, 2));
            __m128 t23 = _mm_shuffle_ps(c2, c3, _MM_SHUFFLE(2, 2, 2, 2));
            __m128 w = _mm_shuffle_ps(t01, t23, _MM_SHUFFLE(2, 0, 2, 0));
            __m128 cmp = _mm_cmpneq_ps(w, vZero);
            acc = _mm_sub_epi32(acc, _mm_castps_si128(cmp));
        }

        __m128i hi = _mm_unpackhi_epi64(acc, acc);
        __m128i s2 = _mm_add_epi32(acc, hi);
        __m128i s1 = _mm_add_epi32(s2, _mm_shuffle_epi32(s2, _MM_SHUFFLE(1, 1, 1, 1)));
        result = (uint32_t)_mm_cvtsi128_si32(s1);

        for (; i < count; i++) {
            float w = *(const float *)(inputs + ((uint64_t)i << 4) + 8);
            if (!(w == 0.0f)) {
                result++;
            }
        }
        return result;
    }

    // Degenerate signed-overflow fallback (exact parity with vanilla movsxd/cmp r8, r10)
    for (; i < count; i++) {
        uint64_t idx = (uint64_t)(int64_t)(int32_t)i;
        if (idx >= fullCount) {
            result++;
        } else {
            float w = *(const float *)(inputs + (idx << 4) + 8);
            if (!(w == 0.0f)) {
                result++;
            }
        }
    }
    return result;
}

__declspec(dllexport)
__attribute__((target("avx2")))
uint32_t EngineFixesGetActiveChildCountAvx2(
    const void *evalCtx,
    const void *smMem,
    uint32_t layerOrIdx,
    uint8_t isTransition)
{
    uint32_t earlyRet = 0u;
    const uint8_t *conn = ef_resolve_active_child_conn(evalCtx, smMem, layerOrIdx, isTransition, &earlyRet);
    if (conn == NULL) {
        return earlyRet;
    }

    uint32_t count = *(const uint32_t *)(conn + 0x30);
    uint64_t fullCount = *(const uint64_t *)(conn + 0x30);
    const uint8_t *inputs = *(const uint8_t *const *)(conn + 0x20);

    uint32_t result = 0u;
    uint32_t i = 0u;
    if (__builtin_expect((uint64_t)count <= fullCount && count < 0x80000000u, 1)) {
        const __m256 vZero256 = _mm256_setzero_ps();
        __m256i acc256 = _mm256_setzero_si256();

        for (; i + 8u <= count; i += 8u) {
            const float *p = (const float *)(inputs + ((uint64_t)i << 4));
            __m256 v0 = _mm256_loadu_ps(p + 0);
            __m256 v1 = _mm256_loadu_ps(p + 8);
            __m256 v2 = _mm256_loadu_ps(p + 16);
            __m256 v3 = _mm256_loadu_ps(p + 24);
            __m256 a = _mm256_shuffle_ps(v0, v1, _MM_SHUFFLE(2, 2, 2, 2));
            __m256 b = _mm256_shuffle_ps(v2, v3, _MM_SHUFFLE(2, 2, 2, 2));
            __m256 w = _mm256_shuffle_ps(a, b, _MM_SHUFFLE(2, 0, 2, 0));
            __m256 cmp = _mm256_cmp_ps(w, vZero256, _CMP_NEQ_UQ);
            acc256 = _mm256_sub_epi32(acc256, _mm256_castps_si256(cmp));
        }

        __m128i acc = _mm_add_epi32(
            _mm256_castsi256_si128(acc256),
            _mm256_extracti128_si256(acc256, 1));

        if (i + 4u <= count) {
            const float *p = (const float *)(inputs + ((uint64_t)i << 4));
            __m128 c0 = _mm_loadu_ps(p + 0);
            __m128 c1 = _mm_loadu_ps(p + 4);
            __m128 c2 = _mm_loadu_ps(p + 8);
            __m128 c3 = _mm_loadu_ps(p + 12);
            __m128 t01 = _mm_shuffle_ps(c0, c1, _MM_SHUFFLE(2, 2, 2, 2));
            __m128 t23 = _mm_shuffle_ps(c2, c3, _MM_SHUFFLE(2, 2, 2, 2));
            __m128 w = _mm_shuffle_ps(t01, t23, _MM_SHUFFLE(2, 0, 2, 0));
            __m128 cmp = _mm_cmpneq_ps(w, _mm_setzero_ps());
            acc = _mm_sub_epi32(acc, _mm_castps_si128(cmp));
            i += 4u;
        }

        __m128i hi = _mm_unpackhi_epi64(acc, acc);
        __m128i s2 = _mm_add_epi32(acc, hi);
        __m128i s1 = _mm_add_epi32(s2, _mm_shuffle_epi32(s2, _MM_SHUFFLE(1, 1, 1, 1)));
        result = (uint32_t)_mm_cvtsi128_si32(s1);

        for (; i < count; i++) {
            float w = *(const float *)(inputs + ((uint64_t)i << 4) + 8);
            if (!(w == 0.0f)) {
                result++;
            }
        }
        return result;
    }

    for (; i < count; i++) {
        uint64_t idx = (uint64_t)(int64_t)(int32_t)i;
        if (idx >= fullCount) {
            result++;
        } else {
            float w = *(const float *)(inputs + (idx << 4) + 8);
            if (!(w == 0.0f)) {
                result++;
            }
        }
    }
    return result;
}
