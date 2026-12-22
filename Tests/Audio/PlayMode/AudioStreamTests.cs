using System;
using System.Collections;
using System.Threading;
using AlicizaX.Audio.Runtime;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using AudioType = AlicizaX.Audio.Runtime.AudioType;
using Object = UnityEngine.Object;

namespace AlicizaX.Audio.Tests
{
    /// <summary>
    /// 流声源的 PlayMode 行为。交接与环形缓冲的确定性测试见 EditMode 的 <c>AudioStreamCoreTests</c>。
    /// </summary>
    public sealed class AudioStreamTests : AudioTestBase
    {
        private sealed class ConstantStream : IAudioStream
        {
            public float Value;
            public int Reads;
            public int SampleRate;
            public int ReadsBeforeEnd = int.MaxValue;

            public bool Read(Span<float> samples, int sampleRate)
            {
                int reads = Interlocked.Increment(ref Reads);
                Volatile.Write(ref SampleRate, sampleRate);
                samples.Fill(Value);
                return reads < Volatile.Read(ref ReadsBeforeEnd);
            }
        }

        private static void RequireStreams()
        {
            if (!AudioPlatform.CompiledCapabilities.Streams) Assert.Ignore("The active build target has no stream support (WebGL).");
        }

        // 依赖真实音频线程（自然结束、出声）的用例调用；没有输出设备时标记为忽略，而不是误判通过
        private static IEnumerator RequireRunningOutput()
        {
            double start = AudioSettings.dspTime;
            double deadline = Time.realtimeSinceStartupAsDouble + 1;
            while (AudioSettings.dspTime == start && Time.realtimeSinceStartupAsDouble < deadline) yield return null;
            if (AudioSettings.dspTime == start) Assert.Ignore("Audio output is not running in this environment.");
        }

        private static IEnumerator WaitUntilEnded(AudioFixture f, AudioHandle handle, float seconds = 2)
        {
            double deadline = Time.realtimeSinceStartupAsDouble + seconds;
            while (f.IsPlaying(handle) && Time.realtimeSinceStartupAsDouble < deadline)
            {
                yield return null;
                f.Tick();
            }
        }

        [UnityTest]
        public IEnumerator StreamVoiceOrdersPortBeforeOcclusionLowPassAndCarriesNoPitchOrDoppler()
        {
            RequireStreams();
            using var f = new AudioFixture(streams: 2, initialize: false);
            AudioFixture.Set(f.Groups[(int)AudioType.Voice], "m_OcclusionEnabled", true);
            f.Reinitialize();
            var head = f.Resources.Keep(new GameObject("head")).transform;
            var stream = new ConstantStream { Value = 0.5f };

            AudioHandle handle = f.Play(AudioPlayDesc.Stream(AudioType.Voice, stream).Follow(head, Vector3.up).WithVolume(0.7f).WithPitch(2f));
            var agent = f.Agent(handle);
            Assert.That(agent.Kind, Is.EqualTo(AudioVoiceKind.Stream));
            Assert.That(agent.Port.IsAttached, Is.True);
            var source = agent.Source;
            Assert.That(source.pitch, Is.EqualTo(1f), "Streams ignore pitch.");
            Assert.That(source.dopplerLevel, Is.Zero);
            Assert.That(source.volume, Is.EqualTo(0.7f).Within(0.001f));
            if (AudioStreamPort.Backend == AudioStreamBackend.Filter)
            {
                Assert.That(source.clip, Is.SameAs(f.Audio.StreamCarrier));
                Assert.That(source.loop, Is.True);
            }

            var components = source.GetComponents<Component>();
            int portIndex = Array.FindIndex(components, c => c is AudioStreamPort);
            int lowPassIndex = Array.FindIndex(components, c => c is AudioLowPassFilter);
            Assert.That(portIndex, Is.GreaterThan(0));
            if (f.Audio.Capabilities.LowPassOcclusion)
                Assert.That(portIndex, Is.LessThan(lowPassIndex), "Occlusion low-pass must filter the stream, not just the carrier.");

            Assert.That(f.Audio.Stop(handle), Is.True);
            Assert.That(agent.Port.IsAttached, Is.False);
            f.Tick();
            f.CheckIdle();
            f.CheckOwnership();
            yield return null;
        }

