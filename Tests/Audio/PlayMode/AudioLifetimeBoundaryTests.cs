using System;
using System.Collections;
using System.Text.RegularExpressions;
using AlicizaX.Audio.Runtime;
using Cysharp.Threading.Tasks;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using AudioType = AlicizaX.Audio.Runtime.AudioType;
using Object = UnityEngine.Object;

namespace AlicizaX.Audio.Tests
{
    public sealed class AudioLifetimeBoundaryTests : AudioTestBase
    {
        [UnityTest]
        public IEnumerator DestroyedLoopClipReleasesPlayersAndCacheUnderEveryPolicy()
        {
            foreach (var policy in new[] { AudioCachePolicy.None, AudioCachePolicy.Ttl, AudioCachePolicy.Pin })
            {
                using var f = new AudioFixture(1, voices: 32, policy: policy);
                var clip = f.Clip("destroyed-loop");
                var handles = new AudioHandle[64];
                for (int i = 0; i < 32; i++)
                {
                    handles[i] = f.Play(AudioPlayDesc.Address(AudioType.Sound, "destroyed-loop").Looping());
                    handles[i + 32] = f.Play(AudioPlayDesc.Clip(AudioType.Music, clip).Looping());
                }
                Object.Destroy(clip);
                yield return null;
                f.Tick();
                foreach (AudioHandle handle in handles) Assert.That(f.IsPlaying(handle), Is.False, policy.ToString());
                Assert.That(f.ClipCount, Is.Zero, "An invalid clip cannot remain pinned or enter the idle cache.");
                Assert.That(f.Loader.LiveHandles, Is.Zero);
                f.CheckOwnership();
            }
        }

        [UnityTest]
        public IEnumerator ReleasingDestroyedPlayersDoesNotCancelTheirReplacementLoad()
        {
            using var f = new AudioFixture(1, voices: 2, policy: AudioCachePolicy.None);
            var clip = f.Clip("reload");
            AudioHandle old = f.Play(AudioPlayDesc.Address(AudioType.Sound, "reload").Looping());
            Object.Destroy(clip);
            yield return null;
            f.Resources.Service.ForceUnloadAllAssets();
            f.Loader.Assets.Remove("reload");
            var replacement = f.Clip("reload");
            f.Loader.CompleteImmediately = false;
            AudioHandle current = f.Play(AudioPlayDesc.Address(AudioType.Sound, "reload").Looping().LoadAsync());
            f.Tick();
            Assert.That(f.IsPlaying(old), Is.False);
            Assert.That(f.IsPlaying(current), Is.True);
            Assert.That(f.Entry("reload").CountPending(), Is.EqualTo(1));
            f.CheckOwnership();
            f.Loader.Complete("reload");
            yield return AudioFixture.Frames();
            Assert.That(f.Source(current).clip, Is.SameAs(replacement));
            Assert.That(f.Entry("reload").RefCount, Is.EqualTo(1));
            f.Audio.Stop(current);
            Assert.That(f.Loader.LiveHandles, Is.Zero);
        }

        [UnityTest]
        public IEnumerator FailedReplacementDoesNotRecycleAnEntryStillOwnedByOldPlayers()
        {
            using var f = new AudioFixture(1, voices: 32, policy: AudioCachePolicy.Pin);
            var clip = f.Clip("reload-failure");
            for (int i = 0; i < 32; i++) f.Play(AudioPlayDesc.Address(AudioType.Sound, "reload-failure").Looping());
            var entry = f.Entry("reload-failure");
            Object.Destroy(clip);
            yield return null;
            f.Resources.Service.ForceUnloadAllAssets();
            f.Loader.Assets.Remove("reload-failure");
            f.Clip("reload-failure");
            f.Loader.CompleteImmediately = false;
            var completed = f.Audio.PreloadAsync("reload-failure", AudioCachePolicy.Pin);
            f.Loader.Complete("reload-failure", false);
            yield return AudioFixture.Frames();
            Assert.That(completed.Status, Is.EqualTo(UniTaskStatus.Succeeded));
            Assert.That(completed.GetAwaiter().GetResult(), Is.False);
            Assert.That(f.Entry("reload-failure"), Is.SameAs(entry));
            Assert.That(entry.RefCount, Is.EqualTo(32));
            f.CheckOwnership();
            f.Tick();
            Assert.That(f.ClipCount, Is.Zero);
            Assert.That(f.Loader.LiveHandles, Is.Zero);
            f.CheckOwnership();
        }

        [TestCase(0.01f)]
        [TestCase(0.5f)]
        [TestCase(1.25f)]
        [TestCase(3f)]
        public void RequestPitchIsAppliedAndResetWhenTheSourceIsReused(float requested)
        {
            using var f = new AudioFixture(voices: 1);
            var clip = f.Clip("pitch");
            AudioHandle handle = f.Play(AudioPlayDesc.Clip(AudioType.Sound, clip).At(Vector3.one).Looping().WithPitch(requested));
            var source = f.Source(handle);
            Assert.That(source.pitch, Is.EqualTo(requested));
            f.Audio.Stop(handle);
            handle = f.Play(AudioPlayDesc.Clip(AudioType.Sound, clip).Looping());
            Assert.That(f.Source(handle), Is.SameAs(source));
            Assert.That(source.pitch, Is.EqualTo(1));
            Assert.That(source.spatialBlend, Is.Zero);
            f.CheckOwnership();
        }

