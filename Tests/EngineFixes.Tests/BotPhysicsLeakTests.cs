using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using EngineFixes.Systems;
#if HAS_MONOMOD
using Cecil = Mono.Cecil;
using Mono.Cecil.Cil;
#endif

namespace EngineFixes.Tests;

public static class BotPhysicsLeakTests
{
    public static void Run()
    {
        TestAuditedTriggerAllowlistRules();
        TestLiveAssemblyCSharpTargets();
        TestLiveAuditedPluginTargetsIfPresent();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException("ASSERT FAILED: " + message);
    }

    // Minimal zero-Unity stand-ins for reflection IL audit tests.
    private class FakeMonoBehaviour { }
    private class FakeCollider
    {
        public FakeGameObject gameObject = new();
    }
    private sealed class FakeGameObject
    {
        public int layer { get; set; }
        public bool TryGetComponent<T>(out T? result) where T : class
        {
            result = null;
            return false;
        }
    }
    private sealed class FakePlayer
    {
        public bool IsYourPlayer { get; set; }
    }
    private sealed class BodyPartCollider { }
    private static class FakeLayersMaskController
    {
        public static int PlayerLayer = 8;
        public static int HitColliderLayer = 16;
    }
    private static class FakeLayerMask
    {
        public static int NameToLayer(string name) => name.Length;
    }

    private sealed class FakeDoorDashClean : FakeMonoBehaviour
    {
        private void OnTriggerEnter(FakeCollider other)
        {
            if (other.gameObject.layer == FakeLayersMaskController.PlayerLayer
                && other.gameObject.TryGetComponent<FakePlayer>(out FakePlayer? player)
                && player != null
                && !player.IsYourPlayer)
            {
                Hit(other.gameObject);
            }
        }

        // Hit() itself references BodyPartCollider just like real DoorDash; only OnTriggerEnter is audited.
        private void Hit(FakeGameObject go)
        {
            go.TryGetComponent<BodyPartCollider>(out _);
        }
    }

    private sealed class FakeDoorDashTamperedHitColliderLayer : FakeMonoBehaviour
    {
        private void OnTriggerEnter(FakeCollider other)
        {
            if (other.gameObject.layer == FakeLayersMaskController.PlayerLayer
                || other.gameObject.layer == FakeLayersMaskController.HitColliderLayer)
            {
                _ = other.gameObject.layer;
            }
        }
    }

    private sealed class FakeDoorDashTamperedBodyPartGeneric : FakeMonoBehaviour
    {
        private void OnTriggerEnter(FakeCollider other)
        {
            if (other.gameObject.layer == FakeLayersMaskController.PlayerLayer
                && other.gameObject.TryGetComponent<BodyPartCollider>(out _))
            {
                _ = other.gameObject.layer;
            }
        }
    }

    private sealed class FakeDoorDashTamperedBodyPartLocal : FakeMonoBehaviour
    {
        private void OnTriggerEnter(FakeCollider other)
        {
            if (other.gameObject.layer == FakeLayersMaskController.PlayerLayer)
            {
                BodyPartCollider? bp = other as object as BodyPartCollider;
                if (bp != null)
                    _ = bp.GetHashCode();
            }
        }
    }

    private sealed class FakeDoorDashMissingPlayerLayer : FakeMonoBehaviour
    {
        private void OnTriggerEnter(FakeCollider other)
        {
            if (other.gameObject.TryGetComponent<FakePlayer>(out FakePlayer? player) && player != null)
                _ = player.IsYourPlayer;
        }
    }

    private sealed class FakeDoorDashAddedOnTriggerStay : FakeMonoBehaviour
    {
        private void OnTriggerEnter(FakeCollider other)
        {
            if (other.gameObject.layer == FakeLayersMaskController.PlayerLayer)
                _ = other.gameObject.layer;
        }

        private void OnTriggerStay(FakeCollider other)
        {
            _ = other.gameObject.layer;
        }
    }

    private sealed class FakeDoorDashHitColliderString : FakeMonoBehaviour
    {
        private void OnTriggerEnter(FakeCollider other)
        {
            if (other.gameObject.layer == FakeLayersMaskController.PlayerLayer
                || other.gameObject.layer == FakeLayerMask.NameToLayer("HitCollider"))
            {
                _ = other.gameObject.layer;
            }
        }
    }

