namespace Cysharp.Threading.Tasks.Triggers
{
    // Test fixtures mirroring real UniTask.dll's sealed 3D trigger adapter components
    // (bundled inside BepInEx\plugins\UnityToolkit\UniTask.dll) for PhysicsTriggerPolicy tests.
    internal class AsyncTriggerFixtureMonoBehaviour { }
    internal class AsyncTriggerFixtureCollider { }

    internal abstract class AsyncTriggerBase<T> : AsyncTriggerFixtureMonoBehaviour { }

    internal sealed class AsyncTriggerEnterTrigger : AsyncTriggerBase<AsyncTriggerFixtureCollider>
    {
        private void OnTriggerEnter(AsyncTriggerFixtureCollider other) { }

        internal sealed class NestedTrigger : AsyncTriggerFixtureMonoBehaviour
        {
            private void OnTriggerEnter(AsyncTriggerFixtureCollider other) { }
        }
    }

    internal sealed class AsyncTriggerStayTrigger : AsyncTriggerBase<AsyncTriggerFixtureCollider>
    {
        private void OnTriggerStay(AsyncTriggerFixtureCollider other) { }
    }

    internal sealed class AsyncTriggerExitTrigger : AsyncTriggerBase<AsyncTriggerFixtureCollider>
    {
        private void OnTriggerExit(AsyncTriggerFixtureCollider other) { }
    }

    internal sealed class AsyncTriggerCustomMod : AsyncTriggerFixtureMonoBehaviour
    {
        private void OnTriggerEnter(AsyncTriggerFixtureCollider other) { }
    }
}

namespace EngineFixes.Tests.UniTaskDerivedFixture
{
    // Third-party mod subclassing UniTask's abstract AsyncTriggerBase<T> and declaring OnTriggerEnter
    // must still be detected by PhysicsTriggerPolicy.
    internal sealed class ModCustomUniTaskBaseTrigger
        : Cysharp.Threading.Tasks.Triggers.AsyncTriggerBase<Cysharp.Threading.Tasks.Triggers.AsyncTriggerFixtureCollider>
    {
        private void OnTriggerEnter(Cysharp.Threading.Tasks.Triggers.AsyncTriggerFixtureCollider other) { }
    }
}
