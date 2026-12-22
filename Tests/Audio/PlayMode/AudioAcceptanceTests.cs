using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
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
    /// <summary>
    /// 借助能力与平台注入在编辑器里确定性运行的验收用例。
    /// 时间由 <see cref="ManualAudioPlatform"/> 推进；声源“已经播完”用 <c>AudioSource.Stop()</c> 模拟，不等待真实时间。
    /// </summary>
    public sealed class AudioAcceptanceTests : AudioTestBase
    {
        public enum PauseLevel
        {
            Handle,
            Bus,
            Master
        }

        private sealed class SilentStream : IAudioStream
        {
            public bool Read(Span<float> samples, int sampleRate)
            {
                samples.Clear();
                return true;
            }
        }

        private static AudioFixture ManualFixture(out ManualAudioPlatform platform, int voices = 8, int streams = 0, int capacity = 8)
        {
            var f = new AudioFixture(capacity, voices: voices, streams: streams, initialize: false);
            platform = new ManualAudioPlatform();
            f.Platform = platform;
            f.Reinitialize();
            return f;
        }

        private static void Step(AudioFixture f, ManualAudioPlatform platform, float seconds, bool dspRunning = true)
        {
            platform.Advance(seconds, dspRunning);
            f.Audio.Advance(seconds, platform.Realtime);
        }

        private static AudioCapabilities Caps(bool? streams = null, bool? lowPass = null, bool? syncLoad = null, bool? resources = null)
        {
            AudioCapabilities c = AudioPlatform.CompiledCapabilities;
            bool s = streams ?? c.Streams;
            return new AudioCapabilities(s, s ? c.StreamBackend : AudioStreamBackend.None, lowPass ?? c.LowPassOcclusion, syncLoad ?? c.SyncLoad,
                resources ?? c.Resources);
        }

        [Test]
        public void StaleHandlesAreRejectedByEveryOperation()
        {
            using var f = new AudioFixture(voices: 1);
            var clip = f.DirectClip("a");
            AudioHandle first = f.Play(AudioPlayDesc.Clip(AudioType.Sound, clip).Looping());
            var source = f.Source(first);
            Assert.That(f.Audio.Stop(first), Is.True);
            AssertStale(f, first);

            AudioHandle second = f.Play(AudioPlayDesc.Clip(AudioType.Sound, clip).Looping());
            Assert.That(f.Source(second), Is.SameAs(source), "the voice is reused");
            Assert.That(second, Is.Not.EqualTo(first), "but under a new generation");
            AssertStale(f, first);
            Assert.That(f.Audio.GetState(second), Is.EqualTo(AudioPlaybackState.Playing));

            f.Reinitialize();
            AssertStale(f, second);
            AssertStale(f, AudioHandle.None);
            f.CheckIdle();
        }

        private static void AssertStale(AudioFixture f, AudioHandle handle)
        {
            Assert.That(f.Audio.Stop(handle), Is.False);
            Assert.That(f.Audio.SetVolume(handle, 0.5f), Is.False);
            Assert.That(f.Audio.SetPaused(handle, true), Is.False);
            Assert.That(f.Audio.GetState(handle), Is.EqualTo(AudioPlaybackState.None));
            Assert.That(f.Audio.WaitForEndAsync(handle).Status, Is.EqualTo(UniTaskStatus.Succeeded));
        }

        [TestCase(PauseLevel.Handle)]
        [TestCase(PauseLevel.Bus)]
        [TestCase(PauseLevel.Master)]
        public void PauseShiftsTheExpectedEndAndFreezesFadesAtEveryLevel(PauseLevel level)
        {
            bool streams = AudioPlatform.CompiledCapabilities.Streams;
            using var f = ManualFixture(out var platform, streams: streams ? 1 : 0);
            AudioHandle oneShot = f.Play(AudioPlayDesc.Clip(AudioType.Sound, f.DirectClip("one", 1f)));
            AudioHandle loop = f.Play(AudioPlayDesc.Clip(AudioType.Sound, f.DirectClip("loop", 1f)).Looping().WithFade(1f));
            var handles = new List<AudioHandle> { oneShot, loop };
            if (streams) handles.Add(f.Play(AudioPlayDesc.Stream(AudioType.Sound, new SilentStream())));
            double end = f.Agent(oneShot).EndDsp;
            Assert.That(end, Is.EqualTo(101d).Within(1e-6));

            Step(f, platform, 0.5f);
            float faded = f.Source(loop).volume;
            Assert.That(faded, Is.EqualTo(0.5f).Within(0.01f));

            SetPaused(f, level, handles, true);
            foreach (var handle in handles) Assert.That(f.Audio.GetState(handle), Is.EqualTo(AudioPlaybackState.Paused));
            f.Audio.Diagnostics.ResetCounters();
            for (int i = 0; i < 4; i++) Step(f, platform, 0.5f);
            Assert.That(f.Source(loop).volume, Is.EqualTo(faded), "fades freeze while paused");
            Assert.That(f.Audio.Diagnostics.IsPlayingQueries, Is.Zero, "paused voices are not polled");
            foreach (var handle in handles) Assert.That(f.IsPlaying(handle), Is.True);

            SetPaused(f, level, handles, false);
            Assert.That(f.Agent(oneShot).EndDsp, Is.EqualTo(end + 2d).Within(1e-4), "the one-shot keeps its remaining 0.5 s");
            Step(f, platform, 0.25f);
            Assert.That(f.Source(loop).volume, Is.EqualTo(0.75f).Within(0.01f), "the fade continues where it stopped");

            // 暂停的 2 秒不计入循环位置：声源被系统停掉后从 0.77 秒处续播
            f.Source(loop).Stop();
            Step(f, platform, 0.02f);
            Assert.That(f.Source(loop).isPlaying, Is.True);
            Assert.That(f.Source(loop).timeSamples, Is.EqualTo((int)(0.77 * 8000)).Within(400));

            f.Source(oneShot).Stop(); // 模拟声源已播完，不等待真实时间
            Step(f, platform, 0.2f);
            Assert.That(f.IsPlaying(oneShot), Is.True, "not reclaimed before the shifted end");
            Step(f, platform, 0.05f);
            Assert.That(f.IsPlaying(oneShot), Is.False);
            for (int i = 1; i < handles.Count; i++) Assert.That(f.IsPlaying(handles[i]), Is.True);
            f.Audio.Master.StopAll();
            f.CheckIdle();
            f.CheckOwnership();
        }

        private static void SetPaused(AudioFixture f, PauseLevel level, List<AudioHandle> handles, bool paused)
        {
            switch (level)
            {
                case PauseLevel.Handle:
                    foreach (var handle in handles) Assert.That(f.Audio.SetPaused(handle, paused), Is.True);
                    break;
                case PauseLevel.Bus:
                    f.Audio.Bus(AudioType.Sound).Paused = paused;
                    break;
                default:
                    f.Audio.Master.Paused = paused;
                    Assert.That(AudioListener.pause, Is.EqualTo(paused));
                    break;
            }
        }

        [Test]
        public void OneShotsAreNotPolledBeforeTheirEndAndEveryEndingCompletesItsWaiters()
        {
            using var f = ManualFixture(out var platform, voices: 1);
            var desc = AudioPlayDesc.Clip(AudioType.Sound, f.DirectClip("one", 1f));

            AudioHandle natural = f.Play(desc);
            UniTask naturalEnd = f.Audio.WaitForEndAsync(natural);
            f.Audio.Diagnostics.ResetCounters();
            for (int i = 0; i < 45; i++) Step(f, platform, 0.02f);
            Assert.That(f.Audio.Diagnostics.IsPlayingQueries, Is.Zero, "no native call before the expected end");
            Assert.That(naturalEnd.Status, Is.EqualTo(UniTaskStatus.Pending));
            f.Source(natural).Stop();
            Step(f, platform, 0.15f);
            Assert.That(f.Audio.Diagnostics.IsPlayingQueries, Is.EqualTo(1));
            Assert.That(f.IsPlaying(natural), Is.False, "reclaimed in the first frame after its end");
            Assert.That(naturalEnd.Status, Is.EqualTo(UniTaskStatus.Succeeded));

            AudioHandle stopped = f.Play(desc);
            UniTask stopEnd = f.Audio.WaitForEndAsync(stopped);
            UniTask secondWaiter = f.Audio.WaitForEndAsync(stopped);
            Assert.That(f.Audio.Stop(stopped), Is.True);
            Assert.That(stopEnd.Status, Is.EqualTo(UniTaskStatus.Succeeded));
            Assert.That(secondWaiter.Status, Is.EqualTo(UniTaskStatus.Succeeded));

            AudioHandle victim = f.Play(desc);
            UniTask stolenEnd = f.Audio.WaitForEndAsync(victim);
            AudioHandle thief = f.Play(desc);
            Assert.That(f.IsPlaying(victim), Is.False);
            Assert.That(stolenEnd.Status, Is.EqualTo(UniTaskStatus.Succeeded));

            // 取消只结束这一次等待，声音照常播放
            using (var cts = new CancellationTokenSource())
            {
                UniTask cancelled = f.Audio.WaitForEndAsync(thief, cts.Token);
                cts.Cancel();
                Assert.That(cancelled.Status, Is.EqualTo(UniTaskStatus.Canceled));
                Assert.That(f.Audio.WaitForEndAsync(thief, cts.Token).Status, Is.EqualTo(UniTaskStatus.Canceled));
                Assert.That(f.IsPlaying(thief), Is.True);
            }

            UniTask disposedEnd = f.Audio.WaitForEndAsync(thief);
            f.Shutdown();
            Assert.That(disposedEnd.Status, Is.EqualTo(UniTaskStatus.Succeeded));
        }

        [UnityTest]
        public IEnumerator EndContinuationsRunAfterThePublicCallAndMayPlayAgain()
        {
            using var f = new AudioFixture(voices: 1);
            var clip = f.DirectClip("a");
            AudioHandle first = f.Play(AudioPlayDesc.Clip(AudioType.Music, clip).Looping());
            AudioHandle next = default;
            PlayNextWhenDone(f.Audio.WaitForEndAsync(first)).Forget();
            f.Audio.Stop(first);
            Assert.That(next.IsValid, Is.True, "the continuation re-entered the service after Stop returned");
            Assert.That(f.IsPlaying(next), Is.True);
            f.CheckOwnership();
            f.Audio.Stop(next);
            yield return null;

            async UniTaskVoid PlayNextWhenDone(UniTask end)
            {
                await end;
                next = f.Play(AudioPlayDesc.Clip(AudioType.Music, clip).Looping());
            }
        }

        [Test]
        public void BusVolumesMapToDecibelsAndMasterDrivesTheListener()
        {
            using var f = new AudioFixture();
            var bus = f.Audio.Bus(AudioType.Music);
            foreach (float volume in new[] { 1f, 0.5f, 0.1f, 0.001f })
            {
                bus.Volume = volume;
                Assert.That(Decibels(f, "MusicVolume"), Is.EqualTo(20f * Mathf.Log10(volume)).Within(0.01f));
            }

            bus.Volume = 0f;
            Assert.That(Decibels(f, "MusicVolume"), Is.EqualTo(-80f).Within(0.01f));
            bus.Volume = 0.5f;
            bus.Muted = true;
            Assert.That(Decibels(f, "MusicVolume"), Is.EqualTo(-80f).Within(0.01f));
            bus.Muted = false;
            Assert.That(Decibels(f, "MusicVolume"), Is.EqualTo(20f * Mathf.Log10(0.5f)).Within(0.01f));
            bus.FadeVolume(0.25f, 0.1f);
            for (int i = 0; i < 10; i++) f.Tick();
            Assert.That(bus.Volume, Is.EqualTo(0.25f), "fades land exactly on the target");
            Assert.That(Decibels(f, "MusicVolume"), Is.EqualTo(20f * Mathf.Log10(0.25f)).Within(0.01f));

            var master = f.Audio.Master;
            master.Volume = 0.3f;
            Assert.That(AudioListener.volume, Is.EqualTo(0.3f).Within(1e-6f));
            master.Muted = true;
            Assert.That(AudioListener.volume, Is.Zero);
            master.Muted = false;
            Assert.That(AudioListener.volume, Is.EqualTo(0.3f).Within(1e-6f));
            master.FadeVolume(0.8f, 0.1f);
            for (int i = 0; i < 10; i++) f.Tick();
            Assert.That(master.Volume, Is.EqualTo(0.8f));
            Assert.That(AudioListener.volume, Is.EqualTo(0.8f).Within(1e-6f));
        }

        private static float Decibels(AudioFixture f, string parameter)
        {
            Assert.That(f.Mixer.GetFloat(parameter, out float value), Is.True);
            return value;
        }

        [Test]
        public void EveryPlayErrorIsReachableAndFailureLogsAreThrottled()
        {
            var produced = new HashSet<AudioPlayError>();
            bool streams = AudioPlatform.CompiledCapabilities.Streams;

            using (var f = new AudioFixture(1, voices: 1, streams: streams ? 1 : 0, initialize: false))
            {
                var platform = new ManualAudioPlatform();
                f.Platform = platform;
                if (streams) AudioFixture.Set(f.Groups[(int)AudioType.Sound], "m_MaxStreamCount", 0);
                f.Reinitialize();
                var clip = f.DirectClip("direct");
                f.Clip("a");
                f.Clip("b");
                f.Clip("c");

                // 限频：同一原因每秒最多一条，不同原因分别计数
                f.Audio.Diagnostics.ResetCounters();
                for (int i = 0; i < 10; i++) Expect(f, AudioPlayDesc.Clip(AudioType.Sound, null), AudioPlayError.InvalidPayload);
                Assert.That(f.Audio.Diagnostics.FailureLogs, Is.EqualTo(1));
                Expect(f, AudioPlayDesc.Clip((AudioType)99, clip), AudioPlayError.InvalidType);
                Assert.That(f.Audio.Diagnostics.FailureLogs, Is.EqualTo(2));
                platform.Realtime += 1.01f;
                Expect(f, AudioPlayDesc.Clip(AudioType.Sound, null), AudioPlayError.InvalidPayload);
                Assert.That(f.Audio.Diagnostics.FailureLogs, Is.EqualTo(3));

                Expect(f, AudioPlayDesc.Clip(AudioType.Sound, clip).Follow(null), AudioPlayError.InvalidArgument);

                AudioHandle important = f.Play(AudioPlayDesc.Clip(AudioType.Sound, clip).Looping().WithPriority(256));
                Expect(f, AudioPlayDesc.Clip(AudioType.Sound, clip).WithPriority(1), AudioPlayError.NoVoice);
                f.Audio.Stop(important);

                f.Audio.Bus(AudioType.Music).Enabled = false;
                Expect(f, AudioPlayDesc.Clip(AudioType.Music, clip), AudioPlayError.BusDisabled);
                f.Audio.Bus(AudioType.Music).Enabled = true;

                AudioHandle holder = f.Play(AudioPlayDesc.Address(AudioType.UISound, "a").Looping());
                Expect(f, AudioPlayDesc.Address(AudioType.UISound, "b"), AudioPlayError.CacheFull);
                f.Audio.Stop(holder);

                f.Loader.ThrowOnLoad = true;
                LogAssert.Expect(LogType.Exception, new Regex("controlled load failure"));
                Expect(f, AudioPlayDesc.Address(AudioType.UISound, "c"), AudioPlayError.LoadFailed);
                f.Loader.ThrowOnLoad = false;

                if (streams)
                {
                    Expect(f, AudioPlayDesc.Stream(AudioType.Sound, new SilentStream()), AudioPlayError.StreamVoicesDisabled);
                    using var buffer = new AudioStreamBuffer(16000);
                    AudioHandle playing = f.Play(AudioPlayDesc.Stream(AudioType.Voice, buffer));
                    Expect(f, AudioPlayDesc.Stream(AudioType.Ambient, buffer), AudioPlayError.StreamAlreadyPlaying);
                    f.Audio.Stop(playing);
                    f.Tick();
                }

                f.CheckIdle();
                var disposed = f.Audio;
                f.Shutdown();
                Assert.That(disposed.TryPlay(AudioPlayDesc.Clip(AudioType.Sound, clip), out _, out AudioPlayError error), Is.False);
                Assert.That(error, Is.EqualTo(AudioPlayError.ServiceDisposed));
                produced.Add(error);
            }

            using (var f = new AudioFixture(initialize: false))
            {
                f.Capabilities = Caps(streams: false, resources: false);
                f.Platform = new ManualAudioPlatform { Gated = true, OutputRunning = false };
                f.Reinitialize();
                var clip = f.DirectClip("direct");
                Expect(f, AudioPlayDesc.Stream(AudioType.Voice, new SilentStream()), AudioPlayError.StreamsNotSupported);
                var create = typeof(AudioPlayDesc).GetMethod("Create", BindingFlags.NonPublic | BindingFlags.Static);
                var resource = (AudioPlayDesc)create.Invoke(null, new object[] { AudioType.Sound, AudioPayloadKind.Resource, clip });
                Expect(f, resource, AudioPlayError.ResourceNotSupported);
                Expect(f, AudioPlayDesc.Clip(AudioType.Sound, clip), AudioPlayError.OutputSuspended);
            }

            foreach (AudioPlayError error in Enum.GetValues(typeof(AudioPlayError)))
            {
                if (error == AudioPlayError.None) continue;
                if (!streams && (error == AudioPlayError.StreamVoicesDisabled || error == AudioPlayError.StreamAlreadyPlaying)) continue;
                Assert.That(produced, Does.Contain(error));
            }

            void Expect(AudioFixture f, AudioPlayDesc desc, AudioPlayError error)
            {
                Assert.That(f.TryPlay(desc, out _), Is.EqualTo(error));
                produced.Add(error);
            }
        }

        [Test]
        public void RepeatedPlaybackWritesNativePropertiesOnlyWhenTheyChange()
        {
            using var f = new AudioFixture(voices: 1);
            var clip = f.DirectClip("a");
            var desc = AudioPlayDesc.Clip(AudioType.Sound, clip).At(new Vector3(3, 0, 0)).WithPitch(1.25f);
            f.Play(desc);
            f.Audio.Diagnostics.ResetCounters();
            for (int i = 0; i < 99; i++) f.Play(desc);
            Assert.That(f.Audio.Diagnostics.PropertyWrites, Is.Zero);
            AudioHandle changed = f.Play(desc.WithPitch(1.5f));
            Assert.That(f.Audio.Diagnostics.PropertyWrites, Is.EqualTo(1));
            Assert.That(f.Source(changed).pitch, Is.EqualTo(1.5f));
            f.Audio.Stop(changed);
        }

        [Test]
        public void SuspendedOutputKeepsOneShotsAndLoopPositionsWhileFadesFollowRealTime()
        {
            using var f = ManualFixture(out var platform);
            AudioHandle oneShot = f.Play(AudioPlayDesc.Clip(AudioType.Sound, f.DirectClip("one", 1f)));
            AudioHandle loop = f.Play(AudioPlayDesc.Clip(AudioType.Music, f.DirectClip("loop", 1f)).Looping().WithFade(4f));
            Step(f, platform, 0.25f);
            var loopSource = f.Source(loop);
            Assert.That(loopSource.volume, Is.EqualTo(0.0625f).Within(0.01f));

            // 应用挂起：真实时间前进 30 秒而 dspTime 不动，系统同时停掉了 BGM 的声源
            loopSource.Stop();
            f.Audio.Diagnostics.ResetCounters();
            for (int i = 0; i < 300; i++) Step(f, platform, 0.1f, dspRunning: false);
            Assert.That(f.IsPlaying(oneShot), Is.True, "one-shots are not reclaimed while the DSP clock is frozen");
            Assert.That(f.Agent(oneShot).EndDsp, Is.EqualTo(101d).Within(1e-6));
            Assert.That(loopSource.volume, Is.EqualTo(1f).Within(1e-4f), "fades follow the interaction clock");
            Assert.That(f.Audio.Diagnostics.RecoverPlays, Is.EqualTo(1), "one restart, no retry storm while dspTime is frozen");
            Assert.That(loopSource.timeSamples, Is.EqualTo(2000).Within(400), "the estimated loop position does not jump");

            f.Source(oneShot).Stop();
            Step(f, platform, 0.5f);
            Assert.That(f.IsPlaying(oneShot), Is.True, "it still has 0.25 s of DSP time left");
            Step(f, platform, 0.3f);
            Assert.That(f.IsPlaying(oneShot), Is.False);
            f.Audio.Stop(loop);
            f.CheckIdle();
        }

        [UnityTest]
        public IEnumerator AutoLoadAndPreloadFollowTheSyncLoadCapability()
        {
            foreach (bool syncLoad in new[] { true, false })
            {
                using var f = new AudioFixture(initialize: false);
                f.Capabilities = Caps(syncLoad: syncLoad);
                f.Reinitialize();
                f.Clip("a");
                f.Clip("b");
                // 同步加载由加载器当场完成；异步加载挂起，由测试手动完成
                f.Loader.CompleteImmediately = syncLoad;
                int synchronous = f.Loader.SynchronousLoads;

                AudioHandle handle = f.Play(AudioPlayDesc.Address(AudioType.Sound, "a").Looping());
                Assert.That(f.Audio.GetState(handle), Is.EqualTo(syncLoad ? AudioPlaybackState.Playing : AudioPlaybackState.Loading));
                if (!syncLoad)
                {
                    f.Loader.Complete("a");
                    yield return AudioFixture.Frames();
                    Assert.That(f.Audio.GetState(handle), Is.EqualTo(AudioPlaybackState.Playing));
                }

                Assert.That(f.Audio.Preload("b"), Is.EqualTo(syncLoad));
                if (!syncLoad)
                {
                    var preload = f.Audio.PreloadAsync("b");
                    f.Loader.Complete("b");
                    yield return AudioFixture.Frames();
                    Assert.That(preload.GetAwaiter().GetResult(), Is.True);
                    Assert.That(f.Audio.Preload("b"), Is.True);
                }

                Assert.That(f.Loader.SynchronousLoads - synchronous, Is.EqualTo(syncLoad ? 2 : 0), "no synchronous load without SyncLoad");
                f.Audio.Stop(handle);
                f.CheckIdle();
            }
        }

        [Test]
        public void RepeatedInitializeAndDisposeKeepOneSubscriptionAndRestoreTheListener()
        {
            using var f = new AudioFixture(initialize: false);
            for (int cycle = 0; cycle < 3; cycle++)
            {
                f.Reinitialize();
                Assert.That(Subscriptions(typeof(AudioSettings), "OnAudioConfigurationChanged"), Is.EqualTo(1));
                Assert.That(Subscriptions(typeof(Application), "lowMemory"), Is.EqualTo(1));
                f.Audio.Master.Volume = 0.3f;
                f.Audio.Master.Paused = true;
                f.Shutdown();
                Assert.That(AudioListener.volume, Is.EqualTo(1f));
                Assert.That(AudioListener.pause, Is.False);
                Assert.That(Subscriptions(typeof(AudioSettings), "OnAudioConfigurationChanged"), Is.Zero);
                Assert.That(Subscriptions(typeof(Application), "lowMemory"), Is.Zero);
            }
        }

        private static int Subscriptions(Type owner, string eventName)
        {
            var field = owner.GetField(eventName, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            Assert.That(field, Is.Not.Null, owner.Name + "." + eventName);
            int count = 0;
            if (field.GetValue(null) is Delegate handlers)
                foreach (var handler in handlers.GetInvocationList())
                    if (handler.Method.DeclaringType == typeof(AudioSystemEvents)) count++;
            return count;
        }

        [Test]
        public void LowMemoryClearsUnpinnedClipsThroughTheSystemEventRoute()
        {
            using var f = new AudioFixture();
            f.Clip("pin");
            f.Clip("ttl");
            Assert.That(f.Audio.Preload("pin", AudioCachePolicy.Pin), Is.True);
            Assert.That(f.Audio.Preload("ttl", AudioCachePolicy.Ttl), Is.True);
            typeof(AudioSystemEvents).GetMethod("OnLowMemory", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, null);
            Assert.That(f.Entry("pin"), Is.Not.Null);
            Assert.That(f.Entry("ttl"), Is.Null);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void OcclusionWithoutLowPassOnlyAttenuates(bool lowPass)
        {
            using var f = new AudioFixture(initialize: false);
            var group = f.Groups[(int)AudioType.Ambient];
            AudioFixture.Set(group, "m_OcclusionEnabled", true);
            AudioFixture.Set(group, "m_OcclusionCheckInterval", 0f);
            f.Capabilities = Caps(lowPass: lowPass);
            f.Reinitialize();
            var wall = f.Resources.Keep(new GameObject("wall"));
            wall.transform.position = new Vector3(5, 0, 0);
            wall.AddComponent<BoxCollider>();
            Physics.SyncTransforms();

            AudioHandle handle = f.Play(AudioPlayDesc.Clip(AudioType.Ambient, f.DirectClip("a")).At(new Vector3(10, 0, 0)).Looping().WithVolume(0.8f));
            var source = f.Source(handle);
            f.Tick();
            var filter = source.GetComponent<AudioLowPassFilter>();
            if (lowPass) Assert.That(filter != null && filter.enabled, Is.True);
            else Assert.That(filter, Is.Null, "no low-pass component without the capability");
            Assert.That(source.volume, Is.EqualTo(0.8f * group.OcclusionVolumeMultiplier).Within(0.001f));

            wall.transform.position = new Vector3(5, 20, 0);
            Physics.SyncTransforms();
            f.Tick();
            Assert.That(source.volume, Is.EqualTo(0.8f).Within(0.001f));
            f.Audio.Stop(handle);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void OutputGateRejectsOneShotsAndRecoversLoopsOnceWhetherUnityDropsOrQueuesRequests(bool unityDropsRequests)
        {
            var platform = new ManualAudioPlatform { Gated = true, OutputRunning = false };
            using var f = new AudioFixture(initialize: false);
            f.Platform = platform;
            f.Reinitialize();
            var clip = f.DirectClip("a");
            Assert.That(f.Audio.OutputSuspended, Is.True, "suspended until the browser reports output");
            Assert.That(f.TryPlay(AudioPlayDesc.Clip(AudioType.Sound, clip), out _), Is.EqualTo(AudioPlayError.OutputSuspended));

            AudioHandle loop = f.Play(AudioPlayDesc.Clip(AudioType.Music, clip).Looping());
            var source = f.Source(loop);
            f.Tick();
            if (unityDropsRequests) source.Stop();
            f.Audio.Diagnostics.ResetCounters();
            f.Tick();
            Assert.That(f.Audio.Diagnostics.RecoverPlays, Is.Zero, "nothing is retried while the gate is closed");

            platform.OutputRunning = true;
            f.Tick();
            Assert.That(f.Audio.OutputSuspended, Is.False);
            Assert.That(f.Audio.Diagnostics.RecoverPlays, Is.EqualTo(unityDropsRequests ? 1 : 0), "dropped loops are replayed once, queued ones are left alone");
            Assert.That(source.isPlaying, Is.True);
            f.Tick();
            f.Tick();
            Assert.That(f.Audio.Diagnostics.RecoverPlays, Is.EqualTo(unityDropsRequests ? 1 : 0));

            AudioHandle oneShot = f.Play(AudioPlayDesc.Clip(AudioType.Sound, clip));
            platform.OutputRunning = false;
            f.Tick();
            Assert.That(f.TryPlay(AudioPlayDesc.Clip(AudioType.Sound, clip), out _), Is.EqualTo(AudioPlayError.OutputSuspended));
            f.Audio.Stop(oneShot);
            f.Audio.Stop(loop);
            f.CheckIdle();
        }

        [Test]
        public void EveryAcceptedRequestLeavesAPositivePitch()
        {
            bool streams = AudioPlatform.CompiledCapabilities.Streams;
            using var f = new AudioFixture(voices: 1, streams: streams ? 1 : 0);
            var clip = f.DirectClip("a");
            foreach (float pitch in new[] { 0.01f, 0.5f, 1f, 2.99f, 3f })
            {
                AudioHandle handle = f.Play(AudioPlayDesc.Clip(AudioType.Sound, clip).WithPitch(pitch));
                Assert.That(f.Source(handle).pitch, Is.EqualTo(pitch).Within(1e-6f));
            }

            AudioHandle plain = f.Play(AudioPlayDesc.Clip(AudioType.Sound, clip));
            Assert.That(f.Source(plain).pitch, Is.EqualTo(1f), "the default pitch is restored on reuse");
            if (streams)
            {
                AudioHandle stream = f.Play(AudioPlayDesc.Stream(AudioType.Voice, new SilentStream()).WithPitch(2f));
                Assert.That(f.Source(stream).pitch, Is.EqualTo(1f));
                f.Audio.Stop(stream);
                f.Tick();
            }

            f.Audio.Stop(plain);
            f.CheckIdle();
        }

        [TestCase(true)]
        [TestCase(false)]
        public void SilentMasterStopsAndRestartsMobileOutputOnlyWhenConfigured(bool configured)
        {
            var output = new ManualAudioPlatform { MobileOutput = true };
            using var f = new AudioFixture(initialize: false);
            f.Platform = output;
            f.Config.StopMobileOutputWhenSilent = configured;
            f.Reinitialize();
            var master = f.Audio.Master;
            int expected = configured ? 1 : 0;

            master.Muted = true;
            master.Muted = true;
            Assert.That(output.Stops, Is.EqualTo(expected));
            master.Muted = false;
            Assert.That(output.Starts, Is.EqualTo(expected));
            master.Volume = 0f;
            master.Volume = 0f;
            Assert.That(output.Stops, Is.EqualTo(2 * expected));
            master.Volume = 0.5f;
            Assert.That(output.Starts, Is.EqualTo(2 * expected));
            master.Volume = 0f;
            f.Shutdown();
            Assert.That(output.Stops, Is.EqualTo(3 * expected));
            Assert.That(output.Starts, Is.EqualTo(3 * expected), "disposing the service restarts a stopped output");
        }

        private sealed class ToggleResetGuard : IAudioOutputResetGuard
        {
            public bool Allow = true;
            public int Queries;

            public bool CanAttemptReset()
            {
                Queries++;
                return Allow;
            }
        }

        [Test]
        public void AudioResetRestoresMasterAndAllCategoryMixerParametersEvenWhileMasterPaused()
        {
            using var f = ManualFixture(out var platform);
            f.Audio.Master.Volume = 0.45f;
            f.Audio.Bus(AudioType.Music).Volume = 0.5f;
            f.Audio.Bus(AudioType.Voice).Muted = true;
            f.Audio.Bus(AudioType.Sound).Volume = 0.25f;

            AudioHandle bgm = f.Play(AudioPlayDesc.Clip(AudioType.Music, f.DirectClip("bgm", 2f)).Looping());
            AudioHandle pausedSfx = f.Play(AudioPlayDesc.Clip(AudioType.Sound, f.DirectClip("sfx", 2f)).Looping());
            Assert.That(f.Audio.SetPaused(pausedSfx, true), Is.True);

            f.Audio.Master.Paused = true;
            Step(f, platform, 0.2f);

            // 模拟底层设备重置冲毁 AudioListener 与 AudioMixer 暴露参数，并停掉声源
            AudioListener.volume = 1f;
            AudioListener.pause = false;
            f.Mixer.SetFloat("MusicVolume", 0f);
            f.Mixer.SetFloat("VoiceVolume", 0f);
            f.Mixer.SetFloat("SoundVolume", 0f);
            f.Source(bgm).Stop();
            f.Source(pausedSfx).Stop();

            f.Audio.OnAudioConfigurationChanged(true);
            f.Audio.Diagnostics.ResetCounters();
            Step(f, platform, 0.02f);

            // Master 暂停期间也要立即恢复 AudioListener 与全部 Mixer 暴露参数，但不提前播声源
            Assert.That(AudioListener.volume, Is.EqualTo(0.45f).Within(1e-4f));
            Assert.That(AudioListener.pause, Is.True);
            Assert.That(Decibels(f, "MusicVolume"), Is.EqualTo(20f * Mathf.Log10(0.5f)).Within(0.02f));
            Assert.That(Decibels(f, "VoiceVolume"), Is.EqualTo(-80f).Within(0.02f));
            Assert.That(Decibels(f, "SoundVolume"), Is.EqualTo(20f * Mathf.Log10(0.25f)).Within(0.02f));
            Assert.That(f.Audio.Diagnostics.RecoverPlays, Is.Zero, "must not start voices while master is paused");
            Assert.That(f.Source(bgm).isPlaying, Is.False);
            Assert.That(f.Source(pausedSfx).isPlaying, Is.False);

            // 解除 Master 暂停：仅恢复未自行暂停的 BGM，自行暂停的声源仍保持暂停
            f.Audio.Master.Paused = false;
            Assert.That(f.Source(bgm).isPlaying, Is.True);
            Assert.That(f.Source(pausedSfx).isPlaying, Is.False, "individually paused voice must stay paused on master resume");
            Assert.That(f.Audio.GetState(pausedSfx), Is.EqualTo(AudioPlaybackState.Paused));

            // 解除单声源暂停：重启该声源
            Assert.That(f.Audio.SetPaused(pausedSfx, false), Is.True);
            Assert.That(f.Source(pausedSfx).isPlaying, Is.True);

            f.Audio.Master.StopAll();
            f.CheckIdle();
            f.CheckOwnership();
        }

        [Test]
        public void AudioResetRebasesClockAcrossBackwardAndForwardJumpsWithoutDoubleRestart()
        {
            using var f = ManualFixture(out var platform);
            AudioHandle loop = f.Play(AudioPlayDesc.Clip(AudioType.Music, f.DirectClip("bgm", 2f)).Looping());
            AudioHandle pausedLoop = f.Play(AudioPlayDesc.Clip(AudioType.Ambient, f.DirectClip("amb", 2f)).Looping());
            AudioHandle oneShot = f.Play(AudioPlayDesc.Clip(AudioType.Sound, f.DirectClip("sfx", 2f)));

            Step(f, platform, 0.5f); // Dsp = 100.5
            Assert.That(f.Audio.SetPaused(pausedLoop, true), Is.True);
            Step(f, platform, 0.25f); // Dsp = 100.75 (loop played 0.75s, pausedLoop paused at 0.5s, oneShot has 1.25s left)

            // 模拟 FMOD 重置导致 dspTime 倒退归零（100.75 -> 1.0）
            f.Source(loop).Stop();
            f.Source(pausedLoop).Stop();
            f.Source(oneShot).Stop();
            platform.Dsp = 1.0d;
            f.Audio.OnAudioConfigurationChanged(true);
            f.Audio.Diagnostics.ResetCounters();
            f.Audio.Advance(0.02f, platform.Realtime + 0.02f);
            platform.Realtime += 0.02f;

            Assert.That(f.Source(loop).isPlaying, Is.True);
            Assert.That(f.Source(loop).timeSamples, Is.EqualTo((int)(0.75 * 8000)).Within(400));
            Assert.That(f.Source(oneShot).isPlaying, Is.True);
            Assert.That(f.Source(oneShot).timeSamples, Is.EqualTo((int)(0.75 * 8000)).Within(400));
            Assert.That(f.Agent(oneShot).EndDsp, Is.EqualTo(2.25d).Within(0.01d));
            Assert.That(f.Audio.Diagnostics.RecoverPlays, Is.EqualTo(2), "loop and long one-shot each recover once, no same-tick double restart");

            // 倒退重置后 _lastRestartDsp 也已重定基准，下一帧再停也能立即恢复
            f.Source(loop).Stop();
            Step(f, platform, 0.05f); // Dsp = 1.05
            Assert.That(f.Source(loop).isPlaying, Is.True);
            Assert.That(f.Audio.Diagnostics.RecoverPlays, Is.EqualTo(3));

            // 暂停中的声源经过 0.05s 新时钟再解除暂停，应精准从暂停点 0.5s 处重启
            Assert.That(f.Audio.SetPaused(pausedLoop, false), Is.True);
            Assert.That(f.Source(pausedLoop).isPlaying, Is.True);
            Assert.That(f.Source(pausedLoop).timeSamples, Is.EqualTo((int)(0.5 * 8000)).Within(400));

            // 模拟大幅前跳（1.05 -> 501.05）同样重定基准，不误杀仍有剩余时长的 one-shot
            f.Source(oneShot).Stop();
            platform.Dsp = 501.05d;
            f.Audio.OnAudioConfigurationChanged(true);
            f.Audio.Advance(0.02f, platform.Realtime + 0.02f);
            platform.Realtime += 0.02f;
            Assert.That(f.IsPlaying(oneShot), Is.True);
            Assert.That(f.Source(oneShot).isPlaying, Is.True);
            Assert.That(f.Agent(oneShot).EndDsp, Is.EqualTo(502.25d).Within(0.02d));

            f.Audio.Master.StopAll();
            f.CheckIdle();
            f.CheckOwnership();
        }

        [Test]
        public void AudioResetResumesLongOneShotAndImmediatelyReclaimsShortFadingAndExpiringOneShots()
        {
            using var f = ManualFixture(out var platform);
            AudioHandle shortSfx = f.Play(AudioPlayDesc.Clip(AudioType.Sound, f.DirectClip("short", 0.15f)));
            AudioHandle fadingSfx = f.Play(AudioPlayDesc.Clip(AudioType.Sound, f.DirectClip("fading", 2f)));
            AudioHandle expiringSfx = f.Play(AudioPlayDesc.Clip(AudioType.Sound, f.DirectClip("expiring", 0.5f)));
            AudioHandle longSfx = f.Play(AudioPlayDesc.Clip(AudioType.Sound, f.DirectClip("long", 2f)));

            UniTask shortEnd = f.Audio.WaitForEndAsync(shortSfx);
            UniTask fadingEnd = f.Audio.WaitForEndAsync(fadingSfx);
            UniTask expiringEnd = f.Audio.WaitForEndAsync(expiringSfx);

            Assert.That(f.Audio.Stop(fadingSfx, 1f), Is.True);
            Step(f, platform, 0.47f); // expiringSfx 只剩 0.03s (< 0.05s)，longSfx 已播 0.47s 还剩 1.53s

            f.Source(shortSfx).Stop();
            f.Source(fadingSfx).Stop();
            f.Source(expiringSfx).Stop();
            f.Source(longSfx).Stop();

            f.Audio.OnAudioConfigurationChanged(true);
            Step(f, platform, 0.01f); // 0.48s elapsed, expiringSfx left 0.02s

            Assert.That(f.IsPlaying(shortSfx), Is.False, "short (<0.25s) one-shot is immediately reclaimed");
            Assert.That(f.IsPlaying(fadingSfx), Is.False, "fading-out one-shot is immediately reclaimed");
            Assert.That(f.IsPlaying(expiringSfx), Is.False, "expiring (<0.05s left) one-shot is immediately reclaimed");
            Assert.That(shortEnd.Status, Is.EqualTo(UniTaskStatus.Succeeded));
            Assert.That(fadingEnd.Status, Is.EqualTo(UniTaskStatus.Succeeded));
            Assert.That(expiringEnd.Status, Is.EqualTo(UniTaskStatus.Succeeded));

            Assert.That(f.IsPlaying(longSfx), Is.True, "long loaded one-shot resumes seamlessly");
            Assert.That(f.Source(longSfx).isPlaying, Is.True);
            Assert.That(f.Source(longSfx).timeSamples, Is.EqualTo((int)(0.48 * 8000)).Within(400));

            f.Audio.Stop(longSfx);
            f.CheckIdle();
            f.CheckOwnership();
        }

        [Test]
        public void SetFollowTargetRebindsClipAndStreamInPlaceWithoutInterruptingPlayback()
        {
            bool streams = AudioPlatform.CompiledCapabilities.Streams;
            using var f = new AudioFixture(voices: 2, streams: streams ? 1 : 0);
            var anchorA = f.Resources.Keep(new GameObject("anchor-a")).transform;
            var anchorB = f.Resources.Keep(new GameObject("anchor-b")).transform;
            anchorA.position = new Vector3(1, 0, 0);
            anchorB.position = new Vector3(10, 2, -4);

            // 2D 声源原地切为 3D 跟随
            AudioHandle flatClip = f.Play(AudioPlayDesc.Clip(AudioType.Sound, f.DirectClip("clip", 2f)).Looping());
            var clipSource = f.Source(flatClip);
            Assert.That(clipSource.spatialBlend, Is.Zero);
            Assert.That(f.Audio.SetFollowTarget(flatClip, null), Is.False);
            Assert.That(f.Audio.SetFollowTarget(AudioHandle.None, anchorB), Is.False);
            Assert.That(f.IsPlaying(flatClip), Is.True, "invalid SetFollowTarget never stops the voice");

            Assert.That(f.Audio.SetFollowTarget(flatClip, anchorB, new Vector3(0, 1, 0)), Is.True);
            Assert.That(f.Source(flatClip), Is.SameAs(clipSource));
            Assert.That(clipSource.spatialBlend, Is.EqualTo(f.Groups[(int)AudioType.Sound].SpatialBlend).Within(1e-4f));
            Assert.That(Vector3.Distance(clipSource.transform.position, new Vector3(10, 3, -4)), Is.LessThan(1e-4f));

            if (streams)
            {
                using var buffer = new AudioStreamBuffer(16000);
                AudioHandle stream = f.Play(AudioPlayDesc.Stream(AudioType.Voice, buffer).Follow(anchorA));
                var streamSource = f.Source(stream);
                Assert.That(Vector3.Distance(streamSource.transform.position, anchorA.position), Is.LessThan(1e-4f));

                // 原地换绑目标：不 Stop/Detach，不触发 StreamAlreadyPlaying
                Assert.That(f.Audio.SetFollowTarget(stream, anchorB, new Vector3(0, 0.5f, 0)), Is.True);
                Assert.That(f.Source(stream), Is.SameAs(streamSource));
                Assert.That(f.IsPlaying(stream), Is.True);
                Assert.That(Vector3.Distance(streamSource.transform.position, new Vector3(10, 2.5f, -4)), Is.LessThan(1e-4f));

                // 销毁旧目标不影响已换绑的新目标
                UnityEngine.Object.DestroyImmediate(anchorA.gameObject);
                f.Tick();
                Assert.That(f.IsPlaying(stream), Is.True);

                f.Audio.Stop(stream);
                f.Tick();
            }

            f.Audio.Stop(flatClip);
            f.CheckIdle();
            f.CheckOwnership();
        }

        [Test]
        public void FilterCarrierIsRecreatedAndReboundToActiveAndIdleStreamVoicesOnAudioReset()
        {
            if (AudioPlatform.CompiledCapabilities.StreamBackend != AudioStreamBackend.Filter)
            {
                Assert.Ignore("Carrier recreation applies to the Filter stream backend.");
            }

            using var f = ManualFixture(out var platform, streams: 2);
            f.Audio.Bus(AudioType.Voice).Prewarm(0, 2);
            AudioClip oldCarrier = f.Audio.StreamCarrier;
            Assert.That(oldCarrier, Is.Not.Null);
            Assert.That(oldCarrier.frequency, Is.EqualTo(48000));

            AudioHandle active = f.Play(AudioPlayDesc.Stream(AudioType.Voice, new SilentStream()));
            AudioVoicePool pool = f.Audio.GetCategory(AudioType.Voice).StreamPool;
            Assert.That(pool.CreatedCount, Is.EqualTo(2));
            Assert.That(pool.ActiveCount, Is.EqualTo(1));
            AudioAgent idleAgent = pool.Agents[1];
            Assert.That(idleAgent.Source.clip, Is.SameAs(oldCarrier));

            platform.SampleRate = 16000;
            f.Audio.OnAudioConfigurationChanged(true);
            Step(f, platform, 0.02f);

            AudioClip newCarrier = f.Audio.StreamCarrier;
            Assert.That(newCarrier, Is.Not.Null);
            Assert.That(newCarrier, Is.Not.SameAs(oldCarrier));
            Assert.That(newCarrier.frequency, Is.EqualTo(16000));
            Assert.That(f.Source(active).clip, Is.SameAs(newCarrier));
            Assert.That(f.Source(active).isPlaying, Is.True);
            Assert.That(idleAgent.Source.clip, Is.SameAs(newCarrier), "idle prewarmed stream voices must also rebind before old carrier is destroyed");

            f.Audio.Stop(active);
            f.Tick();
            f.CheckIdle();
            f.CheckOwnership();
        }

        [Test]
        public void OutputStallWatchdogRespectsThresholdsGuardHitchesPauseAndRetryCap()
        {
            using var f = ManualFixture(out var platform);
            var guard = new ToggleResetGuard { Allow = true };
            f.Audio.SetOutputResetGuard(guard);

            // 1. 无活跃可听声源时绝不触发
            for (int i = 0; i < 30; i++) Step(f, platform, 0.1f, dspRunning: false);
            Assert.That(platform.OutputResetAttempts, Is.Zero);

            AudioHandle bgm = f.Play(AudioPlayDesc.Clip(AudioType.Music, f.DirectClip("bgm", 2f)).Looping());
            Step(f, platform, 0.02f, dspRunning: true); // 确立基准 dsp

            // 2. 编辑器暂停、应用失焦或单帧长卡顿（>=0.5s）不触发
            platform.EditorPaused = true;
            for (int i = 0; i < 20; i++) Step(f, platform, 0.1f, dspRunning: false);
            Assert.That(platform.OutputResetAttempts, Is.Zero);
            platform.EditorPaused = false;

            platform.AppActive = false;
            for (int i = 0; i < 20; i++) Step(f, platform, 0.1f, dspRunning: false);
            Assert.That(platform.OutputResetAttempts, Is.Zero);
            platform.AppActive = true;

            for (int i = 0; i < 20; i++) Step(f, platform, 0.6f, dspRunning: false);
            Assert.That(platform.OutputResetAttempts, Is.Zero, "hitch frames >= 0.5s must not trigger reset");

            // 3. 外部门控拒绝时不触发
            guard.Allow = false;
            for (int i = 0; i < 25; i++) Step(f, platform, 0.1f, dspRunning: false);
            Assert.That(platform.OutputResetAttempts, Is.Zero);
            Assert.That(guard.Queries, Is.GreaterThan(0));
            guard.Allow = true;

            // 4. 必须同时满足 >=15 帧且 >=1.5s（单帧上限按 0.1s 计）才触发第一次恢复
            for (int i = 0; i < 14; i++) Step(f, platform, 0.1f, dspRunning: false);
            Assert.That(platform.OutputResetAttempts, Is.Zero, "14 frames / 1.4s is below threshold");
            // 即使 Reset 同步触发了 OnAudioConfigurationChanged，但 dspTime 依然不动，仍受 3 次重试上限约束
            platform.OnTryResetOutput = () => f.Audio.OnAudioConfigurationChanged(false);
            Step(f, platform, 0.1f, dspRunning: false);
            Assert.That(platform.OutputResetAttempts, Is.EqualTo(1));

            // 5. 5 秒冷却期内不重复触发
            for (int i = 0; i < 40; i++) Step(f, platform, 0.1f, dspRunning: false);
            Assert.That(platform.OutputResetAttempts, Is.EqualTo(1), "cooldown blocks reset within 5s");

            // 冷却后最多重试到总计 3 次，不再无限风暴
            for (int i = 0; i < 300; i++) Step(f, platform, 0.1f, dspRunning: false);
            Assert.That(platform.OutputResetAttempts, Is.EqualTo(3), "capped at 3 retries per continuous stall episode");

            // 6. dspTime 一旦恢复推进，重置配额清零，下一次独立卡死可重新恢复
            Step(f, platform, 0.1f, dspRunning: true);
            platform.Realtime += 6f;
            for (int i = 0; i < 15; i++) Step(f, platform, 0.1f, dspRunning: false);
            Assert.That(platform.OutputResetAttempts, Is.EqualTo(4));

            f.Audio.SetOutputResetGuard(null);
            f.Audio.Stop(bgm);
            f.CheckIdle();
            f.CheckOwnership();
        }

        [Test]
        public void NonLifoPauseInterleavingsAndPlayWhileMasterPausedPreserveExactClockAndResetRecovery()
        {
            using var f = ManualFixture(out var platform);
            AudioHandle vA = f.Play(AudioPlayDesc.Clip(AudioType.Music, f.DirectClip("bgmA", 2f)).Looping());
            AudioHandle vB = f.Play(AudioPlayDesc.Clip(AudioType.Sound, f.DirectClip("sfxB", 2f)));

            Step(f, platform, 0.5f); // Dsp = 100.5（vA、vB 均已播 0.5s）

            // Trace 1A：Self 暂停 -> Master 暂停 -> 设备重置 -> Master 仍暂停时解除 Self -> 解除 Master
            Assert.That(f.Audio.SetPaused(vA, true), Is.True);
            f.Audio.Master.Paused = true;
            Step(f, platform, 2.0f); // Dsp = 102.5
            f.Source(vA).Stop();
            f.Source(vB).Stop();
            f.Audio.OnAudioConfigurationChanged(true);
            Step(f, platform, 1.0f); // Dsp = 103.5（已暂停 3.0s）
            Assert.That(f.Audio.SetPaused(vA, false), Is.True);
            Assert.That(f.Source(vA).isPlaying, Is.False, "still master-paused");
            Step(f, platform, 1.0f); // Dsp = 104.5（总暂停 4.0s）
            f.Audio.Master.Paused = false;
            Assert.That(f.Source(vA).isPlaying, Is.True);
            Assert.That(f.Source(vA).timeSamples, Is.EqualTo((int)(0.5 * 8000)).Within(400), "no double-counted pause");
            Assert.That(f.Source(vB).isPlaying, Is.True);
            Assert.That(f.Agent(vB).EndDsp, Is.EqualTo(106.0d).Within(0.01d));

            // Trace 1B：Master 暂停 -> 3s 后加 Self 暂停 -> 解除 Master -> 解除 Self，3s 暂停时长不得丢失
            f.Audio.Master.Paused = true;
            Step(f, platform, 3.0f); // Dsp = 107.5
            Assert.That(f.Audio.SetPaused(vB, true), Is.True);
            Step(f, platform, 1.0f); // Dsp = 108.5
            f.Audio.Master.Paused = false;
            Assert.That(f.Audio.GetState(vB), Is.EqualTo(AudioPlaybackState.Paused));
            Step(f, platform, 1.0f); // Dsp = 109.5（vB 总计新暂停 5.0s）
            Assert.That(f.Audio.SetPaused(vB, false), Is.True);
            Assert.That(f.IsPlaying(vB), Is.True, "3s master pause before self pause must be preserved");
            Assert.That(f.Agent(vB).EndDsp, Is.EqualTo(111.0d).Within(0.01d), "still has 1.5s remaining");

            // Trace 1C：Master 暂停期间新建声源，解除 Master 时只顺延该声源实际暂停的 1s（非整个 Master 暂停时长）
            f.Audio.Master.Paused = true;
            Step(f, platform, 5.0f); // Dsp = 114.5
            AudioHandle late = f.Play(AudioPlayDesc.Clip(AudioType.Sound, f.DirectClip("late", 2f)));
            Assert.That(f.Agent(late).EndDsp, Is.EqualTo(116.5d).Within(0.01d));
            Step(f, platform, 1.0f); // Dsp = 115.5
            f.Audio.Master.Paused = false;
            Assert.That(f.Agent(late).EndDsp, Is.EqualTo(117.5d).Within(0.01d), "shifted only by 1s, not 6s");

            // Trace Bus Pause -> Reset -> Bus Unpause 同步刷新过期 one-shot 的 WaitForEndAsync
            AudioHandle shortOnBus = f.Play(AudioPlayDesc.Clip(AudioType.Ambient, f.DirectClip("shortBus", 0.1f)));
            UniTask shortBusEnd = f.Audio.WaitForEndAsync(shortOnBus);
            f.Audio.Bus(AudioType.Ambient).Paused = true;
            f.Source(shortOnBus).Stop();
            f.Audio.OnAudioConfigurationChanged(true);
            Step(f, platform, 0.2f);
            f.Audio.Bus(AudioType.Ambient).Paused = false;
            Assert.That(f.IsPlaying(shortOnBus), Is.False);
            Assert.That(shortBusEnd.Status, Is.EqualTo(UniTaskStatus.Succeeded), "Bus unpause flushes reclaimed waiter synchronously");

            f.Audio.Master.StopAll();
            f.CheckIdle();
            f.CheckOwnership();
        }

        [Test]
        public void PendingAudioResetIsDrainedBeforePublicApisAndNeverDoubleRebasesWithOutputGate()
        {
            // 1. 收到设备重置（dsp 倒退）但尚未 Advance，紧接着调用 TryPlay 与 Master.Paused=true，新旧声源均落在统一纪元
            using (var f = ManualFixture(out var platform))
            {
                AudioHandle oldLoop = f.Play(AudioPlayDesc.Clip(AudioType.Music, f.DirectClip("old", 2f)).Looping());
                Step(f, platform, 0.5f); // Dsp = 100.5
                f.Source(oldLoop).Stop();
                platform.Dsp = 1.0d;
                f.Audio.OnAudioConfigurationChanged(true);

                // 未先 Advance 直接起播新 one-shot，不应被随后 Advance 误平移 -99.5s 杀死
                AudioHandle fresh = f.Play(AudioPlayDesc.Clip(AudioType.Sound, f.DirectClip("fresh", 2f)));
                Assert.That(f.Agent(fresh).StartDsp, Is.EqualTo(1.0d).Within(1e-6));
                Assert.That(f.Agent(fresh).EndDsp, Is.EqualTo(3.0d).Within(1e-6));
                Step(f, platform, 0.05f);
                Assert.That(f.IsPlaying(fresh), Is.True);
                Assert.That(f.Agent(fresh).EndDsp, Is.EqualTo(3.0d).Within(1e-6));
                Assert.That(f.Source(oldLoop).isPlaying, Is.True);
                Assert.That(f.Source(oldLoop).timeSamples, Is.EqualTo((int)(0.5 * 8000)).Within(400));

                f.Audio.Master.StopAll();
                f.CheckIdle();
            }

            // 2. 同帧 resetTriggered + OutputGate 解除：严禁双重 RebaseClock
            var gated = new ManualAudioPlatform { Gated = true, OutputRunning = false };
            using (var f = new AudioFixture(initialize: false))
            {
                f.Platform = gated;
                f.Reinitialize();
                AudioHandle loop = f.Play(AudioPlayDesc.Clip(AudioType.Music, f.DirectClip("bgm", 2f)).Looping());
                Step(f, gated, 0.5f); // Dsp = 100.5
                f.Source(loop).Stop();

                gated.Dsp = 1.0d;
                gated.OutputRunning = true;
                f.Audio.OnAudioConfigurationChanged(true);
                f.Audio.Advance(0.02f, gated.Realtime + 0.02f);
                gated.Realtime += 0.02f;

                Assert.That(f.Audio.OutputSuspended, Is.False);
                Assert.That(f.Source(loop).isPlaying, Is.True);
                Assert.That(f.Agent(loop).StartDsp, Is.EqualTo(0.5d).Within(0.02d), "rebased exactly once (-99.5), never twice (-199.0)");
                Assert.That(f.Source(loop).timeSamples, Is.EqualTo((int)(0.5 * 8000)).Within(400));

                f.Audio.Stop(loop);
                f.CheckIdle();
            }
        }

        [Test]
        public void AudioResetToleratesSubMsJitterReclaimsDisabledSourcesAndBusStopAllFlushesWaiters()
        {
            using var f = ManualFixture(out var platform);
            AudioHandle freshLong = f.Play(AudioPlayDesc.Clip(AudioType.Sound, f.DirectClip("long", 2f)));
            AudioHandle disabledLoop = f.Play(AudioPlayDesc.Clip(AudioType.Music, f.DirectClip("loop", 2f)).Looping());
            UniTask disabledEnd = f.Audio.WaitForEndAsync(disabledLoop);

            // 亚毫秒反向抖动（-0.5ms）不得误杀刚起播的长音效；已禁用的声源应立即回收且不增加 RecoverPlays
            f.Source(freshLong).Stop();
            f.Source(disabledLoop).enabled = false;
            platform.Dsp -= 0.0005d;
            f.Audio.Diagnostics.ResetCounters();
            f.Audio.OnAudioConfigurationChanged(true);
            f.Audio.Advance(0.02f, platform.Realtime + 0.02f);
            platform.Realtime += 0.02f;

            Assert.That(f.IsPlaying(freshLong), Is.True, "sub-ms jitter must not kill a fresh 2s one-shot");
            Assert.That(f.Source(freshLong).isPlaying, Is.True);
            Assert.That(f.IsPlaying(disabledLoop), Is.False, "disabled source is reclaimed on reset without play warning");
            Assert.That(disabledEnd.Status, Is.EqualTo(UniTaskStatus.Succeeded));
            Assert.That(f.Audio.Diagnostics.RecoverPlays, Is.EqualTo(1));

            // Category.StopAll 与 Enabled=false 均须同步刷新 WaitForEndAsync
            UniTask longEnd = f.Audio.WaitForEndAsync(freshLong);
            f.Audio.Bus(AudioType.Sound).StopAll();
            Assert.That(longEnd.Status, Is.EqualTo(UniTaskStatus.Succeeded));

            AudioHandle busClip = f.Play(AudioPlayDesc.Clip(AudioType.Ambient, f.DirectClip("amb", 2f)).Looping());
            UniTask busEnd = f.Audio.WaitForEndAsync(busClip);
            f.Audio.Bus(AudioType.Ambient).Enabled = false;
            Assert.That(busEnd.Status, Is.EqualTo(UniTaskStatus.Succeeded));
            f.Audio.Bus(AudioType.Ambient).Enabled = true;

            f.CheckIdle();
            f.CheckOwnership();
        }

        [Test]
        public void WatchdogPreventsRetryCapBypassAndSkipsNativeChecksAtHighFps()
        {
            using var f = ManualFixture(out var platform);
            var guard = new ToggleResetGuard { Allow = true };
            f.Audio.SetOutputResetGuard(guard);
            AudioHandle bgm = f.Play(AudioPlayDesc.Clip(AudioType.Music, f.DirectClip("bgm", 2f)).Looping());
            Step(f, platform, 0.02f, dspRunning: true);

            // 1. 120 FPS 正常节奏（每 3 帧中 2 帧 dsp 不变、第 3 帧推进）：零 guard 查询
            guard.Queries = 0;
            for (int cycle = 0; cycle < 30; cycle++)
            {
                Step(f, platform, 0.008f, dspRunning: false);
                Step(f, platform, 0.008f, dspRunning: false);
                Step(f, platform, 0.008f, dspRunning: true);
            }

            Assert.That(guard.Queries, Is.Zero, "high-FPS normal DSP cadence must skip watchdog native/guard queries");

            // 2. NaN deltaTime 不得污染累加器
            f.Audio.Advance(float.NaN, platform.Realtime);
            Assert.That(platform.OutputResetAttempts, Is.Zero);

            // 3. 打满 3 次重试上限后，切换 guard / 停启声源 / 切换 Master.Paused / dsp 倒退均不得绕过上限
            for (int i = 0; i < 300; i++) Step(f, platform, 0.1f, dspRunning: false);
            Assert.That(platform.OutputResetAttempts, Is.EqualTo(3));

            guard.Allow = false;
            Step(f, platform, 0.1f, dspRunning: false);
            guard.Allow = true;
            f.Audio.Stop(bgm);
            Step(f, platform, 0.1f, dspRunning: false);
            bgm = f.Play(AudioPlayDesc.Clip(AudioType.Music, f.DirectClip("bgm2", 2f)).Looping());
            f.Audio.Master.Paused = true;
            Step(f, platform, 0.1f, dspRunning: false);
            f.Audio.Master.Paused = false;
            platform.Dsp = 0.0d; // 倒退跳变但继续卡死
            platform.Realtime += 10f;
            for (int i = 0; i < 60; i++) Step(f, platform, 0.1f, dspRunning: false);
            Assert.That(platform.OutputResetAttempts, Is.EqualTo(3), "retry cap must hold until dspTime strictly advances forward");

            f.Audio.SetOutputResetGuard(null);
            f.Audio.Stop(bgm);
            f.CheckIdle();
            f.CheckOwnership();
        }

        [Test]
        public void SetFollowTargetPreservesSpatialOverrideResetsOcclusionAndGuardsDestroyedHost()
        {
            using var f = new AudioFixture(voices: 2, initialize: false);
            AudioFixture.Set(f.Groups[(int)AudioType.Ambient], "m_OcclusionEnabled", true);
            AudioFixture.Set(f.Groups[(int)AudioType.Ambient], "m_OcclusionCheckInterval", 10f);
            f.Reinitialize();
            f.Clip("asyncClip");

            var wall = f.Resources.Keep(new GameObject("wall"));
            wall.transform.position = new Vector3(5, 0, 0);
            wall.AddComponent<BoxCollider>();
            Physics.SyncTransforms();

            var occludedTarget = f.Resources.Keep(new GameObject("occluded")).transform;
            occludedTarget.position = new Vector3(10, 0, 0);
            var clearTarget = f.Resources.Keep(new GameObject("clear")).transform;
            clearTarget.position = new Vector3(-10, 0, 0);

            var customSpatial = new AudioSpatialOptions(0.65f, 4f, 42f, AudioRolloffMode.Linear);
            AudioHandle handle = f.Play(AudioPlayDesc.Clip(AudioType.Ambient, f.DirectClip("amb", 2f))
                .Follow(occludedTarget).WithSpatial(customSpatial).Looping());
            f.Tick();
            var source = f.Source(handle);
            Assert.That(source.GetComponent<AudioLowPassFilter>().enabled, Is.True);

            // 换绑到无遮挡目标：保留自定义 3D 曲线并在下一帧立即重算遮挡（不等 10s interval）
            Assert.That(f.Audio.SetFollowTarget(handle, clearTarget), Is.True);
            Assert.That(source.spatialBlend, Is.EqualTo(0.65f).Within(1e-4f));
            Assert.That(source.minDistance, Is.EqualTo(4f));
            Assert.That(source.maxDistance, Is.EqualTo(42f));
            Assert.That(source.rolloffMode, Is.EqualTo(AudioRolloffMode.Linear));
            f.Tick();
            Assert.That(source.GetComponent<AudioLowPassFilter>().enabled, Is.False, "occlusion re-evaluates immediately after rebind");

            // Loading 态也能安全换绑
            f.Loader.CompleteImmediately = false;
            AudioHandle loading = f.Play(AudioPlayDesc.Address(AudioType.Ambient, "asyncClip").Follow(occludedTarget).Looping().LoadAsync());
            Assert.That(f.Audio.GetState(loading), Is.EqualTo(AudioPlaybackState.Loading));
            Assert.That(f.Audio.SetFollowTarget(loading, clearTarget), Is.True);
            Assert.That(Vector3.Distance(f.Source(loading).transform.position, clearTarget.position), Is.LessThan(1e-4f));
            f.Audio.Stop(loading);

            // 外部销毁宿主后返回 false
            UnityEngine.Object.DestroyImmediate(source.gameObject);
            Assert.That(f.Audio.SetFollowTarget(handle, clearTarget), Is.False);
            f.Tick();

            f.CheckIdle();
            f.CheckOwnership();
        }

        [Test]
        public void PostDisposeAudioResetAndMidSetterContinuationsStayConsistent()
        {
            // 1. Shutdown 后音频线程残余回调置 _audioResetPending=1，后续调用绝不能破坏已还原的 AudioListener
            using (var f = ManualFixture(out var platform))
            {
                f.Audio.Master.Volume = 0.25f;
                f.Audio.Master.Paused = true;
                AudioService disposed = f.Audio;
                f.Shutdown();
                Assert.That(AudioListener.volume, Is.EqualTo(1f));
                Assert.That(AudioListener.pause, Is.False);

                disposed.OnAudioConfigurationChanged(true);
                Assert.That(disposed.TryPlay(AudioPlayDesc.Clip(AudioType.Sound, f.DirectClip("x", 1f)), out _, out AudioPlayError err), Is.False);
                Assert.That(err, Is.EqualTo(AudioPlayError.ServiceDisposed));
                Assert.That(disposed.SetPaused(AudioHandle.None, true), Is.False);
                disposed.Master.Paused = false;
                Assert.That(AudioListener.volume, Is.EqualTo(1f), "disposed service must never clobber AudioListener.volume");
                Assert.That(AudioListener.pause, Is.False, "disposed service must never clobber AudioListener.pause");
            }

            // 2. Master.Paused=true 排空挂起重置时，WaitForEndAsync 续体必须在 setter 提交完成后再执行
            using (var f = ManualFixture(out var platform))
            {
                AudioHandle expiring = f.Play(AudioPlayDesc.Clip(AudioType.Sound, f.DirectClip("short", 0.1f)));
                AudioHandle loop = f.Play(AudioPlayDesc.Clip(AudioType.Music, f.DirectClip("bgm", 2f)).Looping());
                bool sawMasterPausedInContinuation = false;
                RunContinuation(f.Audio.WaitForEndAsync(expiring)).Forget();

                f.Source(expiring).Stop();
                f.Source(loop).Stop();
                f.Audio.OnAudioConfigurationChanged(true);
                f.Audio.Master.Paused = true;

                Assert.That(sawMasterPausedInContinuation, Is.True, "continuation observes committed Master.Paused==true");
                Assert.That(f.Audio.Master.Paused, Is.False, "continuation toggling Master.Paused=false is preserved, not overwritten");
                Assert.That(AudioListener.pause, Is.False);
                Assert.That(f.IsPlaying(expiring), Is.False);

                // 3. SetPaused(reclaimedHandle, true) 排空挂起重置时返回 false 且同步完成该句柄等待者
                AudioHandle expiring2 = f.Play(AudioPlayDesc.Clip(AudioType.Sound, f.DirectClip("short2", 0.1f)));
                UniTask end2 = f.Audio.WaitForEndAsync(expiring2);
                f.Source(expiring2).Stop();
                f.Audio.OnAudioConfigurationChanged(true);
                Assert.That(f.Audio.SetPaused(expiring2, true), Is.False);
                Assert.That(end2.Status, Is.EqualTo(UniTaskStatus.Succeeded), "reclaimed handle waiter flushed synchronously");

                f.Audio.Master.StopAll();
                f.CheckIdle();
                f.CheckOwnership();

                async UniTaskVoid RunContinuation(UniTask end)
                {
                    await end;
                    sawMasterPausedInContinuation = f.Audio.Master.Paused && AudioListener.pause;
                    f.Audio.Master.Paused = false;
                }
            }
        }

        [Test]
        public void PreAdvanceForwardJumpResetBeforePauseAndUnpausePreservesExactClock()
        {
            using var f = ManualFixture(out var platform);
            AudioHandle pausedLoop = f.Play(AudioPlayDesc.Clip(AudioType.Music, f.DirectClip("bgm", 2f)).Looping());
            AudioHandle oneShot = f.Play(AudioPlayDesc.Clip(AudioType.Sound, f.DirectClip("sfx", 2f)));

            Step(f, platform, 0.5f); // Dsp = 100.5
            Assert.That(f.Audio.SetPaused(pausedLoop, true), Is.True);
            Step(f, platform, 0.25f); // Dsp = 100.75 (pausedLoop paused at 0.5s, oneShot has 1.25s left)

            // 模拟大幅前跳（+500s）且尚未 Advance，直接调用 SetPaused(false)
            f.Source(pausedLoop).Stop();
            f.Source(oneShot).Stop();
            platform.Dsp = 600.75d;
            f.Audio.OnAudioConfigurationChanged(true);

            Assert.That(f.Audio.SetPaused(pausedLoop, false), Is.True);
            Assert.That(f.Source(pausedLoop).isPlaying, Is.True);
            Assert.That(f.Source(pausedLoop).timeSamples, Is.EqualTo((int)(0.5 * 8000)).Within(400));
            Assert.That(f.Agent(oneShot).EndDsp, Is.EqualTo(602.0d).Within(0.02d));

            // 随后 Advance 不应二次平移
            Step(f, platform, 0.05f);
            Assert.That(f.IsPlaying(oneShot), Is.True);
            Assert.That(f.Agent(oneShot).EndDsp, Is.EqualTo(602.0d).Within(0.02d));

            f.Audio.Master.StopAll();
            f.CheckIdle();
            f.CheckOwnership();
        }

        [Test]
        public void StreamingLoopReloadRetriesTransientFailuresRespectsOutputGateAndReclaimsStreamingOneShot()
        {
            // 1. Streaming BGM：瞬态 LoadAudioData()==false 允许重试至 3 次，遵守 OutputSuspended 门控，Loaded 后按原进度续播
            using (var f = new AudioFixture(initialize: false))
            {
                var platform = new ManualAudioPlatform { Gated = true, OutputRunning = true };
                f.Platform = platform;
                f.Reinitialize();
                Step(f, platform, 0.02f); // 解除初始出声门控，允许后续测试正常起播一次性音效

                AudioHandle bgm = f.Play(AudioPlayDesc.Clip(AudioType.Music, f.DirectClip("streamBgm", 2f)).Looping());
                AudioHandle streamingOneShot = f.Play(AudioPlayDesc.Clip(AudioType.Sound, f.DirectClip("streamSfx", 2f)));
                UniTask streamingOneShotEnd = f.Audio.WaitForEndAsync(streamingOneShot);
                Step(f, platform, 0.4f);

                platform.ClipLoadTypeOverride = AudioClipLoadType.Streaming;
                platform.ClipLoadStateOverride = AudioDataLoadState.Unloaded;
                platform.ClipLoadAudioDataResult = false; // 第 1、2 次瞬态失败

                f.Source(bgm).Stop();
                f.Source(streamingOneShot).Stop();
                f.Audio.Diagnostics.ResetCounters();
                f.Audio.OnAudioConfigurationChanged(true);
                Step(f, platform, 0.05f);

                Assert.That(f.IsPlaying(streamingOneShot), Is.False, "Streaming one-shot is reclaimed immediately on reset");
                Assert.That(streamingOneShotEnd.Status, Is.EqualTo(UniTaskStatus.Succeeded));
                Assert.That(f.IsPlaying(bgm), Is.True, "transient LoadAudioData()==false must NOT kill BGM on first attempt");
                Assert.That(platform.ClipLoadAudioDataCalls, Is.EqualTo(1));

                // 第 2 次重试仍瞬态失败，第 3 次成功进入 Loading 态
                Step(f, platform, 0.05f);
                Assert.That(f.IsPlaying(bgm), Is.True);
                Assert.That(platform.ClipLoadAudioDataCalls, Is.EqualTo(2));

                platform.ClipLoadAudioDataResult = true;
                platform.OnLoadClipAudioData = _ =>
                {
                    platform.ClipLoadStateOverride = AudioDataLoadState.Loading;
                    return true;
                };
                Step(f, platform, 0.05f);
                Assert.That(platform.ClipLoadAudioDataCalls, Is.EqualTo(3));
                Assert.That(f.Source(bgm).isPlaying, Is.False, "waits while Loading");

                // OutputSuspended 期间即使已 Loaded 也不得提前起播
                platform.OutputRunning = false;
                Step(f, platform, 0.05f);
                platform.ClipLoadStateOverride = AudioDataLoadState.Loaded;
                Step(f, platform, 0.05f);
                Assert.That(f.Audio.OutputSuspended, Is.True);
                Assert.That(f.Source(bgm).isPlaying, Is.False, "OutputSuspended gates pending Streaming reload");

                // 门控解除后从准确进度续播
                platform.OutputRunning = true;
                Step(f, platform, 0.05f);
                Assert.That(f.Source(bgm).isPlaying, Is.True);
                Assert.That(f.Source(bgm).timeSamples, Is.EqualTo((int)(0.7 * 8000)).Within(400));

                f.Audio.Stop(bgm);
                f.CheckIdle();
                f.CheckOwnership();
            }

            // 2. 耗尽 3 次重试或进入 Failed 态时安全回收，不死循环锤击 LoadAudioData
            using (var f = ManualFixture(out var platform))
            {
                AudioHandle doomed = f.Play(AudioPlayDesc.Clip(AudioType.Music, f.DirectClip("doomed", 2f)).Looping());
                AudioHandle failed = f.Play(AudioPlayDesc.Clip(AudioType.Ambient, f.DirectClip("failed", 2f)).Looping());
                platform.ClipLoadStateOverride = AudioDataLoadState.Unloaded;
                platform.ClipLoadAudioDataResult = false;
                f.Source(doomed).Stop();
                f.Source(failed).Stop();
                f.Audio.OnAudioConfigurationChanged(true);
                Step(f, platform, 0.05f); // attempt 1 for both

                platform.ClipLoadStateOverride = AudioDataLoadState.Failed;
                Step(f, platform, 0.05f); // Failed 态立即回收
                Assert.That(f.IsPlaying(doomed), Is.False);
                Assert.That(f.IsPlaying(failed), Is.False);

                AudioHandle bounded = f.Play(AudioPlayDesc.Clip(AudioType.Music, f.DirectClip("bounded", 2f)).Looping());
                platform.ClipLoadAudioDataCalls = 0;
                platform.ClipLoadStateOverride = AudioDataLoadState.Unloaded;
                f.Source(bounded).Stop();
                f.Audio.OnAudioConfigurationChanged(true);
                for (int i = 0; i < 10; i++) Step(f, platform, 0.05f);
                Assert.That(f.IsPlaying(bounded), Is.False, "reclaimed after exhausting 3 reload attempts");
                Assert.That(platform.ClipLoadAudioDataCalls, Is.EqualTo(3));

                f.CheckIdle();
                f.CheckOwnership();
            }
        }

        [Test]
        public void WatchdogExhaustedRetryCapSkipsGuardQueriesUntilDspAdvances()
        {
            using var f = ManualFixture(out var platform);
            var guard = new ToggleResetGuard { Allow = true };
            f.Audio.SetOutputResetGuard(guard);
            AudioHandle bgm = f.Play(AudioPlayDesc.Clip(AudioType.Music, f.DirectClip("bgm", 2f)).Looping());
            Step(f, platform, 0.02f, dspRunning: true);

            for (int i = 0; i < 300; i++) Step(f, platform, 0.1f, dspRunning: false);
            Assert.That(platform.OutputResetAttempts, Is.EqualTo(3));

            guard.Queries = 0;
            for (int i = 0; i < 50; i++) Step(f, platform, 0.1f, dspRunning: false);
            Assert.That(guard.Queries, Is.Zero, "exhausted retry cap must short-circuit before native/guard checks");

            f.Audio.SetOutputResetGuard(null);
            f.Audio.Stop(bgm);
            f.CheckIdle();
            f.CheckOwnership();
        }
    }
}