        [UnityTest]
        public IEnumerator ClipVoicesNeverCarryAStreamPortAndStealingStaysInsideEachPool()
        {
            RequireStreams();
            using var f = new AudioFixture(voices: 1, streams: 1);
            var clip = f.DirectClip("plain");
            var first = new ConstantStream { Value = 0.5f };

            AudioHandle stream = f.Play(AudioPlayDesc.Stream(AudioType.Voice, first));
            AudioHandle plain = f.Play(AudioPlayDesc.Clip(AudioType.Voice, clip).Looping());
            Assert.That(f.Agent(plain).Kind, Is.EqualTo(AudioVoiceKind.Clip));
            Assert.That(f.Agent(plain).Port, Is.Null);
            Assert.That(f.Source(plain).GetComponent<AudioStreamPort>(), Is.Null, "Clip voices have no extra components.");
            Assert.That(f.Source(plain), Is.Not.SameAs(f.Source(stream)));

            // 一路 clip 声源：新 clip 只抢占 clip 声源，流不受影响
            var clipSource = f.Source(plain);
            AudioHandle stolenBy = f.Play(AudioPlayDesc.Clip(AudioType.Voice, clip).Looping());
            Assert.That(f.IsPlaying(plain), Is.False);
            Assert.That(f.IsPlaying(stream), Is.True);
            Assert.That(f.Source(stolenBy), Is.SameAs(clipSource));

            // 一路流声源：新流只抢占流声源，clip 不受影响
            AudioHandle second = f.Play(AudioPlayDesc.Stream(AudioType.Voice, new ConstantStream()));
            Assert.That(f.IsPlaying(stream), Is.False);
            Assert.That(f.IsPlaying(stolenBy), Is.True);
            Assert.That(f.Agent(second).Kind, Is.EqualTo(AudioVoiceKind.Stream));
            f.CheckOwnership();
            f.Audio.Master.StopAll();
            f.Tick();
            f.CheckIdle();
            yield return null;
        }

        [UnityTest]
        public IEnumerator StreamRequestsReportEveryRejectionReason()
        {
            RequireStreams();
            using var f = new AudioFixture(streams: 1, initialize: false);
            AudioFixture.Set(f.Groups[(int)AudioType.Sound], "m_MaxStreamCount", 0);
            f.Reinitialize();
            var head = f.Resources.Keep(new GameObject("head")).transform;
            using var buffer = new AudioStreamBuffer(16000);
            Assert.That(f.TryPlay(AudioPlayDesc.Stream(AudioType.Voice, (IAudioStream)null), out _), Is.EqualTo(AudioPlayError.InvalidPayload));
            Assert.That(f.TryPlay(AudioPlayDesc.Stream(AudioType.Voice, (AudioStreamBuffer)null), out _), Is.EqualTo(AudioPlayError.InvalidPayload));
            Assert.That(f.TryPlay(AudioPlayDesc.Stream(AudioType.Voice, new ConstantStream()).Follow(null), out _), Is.EqualTo(AudioPlayError.InvalidArgument));

            AudioHandle playing = f.Play(AudioPlayDesc.Stream(AudioType.Voice, buffer).Follow(head));
            Assert.That(f.TryPlay(AudioPlayDesc.Stream(AudioType.Sound, buffer), out _), Is.EqualTo(AudioPlayError.StreamVoicesDisabled),
                "Sound has no stream voices in this fixture.");
            var other = AudioPlayDesc.Stream(AudioType.Voice, buffer);
            Assert.That(f.TryPlay(other, out _), Is.EqualTo(AudioPlayError.StreamAlreadyPlaying), "One buffer has one consumer.");
            Assert.That(f.IsPlaying(playing), Is.True, "A rejected request never steals.");

            var disposed = new AudioStreamBuffer(16000);
            disposed.Dispose();
            Assert.That(f.TryPlay(AudioPlayDesc.Stream(AudioType.Voice, disposed), out _), Is.EqualTo(AudioPlayError.InvalidPayload));

            f.Audio.Stop(playing);
            f.Tick();
            f.CheckIdle();
            f.CheckOwnership();
            yield return null;
        }

