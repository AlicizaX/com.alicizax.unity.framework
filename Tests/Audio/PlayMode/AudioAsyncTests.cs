using System;
using System.Collections;
using System.Text.RegularExpressions;
using System.Threading;
using AlicizaX.Audio.Runtime;
using Cysharp.Threading.Tasks;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using AudioType = AlicizaX.Audio.Runtime.AudioType;

namespace AlicizaX.Audio.Tests
{
    public sealed class AudioAsyncTests : AudioTestBase
    {
        [UnityTest]
        public IEnumerator ThrowingPreloadContinuationDoesNotSuppressOtherWaiters()
        {
            using var f = new AudioFixture();
            f.Clip("a"); f.Loader.CompleteImmediately = false;
            int calls = 0;
            ThrowAfter(f.Audio.PreloadAsync("a", AudioCachePolicy.Ttl)).Forget();
            for (int i = 0; i < 32; i++) CountSuccess(f.Audio.PreloadAsync("a", AudioCachePolicy.Ttl)).Forget();
            LogAssert.Expect(LogType.Exception, new Regex("InvalidOperationException: preload continuation failure"));
            f.Loader.Complete("a");
            yield return AudioFixture.Frames();
            Assert.That(calls, Is.EqualTo(32));
            Assert.That(f.Entry("a").CountPending(), Is.Zero);

            async UniTaskVoid ThrowAfter(UniTask<bool> task)
            {
                await task;
                throw new InvalidOperationException("preload continuation failure");
            }

            async UniTaskVoid CountSuccess(UniTask<bool> task)
            {
                if (await task) calls++;
            }
        }

        [UnityTest]
        public IEnumerator CallbackCanClearCacheAndReinitializeWithoutInvalidatingDelivery()
        {
            using var f = new AudioFixture();
            f.Clip("a"); f.Clip("b"); f.Loader.CompleteImmediately = false;
            int calls = 0;
            bool reentered = false;
            ClearAndReinitialize(f.Audio.PreloadAsync("a", AudioCachePolicy.Ttl)).Forget();
            Count(f.Audio.PreloadAsync("a", AudioCachePolicy.Ttl)).Forget();
            f.Loader.Complete("a");
            yield return AudioFixture.Frames();
            Assert.That(calls, Is.EqualTo(2));
            Assert.That(reentered, Is.True);
            Assert.That(f.Entry("a"), Is.Null);
            Assert.That(f.Entry("b"), Is.Not.Null);
            f.CheckCache();

            // 续体在完成时同步执行：重入缓存甚至重建服务，都不能影响其余等待者
            async UniTaskVoid ClearAndReinitialize(UniTask<bool> task)
            {
                if (!await task) return;
                f.Audio.ClearCache(true);
                f.Reinitialize();
                reentered = f.Audio.Preload("b");
                calls++;
            }

            async UniTaskVoid Count(UniTask<bool> task)
            {
                if (await task) calls++;
            }
        }

        [UnityTest]
        public IEnumerator AsyncLoaderExceptionCompletesFailureAndPermitsRetry()
        {
            using var f = new AudioFixture(1);
            f.Clip("a"); f.Loader.ThrowOnLoad = true;
            LogAssert.Expect(LogType.Exception, new Regex("InvalidOperationException: controlled load failure"));
            var task = f.Audio.PreloadAsync("a", AudioCachePolicy.Pin);
            yield return AudioFixture.Frames();
            Assert.That(task.Status, Is.EqualTo(UniTaskStatus.Succeeded));
            Assert.That(task.GetAwaiter().GetResult(), Is.False);
            Assert.That(f.ClipCount, Is.Zero);
            f.Loader.ThrowOnLoad = false;
            Assert.That(f.Audio.Preload("a"), Is.True);
        }

        [UnityTest]
        public IEnumerator SyncAndAsyncWaitersJoinOneLoadAcrossCategories()
        {
            using var f = new AudioFixture();
            f.Clip("a"); f.Loader.CompleteImmediately = false;
            AudioHandle sound = f.Play(AudioPlayDesc.Address(AudioType.Sound, "a").Looping().LoadAsync());
            AudioHandle music = f.Play(AudioPlayDesc.Address(AudioType.Music, "a").Looping());
            Assert.That(f.Audio.GetState(sound), Is.EqualTo(AudioPlaybackState.Loading));
            Assert.That(f.Audio.GetState(music), Is.EqualTo(AudioPlaybackState.Loading));
            Assert.That(f.Audio.Preload("a"), Is.False);
            Assert.That(f.Audio.Unload("a", true), Is.False);
            f.Audio.ClearCache(true);
            Assert.That(f.Loader.Loads, Is.EqualTo(1));
            f.Loader.Complete("a");
            yield return AudioFixture.Frames();
            Assert.That(f.Entry("a").RefCount, Is.EqualTo(2));
            Assert.That(f.Audio.GetState(sound), Is.EqualTo(AudioPlaybackState.Playing));
            f.Audio.Stop(sound); f.Audio.Stop(music);
            f.CheckIdle();
        }

