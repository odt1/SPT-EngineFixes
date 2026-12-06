using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using EFT.CameraControl;
using EngineFixes.Config;
using EngineFixes.Core;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.PostProcessing;

namespace EngineFixes.Systems;

/// <summary>
/// Fixes four vanilla VolumetricLightRenderer bugs and GPU/VRAM wastes derived from EFT 0.16.9.40743:
/// 1. OnPreRender() ignores IsOn == false (ThermalVision disables IsOn, yet vanilla still runs depth
///    downsample, material updates, and VolumetricLightPreRender on every light and throws it away).
/// 2. OnPreRender() runs full depth downsample, temporary HDR RT, 2x bilateral blur, upsample, and
///    BlitAdd even when zero volumetric lights are active or inside the camera frustum.
/// 3. CreateOpticVolumetricRenderTexture() unconditionally allocates Quarter HDR + depth RTs even in
///    Half resolution mode (and leaks Half/Quarter RTs when switching to Full).
/// 4. Update() runs the non-optic screen-size check on IsOptic cameras, destroying the shared static
///    optic RTs (renderTexture_5..9) and recreating renderTexture_0 as a full-screen RT whenever
///    optic resolution differs from camera pixel dimensions.
/// </summary>
internal static class VolumetricLightOpt
{
    private static readonly Plane[] FrustumPlanes = new Plane[6];
    private static readonly float[] FrustumPlanes24 = new float[24];
    private static readonly List<VolumetricLight> VisibleLights = new(16);

    private static bool _initialized;
    private static bool _lastGateOn;

