using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using EngineFixes.Systems;
#if HAS_MONOMOD
using Cecil = Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
#endif

namespace EngineFixes.Tests;

internal static class TokenLeakAndHandbookTests
{
    public static void Run(string repoRoot, string sptPath)
    {
        TestOwnedTokenSlotLifecycle();
        TestTokenContainerChildPolicy();
        TestHandbookTreeHelperDifferentialParity();
        TestHandbookTreeHelperEdgeCasesAndScale();
        TestSourceInvariants(repoRoot);
#if HAS_MONOMOD
        TestLivePeAndIlManipulators(sptPath);
#endif
    }

    private static void Assert(bool cond, string msg)
    {
        if (!cond)
            throw new Exception(msg);
    }

    // -------------------------------------------------------------------------
    // 1. OwnedTokenSlot lifecycle & overlap-swap invariants
    // -------------------------------------------------------------------------

    private sealed class FakeToken
    {
        public readonly string Name;
        public int ReleaseCount;
        public FakeToken(string name) => Name = name;
        public void Release() => ReleaseCount++;
    }

    private static void TestOwnedTokenSlotLifecycle()
    {
        var slot = new OwnedTokenSlot<FakeToken>();
        Assert(!slot.HasActive, "fresh slot starts empty");
        Assert(slot.BeginSwapDetach() == null, "BeginSwapDetach on empty slot returns null");
        Assert(slot.DetachActive() == null, "DetachActive on empty slot returns null");

        // Initial load
        var t1 = new FakeToken("t1");
        Assert(slot.CommitActive(t1) == null, "first commit displaces nothing");
        Assert(slot.HasActive, "slot holds active token");

        // Re-committing same reference is a no-op
        Assert(slot.CommitActive(t1) == null, "idempotent commit returns null");
        Assert(slot.HasActive, "slot still holds active token");

        // ChildrenChanged overlap swap:
        //   1. BeginSwapDetach() detaches t1 so DestroyCurrentModel postfix does not release t1 early.
        //   2. DestroyCurrentModel postfix calls DetachActive() -> null.
        //   3. CreateAndParent finishes, CommitActive(t2) binds t2.
        //   4. Caller releases t1 in finally.
        var t2 = new FakeToken("t2");
        FakeToken? prev = slot.BeginSwapDetach();
        Assert(ReferenceEquals(prev, t1), "BeginSwapDetach returns previous active token");
        Assert(!slot.HasActive, "slot empty during DestroyCurrentModel window");
        Assert(slot.DetachActive() == null, "DestroyCurrentModel postfix sees empty slot during swap");
        Assert(slot.CommitActive(t2) == null, "CommitActive installs t2");
        prev!.Release();
        Assert(t1.ReleaseCount == 1 && t2.ReleaseCount == 0, "t1 released once after swap, t2 still live");

        // Unexpected re-entrant overwrite returns displaced token so nothing leaks
        var t3 = new FakeToken("t3");
        FakeToken? displaced = slot.CommitActive(t3);
        Assert(ReferenceEquals(displaced, t2), "CommitActive returns displaced live token");
        displaced!.Release();
        Assert(t2.ReleaseCount == 1, "displaced token released once");

        // Teardown (DestroyCurrentModel / Dispose / OnDestroy / A/B toggle-off)
        FakeToken? finalTok = slot.DetachActive();
        Assert(ReferenceEquals(finalTok, t3), "DetachActive returns t3");
        finalTok!.Release();
        Assert(t3.ReleaseCount == 1, "t3 released once");
        Assert(!slot.HasActive && slot.DetachActive() == null, "slot cleanly empty after detach");

        // TryDetachIfSame (re-entrant CreateAndParent rollback safety)
        var t4 = new FakeToken("t4");
        var t5 = new FakeToken("t5");
        Assert(!slot.TryDetachIfSame(null), "TryDetachIfSame(null) returns false");
        Assert(!slot.TryDetachIfSame(t4), "TryDetachIfSame on empty slot returns false");
        slot.CommitActive(t4);
        Assert(!slot.TryDetachIfSame(t5), "TryDetachIfSame with different token preserves active t4");
        Assert(slot.HasActive, "t4 remains active after mismatched TryDetachIfSame");
        Assert(slot.TryDetachIfSame(t4), "TryDetachIfSame with matching token detaches t4");
        Assert(!slot.HasActive, "slot empty after matching TryDetachIfSame");
        // Simulated re-entrant reload during CreateAndParent: t4 committed, callback commits t5, outer throws ->
        // TryDetachIfSame(t4) returns false so newer t5 is NOT detached!
        slot.CommitActive(t4);
        FakeToken? displacedByReentrant = slot.CommitActive(t5);
        Assert(ReferenceEquals(displacedByReentrant, t4), "re-entrant commit displaces t4");
        Assert(!slot.TryDetachIfSame(t4), "stale TryDetachIfSame(t4) leaves newer t5 intact");
        Assert(ReferenceEquals(slot.DetachActive(), t5), "t5 stayed active after stale rollback attempt");
    }

