using System;
using System.Collections;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using AlicizaX.Audio.Runtime;
using Cysharp.Threading.Tasks;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using AudioType = AlicizaX.Audio.Runtime.AudioType;

namespace AlicizaX.Audio.Tests
{
    public sealed class AudioServiceLifecycleTests : AudioTestBase
    {
        [UnityTest]
        public IEnumerator DisposingDestroysOnlyTheServiceHierarchyAndKeepsTheBorrowedRoot()
        {
            using var f = new AudioFixture(initialVoices: 2);
            var previous = new Transform[f.Root.transform.childCount];
            for (int i = 0; i < previous.Length; i++) previous[i] = f.Root.transform.GetChild(i);
            Assert.That(previous.Length, Is.EqualTo(AudioTypes.Count));
            Assert.That(f.Audio.InstanceRoot, Is.SameAs(f.Root.transform));
            f.Reinitialize();
            yield return null;
            foreach (var root in previous) Assert.That(root == null, Is.True);
            Assert.That(f.Root != null, Is.True);
            Assert.That(f.Root.transform.childCount, Is.EqualTo(AudioTypes.Count));
            f.Shutdown();
            yield return null;
            Assert.That(f.Root != null, Is.True);
            Assert.That(f.Root.transform.childCount, Is.Zero);
        }

        [UnityTest]
        public IEnumerator ReinitializeWavesDoNotAccumulateSourcesOrRoots()
        {
            using var f = new AudioFixture(voices: 16, initialVoices: 2);
            var clip = f.Clip("a");
            for (int wave = 0; wave < 32; wave++)
            {
                for (int i = 0; i < 16; i++) f.Play(AudioPlayDesc.Clip(AudioType.Sound, clip).Looping());
                f.Reinitialize();
                yield return null;
                Assert.That(f.Root.transform.childCount, Is.EqualTo(AudioTypes.Count));
                Assert.That(f.Root.GetComponentsInChildren<AudioSource>(true).Length, Is.EqualTo(10));
                f.CheckIdle();
            }
        }

        [UnityTest]
        public IEnumerator DuplicateComponentRegistrationRollsBackItsPrivateHierarchy()
        {
            using var f = new AudioFixture();
            var clip = f.Clip("a");
            AudioHandle handle = f.Play(AudioPlayDesc.Clip(AudioType.Music, clip).Looping());
            var host = f.Resources.Keep(new GameObject("duplicate-audio"));
            host.SetActive(false);
            var component = host.AddComponent<AudioComponent>();
            AudioFixture.Set(component, "m_AudioMixer", f.Mixer);
            AudioFixture.Set(component, "m_AudioListener", f.Listener);
            AudioFixture.Set(component, "m_AudioGroupConfigs", f.Groups);
            LogAssert.Expect(LogType.Exception, new Regex("InvalidOperationException: Contract .* is already bound to"));
            host.SetActive(true);
            yield return null;
            Assert.That(host.transform.childCount, Is.Zero);
            Assert.That(f.IsPlaying(handle), Is.True);
            Assert.That(AppServices.Require<IAudioService>(), Is.SameAs(f.Audio));
        }

        [UnityTest]
        public IEnumerator ShutdownReentryFromCancellationCallbackDoesNotRepeatCleanup()
        {
            using var f = new AudioFixture();
            f.Clip("a"); f.Clip("b"); f.Loader.CompleteImmediately = false;
            int failures = 0;
            ShutdownAgain(f.Audio.PreloadAsync("a", AudioCachePolicy.Pin)).Forget();
            CountFailure(f.Audio.PreloadAsync("b", AudioCachePolicy.Pin)).Forget();
            f.Shutdown();
            Assert.That(failures, Is.EqualTo(2));
            yield return AudioFixture.Frames();
            Assert.That(f.Loader.LiveHandles, Is.Zero);

            async UniTaskVoid ShutdownAgain(UniTask<bool> task)
            {
                if (await task) return;
                f.Shutdown();
                failures++;
            }

            async UniTaskVoid CountFailure(UniTask<bool> task)
            {
                if (!await task) failures++;
            }
        }

        [UnityTest]
        public IEnumerator ShutdownCallbackCanClearRemainingIdleCache()
        {
            using var f = new AudioFixture();
            f.Clip("pending"); f.Clip("idle"); f.Clip("last");
            f.Loader.CompleteImmediately = false;
            int failures = 0;
            IAudioService audio = f.Audio;
            ClearOnFailure(audio.PreloadAsync("pending", AudioCachePolicy.Pin)).Forget();
            f.Loader.CompleteImmediately = true;
            Assert.That(audio.Preload("idle", AudioCachePolicy.Ttl), Is.True);
            f.Loader.CompleteImmediately = false;
            CountFailure(audio.PreloadAsync("last", AudioCachePolicy.Pin)).Forget();
            f.Shutdown();
            Assert.That(failures, Is.EqualTo(2));
            Assert.That(f.ClipCount, Is.Zero);
            yield return AudioFixture.Frames();
            Assert.That(f.Loader.LiveHandles, Is.Zero);

            async UniTaskVoid ClearOnFailure(UniTask<bool> task)
            {
                if (await task) return;
                audio.ClearCache(true);
                failures++;
            }

            async UniTaskVoid CountFailure(UniTask<bool> task)
            {
                if (!await task) failures++;
            }
        }