        // 检查构建中非法 pitch 触发断言并被拒绝，AudioSource.pitch 不会被设为非正数
        [TestCase(-1f)]
        [TestCase(0f)]
        [TestCase(3.5f)]
        [TestCase(float.NaN)]
        [TestCase(float.PositiveInfinity)]
        public void InvalidPitchIsRejectedInCheckedBuilds(float requested)
        {
            using var f = new AudioFixture(voices: 1);
            var clip = f.Clip("pitch");
            LogAssert.Expect(LogType.Assert, new Regex("Audio pitch must be in"));
            Assert.That(f.TryPlay(AudioPlayDesc.Clip(AudioType.Sound, clip).WithPitch(requested), out _), Is.EqualTo(AudioPlayError.InvalidArgument));
            f.CheckActive(AudioType.Sound, 0);
            LogAssert.Expect(LogType.Assert, new Regex("Audio volume must be a finite number"));
            Assert.That(f.TryPlay(AudioPlayDesc.Clip(AudioType.Sound, clip).WithVolume(float.NaN), out _), Is.EqualTo(AudioPlayError.InvalidArgument));
            AudioHandle handle = f.Play(AudioPlayDesc.Clip(AudioType.Sound, clip).WithVolume(4f));
            Assert.That(f.Source(handle).volume, Is.EqualTo(1f), "Out-of-range volume is clamped, not rejected.");
            Assert.That(f.Source(handle).pitch, Is.GreaterThan(0f));
            f.CheckOwnership();
        }

        [Test]
        public void InvalidResourceLeaseCannotRemainPinnedAfterItsLastPlayerStops()
        {
            using var f = new AudioFixture(1, policy: AudioCachePolicy.Pin);
            var clip = f.Clip("revoked");
            AudioHandle handle = f.Play(AudioPlayDesc.Address(AudioType.Music, "revoked").Looping());
            f.Resources.Service.ForceUnloadAllAssets();
            Assert.That(clip != null, Is.True, "The test backend revokes the lease without destroying the borrowed native clip.");
            Assert.That(f.Entry("revoked").Lease.IsValid, Is.False);
            f.Audio.Stop(handle);
            Assert.That(f.ClipCount, Is.Zero);
            Assert.That(f.Loader.LiveHandles, Is.Zero);
            f.CheckOwnership();
        }

        [UnityTest]
        public IEnumerator ComponentDestructionReleasesOwnedServiceWhileResourceWorldSurvives()
        {
            using var f = new AudioFixture(initialVoices: 2);
            Assert.That(AppServices.Unregister(f.Audio), Is.True);
            var host = f.Resources.Keep(new GameObject("component-lifetime"));
            host.SetActive(false);
            var component = host.AddComponent<AudioComponent>();
            AudioFixture.Set(component, "m_AudioMixer", f.Mixer);
            AudioFixture.Set(component, "m_AudioListener", f.Listener);
            AudioFixture.Set(component, "m_AudioGroupConfigs", f.Groups);
            host.SetActive(true);
            var service = (AudioService)AppServices.Require<IAudioService>();
            f.Clip("playing"); f.Clip("pending");
            Assert.That(service.Play(AudioPlayDesc.Address(AudioType.Music, "playing").Looping()).IsValid, Is.True);
            f.Loader.CompleteImmediately = false;
            var pending = service.PreloadAsync("pending", AudioCachePolicy.Pin);
            Object.Destroy(component);
            yield return AudioFixture.Frames();
            Assert.That(AppServices.TryGet<IAudioService>(out _), Is.False);
            Assert.That(AppServices.Require<AlicizaX.Resource.Runtime.IResourceService>(), Is.SameAs(f.Resources.Service));
            Assert.That(pending.Status, Is.EqualTo(UniTaskStatus.Succeeded));
            Assert.That(pending.GetAwaiter().GetResult(), Is.False);
            Assert.That(f.Loader.LiveHandles, Is.Zero);
            Assert.That(host.transform.childCount, Is.Zero);
            AudioFixture.CheckAudioPoolsReleased();
        }

        [UnityTest]
        public IEnumerator ThousandsOfPreloadWaitersCompleteOnceAndReleaseEveryRequest()
        {
            foreach (int count in new[] { 128, 1024, 4096 })
            foreach (var policy in new[] { AudioCachePolicy.None, AudioCachePolicy.Ttl, AudioCachePolicy.Pin })
            for (int outcome = 0; outcome < 3; outcome++)
            {
                using var f = new AudioFixture(1);
                f.Clip("batch");
                f.Loader.CompleteImmediately = false;
                var waiters = new UniTask<bool>[count];
                for (int i = 0; i < count; i++) waiters[i] = f.Audio.PreloadAsync("batch", policy);
                Assert.That(f.Loader.Loads, Is.EqualTo(1));
                Assert.That(f.Entry("batch").CountPending(), Is.EqualTo(count));
                if (outcome == 2) f.Shutdown();
                else f.Loader.Complete("batch", outcome == 0);
                yield return AudioFixture.Frames();
                int successes = 0;
                foreach (var waiter in waiters)
                {
                    Assert.That(waiter.Status, Is.EqualTo(UniTaskStatus.Succeeded));
                    if (waiter.GetAwaiter().GetResult()) successes++;
                }
                Assert.That(successes, Is.EqualTo(outcome == 0 ? count : 0));
                f.Audio.ClearCache(true);
                Assert.That(f.Loader.LiveHandles, Is.Zero);
                f.CheckOwnership();
                AudioFixture.CheckAudioPoolsReleased();
            }
        }
    }
}