    private class FakeIntermediateBase : FakeMonoBehaviour
    {
        protected void OnTriggerExit(FakeCollider other)
        {
            _ = other.gameObject.layer;
        }
    }

    private sealed class FakeDoorDashHiddenBase : FakeIntermediateBase
    {
        private void OnTriggerEnter(FakeCollider other)
        {
            if (other.gameObject.layer == FakeLayersMaskController.PlayerLayer)
                _ = other.gameObject.layer;
        }
    }

    private sealed class FakeUnknownModTrigger : FakeMonoBehaviour
    {
        private void OnTriggerEnter(FakeCollider other)
        {
            _ = other.gameObject.layer;
        }
    }

    internal static void TestAuditedTriggerAllowlistRules()
    {
        Type mono = typeof(FakeMonoBehaviour);
        Type col = typeof(FakeCollider);

        // Rule 1: VolumetricFogAndMist.FogVolume (exact full name, opt-in allowlisted in any assembly)
        Check(PhysicsTriggerPolicy.IsAuditedOptInTriggerType("VolumetricFogAndMist.FogVolume"),
            "VolumetricFogAndMist.FogVolume must be allowlisted as opt-in audited trigger");
        Check(!PhysicsTriggerPolicy.IsAuditedOptInTriggerType("MyMod.FogVolume"),
            "FogVolume outside VolumetricFogAndMist namespace must be rejected");
        Check(!PhysicsTriggerPolicy.IsAuditedOptInTriggerType("VolumetricFogAndMist.FogVolume+Nested"),
            "nested type under FogVolume must be rejected");
        Check(!PhysicsTriggerPolicy.IsAuditedOptInTriggerType("VolumetricFogAndMist.FogVolumeCustom"),
            "prefix collision on FogVolume must be rejected");
        Check(!PhysicsTriggerPolicy.IsAuditedOptInTriggerType(null), "null type name must be rejected");
        Check(!PhysicsTriggerPolicy.IsAuditedOptInTriggerType(""), "empty type name must be rejected");
        Check(!PhysicsTriggerPolicy.IsKnownSafeLibraryTriggerType("ManimalIcebreakerClient", "VolumetricFogAndMist.FogVolume"),
            "FogVolume must be controlled by AllowAuditedTriggerMods rather than unconditional library bypass");

        // Rule 3: MapVariants TransitPoint.OnTriggerEnter Harmony patch
        Check(PhysicsTriggerPolicy.IsAuditedOptInHarmonyTriggerPatch(
                "EFT.Interactive.TransitPoint",
                "OnTriggerEnter",
                "com.lennoxp90.mapvariants.transitclaim",
                "MapVariants.Client.TransitVariantClaim+ZoneWatch"),
            "MapVariants TransitPoint.OnTriggerEnter patch must be recognized as opt-in audited");
        Check(PhysicsTriggerPolicy.IsKnownSafeHarmonyTriggerPatch(
                "EFT.Interactive.TransitPoint",
                "OnTriggerEnter",
                "com.lennoxp90.mapvariants.transitclaim",
                "MapVariants.Client.TransitVariantClaim+ZoneWatch"),
            "MapVariants TransitPoint.OnTriggerEnter patch must be accepted by IsKnownSafeHarmonyTriggerPatch");
        Check(PhysicsTriggerPolicy.IsKnownSafeHarmonyTriggerPatch(
                "EFT.Interactive.TransitPoint",
                "OnTriggerEnter",
                "COM.LENNOXP90.MAPVARIANTS.TRANSITCLAIM",
                null),
            "MapVariants owner match must be case-insensitive");
        Check(PhysicsTriggerPolicy.IsKnownSafeHarmonyTriggerPatch(
                "EFT.Interactive.TransitPoint",
                "OnTriggerEnter",
                null,
                "MapVariants.Client.TransitVariantClaim"),
            "MapVariants declaring type exact match must be accepted");
        Check(!PhysicsTriggerPolicy.IsKnownSafeHarmonyTriggerPatch(
                "EFT.Interactive.TransitPoint",
                "OnTriggerEnter",
                "com.other.mod",
                "OtherMod.TransitPatch"),
            "unknown mod patching TransitPoint.OnTriggerEnter must be rejected");
        Check(!PhysicsTriggerPolicy.IsKnownSafeHarmonyTriggerPatch(
                "EFT.Interactive.TransitPoint",
                "OnTriggerEnter",
                "com.other.mod",
                "MapVariants.Client.TransitVariantClaimEvil"),
            "prefix collision on TransitVariantClaim without '+' must be rejected");
        Check(!PhysicsTriggerPolicy.IsKnownSafeHarmonyTriggerPatch(
                "EFT.Interactive.TransitPoint",
                "OnTriggerExit",
                "com.lennoxp90.mapvariants.transitclaim",
                "MapVariants.Client.TransitVariantClaim+ZoneWatch"),
            "TransitPoint.OnTriggerExit must not be allowlisted");
        Check(!PhysicsTriggerPolicy.IsKnownSafeHarmonyTriggerPatch(
                "DamageTrigger",
                "OnTriggerEnter",
                "com.lennoxp90.mapvariants.transitclaim",
                "MapVariants.Client.TransitVariantClaim+ZoneWatch"),
            "MapVariants patching unrelated trigger type must not be allowlisted");

        // Unknown mod declaring OnTriggerEnter must be caught and rejected by all allowlists
        Check(PhysicsTriggerPolicy.DeclaresUnityTriggerCallback(typeof(FakeUnknownModTrigger), mono, col),
            "unknown MyMod.OnTriggerEnter must be detected as a Unity trigger callback");
        Check(!PhysicsTriggerPolicy.IsAuditedOptInTriggerType("MyMod.FakeUnknownModTrigger"),
            "unknown mod must not match opt-in audited trigger type");
        Check(!PhysicsTriggerPolicy.IsDoorDashPlayerDamagerType("MyMod", "MyMod.FakeUnknownModTrigger"),
            "unknown mod must not match DoorDash PlayerDamager");

        // Rule 2: tarkin.doordash.PlayerDamager name check + pure symbol evaluator + Reflection IL verifier
        Check(PhysicsTriggerPolicy.IsDoorDashPlayerDamagerType("tarkin.doordash", "tarkin.doordash.PlayerDamager"),
            "exact tarkin.doordash.PlayerDamager must match");
        Check(PhysicsTriggerPolicy.IsDoorDashPlayerDamagerType("TARKIN.DOORDASH", "tarkin.doordash.PlayerDamager"),
            "tarkin.doordash assembly name match must be case-insensitive");
        Check(!PhysicsTriggerPolicy.IsDoorDashPlayerDamagerType("OtherMod", "tarkin.doordash.PlayerDamager"),
            "spoofed PlayerDamager in another assembly must be rejected");
        Check(!PhysicsTriggerPolicy.IsDoorDashPlayerDamagerType("tarkin.doordash", "tarkin.doordash.OtherBehaviour"),
            "other type in tarkin.doordash must be rejected");

        Check(PhysicsTriggerPolicy.EvaluateDoorDashPlayerDamagerSymbols(
                new[] { "LayersMaskController", "PlayerLayer", "LayersMaskController::PlayerLayer", "EFT.Player" }),
            "clean DoorDash symbol stream must pass");
        Check(!PhysicsTriggerPolicy.EvaluateDoorDashPlayerDamagerSymbols(
                new[] { "LayersMaskController", "EFT.Player" }),
            "symbol stream missing PlayerLayer must fail");
        Check(!PhysicsTriggerPolicy.EvaluateDoorDashPlayerDamagerSymbols(
                new[] { "LayersMaskController::PlayerLayer", "LayersMaskController::HitColliderLayer" }),
            "symbol stream referencing HitColliderLayer must fail");
        Check(!PhysicsTriggerPolicy.EvaluateDoorDashPlayerDamagerSymbols(
                new[] { "LayersMaskController::PlayerLayer", "BodyPartCollider" }),
            "symbol stream referencing BodyPartCollider must fail");
        Check(!PhysicsTriggerPolicy.EvaluateDoorDashPlayerDamagerSymbols(
                new[] { "LayersMaskController::PlayerLayer" },
                new[] { "HitCollider" }),
            "string literal referencing HitCollider must fail");

        Check(PhysicsTriggerPolicy.VerifyDoorDashPlayerDamagerByReflection(typeof(FakeDoorDashClean), mono, col),
            "clean DoorDash-shaped PlayerDamager.OnTriggerEnter must pass Reflection IL audit (even when Hit() uses BodyPartCollider)");
        Check(!PhysicsTriggerPolicy.VerifyDoorDashPlayerDamagerByReflection(typeof(FakeDoorDashTamperedHitColliderLayer), mono, col),
            "tampered OnTriggerEnter referencing HitColliderLayer must fail Reflection IL audit");
        Check(!PhysicsTriggerPolicy.VerifyDoorDashPlayerDamagerByReflection(typeof(FakeDoorDashTamperedBodyPartGeneric), mono, col),
            "tampered OnTriggerEnter referencing BodyPartCollider via generic TryGetComponent<BodyPartCollider> must fail Reflection IL audit");
        Check(!PhysicsTriggerPolicy.VerifyDoorDashPlayerDamagerByReflection(typeof(FakeDoorDashTamperedBodyPartLocal), mono, col),
            "tampered OnTriggerEnter with BodyPartCollider local/isinst must fail Reflection IL audit");
        Check(!PhysicsTriggerPolicy.VerifyDoorDashPlayerDamagerByReflection(typeof(FakeDoorDashMissingPlayerLayer), mono, col),
            "tampered OnTriggerEnter missing PlayerLayer check must fail Reflection IL audit");
        Check(!PhysicsTriggerPolicy.VerifyDoorDashPlayerDamagerByReflection(typeof(FakeDoorDashAddedOnTriggerStay), mono, col),
            "tampered PlayerDamager adding OnTriggerStay must fail Reflection IL audit");
        Check(!PhysicsTriggerPolicy.VerifyDoorDashPlayerDamagerByReflection(typeof(FakeDoorDashHitColliderString), mono, col),
            "tampered OnTriggerEnter referencing \"HitCollider\" string literal must fail Reflection IL audit");
        Check(!PhysicsTriggerPolicy.VerifyDoorDashPlayerDamagerByReflection(typeof(FakeDoorDashHiddenBase), mono, col),
            "tampered PlayerDamager inheriting extra trigger from non-MonoBehaviour base must fail Reflection IL audit");
    }