    // -------------------------------------------------------------------------
    // 2. TokenContainer.ReleaseInternal policy
    // -------------------------------------------------------------------------

    private static void TestTokenContainerChildPolicy()
    {
        Assert(!AssetPoolPolicy.ShouldReleaseTokenContainerChild(childPresent: false, childReleased: false),
            "null child never released");
        Assert(!AssetPoolPolicy.ShouldReleaseTokenContainerChild(childPresent: true, childReleased: true),
            "already-released child never double-released");
        Assert(AssetPoolPolicy.ShouldReleaseTokenContainerChild(childPresent: true, childReleased: false),
            "unreleased child released regardless of Finished state");
    }

    // -------------------------------------------------------------------------
    // 3. HandbookTreeHelper differential parity vs vanilla oracle
    // -------------------------------------------------------------------------

    private sealed class SimNode
    {
        public string Id = "";
        public string ParentId = "";
        public string Name = "";
        public bool IsItem;
        public bool New;
        public int Count;
        public int Depth;
        public string[] Category = Array.Empty<string>();
        public SimNode? Parent;
        public readonly Dictionary<string, SimNode> ChildrenDict = new();

        public void AddNodeInitial(SimNode child) => ChildrenDict.Add(child.Id, child);

        public void CacheParentsAndDepthVanilla()
        {
            foreach (SimNode child in ChildrenDict.Values)
            {
                child.Parent = this;
                child.CacheParentsAndDepthVanilla();
            }
            Category = GetCategoryVanilla("");
            Depth = Category.Length;
        }

        private string[] GetCategoryVanilla(string str)
        {
            var list = new List<string>();
            if (!string.IsNullOrEmpty(str))
                list.Add(str);
            if (Parent != null)
                list.InsertRange(0, Parent.GetCategoryVanilla(Parent.Name));
            return list.ToArray();
        }
    }

    private sealed record SimInput(string Id, string ParentId, string Name, bool IsItem, bool IsNew);

    private static (Dictionary<string, SimNode> Dict, List<string> MissingLogs) RunVanillaOracle(SimInput[] inputs)
    {
        var dict = inputs.ToDictionary(
            x => x.Id,
            x => new SimNode { Id = x.Id, ParentId = x.ParentId, Name = x.Name, IsItem = x.IsItem, New = x.IsNew });

        var missing = new List<string>();
        for (int num = dict.Count - 1; num >= 0; num--)
        {
            var kvp = dict.ElementAt(num);
            if (!string.IsNullOrEmpty(kvp.Value.ParentId))
            {
                if (dict.ContainsKey(kvp.Value.ParentId))
                {
                    dict[kvp.Value.ParentId].AddNodeInitial(kvp.Value);
                }
                else
                {
                    missing.Add(kvp.Key);
                    dict.Remove(kvp.Key);
                }
            }
        }

        static int VanillaGetChildCount(Dictionary<string, SimNode> childrenDict)
        {
            int num = 0;
            if (childrenDict.Any())
            {
                num += childrenDict.Sum(kvp =>
                    kvp.Value.ChildrenDict.Count <= 0
                        ? (kvp.Value.IsItem ? 1 : 0)
                        : VanillaGetChildCount(kvp.Value.ChildrenDict));
            }
            return num;
        }

        static IEnumerable<SimNode> Flatten(IEnumerable<SimNode> src)
        {
            foreach (SimNode n in src)
            {
                yield return n;
                foreach (SimNode d in Flatten(n.ChildrenDict.Values))
                    yield return d;
            }
        }

        foreach (SimNode v in dict.Values)
            v.Count = VanillaGetChildCount(v.ChildrenDict);

        foreach (SimNode v2 in dict.Values)
        {
            if (!v2.IsItem)
                v2.New = Flatten(v2.ChildrenDict.Values).Any(y => y.New);
            v2.CacheParentsAndDepthVanilla();
        }

        return (dict, missing);
    }

