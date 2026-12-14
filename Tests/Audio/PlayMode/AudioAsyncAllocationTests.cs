#if UNITY_EDITOR
using System;
using System.Collections;
using System.Runtime.CompilerServices;
using AlicizaX.Audio.Runtime;
using Cysharp.Threading.Tasks;
using NUnit.Framework;
using UnityEditorInternal;
using UnityEngine.Profiling;
using UnityEngine.TestTools;
using AudioType = AlicizaX.Audio.Runtime.AudioType;

namespace AlicizaX.Audio.Tests
{
    public sealed class AudioAsyncAllocationTests : AudioTestBase
    {
        private static object probe;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void AudioAsyncAllocationProbe() => probe = new byte[4096];

        [UnityTest]
        public IEnumerator CrossFrameRecorderFindsAllocationsAfterSuspension()
        {
            yield return AllocationCapture.MeasureFrames("cross-frame-calibration", Probe(),
                sample => Assert.That(sample.Bytes, Is.GreaterThanOrEqualTo(8192)));
            probe = null;
        }

        private static IEnumerator Probe()
        {
            AudioAsyncAllocationProbe();
            yield return null;
            yield return null;
            AudioAsyncAllocationProbe();
            yield return null;
        }

        [UnityTest]
        public IEnumerator RecorderRestoresProfilerWhenMeasuredCodeThrows()
        {
            bool enabled = ProfilerDriver.enabled;
            bool callstacks = Profiler.enableAllocationCallstacks;
            var measurement = AllocationCapture.Measure("expected-exception", 1,
                () => throw new InvalidOperationException("measurement failure"), _ => Assert.Fail("Must not verify failed workload."));
            Assert.That(measurement.MoveNext(), Is.True);
            yield return measurement.Current;
            Assert.Throws<InvalidOperationException>(() => measurement.MoveNext());
            Assert.That(ProfilerDriver.enabled, Is.EqualTo(enabled));
            Assert.That(Profiler.enableAllocationCallstacks, Is.EqualTo(callstacks));
        }

        [UnityTest]
        public IEnumerator SharedLoadsIncludeCompletionDispatchReleaseAndRepeatedCancellation()
        {
            using var f = new AudioFixture(voices: 64);
            f.Clip("a");
            f.Loader.CompleteImmediately = false;
            for (int pass = 0; pass < 4; pass++)
            {
                // PreloadAsync 每次调用分配一个等待对象，放在测量区间之外；
                // 区间内测量 64 个等待者共享一次加载、完成分发与释放的稳态开销
                var waiter = f.Audio.PreloadAsync("a", AudioCachePolicy.Ttl);
                yield return AllocationCapture.MeasureFrames("complete-64-voices-pass-" + pass, Complete(f),
                    sample => Assert.That(sample.Bytes - sample.BackendBytes, Is.LessThanOrEqualTo(pass == 0 ? 128 * 1024 : 64)), pass == 3);
                Assert.That(waiter.Status, Is.EqualTo(UniTaskStatus.Succeeded));
                Assert.That(waiter.GetAwaiter().GetResult(), Is.True);
                Assert.That(f.Loader.LiveHandles, Is.Zero);
                f.CheckOwnership();
                yield return AllocationCapture.MeasureFrames("cancel-64-voices-pass-" + pass, Cancel(f),
                    sample => Assert.That(sample.Bytes - sample.BackendBytes, Is.LessThanOrEqualTo(pass == 0 ? 16 * 1024 : 0)), pass == 3);
                Assert.That(f.Loader.LiveHandles, Is.Zero);
                f.CheckOwnership();
            }
            Assert.That(f.Loader.Loads, Is.EqualTo(8));
        }

        private static IEnumerator Complete(AudioFixture f)
        {
            var desc = AudioPlayDesc.Address(AudioType.Sound, "a").Looping().LoadAsync();
            for (int i = 0; i < 64; i++) Assert.That(f.Audio.Play(desc).IsValid, Is.True);
            f.CheckActive(AudioType.Sound, 64, 64);
            yield return null;
            yield return null;
            f.Loader.Complete("a");
            yield return AudioFixture.Frames();
            f.CheckActive(AudioType.Sound, 64, 64);
            Assert.That(f.Entry("a").RefCount, Is.EqualTo(64));
            f.Audio.Master.StopAll();
            Assert.That(f.Audio.Unload("a"), Is.True);
            yield return AudioFixture.Frames();
        }

        private static IEnumerator Cancel(AudioFixture f)
        {
            var desc = AudioPlayDesc.Address(AudioType.Sound, "a").Looping().LoadAsync();
            for (int i = 0; i < 64; i++) Assert.That(f.Audio.Play(desc).IsValid, Is.True);
            f.CheckActive(AudioType.Sound, 64, 64);
            yield return null;
            f.Audio.Master.StopAll();
            yield return AudioFixture.Frames();
        }
    }
}
#endif
