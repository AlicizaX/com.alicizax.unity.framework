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
    }
}