        [UnityTest]
        public IEnumerator PinSurvivesLastPlayerCancellationUntilExplicitUnload()
        {
            using var f = new AudioFixture();
            f.Clip("a"); f.Loader.CompleteImmediately = false;
            AudioHandle handle = f.Play(AudioPlayDesc.Address(AudioType.Sound, "a").Looping().LoadAsync().WithCache(AudioCachePolicy.Pin));
            f.Audio.Stop(handle);
            f.Loader.Complete("a");
            yield return AudioFixture.Frames();
            Assert.That(f.Entry("a").IsLoaded, Is.True);
            Assert.That(f.Entry("a").RefCount, Is.Zero);
            Assert.That(f.Audio.Unload("a"), Is.True);
            Assert.That(f.Loader.LiveHandles, Is.Zero);
        }

        [UnityTest]
        public IEnumerator ReinitializeCancelsOldWaiterWhileSharedLoadServesNewRequest()
        {
            using var f = new AudioFixture(1);
            f.Clip("a"); f.Loader.CompleteImmediately = false;
            var oldTask = f.Audio.PreloadAsync("a", AudioCachePolicy.Pin);
            var oldRequest = f.Loader.RequestFor("a");
            f.Reinitialize();
            Assert.That(oldTask.Status, Is.EqualTo(UniTaskStatus.Succeeded), "Service disposal ends pending preloads.");
            Assert.That(oldTask.GetAwaiter().GetResult(), Is.False);
            var newTask = f.Audio.PreloadAsync("a", AudioCachePolicy.Pin);
            var newRequest = f.Loader.RequestFor("a");
            Assert.That(newRequest, Is.SameAs(oldRequest));
            f.Loader.Complete(newRequest);
            yield return AudioFixture.Frames();
            Assert.That(newTask.Status, Is.EqualTo(UniTaskStatus.Succeeded));
            Assert.That(newTask.GetAwaiter().GetResult(), Is.True);
            Assert.That(oldTask.GetAwaiter().GetResult(), Is.False);
            Assert.That(f.Entry("a").IsLoaded, Is.True);
            Assert.That(f.Loader.LiveHandles, Is.EqualTo(1));
        }

        [UnityTest]
        public IEnumerator CancelAndRetryStormLeavesNoPendingHandles()
        {
            using var f = new AudioFixture(64, voices: 64);
            for (int i = 0; i < 64; i++) f.Clip("c" + i, 0.001f);
            f.Loader.CompleteImmediately = false;
            for (int wave = 0; wave < 32; wave++)
            {
                for (int i = 0; i < 64; i++)
                {
                    AudioHandle handle = f.Play(AudioPlayDesc.Address(AudioType.Sound, "c" + i).Looping().LoadAsync());
                    Assert.That(f.Audio.Stop(handle, AudioFade.PlayDefault), Is.True);
                    Assert.That(f.Audio.GetState(handle), Is.EqualTo(AudioPlaybackState.None), "Loading voices stop immediately.");
                }
                yield return AudioFixture.Frames(2);
                Assert.That(f.Loader.LiveHandles, Is.Zero);
                Assert.That(f.ClipCount, Is.Zero);
            }
            f.CheckIdle();
        }

        [UnityTest]
        public IEnumerator PreloadCancellationEndsOnlyThatWaitAndKeepsTheSharedLoad()
        {
            using var f = new AudioFixture();
            f.Clip("a"); f.Loader.CompleteImmediately = false;
            using var cancellation = new CancellationTokenSource();
            var cancelled = f.Audio.PreloadAsync("a", AudioCachePolicy.Ttl, cancellation.Token);
            var kept = f.Audio.PreloadAsync("a", AudioCachePolicy.Ttl);
            cancellation.Cancel();
            Assert.That(cancelled.Status, Is.EqualTo(UniTaskStatus.Canceled));
            Assert.That(kept.Status, Is.EqualTo(UniTaskStatus.Pending));
            f.Loader.Complete("a");
            yield return AudioFixture.Frames();
            Assert.That(kept.Status, Is.EqualTo(UniTaskStatus.Succeeded));
            Assert.That(kept.GetAwaiter().GetResult(), Is.True);
            Assert.That(f.Entry("a").IsLoaded, Is.True);
            Assert.That(f.Entry("a").CountPending(), Is.Zero);
            var already = f.Audio.PreloadAsync("a", AudioCachePolicy.Ttl, cancellation.Token);
            Assert.That(already.Status, Is.EqualTo(UniTaskStatus.Canceled), "An already cancelled token never starts a wait.");
            f.Audio.ClearCache(true);
            Assert.That(f.Loader.LiveHandles, Is.Zero);
        }
    }
}