    public static void Init(Harmony harmony, ManualLogSource log)
    {
        if (_initialized)
            return;
        _initialized = true;
        _lastGateOn = false;

        try
        {
            PatchPrefix(
                harmony,
                AccessTools.Method(typeof(VolumetricLightRenderer), nameof(VolumetricLightRenderer.CreateOpticVolumetricRenderTexture), new[] { typeof(int) }),
                nameof(CreateOpticVolumetricRenderTexturePrefix));

            PatchPrefix(
                harmony,
                AccessTools.Method(typeof(VolumetricLightRenderer), nameof(VolumetricLightRenderer.RecreateRTsIfNeeded), Type.EmptyTypes),
                nameof(RecreateRTsIfNeededPrefix));

            PatchPrefix(
                harmony,
                AccessTools.Method(typeof(VolumetricLightRenderer), nameof(VolumetricLightRenderer.Update), Type.EmptyTypes),
                nameof(UpdatePrefix));

            PatchPrefix(
                harmony,
                AccessTools.Method(typeof(VolumetricLightRenderer), nameof(VolumetricLightRenderer.OnPreRender), Type.EmptyTypes),
                nameof(OnPreRenderPrefix));

            if (Settings.DetailedPatchLogging != null && Settings.DetailedPatchLogging.Value)
                log.LogInfo("[VolumetricLightOpt] Initialized VolumetricLightRenderer pass and RT hooks.");
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeVolumetricLights, ex, nameof(Init));
        }
    }

    public static void Apply()
    {
        bool nowOn = RuntimeGate.GateOptimizeVolumetricLights;
        if (nowOn != _lastGateOn)
        {
            _lastGateOn = nowOn;
            // Trigger one-shot optic RT reconciliation on next Update/OnPreRender so unused Quarter
            // optic RTs are freed on toggle-ON and vanilla optic RTs are restored cleanly on toggle-OFF.
            VolumetricLightRenderer._opticTexturesUsedSize = -1;
        }
    }

    public static void OnRaidEnd()
    {
        VisibleLights.Clear();
    }

    public static void Shutdown()
    {
        VisibleLights.Clear();
        if (_lastGateOn)
        {
            VolumetricLightRenderer._opticTexturesUsedSize = -1;
            _lastGateOn = false;
        }
        _initialized = false;
    }

    private static bool CreateOpticVolumetricRenderTexturePrefix(VolumetricLightRenderer __instance, int opticResolution)
    {
        if (!RuntimeGate.GateOptimizeVolumetricLights)
            return true;

        try
        {
            if (VolumetricLightRenderer._opticTexturesInited)
                return false;

            int safeRes = Math.Max(4, opticResolution);
            VolumetricLightRenderer._opticTexturesUsedSize = opticResolution;
            VolumetricLightRenderer.VolumtericResolution res = __instance.Resolution;
            __instance._currentResolution = res;

            RenderTextureFormat hdrFormat = SystemInfo.SupportsRenderTextureFormat(RuntimeUtilities.defaultHDRRenderTextureFormat)
                ? RuntimeUtilities.defaultHDRRenderTextureFormat
                : RenderTextureFormat.ARGB32;
            RenderTextureFormat depthFormat = SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.RHalf)
                ? RenderTextureFormat.RHalf
                : RenderTextureFormat.ARGB32;

            ReleaseRt(ref VolumetricLightRenderer.renderTexture_5);
            VolumetricLightRenderer.renderTexture_5 = new RenderTexture(safeRes, safeRes, 0, hdrFormat)
            {
                name = "OpticVolumeLightBuffer",
                filterMode = FilterMode.Bilinear,
            };

            ReleaseRt(ref VolumetricLightRenderer.renderTexture_6);
            ReleaseRt(ref VolumetricLightRenderer.renderTexture_7);
            if (res == VolumetricLightRenderer.VolumtericResolution.Half
                || res == VolumetricLightRenderer.VolumtericResolution.Quarter)
            {
                int halfRes = Math.Max(2, safeRes / 2);
                if (res == VolumetricLightRenderer.VolumtericResolution.Half)
                {
                    VolumetricLightRenderer.renderTexture_6 = new RenderTexture(halfRes, halfRes, 0, hdrFormat)
                    {
                        name = "OpticVolumeLightBufferHalf",
                        filterMode = FilterMode.Bilinear,
                    };
                }
                VolumetricLightRenderer.renderTexture_7 = new RenderTexture(halfRes, halfRes, 0, depthFormat)
                {
                    name = "OpticVolumeLightHalfDepth",
                    filterMode = FilterMode.Point,
                };
                VolumetricLightRenderer.renderTexture_7.Create();
            }

            ReleaseRt(ref VolumetricLightRenderer.renderTexture_8);
            ReleaseRt(ref VolumetricLightRenderer.renderTexture_9);
            if (res == VolumetricLightRenderer.VolumtericResolution.Quarter)
            {
                int quarterRes = Math.Max(1, safeRes / 4);
                VolumetricLightRenderer.renderTexture_8 = new RenderTexture(quarterRes, quarterRes, 0, hdrFormat)
                {
                    name = "OpticVolumeLightBufferQuarter",
                    filterMode = FilterMode.Bilinear,
                };
                VolumetricLightRenderer.renderTexture_9 = new RenderTexture(quarterRes, quarterRes, 0, depthFormat)
                {
                    name = "OpticVolumeLightQuarterDepth",
                    filterMode = FilterMode.Point,
                };
                VolumetricLightRenderer.renderTexture_9.Create();
            }

            VolumetricLightRenderer._opticTexturesInited = true;
            return false;
        }
        catch (Exception ex)
        {
            VolumetricLightRenderer._opticTexturesUsedSize = -1;
            RuntimeGate.Fail(Settings.OptimizeVolumetricLights, ex, nameof(CreateOpticVolumetricRenderTexturePrefix));
            return true;
        }
    }

    private static bool RecreateRTsIfNeededPrefix(VolumetricLightRenderer __instance)
    {
        if (!RuntimeGate.GateOptimizeVolumetricLights)
            return true;

        try
        {
            VolumetricLightRenderer.VolumtericResolution res = __instance.Resolution;

            if (__instance.IsOptic)
            {
                OpticCameraManager? opticMgr = CameraManager.Exist ? CameraManager.Instance?.OpticCameraManager : null;
                if (opticMgr == null)
                    return false;

                int opticRenderResolution = opticMgr.OpticRenderResolution;
                bool missingOpticRt = !HasRequiredRenderTextures(__instance);

                if (VolumetricLightRenderer._opticTexturesUsedSize != opticRenderResolution
                    || __instance._isNeedToRecreateOpticRT
                    || __instance._currentResolution != res
                    || missingOpticRt)
                {
                    // Release any private non-static RTs previously allocated by vanilla Update()
                    // before SetOpticTextures() overwrites renderTexture_0..4 with static optic RTs.
                    ReleasePrivateOpticRts(__instance);
                    __instance._isNeedToRecreateOpticRT = false;
                    __instance._currentResolution = res;

                    // Reuse already-valid shared static optic RTs (renderTexture_5..9) instead of
                    // destroying another live optic camera's textures when a second optic renderer
                    // initializes or rebinds.
                    if (!HasValidStaticOpticRts(opticRenderResolution, res))
                    {
                        VolumetricLightRenderer._opticTexturesInited = false;
                        __instance.CreateOpticVolumetricRenderTexture(opticRenderResolution);
                    }

                    __instance.SetOpticTextures();
                }

                return false;
            }

            bool missingMainRt = !HasRequiredRenderTextures(__instance);

            if (__instance._currentResolution != res || __instance._isNeedToRecreateRT || missingMainRt)
            {
                __instance._currentResolution = res;
                __instance._isNeedToRecreateRT = false;
                __instance.CreateVolumetricRenderTextures();
            }

            return false;
        }
        catch (Exception ex)
        {
            VolumetricLightRenderer._opticTexturesUsedSize = -1;
            RuntimeGate.Fail(Settings.OptimizeVolumetricLights, ex, nameof(RecreateRTsIfNeededPrefix));
            return true;
        }
    }

    private static bool UpdatePrefix(VolumetricLightRenderer __instance)
    {
        if (!RuntimeGate.GateOptimizeVolumetricLights)
            return true;

        try
        {
            Camera? cam = __instance._camera;
            if (cam == null)
                return false;

            __instance.RecreateRTsIfNeeded();

            // Never run the non-optic full-screen dimension check on optic cameras: vanilla
            // destroyed the shared static optic RTs (renderTexture_5..9) and allocated full-screen
            // replacements whenever optic resolution differed from camera pixel dimensions.
            if (__instance.IsOptic)
                return false;

            SSAA? ssaa = __instance._ssaa;
            int width = ssaa != null ? ssaa.GetInputWidth() : cam.pixelWidth;
            int height = ssaa != null ? ssaa.GetInputHeight() : cam.pixelHeight;
            width = width > 0 ? width : cam.pixelWidth;
            height = height > 0 ? height : cam.pixelHeight;

            if (__instance.renderTexture_0 != null
                && (__instance.renderTexture_0.width != width || __instance.renderTexture_0.height != height))
            {
                __instance.CreateVolumetricRenderTextures();
            }

            return false;
        }
        catch (Exception ex)
        {
            VolumetricLightRenderer._opticTexturesUsedSize = -1;
            RuntimeGate.Fail(Settings.OptimizeVolumetricLights, ex, nameof(UpdatePrefix));
            return true;
        }
    }

    private static bool OnPreRenderPrefix(VolumetricLightRenderer __instance)
    {
        if (!RuntimeGate.GateOptimizeVolumetricLights)
            return true;

        try
        {
            Camera? cam = __instance._camera;
            if (cam == null)
                return false;

            List<VolumetricLight>? lights = VolumetricLightRenderer._lights;

            // Fast path 1: IsOn == false (e.g. ThermalVision on BaseOpticCamera).
            // Clear camera and per-light command buffers so zero stale GPU work executes.
            if (!__instance.IsOn)
            {
                ClearCameraAndLightCommandBuffers(__instance, lights);
                return false;
            }

            // Fast path 2: Zero registered volumetric lights.
            if (lights == null || lights.Count == 0)
            {
                __instance._globalCommandBuffer?.Clear();
                __instance.commandBuffer_1?.Clear();
                return false;
            }

            GeometryUtility.CalculateFrustumPlanes(cam, FrustumPlanes);
            for (int p = 0; p < 6; p++)
            {
                Vector3 n = FrustumPlanes[p].normal;
                int idx = p * 4;
                FrustumPlanes24[idx] = n.x;
                FrustumPlanes24[idx + 1] = n.y;
                FrustumPlanes24[idx + 2] = n.z;
                FrustumPlanes24[idx + 3] = FrustumPlanes[p].distance;
            }

            VisibleLights.Clear();
            try
            {
                for (int i = lights.Count - 1; i >= 0; i--)
                {
                    VolumetricLight? vl = lights[i];
                    if (vl == null)
                    {
                        lights.RemoveAt(i);
                        continue;
                    }

                    if (!vl.NeedToPrerender || !vl.isActiveAndEnabled)
                    {
                        vl._commandBuffer?.Clear();
                        continue;
                    }

                    Light? light = vl._light;
                    if (light == null)
                    {
                        // Preserve vanilla lazy Awake() if _commandBuffer was not yet created;
                        // otherwise prune destroyed light entries safely in reverse order.
                        if (vl._commandBuffer == null)
                        {
                            VisibleLights.Add(vl);
                        }
                        else
                        {
                            vl._commandBuffer.Clear();
                            lights.RemoveAt(i);
                        }
                        continue;
                    }

                    if (light.gameObject == null)
                    {
                        vl._commandBuffer?.Clear();
                        lights.RemoveAt(i);
                        continue;
                    }

                    // Match vanilla CheckIntensity() semantics: do NOT require light.enabled because
                    // shadowless volumetric-only shafts can run with Light.enabled == false while
                    // VolumetricLight.enabled == true (activeInHierarchy is already checked above).
                    if (light.intensity < 0.001f)
                    {
                        vl._commandBuffer?.Clear();
                        continue;
                    }

                    if (IsVolumetricLightVisible(vl, light))
                    {
                        VisibleLights.Add(vl);
                    }
                    else
                    {
                        vl._commandBuffer?.Clear();
                    }
                }

                // Fast path 3: No visible volumetric lights in this camera's frustum.
                // Skip depth downsample, temporary HDR RT, bilateral blurs, upsample, and BlitAdd.
                if (VisibleLights.Count == 0)
                {
                    __instance._globalCommandBuffer?.Clear();
                    __instance.commandBuffer_1?.Clear();
                    return false;
                }

                __instance.RecreateRTsIfNeeded();
                if (!HasRequiredRenderTextures(__instance))
                {
                    ClearCameraAndLightCommandBuffers(__instance, lights);
                    return false;
                }

                __instance._proj = Matrix4x4.Perspective(cam.fieldOfView, cam.aspect, 0.01f, cam.farClipPlane);
                __instance._proj = GL.GetGPUProjectionMatrix(__instance._proj, renderIntoTexture: true);
                __instance._viewProj = __instance._proj * cam.worldToCameraMatrix;
                __instance.InitPrePass();
                __instance.UpdateMaterialParameters();

                // Reverse iteration over VisibleLights preserves exact 0..N-1 vanilla draw order.
                for (int i = VisibleLights.Count - 1; i >= 0; i--)
                {
                    VisibleLights[i].VolumetricLightPreRender(__instance, __instance._viewProj);
                }

                __instance._globalCommandBuffer?.SetRenderTarget(BuiltinRenderTextureType.CameraTarget, BuiltinRenderTextureType.CameraTarget);
                __instance.InitPostRenderPass();
                return false;
            }
            finally
            {
                VisibleLights.Clear();
            }
        }
        catch (Exception ex)
        {
            VisibleLights.Clear();
            VolumetricLightRenderer._opticTexturesUsedSize = -1;
            RuntimeGate.Fail(Settings.OptimizeVolumetricLights, ex, nameof(OnPreRenderPrefix));
            return true;
        }
    }

    private static bool IsVolumetricLightVisible(VolumetricLight vl, Light light)
    {
        switch (light.type)
        {
            case LightType.Directional:
                return true;

            case LightType.Point:
            {
                Vector3 pos = light.transform.position;
                return VolumetricLightMath.IsPointLightVisible(FrustumPlanes24, pos.x, pos.y, pos.z, light.range);
            }

            case LightType.Spot:
            {
                Transform tr = vl.transform;
                Vector3 pos = tr.position;
                Vector3 fwd = tr.forward;
                return VolumetricLightMath.IsSpotLightVisible(
                    FrustumPlanes24,
                    pos.x, pos.y, pos.z,
                    fwd.x, fwd.y, fwd.z,
                    light.range,
                    light.spotAngle);
            }

            default:
                return true;
        }
    }

    private static void ClearCameraAndLightCommandBuffers(VolumetricLightRenderer renderer, List<VolumetricLight>? lights)
    {
        renderer._globalCommandBuffer?.Clear();
        renderer.commandBuffer_1?.Clear();
        if (lights == null)
            return;

        for (int i = 0; i < lights.Count; i++)
        {
            VolumetricLight? vl = lights[i];
            if (vl != null)
                vl._commandBuffer?.Clear();
        }
    }

    private static bool HasValidStaticOpticRts(int opticResolution, VolumetricLightRenderer.VolumtericResolution res)
    {
        if (!VolumetricLightRenderer._opticTexturesInited
            || VolumetricLightRenderer._opticTexturesUsedSize != opticResolution)
        {
            return false;
        }

        int safeRes = Math.Max(4, opticResolution);
        RenderTexture? rtFull = VolumetricLightRenderer.renderTexture_5;
        if (rtFull == null || rtFull.width != safeRes || rtFull.height != safeRes)
            return false;

        switch (res)
        {
            case VolumetricLightRenderer.VolumtericResolution.Half:
            {
                int halfRes = Math.Max(2, safeRes / 2);
                RenderTexture? rtHalf = VolumetricLightRenderer.renderTexture_6;
                RenderTexture? rtHalfDepth = VolumetricLightRenderer.renderTexture_7;
                return rtHalf != null && rtHalf.width == halfRes && rtHalf.height == halfRes
                    && rtHalfDepth != null && rtHalfDepth.width == halfRes && rtHalfDepth.height == halfRes;
            }
            case VolumetricLightRenderer.VolumtericResolution.Quarter:
            {
                int halfRes = Math.Max(2, safeRes / 2);
                int quarterRes = Math.Max(1, safeRes / 4);
                RenderTexture? rtHalfDepth = VolumetricLightRenderer.renderTexture_7;
                RenderTexture? rtQuarter = VolumetricLightRenderer.renderTexture_8;
                RenderTexture? rtQuarterDepth = VolumetricLightRenderer.renderTexture_9;
                return rtHalfDepth != null && rtHalfDepth.width == halfRes && rtHalfDepth.height == halfRes
                    && rtQuarter != null && rtQuarter.width == quarterRes && rtQuarter.height == quarterRes
                    && rtQuarterDepth != null && rtQuarterDepth.width == quarterRes && rtQuarterDepth.height == quarterRes;
            }
            default:
                return true;
        }
    }

    private static bool HasRequiredRenderTextures(VolumetricLightRenderer r)
    {
        if (r.renderTexture_0 == null)
            return false;

        switch (r.Resolution)
        {
            case VolumetricLightRenderer.VolumtericResolution.Half:
                return r.renderTexture_1 != null && r.renderTexture_3 != null;
            case VolumetricLightRenderer.VolumtericResolution.Quarter:
                // Quarter mode uses renderTexture_0 (full), renderTexture_3 (half depth intermediate),
                // renderTexture_2 (quarter color), and renderTexture_4 (quarter depth).
                return r.renderTexture_3 != null && r.renderTexture_2 != null && r.renderTexture_4 != null;
            default:
                return true;
        }
    }

    private static void ReleasePrivateOpticRts(VolumetricLightRenderer r)
    {
        ReleaseIfNotAliased(ref r.renderTexture_0, VolumetricLightRenderer.renderTexture_5);
        ReleaseIfNotAliased(ref r.renderTexture_1, VolumetricLightRenderer.renderTexture_6);
        ReleaseIfNotAliased(ref r.renderTexture_3, VolumetricLightRenderer.renderTexture_7);
        ReleaseIfNotAliased(ref r.renderTexture_2, VolumetricLightRenderer.renderTexture_8);
        ReleaseIfNotAliased(ref r.renderTexture_4, VolumetricLightRenderer.renderTexture_9);
    }

    private static void ReleaseIfNotAliased(ref RenderTexture? instanceRt, RenderTexture? staticRt)
    {
        if (!ReferenceEquals(instanceRt, staticRt))
            ReleaseRt(ref instanceRt);
    }

    private static void ReleaseRt(ref RenderTexture? rt)
    {
        if (rt != null)
        {
            rt.Release();
            GraphicsHelper.SafeDestroy(rt);
        }
        rt = null;
    }

    private static void PatchPrefix(Harmony harmony, MethodBase? target, string prefixName)
    {
        if (target == null)
            throw new MissingMethodException($"Target method missing for {prefixName}.");
        MethodInfo prefix = AccessTools.Method(typeof(VolumetricLightOpt), prefixName)
            ?? throw new MissingMethodException(typeof(VolumetricLightOpt).FullName, prefixName);
        harmony.Patch(target, prefix: new HarmonyMethod(prefix));
    }
}