        [UnityTest]
        public IEnumerator InjectedStreamlessCapabilitiesBehaveLikeWebGL()
        {
            using var f = new AudioFixture(streams: 4, initialStreams: 2, initialize: false);
            var caps = AudioPlatform.CompiledCapabilities;
            f.Capabilities = new AudioCapabilities(false, AudioStreamBackend.None, caps.LowPassOcclusion, caps.SyncLoad, caps.Resources);
            f.Reinitialize();
            Assert.That(f.Audio.Capabilities.Streams, Is.False);
            Assert.That(f.Audio.Capabilities.StreamBackend, Is.EqualTo(AudioStreamBackend.None));
            Assert.That(f.Audio.StreamCarrier, Is.Null);
            Assert.That(f.Root.GetComponentsInChildren<AudioStreamPort>(true), Is.Empty);
            for (int t = 0; t < AudioTypes.Count; t++) Assert.That(f.Audio.GetCategory((AudioType)t).StreamPool, Is.Null);

            using var buffer = new AudioStreamBuffer(16000);
            Assert.That(buffer.Write(new float[256]), Is.EqualTo(256));
            Assert.That(f.TryPlay(AudioPlayDesc.Stream(AudioType.Voice, buffer), out _), Is.EqualTo(AudioPlayError.StreamsNotSupported));
            Assert.That(f.TryPlay(AudioPlayDesc.Stream(AudioType.Voice, new ConstantStream()), out _), Is.EqualTo(AudioPlayError.StreamsNotSupported));
            buffer.Complete();
            f.CheckIdle();
            yield return null;
        }

        [UnityTest]
        public IEnumerator BufferStreamsPlayIn2D3DAndFollowModesAndEndNaturally()
        {
            RequireStreams();
            yield return RequireRunningOutput();
            using var f = new AudioFixture(streams: 3);
            var head = f.Resources.Keep(new GameObject("head")).transform;
            var samples = new float[1600];
            for (int i = 0; i < samples.Length; i++) samples[i] = 0.25f;
            var buffers = new AudioStreamBuffer[3];
            var handles = new AudioHandle[3];
            try
            {
                for (int i = 0; i < buffers.Length; i++)
                {
                    buffers[i] = new AudioStreamBuffer(16000, prebufferMs: 0);
                    Assert.That(buffers[i].Write(samples), Is.EqualTo(samples.Length));
                    buffers[i].Complete();
                }

                handles[0] = f.Play(AudioPlayDesc.Stream(AudioType.Voice, buffers[0]));
                handles[1] = f.Play(AudioPlayDesc.Stream(AudioType.Voice, buffers[1]).At(new Vector3(3, 0, 0)));
                handles[2] = f.Play(AudioPlayDesc.Stream(AudioType.Voice, buffers[2]).Follow(head));
                foreach (var handle in handles) yield return WaitUntilEnded(f, handle);
                foreach (var handle in handles) Assert.That(f.IsPlaying(handle), Is.False, "A drained, completed buffer ends its voice.");
                foreach (var buffer in buffers) Assert.That(buffer.BufferedFrames, Is.Zero);
                f.Tick();
                f.CheckIdle();
                f.CheckOwnership();

                // 结束后消费权已归还，同一缓冲可以再次播放（已完成的缓冲会立即结束）
                AudioHandle again = f.Play(AudioPlayDesc.Stream(AudioType.Voice, buffers[0]));
                yield return WaitUntilEnded(f, again);
                Assert.That(f.IsPlaying(again), Is.False);
            }
            finally
            {
                foreach (var buffer in buffers) buffer?.Dispose();
            }
        }

