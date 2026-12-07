namespace Cysharp.Threading.Tasks.Triggers
{
    // Test fixture mirroring UniTask's optional trigger adapter components bundled inside
    // BepInEx\plugins\UnityToolkit\UniTask.dll for PhysicsTriggerPolicy regression tests.
    internal class AsyncTriggerFixtureMonoBehaviour { }
    internal class AsyncTriggerFixtureCollider { }

    internal class AsyncTriggerEnterTrigger : AsyncTriggerFixtureMonoBehaviour
    {
        private void OnTriggerEnter(AsyncTriggerFixtureCollider other) { }
    }

    internal sealed class AsyncTriggerStayTrigger : AsyncTriggerFixtureMonoBehaviour
    {
        private void OnTriggerStay(AsyncTriggerFixtureCollider other) { }
    }

    internal sealed class AsyncTriggerExitTrigger : AsyncTriggerFixtureMonoBehaviour
    {
        private void OnTriggerExit(AsyncTriggerFixtureCollider other) { }
    }
}

namespace EngineFixes.Tests.UniTaskDerivedFixture
{
    // Any third-party mod subclassing a UniTask trigger adapter has its own namespace/name
    // and must STILL be flagged by PhysicsTriggerPolicy via the ancestor walk.
    internal sealed class ModCustomHitTrigger : Cysharp.Threading.Tasks.Triggers.AsyncTriggerEnterTrigger { }
}
