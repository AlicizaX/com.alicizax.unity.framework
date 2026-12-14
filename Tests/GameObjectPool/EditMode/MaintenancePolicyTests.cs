using AlicizaX;
using NUnit.Framework;
using UnityEngine;

namespace AlicizaX.GameObjectPool.Tests
{
    public sealed class MaintenancePolicyTests : GameObjectPoolFixture
    {
        [TestCase(1f)]
        [TestCase(1.6f)]
        public void IdleTrimIncludesTheDeadlineAndExcludesTheInstantBeforeIt(float releasedAt)
        {
            Prefab("a");
            Catalog(Entry("a", idle: 1f));
            FillIdle("a", 1);
            var pool = RuntimePool("a");
            int index = Read<int>(pool, "_inactiveHead");
            var slots = Read<System.Array>(pool, "_slots");
            object slot = slots.GetValue(index);
            slot.GetType().GetField("lastReleaseTime").SetValue(slot, releasedAt);
            slots.SetValue(slot, index);
            pool.ExecuteMaintenance(releasedAt);
            float deadline = pool.NextMaintenanceAt;
            Assert.That(deadline, Is.EqualTo(releasedAt + 1f));
            pool.ExecuteMaintenance(deadline - 0.01f);
            Ledger("a", 1, 0, 1, true);
            pool.ExecuteMaintenance(deadline);
            Assert.That(pool.TotalCount, Is.Zero, $"At advertised deadline {deadline:R}, elapsed={deadline - releasedAt:R}, idle=1.");
            Ledger("a", 0, 0, 0, false);
        }

        [Test]
        public void ZeroIdleTrimBudgetIsHonoredAcrossTicksInsteadOfDrainingInOneTick()
        {
            Prefab("fx/hit");
            Catalog(Entry("fx/hit", idle: 0f, hard: 64));
            FillIdle("fx/hit", 40);
            Tick();
            Assert.That(DestroyCount("fx/hit"), Is.EqualTo(RuntimeGameObjectPool.TrimPerTick));
            Assert.That(RuntimePool("fx/hit").TotalCount, Is.EqualTo(40 - RuntimeGameObjectPool.TrimPerTick));
            TickUntil("fx/hit", pool => pool.TotalCount == 0, 8);
            Ledger("fx/hit", 0, 0, 0, false);
            Assert.That(Loader.LiveLeases, Is.Zero);
        }

        [Test]
        public void KeepsEveryIdleInstanceUntilIdleSecondsElapseWithoutASoftCap()
        {
            // 旧的 softCapacity 会在需求超过静态上限时立即裁剪，造成反复销毁重建；现在只看空闲时长。
            Prefab("fx/hit");
            Catalog(Entry("fx/hit", hard: 16, idle: 60f));
            FillIdle("fx/hit", 12);
            Tick();
            Ledger("fx/hit", 12, 0, 12, true);
            Assert.That(DestroyCount("fx/hit"), Is.Zero);
        }

        [Test]
        public void NeverTimeoutDoesNotTrimOnTickAndFlushTrimsToMinIdleImmediately()
        {
            Prefab("fx/hit");
            Catalog(Entry("fx/hit", minIdle: 2, hard: 16, idle: Never));
            FillIdle("fx/hit", 6);
            Tick();
            Ledger("fx/hit", 6, 0, 6, true);
            Assert.That(MaintenanceCount(), Is.Zero, "永不超时的池不应排期维护。");
            Service.Flush("fx/hit");
            Ledger("fx/hit", 2, 0, 2, true);
        }

        [Test]
        public void FlushTrimsEveryIdleInstanceAboveMinIdleInOneCallRegardlessOfBudgetOrTimeout()
        {
            // 回归：旧实现每次 Flush 最多销毁 16 个，Sticky 池剩下的永远不会再被清。
            Prefab("fx/never");
            Prefab("fx/slow");
            Catalog(
                Entry("fx/never", minIdle: 2, hard: 64, idle: Never),
                Entry("fx/slow", minIdle: 0, hard: 64, idle: 600f));
            FillIdle("fx/never", 40);
            FillIdle("fx/slow", 40);
            Service.Flush("fx/never");
            Service.Flush("fx/slow");
            Ledger("fx/never", 2, 0, 2, true);
            Ledger("fx/slow", 0, 0, 0, false);
            Assert.That(Loader.LeaseCount(Loader.Prefabs["fx/slow"]), Is.Zero);
            Tick();
            Ledger("fx/never", 2, 0, 2, true);
        }