    internal static void TestLiveAssemblyCSharpTargets()
    {
        string sptPath = ResolveSptPath();
        string asmPath = Path.Combine(sptPath, "EscapeFromTarkov_Data", "Managed", "Assembly-CSharp.dll");
        if (!File.Exists(asmPath))
            return;

        using var pe = new PeMetaHelper(asmPath);

        // Wave 1A: Indoor triggers & EnvironmentManager
        pe.RequireMethod("EnvironmentManagerBase", "TryFindTriggerByPos", 1);
        pe.RequireMethod("EnvironmentManagerBase", "TryFindEnvironmentIdByPos", 1);
        pe.RequireMethod("EnvironmentManagerBase", "Stop", 0);
        pe.RequireField("EnvironmentManagerBase", "_rootTriggerGroup");
        pe.RequireField("EnvironmentManagerBase", "_haveRoot");
        pe.RequireField("EnvironmentManagerBase", "_instance");
        pe.RequireField("EnvironmentManagerBase", "_checkTriggersCancelationToken");
        pe.RequireMethod("EFT.EnvironmentEffect.EnvironmentManager", "Init", 0);
        pe.RequireMethod("EFT.EnvironmentEffect.EnvironmentManager", "TryFindTriggerByPos", 1);
        pe.RequireField("EFT.EnvironmentEffect.EnvironmentManager", "_onPlayerEnvironmentChanged");
        pe.RequireMethod("EFT.EnvironmentEffect.IndoorTrigger", "Check", 1);
        pe.RequireMethod("EFT.EnvironmentEffect.TriggerGroup", "Check", 1);
        pe.RequireField("EFT.EnvironmentEffect.TriggerGroup", "_childrenGroups");
        pe.RequireField("EFT.EnvironmentEffect.TriggerGroup", "_childrenTriggers");
        pe.RequireMethod("EFT.Airdrop.ClientAirDrop", "ReturnToPool", 0);
        pe.RequireField("EFT.Airdrop.ClientAirDrop", "_syncObject");
        pe.RequireField("EFT.Airdrop.ClientAirDrop", "_airdropDust");
        pe.RequireField("EFT.Airdrop.ClientAirDrop", "_airdropFlare");
        pe.RequireField("EFT.Airdrop.ClientAirDrop", "_parachute");
        pe.RequireField("EFT.Airdrop.ClientAirDrop", "_airdropMeshRenderers");
        pe.RequireField("EFT.Airdrop.ClientAirDrop", "_airdropSkinnedMeshRenderers");

        // Wave 1B: Grenade explosion cleanup finalizer
        pe.RequireMethod("EFT.Grenade", "InvokeBlowUpEvent", 0);
        pe.RequireMethod("EFT.Grenade", "OnExplosion", 0);
        pe.RequireField("EFT.Grenade", "_needExplodeByContact");
        pe.RequireField("Throwable", "Rigidbody");
        pe.RequireMethod("SmokeGrenade", "OnExplosion", 0);

        // Wave 1C-1: ServerAirDrop physics release
        pe.RequireMethod("EFT.Airdrop.ServerAirDrop", "Init", 3);
        pe.RequireMethod("EFT.Airdrop.ServerAirDrop", "CollisionEnter", 1);
        pe.RequireMethod("EFT.Airdrop.ServerAirDrop", "ManualUpdate", 1);
        pe.RequireMethod("EFT.Airdrop.ServerAirDrop", "ReturnToPool", 0);
        pe.RequireMethod("EFT.Airdrop.ServerAirDrop", "get_SyncObjectTransform", 0);
        pe.RequireMethod("EFT.Airdrop.ServerAirDrop", "get_SyncObjectRigidbody", 0);
        pe.RequireField("EFT.Airdrop.ServerAirDrop", "_descending");
        pe.RequireField("EFT.Airdrop.ServerAirDrop", "_fallingStage");
        pe.RequireField("EFT.Airdrop.ServerAirDrop", "_syncObject");
        pe.RequireField("EFT.Airdrop.ServerAirDrop", "_offlineSyncPacket");
        pe.RequireField("EFT.Airdrop.ClientAirDrop", "OfflineServerLogic");

        // Wave 1C-2: SmallPhysicsObject sleeping rigidbody release
        pe.RequireMethod("SmallPhysicsObject", "PlayCollision", 3);
        pe.RequireField("SmallPhysicsObject", "TimeOfLife");
        pe.RequireField("SmallPhysicsObject", "Rigidbodies");

        // Wave 1C-3: BeltDetachablePart void-fall timeout
        pe.RequireMethod("EFT.BeltDetachablePart", "Spawn", 0);
        pe.RequireField("EFT.BeltDetachablePart", "_rigidbody");

        // Wave 1C-4: CorpseRagdoll interpolation clear
        pe.RequireMethod("EFT.Interactive.CorpseRagdoll", "StopRigidbody", 1);

        // PhysicsExtensions helpers & Wave 1D TransitPoint target
        pe.RequireMethod("PhysicsExtensions+Simulation", "Update", 0);
        pe.RequireMethod("PhysicsExtensions+Simulation", "SyncTransforms", 0);
        pe.RequireMethod("PhysicsExtensions+Simulation", "get_CanRunSimulate", 0);
        pe.RequireMethod("PhysicsExtensions+UpdateController", "UnsupportRigidbody", 1);
        pe.RequireMethod("PhysicsExtensions+UpdateController", "CheckRigidbodiesDone", 0);
        pe.RequireField("PhysicsExtensions+UpdateController", "_enabled");
        pe.RequireField("PhysicsExtensions+UpdateController", "_rigidbodies");
        pe.RequireMethod("EFT.Interactive.TransitPoint", "OnTriggerEnter", 1);
    }