        [UnityTest]
        public IEnumerator LowMemoryCannotEvictPlayingOrPendingResources()
        {
            using var f = new AudioFixture();
            f.Clip("playing"); f.Clip("pending");
            AudioHandle handle = f.Play(AudioPlayDesc.Address(AudioType.Sound, "playing").Looping());
            f.Loader.CompleteImmediately = false;
            var pending = f.Audio.PreloadAsync("pending", AudioCachePolicy.Ttl);
            AudioFixture.Call(f.Audio, "OnLowMemory");
            Assert.That(f.IsPlaying(handle), Is.True);
            Assert.That(f.ClipCount, Is.EqualTo(2));
            f.Loader.Complete("pending");
            yield return AudioFixture.Frames();
            Assert.That(pending.GetAwaiter().GetResult(), Is.True);
            f.Audio.Stop(handle);
            AudioFixture.Call(f.Audio, "OnLowMemory");
            Assert.That(f.Loader.LiveHandles, Is.Zero);
        }

        [UnityTest]
        public IEnumerator CancellationCallbackObservesDetachedEntryOwnership()
        {
            using var f = new AudioFixture();
            f.Clip("a"); f.Loader.CompleteImmediately = false;
            AudioHandle handle = f.Play(AudioPlayDesc.Address(AudioType.Sound, "a").Looping().LoadAsync());
            var entry = f.Entry("a");
            bool detached = false;
            ulong version = entry.Version;
            using var registration = entry.Cancellation.Token.Register(() => detached = entry.Version != version && f.ClipCount == 0);
            f.Audio.Stop(handle);
            Assert.That(detached, Is.True);
            yield return AudioFixture.Frames();
            Assert.That(f.Loader.LiveHandles, Is.Zero);
        }

        [UnityTest]
        public IEnumerator DisabledAudioSourceReleasesItsLoopReference()
        {
            using var f = new AudioFixture();
            f.Clip("a");
            AudioHandle handle = f.Play(AudioPlayDesc.Address(AudioType.Sound, "a").Looping());
            f.Source(handle).enabled = false;
            f.Tick();
            Assert.That(f.IsPlaying(handle), Is.False);
            f.CheckIdle();
            yield return null;
        }

        [UnityTest]
        public IEnumerator DisabledSourceCanBeUsedByTheNextPlayback()
        {
            using var f = new AudioFixture(voices: 1);
            f.Clip("a");
            AudioHandle old = f.Play(AudioPlayDesc.Address(AudioType.Sound, "a").Looping());
            var source = f.Source(old);
            source.enabled = false;
            f.Tick();
            Assert.That(f.IsPlaying(old), Is.False);
            AudioHandle next = f.Play(AudioPlayDesc.Address(AudioType.Sound, "a").Looping());
            Assert.That(source.enabled, Is.True);
            f.Tick();
            Assert.That(f.IsPlaying(next), Is.True);
            f.CheckOwnership();
            yield return null;
        }

        [UnityTest]
        public IEnumerator DestroyedSourcesDoNotPoisonCapacityOrAccumulateEmptyObjects()
        {
            using var f = new AudioFixture(voices: 1);
            f.Clip("a");
            for (int wave = 0; wave < 12; wave++)
            {
                AudioHandle old = f.Play(AudioPlayDesc.Address(AudioType.Sound, "a").Looping());
                var source = f.Source(old);
                UnityEngine.Object.Destroy((wave & 1) == 0 ? (UnityEngine.Object)source : source.gameObject);
                yield return null;
                f.Tick();
                Assert.That(f.IsPlaying(old), Is.False);
                AudioHandle next = f.Play(AudioPlayDesc.Address(AudioType.Sound, "a").Looping());
                Assert.That(f.Source(next), Is.Not.Null);
                yield return null;
                f.CheckActive(AudioType.Sound, 1, 1);
                f.CheckOwnership();
                Assert.That(f.Root.GetComponentsInChildren<Transform>(true).Length, Is.EqualTo(7));
                f.Audio.Stop(next);
            }
        }

        [UnityTest]
        public IEnumerator FinishedClipDoesNotRetainAReferenceUntilLongFadeInCompletes()
        {
            using var f = new AudioFixture();
            f.Clip("short", 0.04f);
            AudioHandle handle = f.Play(AudioPlayDesc.Address(AudioType.Sound, "short").WithFade(60).WithCache(AudioCachePolicy.None));
            yield return new WaitForSecondsRealtime(0.15f);
            f.Tick(0.15f);
            Assert.That(f.IsPlaying(handle), Is.False);
            Assert.That(f.Loader.LiveHandles, Is.Zero);
            f.CheckOwnership();
        }

        [UnityTest]
        public IEnumerator ShutdownRemovesEventAndPoolRootsKeepingServiceAlive()
        {
            WeakReference reference = CreateReleasedService();
            yield return AudioFixture.Frames();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Assert.That(reference.IsAlive, Is.False, "Service retained by event, async operation, or pooled object after shutdown.");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference CreateReleasedService()
        {
            using var f = new AudioFixture();
            f.Clip("a"); f.Loader.CompleteImmediately = false;
            f.Play(AudioPlayDesc.Address(AudioType.Sound, "a").Looping().LoadAsync());
            return new WeakReference(f.Audio);
        }
    }
}