    private static (Dictionary<string, SimNode> Dict, List<string> MissingLogs) RunFastAlgorithm(SimInput[] inputs)
    {
        var dict = new Dictionary<string, SimNode>(inputs.Length);
        var keys = new string[inputs.Length];
        var nodes = new SimNode[inputs.Length];
        int count = 0;

        for (int i = 0; i < inputs.Length; i++)
        {
            SimInput x = inputs[i];
            var node = new SimNode { Id = x.Id, ParentId = x.ParentId, Name = x.Name, IsItem = x.IsItem, New = x.IsNew };
            dict.Add(x.Id, node);
            keys[count] = x.Id;
            nodes[count] = node;
            count++;
        }

        var missing = new List<string>();
        HandbookTreeHelper.WireParentsReverse(
            dict,
            keys,
            nodes,
            count,
            static n => n.ParentId,
            static (p, c) => p.AddNodeInitial(c),
            id => missing.Add(id));

        var countMemo = new Dictionary<SimNode, int>(dict.Count);
        static int FastChildCount(SimNode node, Dictionary<SimNode, int> memo)
        {
            if (node.ChildrenDict.Count == 0)
                return 0;
            if (memo.TryGetValue(node, out int cached))
                return cached >= 0 ? cached : 0;
            memo[node] = -1;
            int total = 0;
            foreach (SimNode child in node.ChildrenDict.Values)
            {
                if (child.ChildrenDict.Count > 0)
                    total += FastChildCount(child, memo);
                else if (child.IsItem)
                    total++;
            }
            memo[node] = total;
            return total;
        }

        bool anyNew = false;
        foreach (SimNode v in dict.Values)
        {
            if (v.IsItem && v.New)
                anyNew = true;
            v.Count = FastChildCount(v, countMemo);
        }

        foreach (SimNode n in dict.Values)
        {
            foreach (SimNode child in n.ChildrenDict.Values)
                child.Parent = n;
        }

        var newMemo = anyNew ? new Dictionary<SimNode, byte>(dict.Count) : null;
        static bool FastHasNew(SimNode node, Dictionary<SimNode, byte> memo)
        {
            if (node.ChildrenDict.Count == 0)
                return false;
            if (memo.TryGetValue(node, out byte state))
                return state == 2;
            memo[node] = 0;
            bool found = false;
            foreach (SimNode child in node.ChildrenDict.Values)
            {
                if (child.New || FastHasNew(child, memo))
                {
                    found = true;
                    break;
                }
            }
            memo[node] = found ? (byte)2 : (byte)1;
            return found;
        }

        foreach (SimNode n in dict.Values)
        {
            if (!n.IsItem)
                n.New = anyNew && FastHasNew(n, newMemo!);
        }

        var visited = new HashSet<SimNode>();
        static void Populate(SimNode node, string[] cat, int depth, HashSet<SimNode> seen)
        {
            if (!seen.Add(node))
                return;
            node.Category = cat;
            node.Depth = cat.Length;
            if (node.ChildrenDict.Count == 0 || depth >= HandbookTreeHelper.MaxTreeDepth)
                return;
            foreach (SimNode child in node.ChildrenDict.Values)
                Populate(child, HandbookTreeHelper.BuildChildCategory(cat, node.Name), depth + 1, seen);
        }

        foreach (SimNode n in dict.Values)
        {
            if (n.Parent == null)
                Populate(n, Array.Empty<string>(), 0, visited);
        }

        return (dict, missing);
    }

    private static void AssertTreesEqual(
        (Dictionary<string, SimNode> Dict, List<string> MissingLogs) expected,
        (Dictionary<string, SimNode> Dict, List<string> MissingLogs) actual,
        string label)
    {
        Assert(expected.MissingLogs.SequenceEqual(actual.MissingLogs),
            $"{label}: missing-parent logs diverged (exp=[{string.Join(",", expected.MissingLogs)}], act=[{string.Join(",", actual.MissingLogs)}])");
        Assert(expected.Dict.Count == actual.Dict.Count,
            $"{label}: dict count {actual.Dict.Count} != {expected.Dict.Count}");

        foreach (var kvp in expected.Dict)
        {
            Assert(actual.Dict.TryGetValue(kvp.Key, out SimNode? a) && a != null,
                $"{label}: missing key {kvp.Key}");
            SimNode e = kvp.Value;
            Assert(a!.Count == e.Count, $"{label}[{kvp.Key}]: Count {a.Count} != {e.Count}");
            Assert(a.New == e.New, $"{label}[{kvp.Key}]: New {a.New} != {e.New}");
            Assert(a.Depth == e.Depth, $"{label}[{kvp.Key}]: Depth {a.Depth} != {e.Depth}");
            Assert(a.Parent?.Id == e.Parent?.Id, $"{label}[{kvp.Key}]: Parent {a.Parent?.Id} != {e.Parent?.Id}");
            Assert(a.Category.SequenceEqual(e.Category),
                $"{label}[{kvp.Key}]: Category [{string.Join("/", a.Category)}] != [{string.Join("/", e.Category)}]");
            Assert(a.ChildrenDict.Keys.OrderBy(x => x).SequenceEqual(e.ChildrenDict.Keys.OrderBy(x => x)),
                $"{label}[{kvp.Key}]: ChildrenDict mismatch");
        }
    }