    internal static void TestLiveAuditedPluginTargetsIfPresent()
    {
        string sptPath = ResolveSptPath();
        string pluginsDir = Path.Combine(sptPath, "BepInEx", "plugins");
        if (!Directory.Exists(pluginsDir))
            return;

        string doorDashDll = Path.Combine(pluginsDir, "tarkin.doordash.dll");
        if (File.Exists(doorDashDll))
        {
            using var pe = new PeMetaHelper(doorDashDll);
            pe.RequireMethod("tarkin.doordash.PlayerDamager", "OnTriggerEnter", 1);
            pe.RequireMethod("tarkin.doordash.PhysicalDoor", "Start", 0);
            pe.RequireField("tarkin.doordash.PhysicalDoor", "rb");

#if HAS_MONOMOD
            using Cecil.ModuleDefinition module = Cecil.ModuleDefinition.ReadModule(
                doorDashDll,
                new Cecil.ReaderParameters { ReadSymbols = false, ReadingMode = Cecil.ReadingMode.Deferred });
            Cecil.TypeDefinition? td = module.GetType("tarkin.doordash.PlayerDamager");
            Check(td != null, "tarkin.doordash.PlayerDamager not found via Cecil");
            Check(td!.BaseType != null && td.BaseType.FullName == "UnityEngine.MonoBehaviour",
                "tarkin.doordash.PlayerDamager must inherit directly from UnityEngine.MonoBehaviour");

            Cecil.MethodDefinition? onTriggerEnter = null;
            foreach (Cecil.MethodDefinition md in td.Methods)
            {
                if (md.IsStatic || md.IsAbstract || md.HasGenericParameters)
                    continue;
                if (md.Name == "OnTriggerStay" || md.Name == "OnTriggerExit")
                    throw new InvalidOperationException($"Unexpected {md.Name} in live tarkin.doordash.PlayerDamager");
                if (md.Name == "OnTriggerEnter")
                {
                    Check(onTriggerEnter == null, "Multiple OnTriggerEnter overloads in live tarkin.doordash.PlayerDamager");
                    onTriggerEnter = md;
                }
            }

            Check(onTriggerEnter != null && onTriggerEnter.HasBody && onTriggerEnter.Body.Instructions.Count > 0,
                "live tarkin.doordash.PlayerDamager.OnTriggerEnter has no IL body");

            var symbols = new List<string>(32);
            var literals = new List<string>(4);
            foreach (VariableDefinition v in onTriggerEnter!.Body.Variables)
                CollectCecilTypeSymbols(v.VariableType, symbols, 0);

            foreach (Instruction ins in onTriggerEnter.Body.Instructions)
            {
                Check(ins.OpCode.Code != Code.Calli, "live DoorDash OnTriggerEnter uses calli");
                if (ins.Operand is string s)
                    literals.Add(s);
                else if (ins.Operand is Cecil.TypeReference tr)
                    CollectCecilTypeSymbols(tr, symbols, 0);
                else if (ins.Operand is Cecil.MemberReference mr)
                    CollectCecilMemberSymbols(mr, symbols);
            }

            Check(PhysicsTriggerPolicy.EvaluateDoorDashPlayerDamagerSymbols(symbols, literals),
                "live tarkin.doordash.dll PlayerDamager.OnTriggerEnter must pass IL audit");
#endif
        }

        string mapVariantsDll = Path.Combine(pluginsDir, "LennoxP90-MapVariants", "MapVariants.Client.dll");
        if (File.Exists(mapVariantsDll))
        {
            using var pe = new PeMetaHelper(mapVariantsDll);
            pe.RequireMethod("MapVariants.Client.TransitVariantClaim+ZoneWatch", "Entered", 2);
        }

        string icebreakerDll = Path.Combine(pluginsDir, "ManimalIcebreaker", "ManimalIcebreakerClient.dll");
        if (File.Exists(icebreakerDll))
        {
            using var pe = new PeMetaHelper(icebreakerDll);
            pe.RequireMethod("VolumetricFogAndMist.FogVolume", "OnTriggerEnter", 1);
            pe.RequireMethod("VolumetricFogAndMist.FogVolume", "OnTriggerExit", 1);
        }
    }

#if HAS_MONOMOD
    private static void CollectCecilMemberSymbols(Cecil.MemberReference mr, List<string> symbols)
    {
        if (!string.IsNullOrEmpty(mr.Name))
            symbols.Add(mr.Name);
        if (mr.DeclaringType != null)
        {
            symbols.Add($"{mr.DeclaringType.Name}.{mr.Name}");
            symbols.Add($"{mr.DeclaringType.FullName}::{mr.Name}");
            CollectCecilTypeSymbols(mr.DeclaringType, symbols, 0);
        }

        if (mr is Cecil.FieldReference fr)
        {
            CollectCecilTypeSymbols(fr.FieldType, symbols, 0);
        }
        else if (mr is Cecil.MethodReference methRef)
        {
            CollectCecilTypeSymbols(methRef.ReturnType, symbols, 0);
            for (int i = 0; i < methRef.Parameters.Count; i++)
                CollectCecilTypeSymbols(methRef.Parameters[i].ParameterType, symbols, 0);
            if (methRef is Cecil.GenericInstanceMethod gim)
            {
                for (int i = 0; i < gim.GenericArguments.Count; i++)
                    CollectCecilTypeSymbols(gim.GenericArguments[i], symbols, 0);
            }
        }
    }