        [UnityTest]
        public IEnumerator ManagedStreamIsReadOnTheAudioThreadAndEndsWhenReadReturnsFalse()
        {
            RequireStreams();
            yield return RequireRunningOutput();
            using var f = new AudioFixture(streams: 1);
            var stream = new ConstantStream { Value = 0.5f };
            AudioHandle handle = f.Play(AudioPlayDesc.Stream(AudioType.Voice, stream));
            double deadline = Time.realtimeSinceStartupAsDouble + 1;
            while (Volatile.Read(ref stream.Reads) == 0 && Time.realtimeSinceStartupAsDouble < deadline) yield return null;
            Assert.That(Volatile.Read(ref stream.Reads), Is.GreaterThan(0), "The audio thread pulls the stream within 1 s.");
            Assert.That(Volatile.Read(ref stream.SampleRate), Is.EqualTo(AudioSettings.outputSampleRate));
            Assert.That(f.IsPlaying(handle), Is.True);

            Volatile.Write(ref stream.ReadsBeforeEnd, 0);
            yield return WaitUntilEnded(f, handle);
            Assert.That(f.IsPlaying(handle), Is.False);
            int reads = Volatile.Read(ref stream.Reads);
            yield return AudioFixture.Frames(5);
            Assert.That(Volatile.Read(ref stream.Reads), Is.EqualTo(reads), "An ended stream is never read again.");
            f.CheckIdle();
            f.CheckOwnership();
        }

        [UnityTest]
        public IEnumerator StopReleasesTheConsumerSoTheBufferCanBeReplayed()
        {
            RequireStreams();
            using var f = new AudioFixture(streams: 1);
            using var buffer = new AudioStreamBuffer(16000);
            var samples = new float[4000];
            buffer.Write(samples);
            AudioHandle first = f.Play(AudioPlayDesc.Stream(AudioType.Voice, buffer));
            Assert.That(f.Audio.Stop(first), Is.True);
            Assert.That(f.Agent(first), Is.Null);

            // 停止不阻塞：音频线程正在读取时，消费权在下一帧确认读取结束后才归还
            AudioPlayError error = AudioPlayError.StreamAlreadyPlaying;
            AudioHandle second = default;
            double deadline = Time.realtimeSinceStartupAsDouble + 1;
            while (error == AudioPlayError.StreamAlreadyPlaying && Time.realtimeSinceStartupAsDouble < deadline)
            {
                f.Tick();
                error = f.TryPlay(AudioPlayDesc.Stream(AudioType.Voice, buffer), out second);
                if (error == AudioPlayError.StreamAlreadyPlaying) yield return null;
            }

            Assert.That(error, Is.EqualTo(AudioPlayError.None));
            Assert.That(f.IsPlaying(second), Is.True);
            f.Audio.Stop(second);
            f.Tick();
            f.CheckIdle();
            f.CheckOwnership();
        }

        [UnityTest]
        public IEnumerator StreamsStopWithTheirFollowTargetAndServiceShutdownReleasesBuffers()
        {
            RequireStreams();
            using var f = new AudioFixture(streams: 2);
            var head = f.Resources.Keep(new GameObject("head")).transform;
            using var followed = new AudioStreamBuffer(16000);
            using var flat = new AudioStreamBuffer(16000);
            AudioHandle onHead = f.Play(AudioPlayDesc.Stream(AudioType.Voice, followed).Follow(head));
            AudioHandle loose = f.Play(AudioPlayDesc.Stream(AudioType.Voice, flat));
            Object.Destroy(head.gameObject);
            yield return null;
            f.Tick();
            Assert.That(f.IsPlaying(onHead), Is.False, "Streams stop with their follow target.");
            Assert.That(f.IsPlaying(loose), Is.True);

            f.Shutdown();
            yield return null;
            Assert.That(f.Root.GetComponentsInChildren<AudioStreamPort>(true), Is.Empty);

            // 服务释放时已排空延迟释放队列，新服务可以立即再次消费这两个缓冲
            f.Reinitialize();
            AudioHandle replayFollowed = f.Play(AudioPlayDesc.Stream(AudioType.Voice, followed));
            AudioHandle replayFlat = f.Play(AudioPlayDesc.Stream(AudioType.Voice, flat));
            f.Audio.Stop(replayFollowed);
            f.Audio.Stop(replayFlat);
            f.Tick();
            f.CheckIdle();
            f.CheckOwnership();
        }

