using System;
using System.Collections;
using System.Reflection;
using System.Text.RegularExpressions;
using AlicizaX.Resource.Runtime;
using Cysharp.Threading.Tasks;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using YooAsset;
using Object = UnityEngine.Object;

namespace AlicizaX.Resource.Tests
{
    public sealed class ResourceModuleLifecycleTests
    {
        private sealed class ProbeProcedure : ProcedureBase
        {
            internal ResourceScope Scope => Res;
        }

        private GameObject root;
        private TextAsset asset;

        [SetUp]
        public void SetUp()
        {
            AppServices.GetOrCreateRegistry();
            root = new GameObject("ResourceModuleAudit");
        }

        [TearDown]
        public void TearDown()
        {
            Object.DestroyImmediate(root);
            AppServices.Shutdown();
            if (asset != null) Object.DestroyImmediate(asset);
            if (YooAssets.IsInitialized) YooAssets.Destroy();
        }

        private ResourceService AddComponent(out ControlledLoader loader)
        {
            root.AddComponent<ResourceComponent>();
            var service = (ResourceService)AppServices.Require<IResourceService>();
            loader = new ControlledLoader { DefaultPackageName = service.DefaultPackageName };
            asset = new TextAsset("module");
            loader.Assets.Add("module", asset);
            service.Loader = loader;
            return service;
        }

        [Test]
        public void ComponentRegistersOneServiceUnderBothContracts()
        {
            var service = AddComponent(out _);
            Assert.That(AppServices.Require<IResourcePackageService>(), Is.SameAs(service));
            Assert.That(service.App.IsAlive, Is.True);
        }

        [UnityTest]
        public IEnumerator DestroyingTheComponentUnregistersAndReleasesEverything()
        {
            var service = AddComponent(out var loader);
            var lease = service.LoadLease<TextAsset>("module");
            var scope = service.CreateScope();
            scope.Load<TextAsset>("module");
            Object.Destroy(root.GetComponent<ResourceComponent>());
            yield return null;
            Assert.That(AppServices.TryGet<IResourceService>(out _), Is.False);
            Assert.That(AppServices.TryGet<IResourcePackageService>(out _), Is.False);
            Assert.That(lease.IsValid, Is.False);
            Assert.That(scope.IsAlive, Is.False);
            Assert.That(loader.LiveHandles, Is.Zero);
            Assert.That(service.CanLoadResources, Is.False);
        }

        [Test]
        public void WorldTickCompletesPendingLoads()
        {
            var service = AddComponent(out var loader);
            loader.CompleteImmediately = false;
            var task = service.LoadLeaseAsync<TextAsset>("module");
            loader.Complete("module");
            Assert.That(task.GetAwaiter().IsCompleted, Is.False);
            AppServices.GetOrCreateRegistry().Tick(0.016f);
            Assert.That(task.GetAwaiter().IsCompleted, Is.True);
            var lease = task.GetAwaiter().GetResult();
            Assert.That(lease.Asset, Is.SameAs(asset));
            lease.Dispose();
        }

        [Test]
        public void ComponentSettingsForwardToTheService()
        {
            var service = AddComponent(out _);
            var component = root.GetComponent<ResourceComponent>();
            component.ExpireProcessCountPerFrame = 5;
            component.IdleAssetCapacity = 7;
            component.IdleAssetExpireTime = 9f;
            Assert.That(service.IdleReleaseCountPerTick, Is.EqualTo(5));
            Assert.That(service.IdleAssetCapacity, Is.EqualTo(7));
            Assert.That(service.IdleAssetExpireTime, Is.EqualTo(9f));
        }

        [Test]
        public void LowMemoryReleasesIdleAssetsAndCollects()
        {
            var service = AddComponent(out var loader);
            root.GetComponent<ResourceComponent>().UseSystemUnloadUnusedAssets = false;
            service.LoadLease<TextAsset>("module").Dispose();
            Assert.That(loader.LiveHandles, Is.EqualTo(1), "归还后进入空闲缓存");
            int collections = GC.CollectionCount(GC.MaxGeneration);
            LogAssert.Expect(LogType.Warning, new Regex("Low memory"));
            service.OnLowMemory();
            Assert.That(loader.LiveHandles, Is.Zero, "空闲缓存在请求时立即释放");
            Assert.That(service.IsUnloadingUnusedAssets, Is.False);
            Assert.That(GC.CollectionCount(GC.MaxGeneration), Is.EqualTo(collections + 1), "从未 GC 过，回收一结束就 GC");
            Assert.That(service.IsGCCollectPending, Is.False);
        }

