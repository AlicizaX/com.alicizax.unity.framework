using System.Collections.Generic;
using System.Text.RegularExpressions;
using AlicizaX;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace AlicizaX.GameObjectPool.Tests
{
    public sealed class PoolKeyAndSpawnPoseTests : GameObjectPoolFixture
    {
        [Test]
        public void ResolvedKeyAndPathShareOnePool()
        {
            Prefab("fx/hit");
            Catalog(Entry("fx/hit"));
            PoolKey key = Service.Resolve(" Assets/Bundles/fx/hit.prefab ");
            Assert.That(key.Location, Is.EqualTo(" Assets/Bundles/fx/hit.prefab "));
            GameObject first = Service.Spawn(key);
            Assert.That(first, Is.Not.Null);
            Service.Despawn(first);
            Assert.That(Service.Spawn("fx/hit"), Is.SameAs(first));
            Service.Despawn(first);
            Assert.That(Service.Spawn(key), Is.SameAs(first));
            Assert.That(Summary().PoolCount, Is.EqualTo(1));
            Service.Despawn(first);
        }

        [Test]
        public void KeyFromAReplacedCatalogFallsBackToPathResolution()
        {
            Prefab("fx/hit");
            Catalog(Entry("fx/hit", group: "A"));
            PoolKey key = Service.Resolve("fx/hit");
            RuntimeGameObjectPool original = RuntimePool("fx/hit");
            Catalog(Entry("fx/hit", group: "B"));
            GameObject instance = Service.Spawn(key);
            Assert.That(instance, Is.Not.Null);
            Assert.That(RuntimePool("fx/hit"), Is.Not.SameAs(original));
            Ledger("fx/hit", 1, 1, 0, true);
            Service.Despawn(instance);
            Assert.That(instance.transform.parent, Is.EqualTo(GroupRoot("B")));
        }

        [Test]
        public void KeyFromAnotherServiceNeverHitsThisServicesPools()
        {
            Prefab("fx/a");
            GameObject prefabB = Prefab("fx/b");
            Catalog(Entry("fx/a"), Entry("fx/b"));
            PoolKey keyA = Service.Resolve("fx/a");

            var otherLoader = new ControlledPrefabLoader();
            otherLoader.Prefabs["fx/b"] = prefabB;
            var other = new GameObjectPoolService(Keep(new GameObject("other-container")).transform, otherLoader);
            ((IServiceLifecycle)other).Initialize(null);
            try
            {
                var otherConfig = Keep(ScriptableObject.CreateInstance<PoolConfigScriptableObject>());
                otherConfig.entries = new List<PoolEntry> { Entry("fx/b") };
                other.LoadCatalog(otherConfig);
                PoolKey keyB = other.Resolve("fx/b");
                Assert.That(other.LoadPrefab(keyB), Is.SameAs(prefabB));

                // keyA 与 keyB 的池下标相同，但版本号全局唯一，所以只会按路径解析，不会误取 fx/b。
                LogAssert.Expect(LogType.Error, new Regex("not in PoolConfig"));
                Assert.That(other.Spawn(keyA), Is.Null);
            }
            finally
            {
                ((IServiceLifecycle)other).Dispose();
            }

            Assert.That(otherLoader.LiveLeases, Is.Zero);
        }

        [Test]
        public void UnregisteredPathResolvesToAKeyThatSpawnsNull()
        {
            LogAssert.Expect(LogType.Error, new Regex("not in PoolConfig"));
            PoolKey key = Service.Resolve("fx/missing");
            Assert.That(Service.Spawn(key), Is.Null);
            Assert.That(Summary().PoolCount, Is.Zero);
            PoolKey empty = default;
            Assert.That(Service.Spawn(empty), Is.Null);
        }

        [Test]
        public void SpawnWithPoseAppliesTheWorldPoseBeforeActivation()
        {
            GameObject prefab = Prefab("fx/hit", poolable: true);
            prefab.AddComponent<EnablePoseProbe>();
            prefab.transform.localScale = new Vector3(2f, 2f, 2f);
            Catalog(Entry("fx/hit"));
            var parent = Keep(new GameObject("pose-parent")).transform;
            parent.position = new Vector3(10f, 0f, 0f);

            var firstPosition = new Vector3(1f, 2f, 3f);
            GameObject instance = Service.Spawn("fx/hit", firstPosition, Quaternion.identity, parent);
            Service.Despawn(instance);

            var position = new Vector3(-4f, 5f, 6f);
            Quaternion rotation = Quaternion.Euler(0f, 90f, 0f);
            Assert.That(Service.Spawn("fx/hit", position, rotation, parent), Is.SameAs(instance));
            var enableProbe = instance.GetComponent<EnablePoseProbe>();
            Assert.That(enableProbe.Enables, Is.GreaterThanOrEqualTo(2), "EditMode 下需要 [ExecuteAlways] 才能观察 OnEnable。");
            Assert.That(Vector3.Distance(enableProbe.PositionAtEnable, position), Is.LessThan(1e-4f),
                "激活时必须已经处在目标位置，而不是上一次使用的位置。");
            Assert.That(instance.transform.parent, Is.EqualTo(parent));
            Assert.That(Vector3.Distance(instance.transform.position, position), Is.LessThan(1e-4f));
            Assert.That(Quaternion.Angle(instance.transform.rotation, rotation), Is.LessThan(0.01f));
            Assert.That(instance.transform.localScale, Is.EqualTo(new Vector3(2f, 2f, 2f)));
            Service.Despawn(instance);
        }

        [Test]
        public void MissSpawnActivatesExactlyOnceAtTheTargetPose()
        {
            GameObject prefab = Prefab("fx/hit", poolable: true);
            // 测试用的 Prefab 是激活的场景对象，AddComponent 时自己已经 OnEnable 过一次；计数是序列化字段，会被克隆带过去。
            prefab.AddComponent<EnablePoseProbe>().Enables = 0;
            Catalog(Entry("fx/hit"));
            var parent = Keep(new GameObject("pose-parent")).transform;
            var position = new Vector3(3f, -2f, 7f);

            GameObject instance = Service.Spawn("fx/hit", position, Quaternion.identity, parent);

            var enableProbe = instance.GetComponent<EnablePoseProbe>();
            Assert.That(enableProbe.Enables, Is.EqualTo(1), "未命中时只应激活一次：不能先在池节点下激活、停用再激活。");
            Assert.That(Vector3.Distance(enableProbe.PositionAtEnable, position), Is.LessThan(1e-4f),
                "首次激活时必须已经处在目标位置。");
            Assert.That(instance.transform.parent, Is.EqualTo(parent));
            Assert.That(StagedCount(), Is.Zero, "借出的实例不能留在暂存节点下。");
            Service.Despawn(instance);
        }

        [Test]
        public void SpawnWithoutPoseRestoresThePrefabLocalPose()
        {
            GameObject prefab = Prefab("fx/hit");
            prefab.transform.localPosition = new Vector3(0f, 1f, 0f);
            prefab.transform.localRotation = Quaternion.Euler(0f, 0f, 45f);
            Catalog(Entry("fx/hit"));
            GameObject instance = MustSpawn("fx/hit");
            instance.transform.localPosition = new Vector3(5f, 5f, 5f);
            instance.transform.localRotation = Quaternion.identity;
            instance.transform.localScale = Vector3.one * 3f;
            Service.Despawn(instance);
            var parent = Keep(new GameObject("pose-parent")).transform;
            Assert.That(MustSpawn("fx/hit", parent), Is.SameAs(instance));
            Assert.That(instance.transform.localPosition, Is.EqualTo(prefab.transform.localPosition));
            Assert.That(Quaternion.Angle(instance.transform.localRotation, prefab.transform.localRotation), Is.LessThan(0.01f));
            Assert.That(instance.transform.localScale, Is.EqualTo(Vector3.one));
            Service.Despawn(instance);
        }

        [Test]
        public void SpawnWithoutPoseRestoresTheAnchoredPositionOfUiRoots()
        {
            // 回归：UI 根节点曾按 localPosition 还原，非居中锚点下会偏移半个父节点尺寸。
            var prefab = Keep(new GameObject("ui_item", typeof(RectTransform)));
            var prefabRect = (RectTransform)prefab.transform;
            prefabRect.anchorMin = prefabRect.anchorMax = new Vector2(0f, 1f);
            prefabRect.pivot = new Vector2(0f, 1f);
            prefabRect.anchoredPosition = new Vector2(10f, -20f);
            Loader.Prefabs["ui/item"] = prefab;
            Catalog(Entry("ui/item"));
            var parent = (RectTransform)Keep(new GameObject("ui_parent", typeof(RectTransform))).transform;
            parent.sizeDelta = new Vector2(200f, 100f);

            GameObject instance = MustSpawn("ui/item", parent);
            var rect = (RectTransform)instance.transform;
            Assert.That(Vector2.Distance(rect.anchoredPosition, new Vector2(10f, -20f)), Is.LessThan(1e-4f));
            rect.anchoredPosition = new Vector2(70f, -70f);
            Service.Despawn(instance);

            Assert.That(MustSpawn("ui/item", parent), Is.SameAs(instance));
            Assert.That(Vector2.Distance(rect.anchoredPosition, new Vector2(10f, -20f)), Is.LessThan(1e-4f));
            Service.Despawn(instance);
        }

        [Test]
        public void GenericSpawnWithPoseReturnsTheRootComponent()
        {
            Prefab("fx/hit", rootMarker: true);
            Catalog(Entry("fx/hit"));
            RootMarker marker = Service.Spawn<RootMarker>("fx/hit", Vector3.up, Quaternion.identity);
            Assert.That(marker, Is.Not.Null);
            Assert.That(marker.transform.position, Is.EqualTo(Vector3.up));
            Service.Despawn(marker.gameObject);
        }
    }
}