    private static void TestHandbookTreeHelperDifferentialParity()
    {
        // Targeted tricky cases:
        // 1. Cascading reverse orphan (parent appears AFTER child; parent removed first -> child also removed).
        var cascadingReverse = new[]
        {
            new SimInput("child", "orphanParent", "Child", true, true),
            new SimInput("orphanParent", "missingRoot", "OrphanParent", false, false),
            new SimInput("root", "", "Root", false, false),
            new SimInput("goodItem", "root", "Good", true, true),
        };
        AssertTreesEqual(RunVanillaOracle(cascadingReverse), RunFastAlgorithm(cascadingReverse), "cascadingReverse");

        // 2. Forward-order orphan parent (parent appears BEFORE child; child attaches first, then parent removed).
        var forwardOrphanParent = new[]
        {
            new SimInput("orphanParent", "missingRoot", "OrphanParent", false, false),
            new SimInput("child", "orphanParent", "Child", true, false),
        };
        var fastFwd = RunFastAlgorithm(forwardOrphanParent);
        AssertTreesEqual(RunVanillaOracle(forwardOrphanParent), fastFwd, "forwardOrphanParent");
        Assert(fastFwd.Dict["child"].Parent == null && fastFwd.Dict["child"].Depth == 0,
            "forward-order orphan child retains Parent==null and Depth==0 like vanilla");

        // 3. Empty/null intermediate category Name skipped in Category array + non-aliasing sibling arrays.
        var emptyNames = new[]
        {
            new SimInput("r", "", "", false, false),
            new SimInput("c1", "r", "Cat1", false, false),
            new SimInput("c2", "c1", "", false, false),
            new SimInput("i1", "c2", "Item1", true, false),
            new SimInput("i2", "c2", "Item2", true, true),
        };
        var fastEmpty = RunFastAlgorithm(emptyNames);
        AssertTreesEqual(RunVanillaOracle(emptyNames), fastEmpty, "emptyNames");
        Assert(!ReferenceEquals(fastEmpty.Dict["i1"].Category, fastEmpty.Dict["i2"].Category),
            "siblings must not alias mutable Category arrays");

        // 4. Item node that itself has child items (counts children instead of 1, matching vanilla).
        var nestedItems = new[]
        {
            new SimInput("root", "", "Root", false, false),
            new SimInput("parentItem", "root", "ParentItem", true, false),
            new SimInput("subItemA", "parentItem", "SubA", true, true),
            new SimInput("subItemB", "parentItem", "SubB", true, false),
        };
        AssertTreesEqual(RunVanillaOracle(nestedItems), RunFastAlgorithm(nestedItems), "nestedItems");

        // 5. 500 randomized DAG/forest topologies with orphans, shuffled orders, empty names, and mixed New flags.
        var rng = new Random(20261215);
        for (int seed = 0; seed < 500; seed++)
        {
            int nCats = rng.Next(2, 14);
            int nItems = rng.Next(4, 30);
            var list = new List<SimInput>(nCats + nItems);
            // Categories with acyclic parent indices (parent index < self, then shuffled to exercise reverse order!)
            for (int c = 0; c < nCats; c++)
            {
                string parentId;
                int roll = rng.Next(10);
                if (c == 0 || roll < 2) parentId = "";
                else if (roll == 2) parentId = "missing_" + rng.Next(3);
                else parentId = "cat_" + rng.Next(c);
                string name = rng.Next(5) == 0 ? "" : "CatName_" + c;
                list.Add(new SimInput("cat_" + c, parentId, name, false, false));
            }
            for (int k = 0; k < nItems; k++)
            {
                int roll = rng.Next(10);
                string parentId = roll == 0 ? "missing_item" : (roll == 1 ? "" : "cat_" + rng.Next(nCats));
                list.Add(new SimInput("item_" + k, parentId, "ItemName_" + k, true, rng.Next(4) == 0));
            }
            // Fisher-Yates shuffle to test arbitrary dictionary insertion orderings
            for (int i = list.Count - 1; i > 0; i--)
            {
                int j = rng.Next(i + 1);
                (list[i], list[j]) = (list[j], list[i]);
            }
            SimInput[] arr = list.ToArray();
            AssertTreesEqual(RunVanillaOracle(arr), RunFastAlgorithm(arr), $"rand_seed_{seed}");
        }
    }