        [UnityTest]
        public IEnumerator StreamVoiceRecyclesBetweenBufferAndManagedCallbackWithoutLeaks()
        {
            RequireStreams();
            using var f = new AudioFixture(streams: 1);
            using var buffer = new AudioStreamBuffer(16000, prebufferMs: 0, smoothUnderrun: true);
            buffer.Write(new float[1600]);

            AudioHandle ringFirst = f.Play(AudioPlayDesc.Stream(AudioType.Voice, buffer));
            var voiceSource = f.Source(ringFirst);
            Assert.That(f.IsPlaying(ringFirst), Is.True);
            Assert.That(f.Audio.Stop(ringFirst), Is.True);
            yield return null;
            f.Tick();

            var managed = new ConstantStream { Value = 0.25f };
            AudioHandle callbackHandle = f.Play(AudioPlayDesc.Stream(AudioType.Voice, managed));
            Assert.That(f.Source(callbackHandle), Is.SameAs(voiceSource), "same pooled stream voice is reused for managed callback");
            Assert.That(f.IsPlaying(callbackHandle), Is.True);
            Assert.That(f.Audio.Stop(callbackHandle), Is.True);
            yield return null;
            f.Tick();

            AudioHandle ringSecond = f.Play(AudioPlayDesc.Stream(AudioType.Voice, buffer));
            Assert.That(f.Source(ringSecond), Is.SameAs(voiceSource), "same pooled stream voice switches back to ring buffer");
            Assert.That(f.IsPlaying(ringSecond), Is.True);
            Assert.That(f.Audio.Stop(ringSecond), Is.True);
            yield return null;
            f.Tick();

            f.CheckIdle();
            f.CheckOwnership();
        }

        [UnityTest]
        public IEnumerator RapidStreamVoiceStealingBetweenBuffersAndCallbacksStaysClean()
        {
            RequireStreams();
            using var f = new AudioFixture(streams: 1);
            using var ring1 = new AudioStreamBuffer(16000, prebufferMs: 0, smoothUnderrun: true);
            using var ring2 = new AudioStreamBuffer(16000, prebufferMs: 0, smoothUnderrun: true);
            ring1.Write(new float[1600]);
            ring2.Write(new float[1600]);
            var cb1 = new ConstantStream { Value = 0.25f };
            var cb2 = new ConstantStream { Value = 0.5f };

            // 同帧高频抢占切换：ring1 -> ring2 -> cb1 -> cb2 -> ring1，验证无跨会话污染、无泄漏
            AudioHandle h1 = f.Play(AudioPlayDesc.Stream(AudioType.Voice, ring1));
            AudioHandle h2 = f.Play(AudioPlayDesc.Stream(AudioType.Voice, ring2));
            Assert.That(f.IsPlaying(h1), Is.False);
            Assert.That(f.IsPlaying(h2), Is.True);

            AudioHandle h3 = f.Play(AudioPlayDesc.Stream(AudioType.Voice, cb1));
            AudioHandle h4 = f.Play(AudioPlayDesc.Stream(AudioType.Voice, cb2));
            Assert.That(f.IsPlaying(h3), Is.False);
            Assert.That(f.IsPlaying(h4), Is.True);

            f.Audio.Stop(h4);
            yield return null;
            f.Tick();

            // 停止释放后可再次安全复用原缓冲
            AudioHandle h5 = f.Play(AudioPlayDesc.Stream(AudioType.Voice, ring1));
            Assert.That(f.IsPlaying(h5), Is.True);
            f.Audio.Stop(h5);
            yield return null;
            f.Tick();

            f.CheckIdle();
            f.CheckOwnership();
        }
    }
}
