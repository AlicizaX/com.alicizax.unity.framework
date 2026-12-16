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
        }

        [Test]
        public void CollectionWithinTheMinimumIntervalIsSkipped()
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
            Assert.That(GC.CollectionCount(GC.MaxGeneration), Is.EqualTo(collections + 1), "间隔内的 Full 回收跳过 GC");
            service.ProcessFrame(130f);
            service.ProcessFrame(200f);
            Assert.That(GC.CollectionCount(GC.MaxGeneration), Is.EqualTo(collections + 1), "跳过的 GC 不在之后的任意帧补做");

            component.ForceUnloadUnusedAssets(true);
            Assert.That(GC.CollectionCount(GC.MaxGeneration), Is.EqualTo(collections + 2), "间隔满足后的 Full 回收照常 GC");
        }

        [Test]
        public void PeriodicUnloadIsOffByDefault()
        {
            var service = AddComponent(out _);
            Assert.That(root.GetComponent<ResourceComponent>().MaxUnloadUnusedAssetsInterval, Is.Zero);
            Assert.That(service.UnloadUnusedAssetsInterval, Is.Zero);
            service.ProcessFrame(1f);
            service.ProcessFrame(100000f);
            Assert.That(service.IsUnloadingUnusedAssets, Is.False);
            Assert.That(service.UnloadUnusedAssetsElapsed, Is.EqualTo(99999f).Within(1e-3f), "没有发起周期回收");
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

        private static long YooTimeSlice =>
            (long)typeof(YooAssets).Assembly.GetType("YooAsset.AsyncOperationSystem")
                .GetProperty("MaxTimeSlice", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                .GetValue(null);

        [Test]
        public void LoadingBudgetScopesAreRefCountedAndRestoreTheEngineSettings()
        {
            ThreadPriority priority = Application.backgroundLoadingPriority;
            int upload = QualitySettings.asyncUploadTimeSlice;
            try
            {
                Application.backgroundLoadingPriority = ThreadPriority.BelowNormal;
                QualitySettings.asyncUploadTimeSlice = 3;
                var service = AddComponent(out _);
                service.OperationTimeSlice = 12;
                service.LoadingBudget = new ResourceLoadBudget(40, ThreadPriority.High, 9);
                Assert.That(YooTimeSlice, Is.EqualTo(12));
                Assert.That(Application.backgroundLoadingPriority, Is.EqualTo(ThreadPriority.BelowNormal), "稳态不改项目自己的设置");

                ResourceLoadBudgetScope outer = service.EnterLoadingBudget();
                ResourceLoadBudgetScope inner = ((IResourceService)service).EnterLoadingBudget();
                Assert.That(service.IsLoadingBudgetActive, Is.True);
                Assert.That(YooTimeSlice, Is.EqualTo(40));
                Assert.That(Application.backgroundLoadingPriority, Is.EqualTo(ThreadPriority.High));
                Assert.That(QualitySettings.asyncUploadTimeSlice, Is.EqualTo(9));

                outer.Dispose();
                outer.Dispose();
                Assert.That(service.IsLoadingBudgetActive, Is.True, "重复 Dispose 不会退出别的作用域");
                Assert.That(YooTimeSlice, Is.EqualTo(40));
                service.OperationTimeSlice = 15;
                Assert.That(YooTimeSlice, Is.EqualTo(40), "作用域内修改稳态值不影响当前预算");

                inner.Dispose();
                Assert.That(service.IsLoadingBudgetActive, Is.False);
                Assert.That(YooTimeSlice, Is.EqualTo(15));
                Assert.That(Application.backgroundLoadingPriority, Is.EqualTo(ThreadPriority.BelowNormal));
                Assert.That(QualitySettings.asyncUploadTimeSlice, Is.EqualTo(3));
            }
            finally
            {
                Application.backgroundLoadingPriority = priority;
                QualitySettings.asyncUploadTimeSlice = upload;
            }
        }

        [Test]
        public void ShutdownExitsOpenBudgetScopesAndLateDisposeIsHarmless()
        {
            ThreadPriority priority = Application.backgroundLoadingPriority;
            try
            {
                Application.backgroundLoadingPriority = ThreadPriority.Low;
                var service = AddComponent(out _);
                ResourceLoadBudgetScope scope = service.EnterLoadingBudget();
                Assert.That(Application.backgroundLoadingPriority, Is.EqualTo(ThreadPriority.High));
                Object.DestroyImmediate(root.GetComponent<ResourceComponent>());
                Assert.That(service.IsLoadingBudgetActive, Is.False);
                Assert.That(Application.backgroundLoadingPriority, Is.EqualTo(ThreadPriority.Low));
                Assert.That(YooTimeSlice, Is.EqualTo(ResourceLoadBudget.MinOperationTimeSlice));
                scope.Dispose();
                service.EnterLoadingBudget().Dispose();
                Assert.That(service.IsLoadingBudgetActive, Is.False);
                Assert.That(Application.backgroundLoadingPriority, Is.EqualTo(ThreadPriority.Low));
            }
            finally
            {
                Application.backgroundLoadingPriority = priority;
            }
        }

        [Test]
        public void BudgetsDefaultAndClampToTheRangesTheBackendsAccept()
        {
            var service = AddComponent(out _);
            var component = root.GetComponent<ResourceComponent>();
            Assert.That(component.OperationTimeSlice, Is.EqualTo(ResourceLoadBudget.MinOperationTimeSlice));
            Assert.That(component.LoadingBudget, Is.EqualTo(ResourceLoadBudget.Default));
            Assert.That(YooTimeSlice, Is.EqualTo(ResourceLoadBudget.MinOperationTimeSlice));

            service.OperationTimeSlice = 1;
            Assert.That(service.OperationTimeSlice, Is.EqualTo(10), "低于 YooAsset 下限时提前钳制，避免它告警");
            Assert.That(YooTimeSlice, Is.EqualTo(10));
            service.LoadingBudget = new ResourceLoadBudget(0, (ThreadPriority)3, 100);
            Assert.That(service.LoadingBudget, Is.EqualTo(new ResourceLoadBudget(10, ThreadPriority.Normal, 33)));
            component.LoadingBudget = new ResourceLoadBudget(5, ThreadPriority.Low, 0);
            Assert.That(service.LoadingBudget, Is.EqualTo(new ResourceLoadBudget(10, ThreadPriority.Low, 1)));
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
