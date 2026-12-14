using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using AlicizaX.Audio.Runtime;
using Cysharp.Threading.Tasks;
using AlicizaX.Resource.Runtime;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;
using AudioType = AlicizaX.Audio.Runtime.AudioType;

namespace AlicizaX.Audio.Tests
{
    public sealed class AudioLeakAcceptanceTests : AudioTestBase
    {
        [UnityTest]
        public IEnumerator MixedPlaybackCancellationAndEvictionConserveEveryLedger()
        {
            using var f = new AudioFixture(16, voices: 8);
            var names = new string[48];
            for (int i = 0; i < names.Length; i++) { names[i] = "mixed-" + i; f.Clip(names[i]); }
            var handles = new AudioHandle[64];
            var random = new System.Random(731);
            for (int step = 0; step < 4096; step++)
            {
                int slot = random.Next(handles.Length);
                string name = names[random.Next(names.Length)];
                switch (step % 8)
                {
                    case 0:
                    case 1:
                    case 2:
                        f.Loader.CompleteImmediately = (step & 1) == 0;
                        int priority = random.Next(1, 257);
                        var policy = (AudioCachePolicy)random.Next(1, 4);
                        var type = (AudioType)random.Next(5);
                        handles[slot] = f.Audio.Play(AudioPlayDesc.Address(type, name).Looping().LoadAsync().WithPriority(priority).WithCache(policy));
                        break;
                    case 3: f.Audio.Stop(handles[slot]); break;
                    case 4:
                        if (f.Loader.HasRequest(name)) f.Loader.Complete(name, step % 24 != 4);
                        break;
                    case 5: f.Audio.ClearCache(step % 16 == 5); break;
                    case 6: f.Audio.Unload(name); break;
                    case 7: f.Tick(); break;
                }
                f.CheckOwnership();
                if ((step & 31) == 31) yield return null;
                if ((step & 255) == 255)
                {
                    f.Shutdown();
                    yield return AudioFixture.Frames();
                    Assert.That(f.Loader.LiveHandles, Is.Zero, "Resources service is still running.");
                    AudioFixture.CheckAudioPoolsReleased();
                    f.Reinitialize();
                }
            }
        }

        [UnityTest]
        public IEnumerator AudioOnlyShutdownLeavesBorrowedResourcesAndOtherServicesAlive()
        {
            using var f = new AudioFixture(32, voices: 32);
            var borrowed = f.Clip("borrowed");
            f.Clip("shared"); f.Clip("pending");
            using var external = f.Resources.Service.LoadLease<AudioClip>("shared");
            f.Play(AudioPlayDesc.Clip(AudioType.Music, borrowed).Looping());
            f.Play(AudioPlayDesc.Address(AudioType.Sound, "shared").Looping());
            f.Loader.CompleteImmediately = false;
            var pending = f.Audio.PreloadAsync("pending", AudioCachePolicy.Pin);
            f.Shutdown();
            yield return AudioFixture.Frames();
            Assert.That(AppServices.Require<IResourceService>(), Is.SameAs(f.Resources.Service));
            Assert.That(external.IsValid && borrowed != null, Is.True);
            Assert.That(f.Resources.Info("shared").RefCount, Is.EqualTo(1));
            Assert.That(f.Loader.LiveHandles, Is.EqualTo(1));
            AudioFixture.CheckAudioPoolsReleased();
            Assert.That(f.Root.GetComponentsInChildren<AudioSource>(true), Is.Empty);
            Assert.That(f.Root.transform.childCount, Is.Zero);
            Assert.That(pending.Status, Is.EqualTo(UniTaskStatus.Succeeded), "Shutdown ends pending preloads.");
            Assert.That(pending.GetAwaiter().GetResult(), Is.False);
            external.Dispose();
            Assert.That(f.Loader.LiveHandles, Is.Zero);
        }

        [UnityTest]
        public IEnumerator PendingWaitersAndTheirContinuationsAreCollectibleWithoutDestroyingResourceService()
        {
            using var f = new AudioFixture();
            f.Clip("pending"); f.Loader.CompleteImmediately = false;
            WeakReference callback = RegisterWaiter(f);
            f.Shutdown();
            yield return AudioFixture.Frames();
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            Assert.That(callback.IsAlive, Is.False);
            Assert.That(f.Loader.LiveHandles, Is.Zero);
            AudioFixture.CheckAudioPoolsReleased();
            Assert.That(AppServices.Require<IResourceService>(), Is.SameAs(f.Resources.Service));
        }

        private sealed class WaiterTarget
        {
            internal bool? Result;
            internal async UniTaskVoid Await(UniTask<bool> task) => Result = await task;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference RegisterWaiter(AudioFixture f)
        {
            var target = new WaiterTarget();
            target.Await(f.Audio.PreloadAsync("pending", AudioCachePolicy.Pin)).Forget();
            return new WeakReference(target);
        }

        [UnityTest]
        public IEnumerator SceneUnloadReleasesFollowReferencesAndReinitializationDoesNotLeakNativeSources()
        {
            using var f = new AudioFixture(voices: 16);
            f.Clip("a");
            var baseline = SourceIds();
            for (int wave = 0; wave < 24; wave++)
            {
                var scene = SceneManager.CreateScene("audio-wave-" + wave);
                var target = new GameObject("scene-follow-target");
                SceneManager.MoveGameObjectToScene(target, scene);
                for (int i = 0; i < 16; i++) f.Play(AudioPlayDesc.Address(AudioType.Sound, "a").Follow(target.transform).Looping());
                f.CheckActive(AudioType.Sound, 16, 16);
                yield return SceneManager.UnloadSceneAsync(scene);
                f.Tick();
                f.CheckIdle();
                f.CheckOwnership();
                f.Shutdown();
                yield return AudioFixture.Frames();
                Assert.That(SourceIds().SetEquals(baseline), Is.True, "Global source inventory grew after scene/shutdown wave " + wave);
                Assert.That(f.Loader.LiveHandles, Is.Zero);
                AudioFixture.CheckAudioPoolsReleased();
                f.Reinitialize();
            }
        }

        private static HashSet<ulong> SourceIds()
        {
            var ids = new HashSet<ulong>();
            foreach (var source in UnityEngine.Resources.FindObjectsOfTypeAll<AudioSource>()) ids.Add(UnityObjectId.Get(source));
            return ids;
        }

        [Test]
        public void CancelledEndWaitersDoNotAccumulateOnALoopingVoice()
        {
            using var f = new AudioFixture();
            AudioHandle handle = f.Play(AudioPlayDesc.Clip(AudioType.Music, f.DirectClip("bgm")).Looping());
            AudioAgent agent = f.Agent(handle);
            for (int i = 0; i < 64; i++)
            {
                using var cts = new CancellationTokenSource();
                UniTask wait = f.Audio.WaitForEndAsync(handle, cts.Token);
                cts.Cancel();
                Assert.That(wait.Status, Is.EqualTo(UniTaskStatus.Canceled));
            }

            // 每次登记都会摘掉之前已取消的等待者，链表里最多剩下最近取消的那一个
            Assert.That(agent.EndSignalCount, Is.LessThanOrEqualTo(1));
            UniTask live = f.Audio.WaitForEndAsync(handle);
            Assert.That(agent.EndSignalCount, Is.EqualTo(1));
            Assert.That(live.Status, Is.EqualTo(UniTaskStatus.Pending));
            f.Audio.Stop(handle, AudioFade.Immediate);
            Assert.That(live.Status, Is.EqualTo(UniTaskStatus.Succeeded));
        }
    }
}
