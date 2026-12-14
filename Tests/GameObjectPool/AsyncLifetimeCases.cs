using System;
using System.Collections;
using System.Threading;
using Cysharp.Threading.Tasks;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace AlicizaX.GameObjectPool.Tests
{
    public abstract class AsyncLifetimeCases : GameObjectPoolFixture
    {
        [TestCase("spawn", false)]
        [TestCase("spawn", true)]
        [TestCase("load", false)]
        [TestCase("load", true)]
        [TestCase("warmup", false)]
        [TestCase("warmup", true)]
        public void AlreadyCanceledRequestsDoNotLoadOrCreate(string operation, bool loaded)
        {
            Prefab("fx/a");
            Catalog(Entry("fx/a", idle: 0f));
            if (loaded) Service.LoadPrefab("fx/a");
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            UniTask task = operation == "spawn"
                ? Service.SpawnAsync("fx/a", cancellationToken: cancellation.Token).AsUniTask()
                : operation == "load"
                    ? Service.LoadPrefabAsync("fx/a", cancellation.Token).AsUniTask()
                    : Service.WarmupAsync("fx/a", 1, cancellation.Token);
            var awaiter = task.GetAwaiter();
            Assert.That(awaiter.IsCompleted, Is.True);
            Assert.Throws<OperationCanceledException>(() => awaiter.GetResult());
            Assert.That(Loader.AsyncLoadCalls, Is.Zero);
            Ledger("fx/a", 0, 0, 0, loaded);
        }

        [UnityTest]
        public IEnumerator WarmupStopsInTheReplacedPoolAfterCatalogReload()
        {
            Prefab("fx/a", slowAwake: true);
            Prefab("fx/b");
            Catalog(Entry("fx/a", hard: 64, idle: Never));
            Service.LoadPrefab("fx/a");
            UniTask warmup = Service.WarmupAsync("fx/a", 64);
            RuntimeGameObjectPool original = RuntimePool("fx/a");
            yield return UntilWarming(original, warmup);
            Catalog(Entry("fx/b", hard: 64, idle: Never));
            Service.LoadPrefab("fx/b");
            Assert.That(RuntimePool("fx/b"), Is.Not.SameAs(original));
            yield return Canceled(warmup);
            yield return null;
            Assert.That(LiveCopies<SlowAwakeProbe>(), Is.Zero, "被替换的池必须销毁已克隆的实例。");
            Ledger("fx/b", 0, 0, 0, true);
            Assert.That(Loader.LiveLeases, Is.EqualTo(1));
            Assert.That(Loader.UnloadCalls, Is.EqualTo(1));
        }

        [UnityTest]
        public IEnumerator WarmupStopsAfterServiceShutdown()
        {
            Prefab("fx/a", slowAwake: true);
            Catalog(Entry("fx/a", hard: 64));
            UniTask warmup = Service.WarmupAsync("fx/a", 64);
            yield return UntilWarming(RuntimePool("fx/a"), warmup);
            ((IServiceLifecycle)Service).Dispose();
            Assert.That(PoolCount(), Is.Zero);
            Service = null;
            yield return Canceled(warmup);
            yield return null;
            Assert.That(LiveCopies<SlowAwakeProbe>(), Is.Zero, "关闭必须销毁已克隆未收编的实例。");
            Assert.That(Loader.LiveLeases, Is.Zero);
        }

        [UnityTest]
        public IEnumerator CanceledWarmupSchedulesItsCreatedIdleInstances()
        {
            Prefab("fx/a", slowAwake: true);
            Catalog(Entry("fx/a", hard: 64, idle: 0f));
            using var cancellation = new CancellationTokenSource();
            UniTask warmup = Service.WarmupAsync("fx/a", 64, cancellation.Token);
            yield return UntilWarming(RuntimePool("fx/a"), warmup);
            int created = RuntimePool("fx/a").TotalCount;
            cancellation.Cancel();
            yield return Canceled(warmup);
            yield return null;
            Ledger("fx/a", created, 0, created, true);
            Assert.That(LiveCopies<SlowAwakeProbe>(), Is.EqualTo(created), "取消只保留已收编的实例。");
            Assert.That(MaintenanceCount(), Is.EqualTo(1));
            TickUntil("fx/a", pool => pool.TotalCount == 0);
            Assert.That(Loader.LiveLeases, Is.Zero);
        }

        [UnityTest]
        public IEnumerator FlushRightAfterWarmupStartCancelsInFlightClones()
        {
            // Prefab 已加载时预热在调用里就提交了异步实例化；同一帧 Flush 必须取消它们并立刻释放 Prefab。
            Prefab("fx/a", rootMarker: true);
            Catalog(Entry("fx/a", hard: 64));
            Service.LoadPrefab("fx/a");
            UniTask warmup = Service.WarmupAsync("fx/a", 64);
            Assert.That(warmup.Status, Is.EqualTo(UniTaskStatus.Pending));
            Service.Flush("fx/a");
            Ledger("fx/a", 0, 0, 0, false);
            Assert.That(Loader.LiveLeases, Is.Zero);
            yield return Wait(warmup);
            yield return null;
            Ledger("fx/a", 0, 0, 0, false);
            Assert.That(LiveCopies<RootMarker>(), Is.Zero);
        }

        [UnityTest]
        public IEnumerator WarmupStopsWhenSpawnsFillHardCapacity()
        {
            Prefab("fx/a", slowAwake: true);
            Catalog(Entry("fx/a", hard: 6, idle: Never));
            UniTask warmup = Service.WarmupAsync("fx/a", 6);
            yield return UntilWarming(RuntimePool("fx/a"), warmup);
            var spawned = new GameObject[6];
            for (int i = 0; i < spawned.Length; i++)
                spawned[i] = MustSpawn("fx/a");
            yield return Wait(warmup);
            yield return null;
            Ledger("fx/a", 6, 6, 0, true);
            Assert.That(LiveCopies<SlowAwakeProbe>(), Is.EqualTo(6), "容量占满后剩余的克隆必须销毁。");
            foreach (GameObject instance in spawned)
                Service.Despawn(instance);
        }

        [UnityTest]
        public IEnumerator ConcurrentWarmupsOfOnePoolFillTheLargerTargetOnce()
        {
            Prefab("fx/a");
            Catalog(Entry("fx/a", hard: 16, idle: Never));
            UniTask small = Service.WarmupAsync("fx/a", 3);
            UniTask large = Service.WarmupAsync("fx/a", 5);
            yield return Wait(small);
            yield return Wait(large);
            yield return null;
            Ledger("fx/a", 5, 0, 5, true);
            Assert.That(StagedCount(), Is.Zero);
        }

        [UnityTest]
        public IEnumerator MixedWaitersShareLoadAndCancelOnlyTheSpawnWaiter()
        {
            Prefab("fx/a");
            Catalog(Entry("fx/a", hard: 8, idle: Never));
            Loader.CompleteImmediately = false;
            using var cancellation = new CancellationTokenSource();
            UniTask<GameObject> spawn = Service.SpawnAsync("fx/a", cancellationToken: cancellation.Token);
            UniTask<GameObject> load = Service.LoadPrefabAsync("fx/a");
            UniTask warmup = Service.WarmupAsync("fx/a", 3);
            cancellation.Cancel();
            yield return WaitCanceled(spawn);
            Assert.That(Loader.AsyncLoadCalls, Is.EqualTo(1));
            Loader.CompletePending();
            yield return Wait(load, value => Assert.That(value, Is.SameAs(Loader.Prefabs["fx/a"])));
            yield return Wait(warmup);
            Ledger("fx/a", 3, 0, 3, true);
            Assert.That(Loader.LiveLeases, Is.EqualTo(1));
        }

        private static IEnumerator Canceled(UniTask task)
        {
            var awaiter = task.GetAwaiter();
            for (int frame = 0; !awaiter.IsCompleted && frame < 180; frame++) yield return null;
            Assert.That(awaiter.IsCompleted, Is.True, "Canceled operation did not terminate.");
            Assert.Throws<OperationCanceledException>(() => awaiter.GetResult());
        }
    }
}
