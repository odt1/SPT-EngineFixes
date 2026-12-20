param(
    [string]$UnityPath = "C:\Program Files\Unity\Hub\Editor\2022.3.43f1\Editor\Unity.exe",
    [switch]$SkipGpuValidation
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$resDir = Join-Path $repoRoot "Client\Resources"
$outBundle = Join-Path $resDir "distantshadows"

if (-not (Test-Path $UnityPath)) {
    throw "Unity 2022.3.43f1 not found at $UnityPath. Pass -UnityPath to override."
}

$shaderFiles = @(
    "DistantShadowDownscale.shader",
    "DistantShadowSampling.shader",
    "DistantShadowUpscale.shader",
    "DistantShadowBlur.shader"
)
foreach ($sf in $shaderFiles) {
    $src = Join-Path $resDir $sf
    if (-not (Test-Path $src)) {
        throw "Missing shader source: $src"
    }
}

$workDir = Join-Path $env:TEMP "ef-ds-bundle-build"
if (Test-Path $workDir) {
    Remove-Item -Recurse -Force $workDir
}
New-Item -ItemType Directory -Path (Join-Path $workDir "Assets\Editor") -Force | Out-Null

foreach ($sf in $shaderFiles) {
    Copy-Item (Join-Path $resDir $sf) (Join-Path $workDir "Assets\$sf")
}

$editorScript = @'
using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

public static class BuildDistantShadowBundle
{
    private static readonly string[] AssetPaths =
    {
        "Assets/DistantShadowDownscale.shader",
        "Assets/DistantShadowSampling.shader",
        "Assets/DistantShadowUpscale.shader",
        "Assets/DistantShadowBlur.shader",
    };

    public static void Build()
    {
        BuildInternal(runGpuValidation: false);
    }

    public static void BuildAndValidate()
    {
        BuildInternal(runGpuValidation: true);
    }

    private static void BuildInternal(bool runGpuValidation)
    {
        try
        {
            foreach (string path in AssetPaths)
            {
                Shader shader = AssetDatabase.LoadAssetAtPath<Shader>(path);
                if (shader == null)
                    throw new Exception("Failed to load shader asset: " + path);
                if (ShaderUtil.ShaderHasError(shader))
                {
                    int msgCount = ShaderUtil.GetShaderMessageCount(shader);
                    var msgs = ShaderUtil.GetShaderMessages(shader);
                    string details = string.Join("\n", msgs.Select(m => $"{m.severity} L{m.line}: {m.message} ({m.messageDetails})"));
                    throw new Exception($"Shader compilation errors in {path} ({msgCount}):\n{details}");
                }
                Debug.Log($"[BuildDS] Verified shader OK: {path} -> {shader.name} (passes={shader.passCount})");
            }

            const string outDir = "AssetBundles";
            if (Directory.Exists(outDir))
                Directory.Delete(outDir, true);
            Directory.CreateDirectory(outDir);

            var build = new AssetBundleBuild
            {
                assetBundleName = "distantshadows",
                assetNames = AssetPaths,
            };

            AssetBundleManifest manifest = BuildPipeline.BuildAssetBundles(
                outDir,
                new[] { build },
                BuildAssetBundleOptions.ForceRebuildAssetBundle | BuildAssetBundleOptions.ChunkBasedCompression,
                BuildTarget.StandaloneWindows64);

            if (manifest == null)
                throw new Exception("BuildPipeline.BuildAssetBundles returned null.");

            string bundlePath = Path.Combine(outDir, "distantshadows");
            if (!File.Exists(bundlePath))
                throw new Exception("Expected bundle file missing: " + bundlePath);

            Debug.Log($"[BuildDS] Built bundle: {bundlePath} ({new FileInfo(bundlePath).Length} bytes)");

            if (runGpuValidation)
                RunD3D11SmokeAndParity(bundlePath);
        }
        catch (Exception ex)
        {
            Debug.LogException(ex);
            EditorApplication.Exit(1);
        }
    }

    private static void Check(bool cond, string msg)
    {
        if (!cond)
            throw new Exception("VALIDATION FAILED: " + msg);
    }

    private static Texture2D MakeFloatTex(int w, int h, Func<int, int, float> fn)
    {
        var t = new Texture2D(w, h, TextureFormat.RFloat, false, true)
        {
            filterMode = FilterMode.Point,
            wrapMode = TextureWrapMode.Clamp,
        };
        var px = new Color[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                px[y * w + x] = new Color(fn(x, y), 0f, 0f, 1f);
        t.SetPixels(px);
        t.Apply();
        return t;
    }

    private static Color[] ReadRt(RenderTexture rt)
    {
        RenderTexture prev = RenderTexture.active;
        RenderTexture.active = rt;
        var tex = new Texture2D(rt.width, rt.height, TextureFormat.RGBAFloat, false, true);
        tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
        tex.Apply();
        Color[] data = tex.GetPixels();
        UnityEngine.Object.DestroyImmediate(tex);
        RenderTexture.active = prev;
        return data;
    }

    private static void RunD3D11SmokeAndParity(string bundlePath)
    {
        Check(SystemInfo.graphicsDeviceType == GraphicsDeviceType.Direct3D11, "Expected Direct3D11 device, got " + SystemInfo.graphicsDeviceType);

        AssetBundle bundle = AssetBundle.LoadFromMemory(File.ReadAllBytes(bundlePath));
        Check(bundle != null, "AssetBundle.LoadFromMemory failed");

        Shader sDown = bundle.LoadAsset<Shader>("Assets/DistantShadowDownscale.shader");
        Shader sMask = bundle.LoadAsset<Shader>("Assets/DistantShadowSampling.shader");
        Shader sUp = bundle.LoadAsset<Shader>("Assets/DistantShadowUpscale.shader");
        Shader sBlur = bundle.LoadAsset<Shader>("Assets/DistantShadowBlur.shader");

        Check(sDown != null && sDown.isSupported, "Downscale shader unsupported");
        Check(sMask != null && sMask.isSupported && sMask.passCount == 2, "Sampling shader unsupported or passCount != 2");
        Check(sUp != null && sUp.isSupported, "Upscale shader unsupported");
        Check(sBlur != null && sBlur.isSupported && sBlur.passCount == 2, "Blur shader unsupported or passCount != 2");

        var camGo = new GameObject("DSValCam");
        Camera cam = camGo.AddComponent<Camera>();
        cam.cullingMask = 0;
        cam.clearFlags = CameraClearFlags.Nothing;
        cam.nearClipPlane = 0.03f;
        cam.farClipPlane = 1000f;
        cam.fieldOfView = 60f;
        cam.allowHDR = true;
        cam.allowMSAA = false;

        var mesh = new Mesh
        {
            vertices = new[] { new Vector3(-1f, -1f, 0f), new Vector3(-1f, 3f, 0f), new Vector3(3f, -1f, 0f), Vector3.zero },
            uv = new[] { new Vector2(0f, 0f), new Vector2(0f, 2f), new Vector2(2f, 0f), Vector2.zero },
            triangles = new[] { 0, 1, 2, 0, 0, 0 },
        };

        const int W = 128;
        const int H = 72;
        const int HW = W / 2;
        const int HH = H / 2;

        // Top half (y >= H/2 in Unity Texture2D bottom-up = top of screen): sky (depth = 0).
        // Bottom half (y < H/2): terrain around 10-30m away (reversed-Z depth ~0.001..0.003 at near=0.03, far=1000).
        Texture2D fullDepth = MakeFloatTex(W, H, (x, y) =>
        {
            if (y >= H / 2) return 0f;
            if (x >= 40 && x < 56 && y >= 8 && y < 28) return 0.015f; // close building (~2m)
            return 0.001f + y * 0.00004f; // terrain (~12-30m)
        });

        // Shadow depth map: left half occluded (high reversed-Z depth 0.85 > receiver z ~0.6), right half unoccluded (0.10).
        Texture2D shadowMap = MakeFloatTex(64, 64, (x, y) => (x < 32) ? 0.85f : 0.10f);
        var halton = new ComputeBuffer(25, 8);
        halton.SetData(Enumerable.Range(0, 25).Select(k => new Vector2(((k % 5) - 2) * 0.35f, ((k / 5) - 2) * 0.35f)).ToArray());

        var rtLowDepth = new RenderTexture(HW, HH, 0, RenderTextureFormat.RFloat, RenderTextureReadWrite.Linear);
        var rtLowMask = new RenderTexture(HW, HH, 0, RenderTextureFormat.R8, RenderTextureReadWrite.Linear);
        var rtBlurMask = new RenderTexture(W, H, 0, RenderTextureFormat.R8, RenderTextureReadWrite.Linear);
        var rtFullMask = new RenderTexture(W, H, 0, RenderTextureFormat.R8, RenderTextureReadWrite.Linear);
        var rtFullBuf = new RenderTexture(W, H, 0, RenderTextureFormat.R8, RenderTextureReadWrite.Linear);
        var rtDummy = new RenderTexture(W, H, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear);
        rtLowDepth.Create(); rtLowMask.Create(); rtBlurMask.Create(); rtFullMask.Create(); rtFullBuf.Create(); rtDummy.Create();
        cam.targetTexture = rtDummy;

        var mDown = new Material(sDown);
        var mMask = new Material(sMask);
        var mUp = new Material(sUp);
        var mBlur = new Material(sBlur);

        // Precompute 12-tap uniform + rotated Gaussian taps matching DistantShadowSampleMath.
        var tapsU = new Vector4[25];
        var tapsG = new Vector4[25];
        int count = 12;
        int rows = 3;
        int idx = 0;
        double sumW = 0.0;
        var rawG = new (float rx, float ry, double w)[count];
        for (int r = 0; r < rows; r++)
        {
            int cols = (count / rows) + (r < (count % rows) ? 1 : 0);
            float start = (float)idx / count;
            float height = (float)cols / count;
            for (int c = 0; c < cols; c++)
            {
                float tx = -3f + (5f * (c + 0.5f) / cols);
                float ty = -3f + (5f * (start + height * 0.5f));
                tapsU[idx] = new Vector4(tx, ty, 1f / count, 0f);
                float rx = 0.986143f * tx - 0.165896f * ty;
                float ry = 0.165896f * tx + 0.986143f * ty;
                double w = Math.Exp(-0.5 * (rx * rx + ry * ry));
                rawG[idx] = (rx, ry, w);
                sumW += w;
                idx++;
            }
        }
        for (int k = 0; k < count; k++)
            tapsG[k] = new Vector4(rawG[k].rx, rawG[k].ry, (float)(rawG[k].w / sumW), 0f);

        // Place shadow camera directly above/behind world origin looking along +Z so world points in [-50..50] project cleanly inside shadow frustum with z in (0.3, 0.7).
        var shadowCamGo = new GameObject("DSShadowCam");
        shadowCamGo.transform.position = new Vector3(0f, 0f, -60f);
        shadowCamGo.transform.LookAt(Vector3.zero);
        Matrix4x4 ortho = Matrix4x4.Ortho(-50f, 50f, -50f, 50f, -0.1f, -200f);
        Matrix4x4 worldToScreen = GL.GetGPUProjectionMatrix(ortho, false) * shadowCamGo.transform.worldToLocalMatrix;

        using (var cb = new CommandBuffer())
        {
            cb.SetGlobalTexture("_CameraDepthTexture", fullDepth);
            cb.SetGlobalTexture("GlobalShadowSampled", shadowMap);
            cb.SetGlobalTexture("GlobalShadowSampled2", shadowMap);
            cb.SetGlobalMatrix("GlobalShadowWorldToScreen", worldToScreen);
            cb.SetGlobalMatrix("GlobalShadowWorldToScreen2", worldToScreen);
            cb.SetGlobalVector("GlobalShadowTexelSize", new Vector4(1f / 64f, 1f / 64f, 64f, 64f));
            cb.SetGlobalVector("GlobalShadowSettings", new Vector4(0f, 0.001f, 0.0003f, 0.0003f));
            cb.SetGlobalVector("GlobalShadowProj", new Vector4(0.25f, 0f, 0.5f, 200f));
            cb.SetGlobalVector("GlobalShadowL0", new Vector4(0.0f, 0.0f, -1.0f, 0f));
            cb.SetGlobalVector("GlobalShadowL0Old", new Vector4(0.0f, 0.0f, -1.0f, 0f));
            cb.SetGlobalVector("GlobalShadowL1", new Vector4(0.02f, 0.01f, -0.99975f, 0f));
            cb.SetGlobalFloat("ParallaxSearchMul", 1000f);
            cb.SetGlobalInt("_FTFX_DSCount", count);
            cb.SetGlobalFloat("_EF_DSInvCount", 1f / count);
            cb.SetGlobalVectorArray("_FTFX_DSTaps", tapsU);
            cb.SetGlobalVectorArray("_EF_DSGaussTaps", tapsG);
            cb.SetGlobalBuffer("HaltonOffsets", halton);

            // 1. Downscale (HALF_DEPTH)
            cb.DisableShaderKeyword("QUARTER_DEPTH");
            cb.EnableShaderKeyword("HALF_DEPTH");
            cb.SetRenderTarget(rtLowDepth);
            cb.SetViewport(new Rect(0, 0, HW, HH));
            cb.DrawMesh(mesh, Matrix4x4.identity, mDown);

            // 2. ComputeMask Pass 0 (HALF_DEPTH + LOWRES_DEPTH + GAUSS + PARALLAX + BLEND)
            cb.EnableShaderKeyword("LOWRES_DEPTH");
            cb.EnableShaderKeyword("USE_GAUSS_DISTRIBUTION");
            cb.EnableShaderKeyword("ENABLE_PARALLAX");
            cb.EnableShaderKeyword("DISTANT_SHADOWS_BLEND");
            cb.SetGlobalTexture("_LowResDepth", rtLowDepth);
            cb.SetRenderTarget(rtLowMask);
            cb.SetViewport(new Rect(0, 0, HW, HH));
            cb.DrawMesh(mesh, Matrix4x4.identity, mMask, 0, 0);

            // 3. BlurMask Pass 1 (HALF_DEPTH 4-gather)
            cb.SetGlobalTexture("ShadowMaskLowRes", rtLowMask);
            cb.SetRenderTarget(rtBlurMask);
            cb.SetViewport(new Rect(0, 0, W, H));
            cb.DrawMesh(mesh, Matrix4x4.identity, mMask, 0, 1);

            // 4. UpscaleMask (HALF_DEPTH + ENABLE_BLUR_MASK)
            cb.SetGlobalTexture("_BlurMask", rtBlurMask);
            cb.EnableShaderKeyword("ENABLE_BLUR_MASK");
            cb.SetRenderTarget(rtFullMask);
            cb.SetViewport(new Rect(0, 0, W, H));
            cb.ClearRenderTarget(false, true, Color.white);
            cb.DrawMesh(mesh, Matrix4x4.identity, mUp);

            // 5. Blur H + V (ENABLE_BLUR_MASK + REDUCE_SAMPLES + DISTANT_SHADOW_FIX_GLOW)
            cb.EnableShaderKeyword("REDUCE_SAMPLES");
            cb.EnableShaderKeyword("DISTANT_SHADOW_FIX_GLOW");
            cb.SetGlobalFloat("DSBlurThreshold", 5f);
            var mpb0 = new MaterialPropertyBlock();
            mpb0.SetTexture("_MainTex", rtFullMask);
            cb.SetRenderTarget(rtFullBuf);
            cb.ClearRenderTarget(false, true, Color.white);
            cb.DrawMesh(mesh, Matrix4x4.identity, mBlur, 0, 0, mpb0);

            var mpb1 = new MaterialPropertyBlock();
            mpb1.SetTexture("_MainTex", rtFullBuf);
            cb.SetRenderTarget(rtFullMask);
            cb.ClearRenderTarget(false, true, Color.white);
            cb.DrawMesh(mesh, Matrix4x4.identity, mBlur, 0, 1, mpb1);

            cb.DisableShaderKeyword("ENABLE_BLUR_MASK");
            cb.DisableShaderKeyword("DISTANT_SHADOW_FIX_GLOW");
            cb.DisableShaderKeyword("REDUCE_SAMPLES");
            cb.DisableShaderKeyword("HALF_DEPTH");

            cam.AddCommandBuffer(CameraEvent.AfterEverything, cb);
            cam.Render();
            cam.RemoveCommandBuffer(CameraEvent.AfterEverything, cb);
        }

        Color[] lowDepthPx = ReadRt(rtLowDepth);
        Color[] lowMaskPx = ReadRt(rtLowMask);
        Color[] blurMaskPx = ReadRt(rtBlurMask);
        Color[] finalPx = ReadRt(rtFullMask);

        Check(lowDepthPx.All(c => !float.IsNaN(c.r) && !float.IsInfinity(c.r)), "Downscale produced NaN/Inf");
        Check(lowMaskPx.All(c => !float.IsNaN(c.r) && c.r >= -0.001f && c.r <= 1.001f), "ComputeMask out of [0,1]");
        Check(blurMaskPx.All(c => c.r == 0f || c.r == 1f), "BlurMask must be binary 0 or 1");
        Check(finalPx.All(c => !float.IsNaN(c.r) && c.r >= -0.001f && c.r <= 1.001f), "Final blurred mask out of [0,1]");

        int activeBlurPx = blurMaskPx.Count(c => c.r > 0.5f);
        int shadowedPx = finalPx.Count(c => c.r < 0.5f);
        int litPx = finalPx.Count(c => c.r > 0.95f);
        Check(activeBlurPx > 500 && activeBlurPx < (W * H * 3) / 4, $"BlurMask should selectively cover shadows only: {activeBlurPx}/{W * H}");
        Check(shadowedPx > 500 && litPx > 2000, $"Pipeline must produce non-trivial shadows and lit regions: shadowed={shadowedPx}, lit={litPx}");

        // Verify pure sky rows (far from horizon, y >= 3*H/4) stay 100% lit (1.0) and inactive in _BlurMask (0.0).
        int skyActive = 0, skyDark = 0;
        for (int y = (3 * H) / 4; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                if (blurMaskPx[y * W + x].r > 0.5f) skyActive++;
                if (finalPx[y * W + x].r < 0.99f) skyDark++;
            }
        Check(skyActive == 0 && skyDark == 0, $"Sky pixels must be unshadowed and culled by BlurMask: skyActive={skyActive}, skyDark={skyDark}");
        Debug.Log($"[BuildDS] D3D11 GPU pipeline validated on {SystemInfo.graphicsDeviceName}: activeBlurMask={activeBlurPx}/{W * H}, shadowed={shadowedPx}, lit={litPx}, skyDark={skyDark}");
        UnityEngine.Object.DestroyImmediate(shadowCamGo);

        // Verify Half UpscaleMask does NOT exhibit BSG's (pos >> 2) center-tap bug:
        // Place a distinct dark band ONLY in the bottom-right quadrant of lowMask (x >= HW/2, y >= HH/2),
        // uniform depth everywhere -> bottom-right full-res pixel must read dark (< 0.1), NOT top-left (1.0)!
        Texture2D flatDepth = MakeFloatTex(W, H, (x, y) => 0.05f);
        Texture2D flatLowDepth = MakeFloatTex(HW, HH, (x, y) => 0.05f);
        Texture2D quadLowMask = MakeFloatTex(HW, HH, (x, y) => (x >= HW / 2 && y >= HH / 2) ? 0.0f : 1.0f);
        using (var cb2 = new CommandBuffer())
        {
            cb2.DisableShaderKeyword("QUARTER_DEPTH");
            cb2.DisableShaderKeyword("ENABLE_BLUR_MASK");
            cb2.EnableShaderKeyword("HALF_DEPTH");
            cb2.SetGlobalTexture("_CameraDepthTexture", flatDepth);
            cb2.SetGlobalTexture("_LowResDepth", flatLowDepth);
            cb2.SetGlobalTexture("ShadowMaskLowRes", quadLowMask);
            cb2.SetRenderTarget(rtFullMask);
            cb2.SetViewport(new Rect(0, 0, W, H));
            cb2.DrawMesh(mesh, Matrix4x4.identity, mUp);
            cb2.DisableShaderKeyword("HALF_DEPTH");
            cam.AddCommandBuffer(CameraEvent.AfterEverything, cb2);
            cam.Render();
            cam.RemoveCommandBuffer(CameraEvent.AfterEverything, cb2);
        }
        Color[] upPx = ReadRt(rtFullMask);
        // Check a pixel squarely inside bottom-right quadrant (x = 3*W/4, y = 3*H/4).
        // Under BSG's buggy (pos >> 2), this sampled (3*W/16, 3*H/16) in the top-left quadrant (1.0)!
        float brSample = upPx[(3 * H / 4) * W + (3 * W / 4)].r;
        float tlSample = upPx[(H / 4) * W + (W / 4)].r;
        Check(brSample < 0.05f && tlSample > 0.95f,
            $"Upscale HALF_DEPTH coordinate bug check failed: br={brSample}, tl={tlSample}");
        Debug.Log($"[BuildDS] Upscale HALF_DEPTH (pos >> 1) fix verified on GPU: br={brSample:F3}, tl={tlSample:F3}");

        // Cleanup
        cam.targetTexture = null;
        rtLowDepth.Release(); rtLowMask.Release(); rtBlurMask.Release(); rtFullMask.Release(); rtFullBuf.Release(); rtDummy.Release();
        UnityEngine.Object.DestroyImmediate(rtLowDepth); UnityEngine.Object.DestroyImmediate(rtLowMask);
        UnityEngine.Object.DestroyImmediate(rtBlurMask); UnityEngine.Object.DestroyImmediate(rtFullMask);
        UnityEngine.Object.DestroyImmediate(rtFullBuf); UnityEngine.Object.DestroyImmediate(rtDummy);
        UnityEngine.Object.DestroyImmediate(fullDepth); UnityEngine.Object.DestroyImmediate(shadowMap);
        UnityEngine.Object.DestroyImmediate(flatDepth); UnityEngine.Object.DestroyImmediate(flatLowDepth); UnityEngine.Object.DestroyImmediate(quadLowMask);
        UnityEngine.Object.DestroyImmediate(mDown); UnityEngine.Object.DestroyImmediate(mMask);
        UnityEngine.Object.DestroyImmediate(mUp); UnityEngine.Object.DestroyImmediate(mBlur);
        UnityEngine.Object.DestroyImmediate(mesh); UnityEngine.Object.DestroyImmediate(camGo);
        halton.Release();
        bundle.Unload(true);
    }
}
'@

[System.IO.File]::WriteAllText((Join-Path $workDir "Assets\Editor\BuildDistantShadowBundle.cs"), $editorScript, (New-Object System.Text.UTF8Encoding($false)))

$logFile = Join-Path $workDir "unity-build.log"
$unityArgs = @("-batchmode", "-quit", "-projectPath", $workDir, "-logFile", $logFile)
if ($SkipGpuValidation) {
    $unityArgs += @("-nographics", "-executeMethod", "BuildDistantShadowBundle.Build")
} else {
    $unityArgs += @("-executeMethod", "BuildDistantShadowBundle.BuildAndValidate")
}

Write-Host "Running Unity 2022.3.43f1 ($($unityArgs -join ' '))..."
$proc = Start-Process -FilePath $UnityPath -ArgumentList $unityArgs -PassThru -Wait
if ($proc.ExitCode -ne 0) {
    Write-Host "=== Unity build log (tail) ==="
    if (Test-Path $logFile) {
        Get-Content $logFile -Tail 80
    }
    throw "Unity failed with exit code $($proc.ExitCode)"
}

if (Test-Path $logFile) {
    Select-String -Path $logFile -Pattern "\[BuildDS\]" | ForEach-Object { Write-Host $_.Line }
}

$builtBundle = Join-Path $workDir "AssetBundles\distantshadows"
if (-not (Test-Path $builtBundle)) {
    throw "Built bundle missing at $builtBundle"
}

Copy-Item -Force $builtBundle $outBundle
$bytes = [System.IO.File]::ReadAllBytes($outBundle)
$sha = [System.BitConverter]::ToString([System.Security.Cryptography.SHA256]::Create().ComputeHash($bytes)).Replace("-", "")
Write-Host "Installed: $outBundle"
Write-Host "Length:    $($bytes.Length) bytes"
Write-Host "SHA-256:   $sha"