    private static void TestHandbookTreeHelperEdgeCasesAndScale()
    {
        // BuildChildCategory edge cases
        Assert(HandbookTreeHelper.BuildChildCategory(null, null).Length == 0, "null/null -> empty");
        Assert(HandbookTreeHelper.BuildChildCategory(Array.Empty<string>(), "").Length == 0, "empty/empty -> empty");
        string[] c1 = HandbookTreeHelper.BuildChildCategory(Array.Empty<string>(), "Weapons");
        Assert(c1.SequenceEqual(new[] { "Weapons" }), "root child gets [Weapons]");
        string[] c2 = HandbookTreeHelper.BuildChildCategory(c1, "");
        Assert(c2.SequenceEqual(new[] { "Weapons" }) && !ReferenceEquals(c1, c2), "empty name copies parent without aliasing");
        string[] c3 = HandbookTreeHelper.BuildChildCategory(c1, "Rifles");
        Assert(c3.SequenceEqual(new[] { "Weapons", "Rifles" }), "nested child appends name");

        // Scale sanity: 8,000-node modded handbook must finish in well under 500 ms (typically < 15 ms).
        const int nCats = 200;
        const int nItems = 7800;
        var big = new SimInput[nCats + nItems];
        for (int c = 0; c < nCats; c++)
            big[c] = new SimInput($"c{c}", c == 0 ? "" : $"c{c / 4}", $"Cat{c}", false, false);
        for (int i = 0; i < nItems; i++)
            big[nCats + i] = new SimInput($"i{i}", $"c{i % nCats}", $"Item{i}", true, (i & 31) == 0);

        var sw = Stopwatch.StartNew();
        var (dict, missing) = RunFastAlgorithm(big);
        sw.Stop();
        Assert(dict.Count == nCats + nItems && missing.Count == 0, "8k tree intact");
        Assert(dict["c0"].Count == nItems, $"root Count {dict["c0"].Count} != {nItems}");
        Assert(dict["c0"].New, "root New propagates from descendants");
        Assert(sw.ElapsedMilliseconds < 500, $"8k tree took {sw.ElapsedMilliseconds} ms (expected O(N) < 500 ms)");
    }

    // -------------------------------------------------------------------------
    // 4. Source invariants (Headless gating, Mono gshared guard, NewNodesCount rollback)
    // -------------------------------------------------------------------------

    private static void TestSourceInvariants(string repoRoot)
    {
        string systemsDir = Path.Combine(repoRoot, "Client", "Systems");
        string poolSrc = File.ReadAllText(Path.Combine(systemsDir, "AssetPoolFixes.cs"));
        string menuSrc = File.ReadAllText(Path.Combine(systemsDir, "MenuUiOpt.cs"));

        Assert(poolSrc.Contains("if (!RuntimeGate.IsHeadless)") && poolSrc.Contains("InstallClientOnlyLeakPatches(harmony);"),
            "AssetPoolFixes must skip client-only Hideout/WeaponPreview/ItemIconCreator/DLSS hooks on Headless");
        Assert(poolSrc.Contains("TokenContainerReleaseInternalPrefix(object? __instance"),
            "TokenContainerReleaseInternalPrefix must accept object? __instance for Mono gshared safety");
        Assert(poolSrc.Contains("__instance is not DependencyGraph<IEasyBundle>.TokenContainer"),
            "TokenContainerReleaseInternalPrefix must type-guard IEasyBundle instantiation");
        Assert(poolSrc.Contains("RenderTexture.active == current"),
            "DLSSWrapper RT cleanup must clear RenderTexture.active before Release()");
        Assert(poolSrc.Contains("class StashItemModelTokenReleaser : MonoBehaviour")
            && poolSrc.Contains("HideoutStashControllerDisposePostfix"),
            "AssetPoolFixes must attach active-before-Init StashItemModelTokenReleaser and cancel _updateCancellationToken on Hideout Dispose");
        Assert(poolSrc.Contains("slotView._playerBody == null")
            && poolSrc.Contains("holder.TryDetachIfSame(bundleToken)"),
            "SlotView async path must guard destroyed PlayerBody and commit before CreateAndParent with rollback");

        Assert(menuSrc.Contains("int savedNewNodesCount = __instance._newNodesCount;")
            && menuSrc.Contains("__instance._newNodesCount = savedNewNodesCount;"),
            "HandbookCreateNodeTreePrefix must roll back _newNodesCount on exception fallback");
    }

    // -------------------------------------------------------------------------
    // 5. Live PE contracts & MonoMod IL manipulator verification
    // -------------------------------------------------------------------------

#if HAS_MONOMOD
    private static void DummyWaitForAllBundles(object? bundles, Action? onFinished, CancellationToken ct, IProgress<float>? progress) { }
    private static void DummyReleaseToken(object? token) { }
    private static float DummyIncBudget() => 0f;
    private static void DummyResBudget() { }