    private static void CollectCecilTypeSymbols(Cecil.TypeReference? tr, List<string> symbols, int depth)
    {
        if (tr == null || depth > 8)
            return;
        if (!string.IsNullOrEmpty(tr.Name))
            symbols.Add(tr.Name);
        if (!string.IsNullOrEmpty(tr.FullName))
            symbols.Add(tr.FullName);
        if (tr is Cecil.TypeSpecification ts)
            CollectCecilTypeSymbols(ts.ElementType, symbols, depth + 1);
        if (tr is Cecil.GenericInstanceType git)
        {
            for (int i = 0; i < git.GenericArguments.Count; i++)
                CollectCecilTypeSymbols(git.GenericArguments[i], symbols, depth + 1);
        }
    }
#endif

    private static string ResolveSptPath()
    {
        string? envPath = Environment.GetEnvironmentVariable("SPT_PATH");
        if (!string.IsNullOrWhiteSpace(envPath))
            return envPath;

        foreach (AssemblyMetadataAttribute attr in typeof(BotPhysicsLeakTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
        {
            if (attr.Key == "SptRoot" && !string.IsNullOrWhiteSpace(attr.Value))
                return attr.Value;
        }

        return @"C:\Games\SPT";
    }

    private sealed class PeMetaHelper : IDisposable
    {
        private readonly FileStream _fs;
        private readonly PEReader _pe;
        private readonly MetadataReader _mr;
        private readonly Dictionary<string, TypeDefinitionHandle> _types = new(StringComparer.Ordinal);
        private readonly string _name;

        public PeMetaHelper(string dllPath)
        {
            _name = Path.GetFileName(dllPath);
            _fs = File.OpenRead(dllPath);
            _pe = new PEReader(_fs);
            _mr = _pe.GetMetadataReader();

            foreach (TypeDefinitionHandle h in _mr.TypeDefinitions)
                _types[BuildFullName(h)] = h;
        }

        private string BuildFullName(TypeDefinitionHandle h)
        {
            TypeDefinition td = _mr.GetTypeDefinition(h);
            string name = _mr.GetString(td.Name);
            TypeDefinitionHandle decl = td.GetDeclaringType();
            if (!decl.IsNil)
                return BuildFullName(decl) + "+" + name;
            string ns = _mr.GetString(td.Namespace);
            return string.IsNullOrEmpty(ns) ? name : ns + "." + name;
        }

        public void RequireMethod(string typeName, string methodName, int? paramCount = null)
        {
            Check(_types.TryGetValue(typeName, out TypeDefinitionHandle h), $"Missing type {typeName} in {_name}");
            TypeDefinition td = _mr.GetTypeDefinition(h);
            foreach (MethodDefinitionHandle mh in td.GetMethods())
            {
                MethodDefinition md = _mr.GetMethodDefinition(mh);
                if (_mr.GetString(md.Name) != methodName)
                    continue;
                if (paramCount.HasValue)
                {
                    BlobReader sig = _mr.GetBlobReader(md.Signature);
                    SignatureHeader header = sig.ReadSignatureHeader();
                    if (header.IsGeneric)
                        sig.ReadCompressedInteger();
                    int pCount = sig.ReadCompressedInteger();
                    if (pCount != paramCount.Value)
                        continue;
                }
                return;
            }
            Check(false, $"Missing method {typeName}.{methodName}" + (paramCount.HasValue ? $"({paramCount} params)" : "") + $" in {_name}");
        }

        public void RequireField(string typeName, string fieldName)
        {
            Check(_types.TryGetValue(typeName, out TypeDefinitionHandle h), $"Missing type {typeName} in {_name}");
            TypeDefinition td = _mr.GetTypeDefinition(h);
            foreach (FieldDefinitionHandle fh in td.GetFields())
            {
                FieldDefinition fd = _mr.GetFieldDefinition(fh);
                if (_mr.GetString(fd.Name) == fieldName)
                    return;
            }
            Check(false, $"Missing field {typeName}.{fieldName} in {_name}");
        }

        public void Dispose()
        {
            _pe.Dispose();
            _fs.Dispose();
        }
    }
}
