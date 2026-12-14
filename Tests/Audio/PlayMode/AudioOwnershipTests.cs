using System;
using System.Collections;
using AlicizaX.Audio.Runtime;
using Cysharp.Threading.Tasks;
using AudioType = AlicizaX.Audio.Runtime.AudioType;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace AlicizaX.Audio.Tests
{
    public sealed class AudioOwnershipTests : AudioTestBase
    {
        [UnityTest]
        public IEnumerator SharedClipRetainsExactlyOneResourceLease()
        {
            using var f = new AudioFixture(4, voices: 32);
            f.Clip("a");
            var handles = new AudioHandle[32];
            for (int i = 0; i < handles.Length; i++) handles[i] = f.Play(AudioPlayDesc.Address(AudioType.Sound, "a").Looping());
            Assert.That(f.Entry("a").RefCount, Is.EqualTo(32));
            Assert.That(f.Resources.Info("a").RefCount, Is.EqualTo(1));
            Assert.That(f.Audio.Unload("a", true), Is.False);
            f.Audio.ClearCache(true);
            Assert.That(f.Loader.LiveHandles, Is.EqualTo(1));
            foreach (AudioHandle handle in handles) Assert.That(f.Audio.Stop(handle), Is.True);
            f.CheckIdle();
            f.Audio.ClearCache(true);
            Assert.That(f.Loader.LiveHandles, Is.Zero);
            yield return null;
        }

        [UnityTest]
        public IEnumerator CancelledLoadCannotCompleteIntoReusedEntry()
        {
            using var f = new AudioFixture(1);
            f.Clip("old"); var expected = f.Clip("new");
            f.Loader.CompleteImmediately = false;
            AudioHandle old = f.Play(AudioPlayDesc.Address(AudioType.Sound, "old").Looping().LoadAsync());
            f.Audio.Stop(old);
            AudioHandle current = f.Play(AudioPlayDesc.Address(AudioType.Sound, "new").Looping().LoadAsync());
            f.Loader.Complete("old");
            yield return AudioFixture.Frames();
            var entry = f.Entry("new");
            Assert.That(entry, Is.Not.Null);
            Assert.That(entry.Loading, Is.True, "Old completion must not finish the new address.");
            f.Loader.Complete("new");
            yield return AudioFixture.Frames();
            Assert.That(f.Entry("new").Clip, Is.SameAs(expected));
            Assert.That(f.IsPlaying(current), Is.True);
            f.Audio.Master.StopAll();
        }

        [UnityTest]
        public IEnumerator LastCancellationReleasesBackendWithoutWaitingForCompletion()
        {
            using var f = new AudioFixture();
            f.Clip("a"); f.Loader.CompleteImmediately = false;
            AudioHandle handle = f.Play(AudioPlayDesc.Address(AudioType.Sound, "a").Looping().LoadAsync());
            f.Audio.Stop(handle);
            yield return AudioFixture.Frames();
            Assert.That(f.Loader.LiveHandles, Is.Zero);
            Assert.That(f.ClipCount, Is.Zero);
        }

        [UnityTest]
        public IEnumerator AsyncSingleFlightSurvivesPartialCancellation()
        {
            using var f = new AudioFixture(4, voices: 64);
            f.Clip("a"); f.Loader.CompleteImmediately = false;
            var handles = new AudioHandle[64];
            for (int i = 0; i < handles.Length; i++) handles[i] = f.Play(AudioPlayDesc.Address(AudioType.Sound, "a").Looping().LoadAsync());
            for (int i = 0; i < 32; i++) f.Audio.Stop(handles[i]);
            Assert.That(f.Loader.Loads, Is.EqualTo(1));
            Assert.That(f.Entry("a").CountPending(), Is.EqualTo(32));
            f.Loader.Complete("a");
            yield return AudioFixture.Frames();
            Assert.That(f.Entry("a").RefCount, Is.EqualTo(32));
            f.Audio.Master.StopAll();
            f.CheckIdle();
        }

        [UnityTest]
        public IEnumerator DestroyedFollowTargetReleasesLoopAndLease()
        {
            using var f = new AudioFixture();
            f.Clip("a");
            var target = f.Resources.Keep(new GameObject("target"));
            AudioHandle handle = f.Play(AudioPlayDesc.Address(AudioType.Ambient, "a").Follow(target.transform, Vector3.zero).Looping());
            Object.Destroy(target);
            yield return null;
            f.Tick();
            Assert.That(f.IsPlaying(handle), Is.False);
            f.CheckIdle();
        }

        [UnityTest]
        public IEnumerator DestroyedSourceReleasesLoopAndLease()
        {
            using var f = new AudioFixture();
            f.Clip("a");
            AudioHandle handle = f.Play(AudioPlayDesc.Address(AudioType.Sound, "a").Looping());
            Object.Destroy(f.Source(handle).gameObject);
            yield return null;
            f.Tick();
            Assert.That(f.IsPlaying(handle), Is.False);
            f.CheckIdle();
        }

        [UnityTest]
        public IEnumerator ReinitializationDoesNotReuseLiveHandleIdentity()
        {
            using var f = new AudioFixture();
            var clip = f.Clip("a");
            AudioHandle old = f.Play(AudioPlayDesc.Clip(AudioType.Sound, clip).Looping());
            f.Reinitialize();
            AudioHandle current = f.Play(AudioPlayDesc.Clip(AudioType.Sound, clip).Looping());
            Assert.That(current, Is.Not.EqualTo(old));
            Assert.That(f.Audio.Stop(old), Is.False);
            Assert.That(f.IsPlaying(current), Is.True);
            yield return null;
        }

        [UnityTest]
        public IEnumerator ShutdownCompletesPendingPreloadsOnceAndRejectsReentry()
        {
            using var f = new AudioFixture();
            f.Clip("a"); f.Loader.CompleteImmediately = false;
            int calls = 0;
            bool reentryRejected = false;
            IAudioService audio = f.Audio;
            Reenter(audio.PreloadAsync("a", AudioCachePolicy.Pin)).Forget();
            AppServices.Unregister(f.Audio);
            Assert.That(calls, Is.EqualTo(1));
            Assert.That(reentryRejected, Is.True);
            yield return AudioFixture.Frames();
            Assert.That(f.Loader.LiveHandles, Is.Zero);

            async UniTaskVoid Reenter(UniTask<bool> task)
            {
                bool success = await task;
                calls++;
                reentryRejected = !success && !audio.Preload("a");
            }
        }

        [UnityTest]
        public IEnumerator DefaultPolicyIsAppliedToOrdinaryPlayback()
        {
            using var f = new AudioFixture(policy: AudioCachePolicy.None);
            f.Clip("a");
            AudioHandle handle = f.Play(AudioPlayDesc.Address(AudioType.Sound, "a").Looping());
            f.Audio.Stop(handle);
            Assert.That(f.ClipCount, Is.Zero);
            Assert.That(f.Loader.LiveHandles, Is.Zero);
            yield return null;
        }

        [UnityTest]
        public IEnumerator FailedAsyncLoadFreesAgentsAndInvokesAllWaiters()
        {
            using var f = new AudioFixture();
            f.Clip("a"); f.Loader.CompleteImmediately = false;
            AudioHandle handle = f.Play(AudioPlayDesc.Address(AudioType.Sound, "a").Looping().LoadAsync());
            var waiter = f.Audio.PreloadAsync("a", AudioCachePolicy.Ttl);
            f.Loader.Complete("a", false);
            yield return AudioFixture.Frames();
            Assert.That(waiter.Status, Is.EqualTo(UniTaskStatus.Succeeded));
            Assert.That(waiter.GetAwaiter().GetResult(), Is.False);
            Assert.That(f.IsPlaying(handle), Is.False);
            Assert.That(f.ClipCount, Is.Zero);
            f.CheckIdle();
        }
    }
}
