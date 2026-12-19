using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using EngineFixes.Systems;
#if HAS_MONOMOD
using Mono.Cecil;
using Mono.Cecil.Cil;
#endif

namespace EngineFixes.Tests;

/// <summary>Offline tests for the item database reuse decisions and the game code they rely on.</summary>
internal static class ItemDatabaseTests
{
    private static void Check(bool cond, string message)
    {
        if (!cond)
            throw new Exception("ASSERT FAILED: " + message);
    }

    internal static void TestFingerprint()
    {
        byte[] list = Body(4096, seed: 1);
        string? fingerprint = ItemDatabasePolicy.Fingerprint(list);
        Check(fingerprint == "4096:" + Convert.ToBase64String(SHA1.HashData(list)), "a fingerprint is the body length and its SHA-1");
        Check(fingerprint == ItemDatabasePolicy.Fingerprint((byte[])list.Clone()), "identical bodies share a fingerprint");

        byte[] flipped = (byte[])list.Clone();
        flipped[^1] ^= 1;
        Check(fingerprint != ItemDatabasePolicy.Fingerprint(flipped), "one changed byte changes the fingerprint");

        byte[] longer = new byte[list.Length + 1];
        Array.Copy(list, longer, list.Length);
        Check(fingerprint != ItemDatabasePolicy.Fingerprint(longer), "one more byte changes the fingerprint");

        // An error reply is short; it must never stand in for an item list.
        Check(ItemDatabasePolicy.Fingerprint(null) == null, "no body has no fingerprint");
        Check(ItemDatabasePolicy.Fingerprint(Array.Empty<byte>()) == null, "an empty body has no fingerprint");
        Check(ItemDatabasePolicy.Fingerprint(new byte[ItemDatabasePolicy.MinItemListBytes - 1]) == null, "a body below the minimum has no fingerprint");
        Check(ItemDatabasePolicy.Fingerprint(new byte[ItemDatabasePolicy.MinItemListBytes]) != null, "the smallest accepted body has a fingerprint");
    }

    internal static void TestReuseDecision()
    {
        string loaded = ItemDatabasePolicy.Fingerprint(Body(4096, seed: 1))!;
        string same = ItemDatabasePolicy.Fingerprint(Body(4096, seed: 1))!;
        string other = ItemDatabasePolicy.Fingerprint(Body(4096, seed: 2))!;

        Check(ItemDatabasePolicy.Decide(loaded, same) == ItemDatabaseDecision.Reuse, "equal fingerprints keep the loaded database");
        Check(ItemDatabasePolicy.Decide(loaded, other) == ItemDatabaseDecision.Reload, "different fingerprints load the list again");
        Check(ItemDatabasePolicy.Decide(loaded, loaded.ToLowerInvariant()) == ItemDatabaseDecision.Reload, "fingerprints compare case-sensitively");

        // A missing fingerprint is never a match, not even against another missing one.
        Check(ItemDatabasePolicy.Decide(null, loaded) == ItemDatabaseDecision.GiveUp, "no loaded fingerprint gives up");
        Check(ItemDatabasePolicy.Decide(loaded, null) == ItemDatabaseDecision.GiveUp, "no server fingerprint gives up");
        Check(ItemDatabasePolicy.Decide(null, null) == ItemDatabaseDecision.GiveUp, "two missing fingerprints give up");
        Check(ItemDatabasePolicy.Decide(string.Empty, string.Empty) == ItemDatabaseDecision.GiveUp, "two empty fingerprints give up");

        Check(ItemDatabasePolicy.FingerprintTimeoutMs > 0, "the check must be bounded");
    }