        [Test]
        public void RequestedCollectionWaitsForIntervalAndRunsOnce()
        {
            var service = AddComponent(out _);
            var component = root.GetComponent<ResourceComponent>();
            component.UseSystemUnloadUnusedAssets = false;
            service.MinGCCollectInterval = 30f;
            service.ProcessFrame(100f);
            int collections = GC.CollectionCount(GC.MaxGeneration);
            component.ForceUnloadUnusedAssets(true);
            Assert.That(GC.CollectionCount(GC.MaxGeneration), Is.EqualTo(collections + 1));

            service.ProcessFrame(110f);
            component.ForceUnloadUnusedAssets(true);
            Assert.That(GC.CollectionCount(GC.MaxGeneration), Is.EqualTo(collections + 1), "间隔内的请求推迟 GC");
            Assert.That(service.IsGCCollectPending, Is.True);
            service.ProcessFrame(120f);
            Assert.That(GC.CollectionCount(GC.MaxGeneration), Is.EqualTo(collections + 1));

            service.ProcessFrame(130f);
            Assert.That(GC.CollectionCount(GC.MaxGeneration), Is.EqualTo(collections + 2), "间隔满足后执行一次");
            Assert.That(service.IsGCCollectPending, Is.False);
            service.ProcessFrame(200f);
            Assert.That(GC.CollectionCount(GC.MaxGeneration), Is.EqualTo(collections + 2));
        }

        [UnityTest]
        public IEnumerator UnloadRequestsDuringAPassJoinTheNextPass()
        {
            var service = AddComponent(out var loader);
            service.ProcessFrame(Time.unscaledTime);
            UniTask full = service.UnloadUnusedAssetsAsync(ResourceUnloadLevel.Full);
            Assert.That(service.IsUnloadingUnusedAssets, Is.True, "Full 要等 Resources.UnloadUnusedAssets 完成");

            service.LoadLease<TextAsset>("module").Dispose();
            UniTask first = service.UnloadUnusedAssetsAsync();
            UniTask second = service.UnloadUnusedAssetsAsync();
            Assert.That(loader.LiveHandles, Is.Zero, "空闲缓存在请求时立即释放，不等进行中的那一轮");
            Assert.That(first.Status, Is.EqualTo(UniTaskStatus.Pending), "进行中那一轮发起时这份资源还没释放，必须等下一轮");
            Assert.That(second.Status, Is.EqualTo(UniTaskStatus.Pending));

            for (int frame = 0; frame < 600 && full.Status == UniTaskStatus.Pending; frame++)
            {
                yield return null;
                service.ProcessFrame(Time.unscaledTime);
            }

            Assert.That(full.Status, Is.EqualTo(UniTaskStatus.Succeeded));
            Assert.That(first.Status, Is.EqualTo(UniTaskStatus.Succeeded), "并入的下一轮紧接着发起并完成");
            Assert.That(second.Status, Is.EqualTo(UniTaskStatus.Succeeded));
            Assert.That(service.IsUnloadingUnusedAssets, Is.False);
        }

        [Test]
        public void PeriodicUnloadStartsCountingFromTheFirstFrame()
        {
            var service = AddComponent(out _);
            service.UnloadUnusedAssetsInterval = 300f;
            service.ProcessFrame(1000f);
            Assert.That(service.UnloadUnusedAssetsElapsed, Is.Zero, "服务创建前流逝的时间不计入周期");
            service.ProcessFrame(1299f);
            Assert.That(service.UnloadUnusedAssetsElapsed, Is.EqualTo(299f).Within(1e-3f));
            service.ProcessFrame(1300f);
            Assert.That(service.UnloadUnusedAssetsElapsed, Is.Zero, "到期发起一轮周期回收");
        }

        [Test]
        public void ProcedureLeaveDisposesItsScope()
        {
            var service = AddComponent(out var loader);
            var procedure = new ProbeProcedure();
            var first = procedure.Scope;
            Assert.That(first.IsAlive, Is.True);
            Assert.That(procedure.Scope.Generation, Is.EqualTo(first.Generation));
            first.Load<TextAsset>("module");
            procedure.Leave();
            Assert.That(first.IsAlive, Is.False);
            Assert.That(service.GetStats().ReferenceCount, Is.Zero);
            var second = procedure.Scope;
            Assert.That(second.IsAlive, Is.True, "Re-entering creates a fresh scope.");
            procedure.Leave();
            Assert.That(loader.Loads, Is.EqualTo(1));
        }

        [Test]
        public void ReplacementServiceInitializesAgainstTheExistingBackend()
        {
            root.AddComponent<ResourceComponent>();
            var original = AppServices.Require<IResourceService>();
            AppServices.Unregister(original);
            var replacement = new ResourceService();
            AppServices.Register<IResourceService, IResourcePackageService>(replacement);
            Assert.DoesNotThrow(() => replacement.Initialize());
            Assert.That(AppServices.Require<IResourcePackageService>(), Is.SameAs(replacement));
        }
    }
}
