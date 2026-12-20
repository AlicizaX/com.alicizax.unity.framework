#if UNITY_EDITOR
using System;
using System.Collections;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using AlicizaX.UI.Runtime;
using Cysharp.Threading.Tasks;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace AlicizaX.UI.Tests
{
    public abstract class UIServiceApiCases
    {
        private UIFixture _fixture;
        [SetUp] public void SetUp() => _fixture = new UIFixture();
        [TearDown] public void TearDown() => _fixture?.Dispose();

        private IUIDebugService Debug => _fixture.Service;

        private static int SortingOrder(UIWindow window) => window.Holder.GetComponent<Canvas>().sortingOrder;

        [Test]
        public void ReopeningAnOlderWindowBringsItToTheFrontAndClosingReindexes()
        {
            UIProbeWindow probe = _fixture.Open();
            UISecondWindow second = _fixture.Service.ShowUISync<UISecondWindow>();
            UIThirdWindow third = _fixture.Service.ShowUISync<UIThirdWindow>();
            Assert.That(new[] { probe.LayerIndex, second.LayerIndex, third.LayerIndex }, Is.EqualTo(new[] { 0, 1, 2 }));
            _fixture.Open();
            Assert.That(new[] { second.LayerIndex, third.LayerIndex, probe.LayerIndex }, Is.EqualTo(new[] { 0, 1, 2 }));
            _fixture.Service.CloseUI<UIThirdWindow>();
            Assert.That(third.LayerIndex, Is.EqualTo(-1));
            Assert.That(new[] { second.LayerIndex, probe.LayerIndex }, Is.EqualTo(new[] { 0, 1 }));
            Assert.That(SortingOrder(second), Is.EqualTo(second.Depth));
            Assert.That(SortingOrder(probe), Is.EqualTo(probe.Depth));
            Assert.That(probe.Depth, Is.GreaterThan(second.Depth));
            _fixture.Service.ShowUISync<UIThirdWindow>();
            Assert.That(third.LayerIndex, Is.EqualTo(2));
            Assert.That(SortingOrder(third), Is.EqualTo(third.Depth));
        }

        [Test]
        public void HigherLayerStaysAboveRegardlessOfOpenOrder()
        {
            UIPopupWindow popup = _fixture.Service.ShowUISync<UIPopupWindow>();
            UIProbeWindow probe = _fixture.Open();
            Assert.That(popup.LayerIndex, Is.Zero);
            Assert.That(probe.LayerIndex, Is.Zero);
            Assert.That(popup.Depth, Is.GreaterThan(probe.Depth));
            Assert.That(SortingOrder(popup), Is.GreaterThan(SortingOrder(probe)));
        }

        [Test]
        public void SystemLayerStaysAboveTopWhenTopOpensLast()
        {
            UIFixture.RegisterWindow<UISecondWindow>(UICacheTime.None, false, UILayer.System);
            UIFixture.RegisterWindow<UIThirdWindow>(UICacheTime.None, false, UILayer.Top);
            UISecondWindow system = _fixture.Service.ShowUISync<UISecondWindow>();
            UIThirdWindow top = _fixture.Service.ShowUISync<UIThirdWindow>();
            Assert.That(system.Holder.transform.parent, Is.SameAs(_fixture.Service.GetLayer(UILayer.System)));
            Assert.That(SortingOrder(system), Is.GreaterThan(SortingOrder(top)));
            Assert.That(_fixture.Service.TryGetTopVisibleHolder(null, out UIHolderObjectBase holder), Is.True);
            Assert.That(holder, Is.SameAs(system.Holder));
        }

        [Test]
        public void TopVisibleHolderPrefersHigherLayersThenTheTopmostAndSkipsClosing()
        {
            UIProbeWindow probe = _fixture.Open();
            UISecondWindow second = _fixture.Service.ShowUISync<UISecondWindow>();
            UIPopupWindow popup = _fixture.Service.ShowUISync<UIPopupWindow>();
            Assert.That(_fixture.Service.TryGetTopVisibleHolder(null, out UIHolderObjectBase holder), Is.True);
            Assert.That(holder, Is.SameAs(popup.Holder));
            _fixture.Gate(popup);
            _fixture.Service.CloseUI<UIPopupWindow>();
            Assert.That(_fixture.Service.TryGetTopVisibleHolder(null, out holder), Is.True);
            Assert.That(holder, Is.SameAs(second.Holder));
            Assert.That(_fixture.Service.TryGetTopVisibleHolder(h => h != second.Holder, out holder), Is.True);
            Assert.That(holder, Is.SameAs(probe.Holder));
            Assert.That(_fixture.Service.TryGetTopVisibleHolder(_ => false, out holder), Is.False);
            Assert.That(holder, Is.Null);
        }

        [UnityTest]
        public IEnumerator CloseTopClosesTheTopmostMatchingOpenWindow()
        {
            UIProbeWindow probe = _fixture.Open();
            UISecondWindow second = _fixture.Service.ShowUISync<UISecondWindow>();
            UIPopupWindow popup = _fixture.Service.ShowUISync<UIPopupWindow>();
            RuntimeTypeHandle popupHandle = typeof(UIPopupWindow).TypeHandle;
            bool closed = false;
            yield return _fixture.Wait(_fixture.Service.TryCloseTopAsync(h => !h.Equals(popupHandle)), value => closed = value);
            Assert.That(closed, Is.True);
            Assert.That(second.State, Is.EqualTo(UIState.Closed));
            Assert.That(popup.State, Is.EqualTo(UIState.Opened));
            yield return _fixture.Wait(_fixture.Service.TryCloseTopAsync(_ => true), value => closed = value);
            Assert.That(popup.State, Is.EqualTo(UIState.Closed));
            yield return _fixture.Wait(_fixture.Service.TryCloseTopAsync(h => h.Equals(typeof(UIThirdWindow).TypeHandle)), value => closed = value);
            Assert.That(closed, Is.False);
            yield return _fixture.Wait(_fixture.Service.TryCloseTopAsync(null, force: true), value => closed = value);
            Assert.That(closed, Is.True);
            Assert.That(probe.State, Is.EqualTo(UIState.Destroyed));
            yield return _fixture.Wait(_fixture.Service.TryCloseTopAsync(null), value => closed = value);
            Assert.That(closed, Is.False);
        }

        [Test]
        public void BlockShowsRetimesAndForceExitHides()
        {
            var info = new UIServiceDebugInfo();
            _fixture.Service.SetUIBlock(10f);
            Debug.FillServiceDebugInfo(info);
            Assert.That(info.BlockActive, Is.True);
            Assert.That(info.BlockRemaining, Is.GreaterThan(9f));
            _fixture.Service.SetUIBlock(20f);
            Debug.FillServiceDebugInfo(info);
            Assert.That(info.BlockRemaining, Is.GreaterThan(19f));
            _fixture.Service.ForceExitBlock();
            Debug.FillServiceDebugInfo(info);
            Assert.That(info.BlockActive, Is.False);
            Assert.That(info.BlockRemaining, Is.Zero);
        }

        [Test]
        public void GetLayerReturnsTheLayerRoot()
        {
            RectTransform layer = _fixture.Service.GetLayer(UILayer.UI);
            Assert.That(layer, Is.Not.Null);
            Assert.That(_fixture.Open().Holder.transform.parent, Is.SameAs(layer));
            Assert.That(_fixture.Service.ShowUISync<UIPopupWindow>().Holder.transform.parent, Is.SameAs(_fixture.Service.GetLayer(UILayer.Popup)));
        }

        [UnityTest]
        public IEnumerator ShowByNameAndByHandleReachTheSameWindow()
        {
            UIWindow byName = null, byHandle = null;
            yield return _fixture.Wait(_fixture.Service.ShowUI(typeof(UIProbeWindow).FullName), value => byName = value);
            yield return _fixture.Wait(_fixture.Service.ShowUI(typeof(UIProbeWindow).TypeHandle, "handle"), value => byHandle = value);
            Assert.That(byName, Is.InstanceOf<UIProbeWindow>());
            Assert.That(byHandle, Is.SameAs(byName));
            Assert.That(((UIProbeWindow)byName).Argument, Is.EqualTo("handle"));
            _fixture.Service.CloseUI(typeof(UIProbeWindow).TypeHandle);
            Assert.That(byName.State, Is.EqualTo(UIState.Closed));
        }

        [UnityTest]
        public IEnumerator ShowWithInvalidTypesReturnsNull()
        {
            UIWindow result = null;
            LogAssert.Expect(LogType.Error, new Regex("Unknown UI type"));
            yield return _fixture.Wait(_fixture.Service.ShowUI("No.Such.Window"), value => result = value);
            Assert.That(result, Is.Null);
            LogAssert.Expect(LogType.Error, new Regex("must be a window"));
            yield return _fixture.Wait(_fixture.Service.ShowUI(typeof(UIProbeWidget).FullName), value => result = value);
            Assert.That(result, Is.Null);
            LogAssert.Expect(LogType.Error, new Regex("Unknown UI type handle"));
            yield return _fixture.Wait(_fixture.Service.ShowUI(default(RuntimeTypeHandle)), value => result = value);
            Assert.That(result, Is.Null);
        }

        [Test]
        public void ShowWithAnAlreadyCancelledTokenDoesNotLoad()
        {
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            Assert.That(_fixture.Service.ShowUI<UIProbeWindow>(cancellation.Token).GetAwaiter().GetResult(), Is.Null);
            Assert.That(_fixture.Loader.Loads, Is.Zero);
            Assert.That(_fixture.Service.GetUI<UIProbeWindow>(), Is.Null);
        }

        [UnityTest]
        public IEnumerator QueriesReflectEveryState()
        {
            _fixture.Loader.Deferred = true;
            UniTask<UIProbeWindow> show = _fixture.Service.ShowUI<UIProbeWindow>();
            AssertQueries(open: false, window: null);
            _fixture.Loader.Deliver();
            UIProbeWindow window = null;
            yield return _fixture.Wait(show, value => window = value);
            AssertQueries(open: true, window: window);
            UIGateTransition gate = _fixture.Gate(window);
            _fixture.Service.CloseUI<UIProbeWindow>();
            AssertQueries(open: false, window: null);
            _fixture.Open();
            Assert.That(window.State, Is.EqualTo(UIState.Opening));
            AssertQueries(open: true, window: window);
            gate.Finish();
            _fixture.Service.CloseUI<UIProbeWindow>();
            gate.Finish();
            Assert.That(window.State, Is.EqualTo(UIState.Closed));
            AssertQueries(open: false, window: window);
            _fixture.Service.CloseUI<UIProbeWindow>(force: true);
            AssertQueries(open: false, window: null);
        }

        [UnityTest]
        public IEnumerator PreloadInitializesWithoutOpeningAndIsReusedByTheFirstOpen()
        {
            bool preloaded = false;
            yield return _fixture.Wait(_fixture.Service.PreloadUIAsync<UIProbeWindow>(), value => preloaded = value);
            Assert.That(preloaded, Is.True);
            UIProbeWindow window = _fixture.Service.GetUI<UIProbeWindow>();
            Assert.That(window, Is.Not.Null);
            Assert.That(window.State, Is.EqualTo(UIState.Closed));
            Assert.That(window.Visible, Is.False);
            Assert.That(window.LayerIndex, Is.LessThan(0));
            Assert.That(window.Initializes, Is.EqualTo(1));
            Assert.That(window.Opens, Is.Zero);
            Assert.That(_fixture.Service.IsOpen<UIProbeWindow>(), Is.False);
            _fixture.Verify();

            yield return _fixture.Wait(_fixture.Service.PreloadUIAsync(typeof(UIProbeWindow).TypeHandle), value => preloaded = value);
            Assert.That(preloaded, Is.True);
            Assert.That(_fixture.Loader.Loads, Is.EqualTo(1));

            UIProbeWindow shown = null;
            yield return _fixture.Wait(_fixture.Service.ShowUI<UIProbeWindow>("arg"), value => shown = value);
            Assert.That(shown, Is.SameAs(window));
            Assert.That(_fixture.Loader.Loads, Is.EqualTo(1));
            Assert.That(window.Initializes, Is.EqualTo(1));
            Assert.That(window.Opens, Is.EqualTo(1));
            Assert.That(window.Argument, Is.EqualTo("arg"));
            _fixture.Verify();

            yield return _fixture.Wait(_fixture.Service.PreloadUIAsync<UIProbeWindow>(), value => preloaded = value);
            Assert.That(preloaded, Is.True);
            Assert.That(window.State, Is.EqualTo(UIState.Opened), "Preloading an open window must not touch it.");
        }

        [Test]
        public void PreloadedWindowIgnoresCacheTimeUntilItsFirstOpen()
        {
            Assert.That(_fixture.Service.PreloadUIAsync<UIZeroCacheWindow>().GetAwaiter().GetResult(), Is.True);
            UIZeroCacheWindow window = _fixture.Service.GetUI<UIZeroCacheWindow>();
            Assert.That(window, Is.Not.Null);
            _fixture.Service.CloseUI<UIZeroCacheWindow>();
            Assert.That(window.State, Is.EqualTo(UIState.Closed), "A non-forced close leaves a preloaded window alone.");
            Assert.That(_fixture.Service.ShowUISync<UIZeroCacheWindow>(), Is.SameAs(window));
            _fixture.Service.CloseUI<UIZeroCacheWindow>(snap: true);
            Assert.That(window.State, Is.EqualTo(UIState.Destroyed), "After the first open CacheTime applies again.");
            Assert.That(window.Destroys, Is.EqualTo(1));
            Assert.That(_fixture.Service.GetUI<UIZeroCacheWindow>(), Is.Null);
        }

        [Test]
        public void ForcedCloseReleasesAPreloadedWindow()
        {
            Assert.That(_fixture.Service.PreloadUIAsync<UISecondWindow>().GetAwaiter().GetResult(), Is.True);
            UISecondWindow window = _fixture.Service.GetUI<UISecondWindow>();
            _fixture.Service.CloseUI<UISecondWindow>(force: true);
            Assert.That(window.State, Is.EqualTo(UIState.Destroyed));
            Assert.That(_fixture.Service.GetUI<UISecondWindow>(), Is.Null);
            _fixture.Verify();
        }

        [UnityTest]
        public IEnumerator ShowDuringPreloadOpensOnceTheLoadCompletes()
        {
            _fixture.Loader.Deferred = true;
            UniTask<bool> preload = _fixture.Service.PreloadUIAsync<UIProbeWindow>();
            UniTask<UIProbeWindow> show = _fixture.Service.ShowUI<UIProbeWindow>("arg");
            LogAssert.Expect(LogType.Warning, new Regex("is loading asynchronously"));
            Assert.That(_fixture.Service.ShowUISync<UIProbeWindow>(), Is.Null);
            Assert.That(_fixture.Loader.Loads, Is.EqualTo(1));
            _fixture.Loader.Deliver();
            bool preloaded = false;
            UIProbeWindow window = null;
            yield return _fixture.Wait(preload, value => preloaded = value);
            yield return _fixture.Wait(show, value => window = value);
            Assert.That(preloaded, Is.True);
            Assert.That(window, Is.Not.Null);
            Assert.That(window.State, Is.EqualTo(UIState.Opened));
            Assert.That(window.Argument, Is.EqualTo("arg"));
            Assert.That(window.Initializes, Is.EqualTo(1));
            Assert.That(window.Opens, Is.EqualTo(1));
            _fixture.Verify();
        }

        [UnityTest]
        public IEnumerator ClosingDuringPreloadCancelsTheLoad()
        {
            _fixture.Loader.Deferred = true;
            UniTask<bool> preload = _fixture.Service.PreloadUIAsync<UIProbeWindow>();
            _fixture.Service.CloseUI<UIProbeWindow>();
            bool preloaded = true;
            yield return _fixture.Wait(preload, value => preloaded = value);
            Assert.That(preloaded, Is.False);
            Assert.That(_fixture.Service.GetUI<UIProbeWindow>(), Is.Null);
            _fixture.Verify();
        }

        [UnityTest]
        public IEnumerator CancellingAPreloadWaitKeepsTheLoadRunning()
        {
            _fixture.Loader.Deferred = true;
            using var cancellation = new CancellationTokenSource();
            UniTask<bool> cancelled = _fixture.Service.PreloadUIAsync<UIProbeWindow>(cancellation.Token);
            UniTask<bool> other = _fixture.Service.PreloadUIAsync<UIProbeWindow>();
            cancellation.Cancel();
            bool result = true;
            yield return _fixture.Wait(cancelled, value => result = value);
            Assert.That(result, Is.False);
            _fixture.Loader.Deliver();
            yield return _fixture.Wait(other, value => result = value);
            Assert.That(result, Is.True);
            Assert.That(_fixture.Service.GetUI<UIProbeWindow>().State, Is.EqualTo(UIState.Closed));
        }

        [Test]
        public void PreloadRejectsInvalidRequestsWithoutLoading()
        {
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            Assert.That(_fixture.Service.PreloadUIAsync<UIProbeWindow>(cancellation.Token).GetAwaiter().GetResult(), Is.False);
            LogAssert.Expect(LogType.Error, new Regex("Unknown UI type handle"));
            Assert.That(_fixture.Service.PreloadUIAsync(default(RuntimeTypeHandle)).GetAwaiter().GetResult(), Is.False);
            LogAssert.Expect(LogType.Error, new Regex("must be a window"));
            Assert.That(_fixture.Service.PreloadUIAsync(typeof(UIProbeWidget).TypeHandle).GetAwaiter().GetResult(), Is.False);
            Assert.That(_fixture.Loader.Loads, Is.Zero);
        }

        [Test]
        public void FailedPreloadReturnsFalse()
        {
            _fixture.Loader.Fail = true;
            LogAssert.Expect(LogType.Error, new Regex("could not be loaded"));
            Assert.That(_fixture.Service.PreloadUIAsync<UIProbeWindow>().GetAwaiter().GetResult(), Is.False);
            Assert.That(_fixture.Service.GetUI<UIProbeWindow>(), Is.Null);
        }

        private void AssertQueries(bool open, UIProbeWindow window)
        {
            Assert.That(_fixture.Service.IsOpen<UIProbeWindow>(), Is.EqualTo(open));
            Assert.That(_fixture.Service.IsOpen(typeof(UIProbeWindow).TypeHandle), Is.EqualTo(open));
            Assert.That(_fixture.Service.GetUI<UIProbeWindow>(), Is.SameAs(window));
        }

        [UnityTest]
        public IEnumerator WidgetByTypeNameIsCreatedAndWindowTypeIsRejected()
        {
            UIProbeWindow window = _fixture.Open();
            UIWidget widget = window.CreateByName(typeof(UIProbeWidget).FullName);
            Assert.That(widget, Is.InstanceOf<UIProbeWidget>());
            Assert.That(widget.State, Is.EqualTo(UIState.Opened));
            UIWidget loaded = null;
            yield return _fixture.Wait(window.CreateByNameAsync(typeof(UISecondWidget).FullName), value => loaded = value);
            Assert.That(loaded, Is.InstanceOf<UISecondWidget>());
            LogAssert.Expect(LogType.Error, new Regex("must be a Widget"));
            Assert.That(window.CreateByName(typeof(UISecondWindow).FullName), Is.Null);
        }

        [Test]
        public void DestroyCancellationTokenIsCancelledOnDestroy()
        {
            UIProbeWindow window = _fixture.Open();
            CancellationToken token = window.DestroyCancellationToken;
            bool cancelled = false;
            token.Register(() => cancelled = true);
            Assert.That(token.IsCancellationRequested, Is.False);
            _fixture.Service.CloseUI<UIProbeWindow>(force: true);
            Assert.That(cancelled, Is.True);
            Assert.That(window.DestroyCancellationToken.IsCancellationRequested, Is.True);
        }

        [Test]
        public void SetTransitionNullRestoresTheSerializedDefault()
        {
            UIProbeWindow window = _fixture.Open();
            var preset = window.Holder.gameObject.AddComponent<UIPresetTransition>();
            typeof(UIHolderObjectBase).GetField("_defaultTransition", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(window.Holder, preset);
            Assert.That(window.Holder.UITransition, Is.SameAs(preset));
            UIGateTransition gate = _fixture.Gate(window);
            Assert.That(window.Holder.UITransition, Is.SameAs(gate));
            window.Holder.SetTransition(null);
            Assert.That(window.Holder.UITransition, Is.SameAs(preset));
        }

        [Test]
        public void ConstructorRejectsRootsWithoutCanvasOrCamera()
        {
            var noCanvas = new GameObject("NoCanvas");
            var noCamera = new GameObject("NoCamera", typeof(RectTransform), typeof(Canvas));
            try
            {
                Assert.That(() => new UIService(noCanvas.transform, _fixture.Timer),
                    Throws.InvalidOperationException.With.Message.Contains("must contain a Canvas"));
                Assert.That(() => new UIService(noCamera.transform, _fixture.Timer),
                    Throws.InvalidOperationException.With.Message.Contains("worldCamera"));
            }
            finally
            {
                Object.DestroyImmediate(noCanvas);
                Object.DestroyImmediate(noCamera);
            }
        }
    }
}
#endif
