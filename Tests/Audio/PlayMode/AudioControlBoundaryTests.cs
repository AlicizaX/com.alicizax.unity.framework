using System;
using System.Collections;
using AlicizaX.Audio.Runtime;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using AudioType = AlicizaX.Audio.Runtime.AudioType;

namespace AlicizaX.Audio.Tests
{
    public sealed class AudioControlBoundaryTests : AudioTestBase
    {
        [Test]
        public void GlobalMutePreservesPlaybackAndRestoresTheLatestClampedVolume()
        {
            using var f = new AudioFixture();
            AudioHandle handle = f.Play(AudioPlayDesc.Clip(AudioType.Music, f.Clip("a")).Looping());
            f.Audio.Master.Volume = 2f;
            Assert.That(f.Audio.Master.Volume, Is.EqualTo(1f));
            Assert.That(AudioListener.volume, Is.EqualTo(1f));
            f.Audio.Master.Muted = true;
            f.Audio.Master.Volume = 0.25f;
            Assert.That(AudioListener.volume, Is.Zero);
            Assert.That(f.IsPlaying(handle), Is.True, "Muting keeps playback running.");
            f.Audio.Master.Muted = false;
            Assert.That(AudioListener.volume, Is.EqualTo(0.25f));
            f.Audio.Master.Volume = -1f;
            Assert.That(f.Audio.Master.Volume, Is.Zero);
            Assert.That(AudioListener.volume, Is.Zero);
        }

        [TestCase(AudioType.Sound)]
        [TestCase(AudioType.UISound)]
        [TestCase(AudioType.Music)]
        [TestCase(AudioType.Voice)]
        [TestCase(AudioType.Ambient)]
        public void CategoryVolumeClampAndMuteUpdateOnlyTheRequestedMixerParameter(AudioType type)
        {
            using var f = new AudioFixture();
            string parameter = type + "Volume";
            f.Audio.Bus(type).Volume = -1;
            Assert.That(f.Audio.Bus(type).Volume, Is.Zero);
            Assert.That(f.Mixer.GetFloat(parameter, out float decibels), Is.True);
            Assert.That(decibels, Is.EqualTo(-80f).Within(0.001f));
            f.Audio.Bus(type).Volume = 2;
            Assert.That(f.Audio.Bus(type).Volume, Is.EqualTo(1));
            f.Audio.Bus(type).Enabled = false;
            f.Audio.Bus(type).Volume = 0.5f;
            f.Mixer.GetFloat(parameter, out decibels);
            Assert.That(decibels, Is.EqualTo(-80f).Within(0.001f));
            f.Audio.Bus(type).Enabled = true;
            f.Mixer.GetFloat(parameter, out decibels);
            Assert.That(decibels, Is.EqualTo(-6.0206f).Within(0.001f));
            f.Audio.Bus(type).Muted = true;
            f.Mixer.GetFloat(parameter, out decibels);
            Assert.That(decibels, Is.EqualTo(-80f).Within(0.001f));
            f.Audio.Bus(type).Muted = false;
            f.Mixer.GetFloat(parameter, out decibels);
            Assert.That(decibels, Is.EqualTo(-6.0206f).Within(0.001f));
            for (int i = 0; i < AudioTypes.Count; i++)
                if ((AudioType)i != type) Assert.That(f.Audio.Bus((AudioType)i).Volume, Is.EqualTo(1f));
        }

        [Test]
        public void WarmupBoundsCapacityWithoutLeasingClipsOrStealingAnActiveVoice()
        {
            using var f = new AudioFixture(voices: 4);
            f.Audio.Bus(AudioType.Sound).Prewarm(-1);
            Assert.Throws<ArgumentOutOfRangeException>(() => f.Audio.Bus((AudioType)999));
            f.CheckActive(AudioType.Sound, 0, 0);
            f.Audio.Bus(AudioType.Sound).Prewarm(2);
            f.CheckActive(AudioType.Sound, 0, 2);
            AudioHandle playing = f.Play(AudioPlayDesc.Clip(AudioType.Sound, f.Clip("a")).Looping());
            f.Audio.Bus(AudioType.Sound).Prewarm(100);
            f.Audio.Bus(AudioType.Sound).Prewarm(1);
            f.CheckActive(AudioType.Sound, 1, 4);
            Assert.That(f.IsPlaying(playing), Is.True);
            Assert.That(f.Loader.Loads, Is.Zero);
            f.CheckActive(AudioType.Music, 0, 0);
            f.CheckOwnership();
        }

        [UnityTest]
        public IEnumerator TtlExpiresWhileScaledTimeIsPaused()
        {
            float scale = Time.timeScale;
            using var f = new AudioFixture(ttl: 0.05f);
            try
            {
                Time.timeScale = 0;
                f.Clip("a");
                Assert.That(f.Audio.Preload("a", AudioCachePolicy.Ttl), Is.True);
                Assert.That(f.Loader.LiveHandles, Is.EqualTo(1));
                double scaled = Time.timeAsDouble;
                yield return new WaitForSecondsRealtime(0.1f);
                f.Tick();
                Assert.That(Time.timeAsDouble, Is.EqualTo(scaled));
                Assert.That(f.Entry("a"), Is.Null);
                Assert.That(f.Loader.LiveHandles, Is.Zero);
            }
            finally { Time.timeScale = scale; }
        }
    }
}