        [Test]
        public void LowMemoryTrimsEveryPoolToMinIdleInOneCall()
        {
            Prefab("fx/a");
            Prefab("fx/b");
            Catalog(
                Entry("fx/a", minIdle: 1, hard: 64, idle: Never),
                Entry("fx/b", minIdle: 0, hard: 64, idle: 600f, unload: false));
            FillIdle("fx/a", 40);
            FillIdle("fx/b", 40);
            RaiseLowMemory();
            Ledger("fx/a", 1, 0, 1, true);
            Ledger("fx/b", 0, 0, 0, true);
        }

        [Test]
        public void FlushGroupAndFlushAllTrimToMinIdleWithoutShutdown()
        {
            Prefab("fx/a");
            Prefab("fx/b");
            Catalog(
                Entry("fx/a", minIdle: 1, hard: 16, idle: 60f, group: "A"),
                Entry("fx/b", minIdle: 1, hard: 16, idle: 60f, group: "B"));
            FillIdle("fx/a", 4);
            FillIdle("fx/b", 4);
            Service.FlushGroup("A");
            Ledger("fx/a", 1, 0, 1, true);
            Ledger("fx/b", 4, 0, 4, true);
            Service.FlushAll();
            Ledger("fx/b", 1, 0, 1, true);
            Assert.That(PoolCount(), Is.EqualTo(2));
        }

        [Test]
        public void UnloadPrefabFalseKeepsLeaseWhenEmpty()
        {
            Prefab("fx/hit");
            Catalog(Entry("fx/hit", hard: 8, idle: 0f, unload: false));
            FillIdle("fx/hit", 2);
            Service.Flush("fx/hit");
            Ledger("fx/hit", 0, 0, 0, true);
            Assert.That(Loader.LiveLeases, Is.EqualTo(1));
        }

        [Test]
        public void EmptyHeapDisablesTickAndUnknownFlushIsNoOp()
        {
            Prefab("fx/hit");
            Catalog(Entry("fx/hit"));
            Assert.That(Read<bool>(Service, "_enabled"), Is.False);
            Service.Flush("missing");
            Service.FlushGroup("missing");
            Tick();
            Assert.That(Summary().PoolCount, Is.Zero);
        }

        [Test]
        public void FlushDoesNotDestroyActiveInstances()
        {
            Prefab("fx/hit");
            Catalog(Entry("fx/hit", hard: 16, idle: 0f));
            Service.LoadPrefab("fx/hit");
            GameObject active = MustSpawn("fx/hit");
            GameObject idleA = MustSpawn("fx/hit");
            GameObject idleB = MustSpawn("fx/hit");
            GameObject idleC = MustSpawn("fx/hit");
            Service.Despawn(idleA);
            Service.Despawn(idleB);
            Service.Despawn(idleC);
            Ledger("fx/hit", 4, 1, 3, true);
            Service.Flush("fx/hit");
            Ledger("fx/hit", 1, 1, 0, true);
            Assert.That(active != null, Is.True);
            Service.Despawn(active);
        }

        [Test]
        public void ShutdownCancelsMaintenanceAndReleasesRuntimePool()
        {
            Prefab("fx/hit");
            Catalog(Entry("fx/hit", hard: 16, idle: 0f));
            FillIdle("fx/hit", 3);
            Assert.That(PoolCount(), Is.EqualTo(1));
            ((IServiceLifecycle)Service).Dispose();
            Assert.That(PoolCount(), Is.Zero);
            Assert.That(MaintenanceCount(), Is.Zero);
            Service = null;
            Assert.That(Loader.LiveLeases, Is.Zero);
        }
    }
}
