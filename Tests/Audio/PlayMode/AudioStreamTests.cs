using System;
using System.Collections;
using System.Reflection;
using System.Threading;
using AlicizaX.Audio.Runtime;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using AudioType = AlicizaX.Audio.Runtime.AudioType;
using Object = UnityEngine.Object;

namespace AlicizaX.Audio.Tests
{
    public sealed class AudioStreamTests : AudioTestBase
    {
        private static readonly MethodInfo FilterRead =
            typeof(AudioStreamFilter).GetMethod("OnAudioFilterRead", BindingFlags.Instance | BindingFlags.NonPublic);

        private sealed class ConstantStream : IAudioStream
        {
            public float Value;
            public int Reads;
            public int SampleRate;

            public void Read(Span<float> samples, int sampleRate)
            {
                Interlocked.Increment(ref Reads);
                SampleRate = sampleRate;
                samples.Fill(Value);
            }
        }

        // 直接驱动滤波器，不依赖测试环境里真的有音频输出
        private static float[] Filter(AudioStreamFilter filter, int channels, params float[] data)
        {
            FilterRead.Invoke(filter, new object[] { data, channels });
            return data;
        }

        [UnityTest]
        public IEnumerator StreamRunsBeforeOcclusionAndScalesTheSpatializedCarrier()
        {
            using var f = new AudioFixture();
            AudioFixture.Set(f.Groups[(int)AudioType.Voice], "m_OcclusionEnabled", true);
            f.Reinitialize();
            var head = f.Resources.Keep(new GameObject("head")).transform;
            var stream = new ConstantStream { Value = 0.5f };

            ulong handle = f.Audio.PlayFollow(AudioType.Voice, stream, head, Vector3.up, 0.7f, default, default);
            Assert.That(handle, Is.Not.Zero);
            Assert.That(f.Audio.IsPlaying(handle), Is.True);
            var source = f.Source(handle);
            Assert.That(source.loop, Is.True);
            Assert.That(source.clip, Is.Not.Null);
            Assert.That(source.volume, Is.EqualTo(0.7f).Within(0.001f));

            var components = source.GetComponents<Component>();
            int streamIndex = Array.FindIndex(components, c => c is AudioStreamFilter);
            int lowPassIndex = Array.FindIndex(components, c => c is AudioLowPassFilter);
            Assert.That(streamIndex, Is.GreaterThan(0));
            Assert.That(streamIndex, Is.LessThan(lowPassIndex), "Occlusion low-pass must filter the stream, not just the carrier.");

            var filter = (AudioStreamFilter)components[streamIndex];
            // 两帧立体声，载波已经带上了衰减和声像
            Assert.That(Filter(filter, 2, 0.8f, 0.4f, 1f, 1f), Is.EqualTo(new[] { 0.4f, 0.2f, 0.5f, 0.5f }).Within(1e-6f));
            Assert.That(stream.SampleRate, Is.EqualTo(AudioSettings.outputSampleRate));

            f.Audio.Stop(handle);
            int reads = Volatile.Read(ref stream.Reads);
            Assert.That(Filter(filter, 2, 0.8f, 0.4f), Is.EqualTo(new[] { 0.8f, 0.4f }), "Stopped streams are detached.");
            Assert.That(Volatile.Read(ref stream.Reads), Is.EqualTo(reads));
            f.CheckIdle();
            f.CheckOwnership();
            yield return null;
        }

        [UnityTest]
        public IEnumerator ReusedSourcePassesClipsThroughAndKeepsOneFilter()
        {
            using var f = new AudioFixture(voices: 1);
            var clip = f.Clip("plain");
            var head = f.Resources.Keep(new GameObject("head")).transform;
            var stream = new ConstantStream { Value = 0.5f };

            ulong first = f.Audio.PlayFollow(AudioType.Voice, stream, head, Vector3.zero, 1f, default, default);
            var source = f.Source(first);
            var filter = source.GetComponent<AudioStreamFilter>();

            // 只有一个声源，普通 clip 会把流的声源抢走
            ulong plain = f.Audio.Play(AudioType.Voice, clip, true);
            Assert.That(f.Audio.IsPlaying(first), Is.False);
            Assert.That(f.Source(plain), Is.SameAs(source));
            Assert.That(source.clip, Is.SameAs(clip));
            Assert.That(Filter(filter, 2, 0.8f, 0.4f), Is.EqualTo(new[] { 0.8f, 0.4f }), "A dormant stream filter passes clips through.");
            f.Audio.Stop(plain);

            ulong second = f.Audio.PlayFollow(AudioType.Voice, stream, head, Vector3.zero, 1f, default, default);
            Assert.That(f.Source(second), Is.SameAs(source));
            Assert.That(source.GetComponents<AudioStreamFilter>(), Has.Length.EqualTo(1));
            Assert.That(Filter(filter, 1, 1f), Is.EqualTo(new[] { 0.5f }));
            f.CheckOwnership();

            Object.Destroy(head.gameObject);
            yield return null;
            f.Tick();
            Assert.That(f.Audio.IsPlaying(second), Is.False, "Streams stop with their follow target.");
            Assert.That(Filter(filter, 1, 1f), Is.EqualTo(new[] { 1f }));
            f.CheckIdle();
            f.CheckOwnership();
        }

        [UnityTest]
        public IEnumerator InvalidStreamRequestsAreRejected()
        {
            using var f = new AudioFixture();
            var head = f.Resources.Keep(new GameObject("head")).transform;
            Assert.That(f.Audio.PlayFollow(AudioType.Voice, (IAudioStream)null, head, Vector3.zero, 1f, default, default), Is.Zero);
            Assert.That(f.Audio.PlayFollow(AudioType.Voice, new ConstantStream(), null, Vector3.zero, 1f, default, default), Is.Zero);
            f.CheckIdle();
            yield return null;
        }
    }
}