    private static void TestLivePeAndIlManipulators(string sptPath)
    {
        string managed = Path.Combine(sptPath, "EscapeFromTarkov_Data", "Managed");
        string acsPath = Path.Combine(managed, "Assembly-CSharp.dll");
        string ppPath = Path.Combine(managed, "Unity.Postprocessing.Runtime.dll");
        if (!File.Exists(acsPath) || !File.Exists(ppPath))
        {
            Console.WriteLine("       [SKIP] Live Assembly-CSharp / Postprocessing IL checks (SPT Managed dir not found)");
            return;
        }

        using Cecil.AssemblyDefinition acs = Cecil.AssemblyDefinition.ReadAssembly(acsPath);
        using Cecil.AssemblyDefinition pp = Cecil.AssemblyDefinition.ReadAssembly(ppPath);

        // 5A. WeaponPreview.SetupItemPreview single-token WaitForAllBundles in-place swap
        Cecil.TypeDefinition wpType = acs.MainModule.GetType("EFT.UI.WeaponModding.WeaponPreview")
            ?? throw new Exception("WeaponPreview missing");
        Cecil.MethodDefinition setupMethod = wpType.Methods.Single(m => m.Name == "SetupItemPreview" && m.Parameters.Count == 7);
        int setupBefore = setupMethod.Body.Instructions.Count;
        MethodInfo dummyWait = typeof(TokenLeakAndHandbookTests).GetMethod(nameof(DummyWaitForAllBundles), BindingFlags.Static | BindingFlags.NonPublic)!;
        using (ILContext wpIl = new(setupMethod))
        {
            int replaced = 0;
            wpIl.Invoke(il => replaced = AssetPoolIlPatcher.ReplaceSingleTokenWaitForAllBundlesCalls(il, dummyWait));
            Assert(replaced == 1, $"Expected 1 WaitForAllBundles swap in WeaponPreview.SetupItemPreview, got {replaced}");
            Assert(setupMethod.Body.Instructions.Count == setupBefore, "WeaponPreview swap must be zero-instruction-delta in-place");
            // Second pass must fail closed (0 matches)
            int secondPass = 0;
            wpIl.Invoke(il => secondPass = AssetPoolIlPatcher.ReplaceSingleTokenWaitForAllBundlesCalls(il, dummyWait));
            Assert(secondPass == 0, $"Re-running WeaponPreview swap must match 0, got {secondPass}");
        }

        // Negative check: EasyAssetsExtensions.WaitForAllBundles(Token[], ...) must NOT match single-token swap
        Cecil.TypeDefinition eaeType = acs.MainModule.GetType("EFT.EasyAssetsExtensions")
            ?? throw new Exception("EasyAssetsExtensions missing");
        Cecil.MethodDefinition arrayOverload = eaeType.Methods.Single(m =>
            m.Name == "WaitForAllBundles" && m.Parameters.Count == 4 && m.Parameters[0].ParameterType.IsArray);
        using (ILContext arrIl = new(arrayOverload))
        {
            int arrReplaced = 0;
            arrIl.Invoke(il => arrReplaced = AssetPoolIlPatcher.ReplaceSingleTokenWaitForAllBundlesCalls(il, dummyWait));
            Assert(arrReplaced == 0, "Token[] WaitForAllBundles overload must never be rewritten");
        }

        // 5B. ItemIconCreator/CG_RenderModel.MoveNext catch-block token release + composition with MipStreamingIlPatcher
        Cecil.TypeDefinition iicType = acs.MainModule.GetType("ItemIconCreator")
            ?? throw new Exception("ItemIconCreator missing");
        Cecil.TypeDefinition smType = iicType.NestedTypes.Single(t => t.Name == "CG_RenderModel");
        Cecil.MethodDefinition moveNext = smType.Methods.Single(m => m.Name == "MoveNext");
        int mnBefore = moveNext.Body.Instructions.Count;
        ExceptionHandler catchBefore = moveNext.Body.ExceptionHandlers.Single(eh => eh.HandlerType == ExceptionHandlerType.Catch);
        Instruction origHandlerStart = catchBefore.HandlerStart;
        Instruction origHandlerEnd = catchBefore.HandlerEnd;

        MethodInfo dummyRelease = typeof(TokenLeakAndHandbookTests).GetMethod(nameof(DummyReleaseToken), BindingFlags.Static | BindingFlags.NonPublic)!;
        using (ILContext mnIl = new(moveNext))
        {
            bool injected = false;
            mnIl.Invoke(il => injected = AssetPoolIlPatcher.InjectAsyncCatchTokenRelease(il, dummyRelease));
            Assert(injected, "InjectAsyncCatchTokenRelease must match live ItemIconCreator/CG_RenderModel.MoveNext (raw Cecil)");
            Assert(moveNext.Body.Instructions.Count == mnBefore + 3,
                $"Expected +3 instructions in CG_RenderModel.MoveNext, got {moveNext.Body.Instructions.Count - mnBefore}");

            // Duplicate application must fail closed with zero added instructions
            bool dup = true;
            mnIl.Invoke(il => dup = AssetPoolIlPatcher.InjectAsyncCatchTokenRelease(il, dummyRelease));
            Assert(!dup && moveNext.Body.Instructions.Count == mnBefore + 3,
                "InjectAsyncCatchTokenRelease must fail closed on already-patched MoveNext");

            // Compose MipStreamingIlPatcher on the exact same MoveNext to guarantee full composability!
            MethodInfo dummyInc = typeof(TokenLeakAndHandbookTests).GetMethod(nameof(DummyIncBudget), BindingFlags.Static | BindingFlags.NonPublic)!;
            MethodInfo dummyRes = typeof(TokenLeakAndHandbookTests).GetMethod(nameof(DummyResBudget), BindingFlags.Static | BindingFlags.NonPublic)!;
            int incCount = 0, resCount = 0;
            mnIl.Invoke(il => (incCount, resCount) = MipStreamingIlPatcher.ReplaceParameterlessStaticCalls(
                il,
                "EFT.Settings.Graphics.GraphicsSettingsController",
                "IncreaseMemoryBudgetForIcon",
                dummyInc,
                "EFT.Settings.Graphics.GraphicsSettingsController",
                "RestoreMemoryBudget",
                dummyRes));
            Assert(incCount == 1 && resCount == 1, $"MipStreamingIlPatcher composition failed: ({incCount}, {resCount})");
        }

        // Verify HarmonyX DynamicMethodDefinition (static DMD) shape:
        // DeclaringType is a synthetic fieldless DMD owner, HasThis == false, Parameters[0] == CG_RenderModel& (ByReferenceType).
        using (Cecil.AssemblyDefinition acsDmd = Cecil.AssemblyDefinition.ReadAssembly(acsPath))
        {
            Cecil.TypeDefinition dmdIic = acsDmd.MainModule.GetType("ItemIconCreator")!;
            Cecil.TypeDefinition dmdSm = dmdIic.NestedTypes.Single(t => t.Name == "CG_RenderModel");
            Cecil.MethodDefinition dmdMoveNext = dmdSm.Methods.Single(m => m.Name == "MoveNext");
            dmdSm.Methods.Remove(dmdMoveNext);
            var syntheticDmdOwner = new Cecil.TypeDefinition("", "DMD<ItemIconCreator+CG_RenderModel::MoveNext>", Cecil.TypeAttributes.NotPublic | Cecil.TypeAttributes.Abstract | Cecil.TypeAttributes.Sealed);
            acsDmd.MainModule.Types.Add(syntheticDmdOwner);
            syntheticDmdOwner.Methods.Add(dmdMoveNext);
            dmdMoveNext.HasThis = false;
            dmdMoveNext.Parameters.Insert(0, new Cecil.ParameterDefinition("this", Cecil.ParameterAttributes.None, new Cecil.ByReferenceType(dmdSm)));
            int dmdBefore = dmdMoveNext.Body.Instructions.Count;
            using ILContext dmdIl = new(dmdMoveNext);
            bool dmdInjected = false;
            string? dmdReason = null;
            dmdIl.Invoke(il => dmdInjected = AssetPoolIlPatcher.InjectAsyncCatchTokenRelease(
                il,
                dummyRelease,
                explicitTokenField: null,
                requiredTokenTypeFullName: null,
                out dmdReason));
            Assert(dmdInjected, $"InjectAsyncCatchTokenRelease must match HarmonyX static-DMD shape (reason={dmdReason})");
            Assert(dmdMoveNext.Body.Instructions.Count == dmdBefore + 3,
                $"Expected +3 instructions in static-DMD CG_RenderModel.MoveNext, got {dmdMoveNext.Body.Instructions.Count - dmdBefore}");
        }

        // Verify exception handler bounds and trailing catch leave -> ret stayed intact
        ExceptionHandler catchAfter = moveNext.Body.ExceptionHandlers.Single(eh => eh.HandlerType == ExceptionHandlerType.Catch);
        Assert(ReferenceEquals(catchAfter.HandlerStart, origHandlerStart), "HandlerStart instruction must not move");
        Assert(ReferenceEquals(catchAfter.HandlerEnd, origHandlerEnd), "HandlerEnd instruction must not move");
        Instruction catchTail = catchAfter.HandlerEnd.Previous;
        Assert(catchTail.OpCode == OpCodes.Leave || catchTail.OpCode == OpCodes.Leave_S,
            $"Catch block must end with leave, got {catchTail.OpCode}");
        Instruction leaveTarget = (Instruction)catchTail.Operand;
        Assert(leaveTarget.OpCode == OpCodes.Ret,
            $"Catch block leave must target ret (not HandlerEnd), got {leaveTarget.OpCode}");

        // Fail-closed check: non-token MoveNext (CG_RequestMipZero) must return false without mutating IL
        Cecil.TypeDefinition mipSm = iicType.NestedTypes.Single(t => t.Name == "CG_RequestMipZero");
        Cecil.MethodDefinition mipMn = mipSm.Methods.Single(m => m.Name == "MoveNext");
        int mipBefore = mipMn.Body.Instructions.Count;
        using (ILContext mipIl = new(mipMn))
        {
            bool bad = true;
            mipIl.Invoke(il => bad = AssetPoolIlPatcher.InjectAsyncCatchTokenRelease(il, dummyRelease));
            Assert(!bad && mipMn.Body.Instructions.Count == mipBefore,
                "InjectAsyncCatchTokenRelease must fail closed on MoveNext without a DependencyGraph token field");
        }

        // 5C. DLSSWrapper.OnDestroy + all 13 non-publicized fields in Unity.Postprocessing.Runtime.dll
        Cecil.TypeDefinition dlssType = pp.MainModule.GetType("DLSSWrapper")
            ?? throw new Exception("DLSSWrapper missing in Unity.Postprocessing.Runtime.dll");
        Assert(dlssType.Methods.Any(m => m.Name == "OnDestroy" && m.Parameters.Count == 0), "DLSSWrapper.OnDestroy missing");
        string[] requiredDlssFields =
        {
            "_textureBuffer", "_srcCopyUAV", "_motionVectorsCopy", "_depthCopy",
            "_mesh", "_cmdBufEvaluate", "_cmdBufCopy",
            "_dlssHandle", "_createdDLSSBuffers",
            "_srcCopyUAVPtr", "_motionVectorsCopyPtr", "_depthCopyPtr", "_textureBufferPtr",
        };
        foreach (string fName in requiredDlssFields)
        {
            Assert(dlssType.Fields.Any(f => f.Name == fName), $"DLSSWrapper.{fName} missing");
        }

        // 5D. PlayerBody.SlotView, HideoutAreaStashController, StashItemModel, TokenContainer, Handbook.CreateNodeTree
        Cecil.TypeDefinition pbType = acs.MainModule.GetType("EFT.PlayerBody") ?? throw new Exception("PlayerBody missing");
        Cecil.TypeDefinition svType = pbType.NestedTypes.Single(t => t.Name == "SlotView");
        Assert(svType.Methods.Any(m => m.Name == "CreateItemAsync" && m.Parameters.Count == 1), "SlotView.CreateItemAsync missing");
        Assert(svType.Methods.Any(m => m.Name == "DestroyCurrentModel" && m.Parameters.Count == 0), "SlotView.DestroyCurrentModel missing");
        Assert(svType.Methods.Any(m => m.Name == "Dispose" && m.Parameters.Count == 0), "SlotView.Dispose missing");
        Assert(svType.Fields.Any(f => f.Name == "_cancellationTokenSource"), "SlotView._cancellationTokenSource missing");
        Assert(svType.Fields.Any(f => f.Name == "_model"), "SlotView._model missing");
        Assert(svType.Fields.Any(f => f.Name == "_playerBody"), "SlotView._playerBody missing");
        Assert(pbType.Methods.Any(m => m.Name == "OnDestroy" && m.Parameters.Count == 0), "PlayerBody.OnDestroy missing");

        Cecil.TypeDefinition hscType = acs.MainModule.GetType("EFT.Hideout.HideoutAreaStashController") ?? throw new Exception("HideoutAreaStashController missing");
        Assert(hscType.Methods.Any(m => m.Name == "SpawnNewItem" && m.Parameters.Count == 2), "HideoutAreaStashController.SpawnNewItem missing");
        Assert(hscType.Methods.Any(m => m.Name == "Dispose" && m.Parameters.Count == 0), "HideoutAreaStashController.Dispose missing");
        Assert(hscType.Fields.Any(f => f.Name == "_updateCancellationToken"), "HideoutAreaStashController._updateCancellationToken missing");
        Cecil.TypeDefinition simType = acs.MainModule.GetType("EFT.Hideout.StashItemModel") ?? throw new Exception("StashItemModel missing");
        Assert(simType.Methods.Any(m => m.Name == "Dispose" && m.Parameters.Count == 0), "StashItemModel.Dispose missing");

        Cecil.TypeDefinition dgType = acs.MainModule.GetType("Diz.DependencyManager.DependencyGraph`1") ?? throw new Exception("DependencyGraph`1 missing");
        Cecil.TypeDefinition tcType = dgType.NestedTypes.Single(t => t.Name == "TokenContainer");
        Assert(tcType.Methods.Any(m => m.Name == "ReleaseInternal" && m.Parameters.Count == 0), "TokenContainer.ReleaseInternal missing");

        Cecil.TypeDefinition hbType = acs.MainModule.GetType("EFT.HandBook.Handbook") ?? throw new Exception("Handbook missing");
        Assert(hbType.Methods.Any(m => m.Name == "CreateNodeTree" && m.Parameters.Count == 3), "Handbook.CreateNodeTree(3) missing");
        Assert(hbType.Fields.Any(f => f.Name == "_newNodesCount"), "Handbook._newNodesCount missing");
        Assert(hbType.Fields.Any(f => f.Name == "dictionary_0"), "Handbook.dictionary_0 missing");
        Assert(hbType.Fields.Any(f => f.Name == "list_0"), "Handbook.list_0 missing");

        Console.WriteLine("       Verified TokenLeak & Handbook parity (500 seeds + 8k scale) + live PE & IL manipulators");
    }
#endif
}