    private static byte[] Body(int length, int seed)
    {
        byte[] body = new byte[length];
        new Random(seed).NextBytes(body);
        return body;
    }

#if HAS_MONOMOD
    /// <summary>
    /// ItemDatabaseOpt replaces <c>PrepareItemTemplatesForItemFactory</c> with "store a task that ends in the loaded factory
    /// or in <c>CreateItemFactory</c>". That is only equivalent while the vanilla method does nothing but store
    /// <c>CreateItemFactory(backendSession, itemFactory)</c> in <c>_itemFactoryCreationTask</c>.
    /// </summary>
    internal static void TestItemFactoryCreationShapeLiveGame()
    {
        string managed = Path.Combine(ResolveSptPath(), "EscapeFromTarkov_Data", "Managed", "Assembly-CSharp.dll");
        if (!File.Exists(managed))
        {
            Console.WriteLine("       [SKIP] Live Assembly-CSharp.dll item factory creation check (SPT Managed dir not found)");
            return;
        }

        using AssemblyDefinition game = AssemblyDefinition.ReadAssembly(managed);
        TypeDefinition operation = One(game.MainModule.GetTypes().Where(t => t.FullName == "EFT.ItemFactoryCreateOperation"), "ItemFactoryCreateOperation");

        MethodDefinition prepare = One(operation.Methods.Where(m => m.Name == "PrepareItemTemplatesForItemFactory"), "PrepareItemTemplatesForItemFactory");
        Check(prepare.IsStatic && prepare.ReturnType.FullName == "System.Threading.Tasks.Task", "PrepareItemTemplatesForItemFactory must be a static Task method");
        Check(prepare.Parameters.Count == 2
                && prepare.Parameters[0].Name == "backendSession" && prepare.Parameters[0].ParameterType.FullName == "IClientBackEnd`1<EFT.IEftSession>"
                && prepare.Parameters[1].Name == "itemFactory" && prepare.Parameters[1].ParameterType.FullName == "EFT.ItemFactory",
            "PrepareItemTemplatesForItemFactory must take (IClientBackEnd<IEftSession> backendSession, ItemFactory itemFactory)");

        MethodDefinition moveNext = One(
            One(operation.NestedTypes.Where(t => t.Name == "CG_PrepareItemTemplatesForItemFactory"), "PrepareItemTemplatesForItemFactory state machine")
                .Methods.Where(m => m.Name == "MoveNext"),
            "PrepareItemTemplatesForItemFactory MoveNext");
        List<Instruction> body = moveNext.Body.Instructions.ToList();

        MethodReference create = One(
            body.Where(i => i.OpCode == OpCodes.Call && i.Operand is MethodReference mr && mr.DeclaringType.FullName == operation.FullName)
                .Select(i => (MethodReference)i.Operand),
            "ItemFactoryCreateOperation call in PrepareItemTemplatesForItemFactory");
        Check(create.Name == "CreateItemFactory"
                && create.Parameters.Count == 2
                && create.Parameters[0].ParameterType.FullName == "IClientBackEnd`1<EFT.IEftSession>"
                && create.ReturnType.FullName == "System.Threading.Tasks.Task`1<EFT.ItemFactory>",
            "PrepareItemTemplatesForItemFactory must call CreateItemFactory(IClientBackEnd<IEftSession>, ItemFactory)");

        List<Instruction> stores = body
            .Where(i => i.OpCode == OpCodes.Stsfld && i.Operand is FieldReference fr && fr.DeclaringType.FullName == operation.FullName)
            .ToList();
        Check(stores.Count == 2 && stores.All(i => ((FieldReference)i.Operand).Name == "_itemFactoryCreationTask"),
            "PrepareItemTemplatesForItemFactory must only clear and set _itemFactoryCreationTask");
        Check(body[body.IndexOf(stores[1]) - 1].Operand == create, "the CreateItemFactory task must be what is stored");

        // No await: the method has finished by the time it returns, so a prefix that skips it can hand back a completed task.
        Check(!body.Any(i => i.Operand is MethodReference mr && mr.Name.StartsWith("Await", StringComparison.Ordinal)),
            "PrepareItemTemplatesForItemFactory must not await anything");

        MethodDefinition getTask = One(operation.Methods.Where(m => m.Name == "GetItemFactoryCreationTask"), "GetItemFactoryCreationTask");
        Check(getTask.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == prepare.Name)
                && getTask.Body.Instructions.Count(i => i.OpCode == OpCodes.Ldsfld && i.Operand is FieldReference fr && fr.Name == "_itemFactoryCreationTask") == 2,
            "GetItemFactoryCreationTask must go through PrepareItemTemplatesForItemFactory and return _itemFactoryCreationTask");

        Console.WriteLine("       Verified the item factory creation task flow against live Assembly-CSharp.dll");
    }

    private static T One<T>(IEnumerable<T> items, string what)
    {
        List<T> list = items.ToList();
        Check(list.Count == 1, $"expected exactly one {what}, found {list.Count}");
        return list[0];
    }

    private static string ResolveSptPath()
    {
        string? envPath = Environment.GetEnvironmentVariable("SPT_PATH");
        if (!string.IsNullOrWhiteSpace(envPath))
            return envPath;

        foreach (AssemblyMetadataAttribute attr in typeof(ItemDatabaseTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
        {
            if (attr.Key == "SptRoot" && !string.IsNullOrWhiteSpace(attr.Value))
                return attr.Value;
        }

        return @"C:\Games\SPT";
    }
#endif
}
