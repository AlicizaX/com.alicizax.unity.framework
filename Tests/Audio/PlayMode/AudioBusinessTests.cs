using System;
using System.Collections;
using System.Collections.Generic;
using AlicizaX.Audio.Runtime;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using AudioType = AlicizaX.Audio.Runtime.AudioType;
using Object = UnityEngine.Object;

namespace AlicizaX.Audio.Tests
{
    public sealed class AudioBusinessTests : AudioTestBase
    {
        [TestCase(AudioType.Sound, AudioCachePolicy.None)]
        [TestCase(AudioType.Sound, AudioCachePolicy.Ttl)]
        [TestCase(AudioType.Sound, AudioCachePolicy.Pin)]
        [TestCase(AudioType.UISound, AudioCachePolicy.None)]
        [TestCase(AudioType.UISound, AudioCachePolicy.Ttl)]
        [TestCase(AudioType.UISound, AudioCachePolicy.Pin)]
        [TestCase(AudioType.Music, AudioCachePolicy.None)]
        [TestCase(AudioType.Music, AudioCachePolicy.Ttl)]
        [TestCase(AudioType.Music, AudioCachePolicy.Pin)]
        [TestCase(AudioType.Voice, AudioCachePolicy.None)]
        [TestCase(AudioType.Voice, AudioCachePolicy.Ttl)]
        [TestCase(AudioType.Voice, AudioCachePolicy.Pin)]
        [TestCase(AudioType.Ambient, AudioCachePolicy.None)]
        [TestCase(AudioType.Ambient, AudioCachePolicy.Ttl)]
        [TestCase(AudioType.Ambient, AudioCachePolicy.Pin)]
        public void CategoryPolicyAndDirectClipOwnership(AudioType category, AudioCachePolicy policy)
        {
            using var f = new AudioFixture();
            var clip = f.Clip("a");
            AudioHandle addressHandle = f.Play(AudioPlayDesc.Address(category, "a").Looping().WithVolume(0.5f).WithCache(policy));
            AudioHandle borrowedHandle = f.Play(AudioPlayDesc.Clip(category, clip).Looping());
            Assert.That(f.Entry("a").RefCount, Is.EqualTo(1));
            f.Audio.Stop(addressHandle);
            Assert.That(f.ClipCount, Is.EqualTo(policy == AudioCachePolicy.None ? 0 : 1));
            Assert.That(f.IsPlaying(borrowedHandle), Is.True);
            f.Audio.Stop(borrowedHandle);
            Assert.That(clip, Is.Not.Null, "Caller-owned clips must never be destroyed by Audio.");
            f.CheckIdle();
        }

        [TestCase(0)] [TestCase(1)] [TestCase(31)] [TestCase(32)]
        [TestCase(63)] [TestCase(64)] [TestCase(127)] [TestCase(128)]
        [TestCase(255)] [TestCase(256)]
        public void PriorityBoundariesAndFifoStealing(int priority)
        {
            using var f = new AudioFixture(voices: 2);
            var clip = f.Clip("a");
            AudioFixture.Set(f.Groups[0], "m_SourcePriority", 256);
            var desc = AudioPlayDesc.Clip(AudioType.Sound, clip).Looping().WithPriority(priority);
            AudioHandle oldest = f.Play(desc);
            AudioHandle newer = f.Play(desc);
            AudioHandle latest = f.Play(desc);
            Assert.That(f.IsPlaying(oldest), Is.False);
            Assert.That(f.IsPlaying(newer), Is.True);
            Assert.That(f.IsPlaying(latest), Is.True);
            f.Audio.Stop(newer);
            f.Audio.Stop(latest);
            f.CheckIdle();
        }

        [Test]
        public void RandomPriorityChurnMatchesReferenceModel()
        {
            using var f = new AudioFixture(voices: 32);
            var clip = f.Clip("a");
            var active = new List<(AudioHandle handle, int priority)>();
            var random = new System.Random(716);
            for (int i = 0; i < 10000; i++)
            {
                if (active.Count > 0 && random.Next(4) == 0)
                {
                    int index = random.Next(active.Count);
                    Assert.That(f.Audio.Stop(active[index].handle), Is.True);
                    active.RemoveAt(index);
                    continue;
                }
                int priority = random.Next(1, 257);
                int victim = 0;
                for (int j = 1; j < active.Count; j++)
                    if (active[j].priority < active[victim].priority) victim = j;
                var error = f.TryPlay(AudioPlayDesc.Clip(AudioType.Sound, clip).Looping().WithPriority(priority), out AudioHandle handle);
                if (active.Count == 32 && priority < active[victim].priority)
                {
                    Assert.That(error, Is.EqualTo(AudioPlayError.NoVoice));
                    continue;
                }
                if (active.Count == 32)
                {
                    Assert.That(f.IsPlaying(active[victim].handle), Is.False);
                    active.RemoveAt(victim);
                }
                Assert.That(error, Is.EqualTo(AudioPlayError.None));
                active.Add((handle, priority));
            }
            foreach (var voice in active) Assert.That(f.IsPlaying(voice.handle), Is.True);
            f.Audio.Master.StopAll();
            f.CheckIdle();
        }

        [Test]
        public void InvalidPlaybackDoesNotStealAnExistingVoice()
        {
            using var f = new AudioFixture(voices: 1);
            var clip = f.Clip("a");
            AudioHandle handle = f.Play(AudioPlayDesc.Clip(AudioType.Sound, clip).Looping());
            Assert.That(f.TryPlay(AudioPlayDesc.Address(AudioType.Sound, null), out _), Is.EqualTo(AudioPlayError.InvalidPayload));
            Assert.That(f.TryPlay(AudioPlayDesc.Address(AudioType.Sound, string.Empty), out _), Is.EqualTo(AudioPlayError.InvalidPayload));
            Assert.That(f.TryPlay(AudioPlayDesc.Clip(AudioType.Sound, null), out _), Is.EqualTo(AudioPlayError.InvalidPayload));
            Assert.That(f.TryPlay(AudioPlayDesc.Clip((AudioType)999, clip), out _), Is.EqualTo(AudioPlayError.InvalidType));
            Assert.That(f.TryPlay(AudioPlayDesc.Clip(AudioType.Sound, clip).Follow(null), out _), Is.EqualTo(AudioPlayError.InvalidArgument));
            Assert.That(f.TryPlay(default, out _), Is.EqualTo(AudioPlayError.InvalidPayload));
            Assert.That(f.Audio.Play(AudioType.Sound, (AudioClip)null), Is.EqualTo(AudioHandle.None));
            Assert.That(f.IsPlaying(handle), Is.True);
            Assert.That(f.Audio.Stop(new AudioHandle(ulong.MaxValue)), Is.False);
            Assert.That(f.Audio.SetVolume(AudioHandle.None, 1), Is.False);
            Assert.That(f.Audio.SetPaused(AudioHandle.None, true), Is.False);
            Assert.That(f.Audio.GetState(AudioHandle.None), Is.EqualTo(AudioPlaybackState.None));
        }

        [Test]
        public void FadeAndVolumeTransitionsReleaseAtTheirDeadline()
        {
            using var f = new AudioFixture();
            f.Clip("a");
            AudioHandle handle = f.Play(AudioPlayDesc.Address(AudioType.Music, "a").Looping().WithVolume(0.8f).WithFade(0.5f).WithPitch(1.25f));
            var source = f.Source(handle);
            Assert.That(source.volume, Is.Zero.Within(0.001f));
            Assert.That(source.pitch, Is.EqualTo(1.25f));
            f.Tick(0.25f);
            Assert.That(source.volume, Is.EqualTo(0.4f).Within(0.001f));
            f.Audio.SetVolume(handle, 0.4f, 0.5f);
            f.Tick(0.25f);
            Assert.That(source.volume, Is.EqualTo(0.6f).Within(0.001f));
            f.Audio.Stop(handle, 0.5f);
            f.Tick(0.25f);
            Assert.That(f.IsPlaying(handle), Is.True);
            f.Tick(0.25f);
            Assert.That(f.IsPlaying(handle), Is.False);
            Assert.That(source.clip, Is.Null);
            f.CheckIdle();
        }

        [UnityTest]
        public IEnumerator NaturalCompletionAndInactiveTargetsReleaseReferences()
        {
            using var f = new AudioFixture();
            f.Clip("short", 0.02f);
            AudioHandle handle = f.Audio.Play(AudioType.Sound, "short");
            double deadline = Time.realtimeSinceStartupAsDouble + 2;
            while (f.IsPlaying(handle) && Time.realtimeSinceStartupAsDouble < deadline)
            {
                yield return null;
                f.Tick();
            }
            Assert.That(f.IsPlaying(handle), Is.False);
            var target = f.Resources.Keep(new GameObject("follow"));
            handle = f.Play(AudioPlayDesc.Address(AudioType.Ambient, "short").Follow(target.transform, Vector3.one).Looping());
            target.transform.position = new Vector3(2, 3, 4);
            f.Tick();
            Assert.That(f.Source(handle).transform.position, Is.EqualTo(target.transform.position + Vector3.one));
            target.SetActive(false);
            f.Tick();
            Assert.That(f.IsPlaying(handle), Is.False);
            f.CheckIdle();
        }

        [Test]
        public void SpatialOverrideAndCategoryDisableCleanUpOnlyTheirGroup()
        {
            using var f = new AudioFixture();
            var clip = f.Clip("a");
            var spatial = new AudioSpatialOptions(0.75f, 3, 20, AudioRolloffMode.Linear);
            AudioHandle sound = f.Play(AudioPlayDesc.Clip(AudioType.Sound, clip).At(new Vector3(1, 2, 3)).Looping().WithSpatial(spatial));
            AudioHandle music = f.Play(AudioPlayDesc.Clip(AudioType.Music, clip).Looping());
            var source = f.Source(sound);
            Assert.That(source.minDistance, Is.EqualTo(3));
            Assert.That(source.maxDistance, Is.EqualTo(20));
            Assert.That(source.spatialBlend, Is.EqualTo(0.75f));
            Assert.That(source.rolloffMode, Is.EqualTo(AudioRolloffMode.Linear));
            f.Audio.Bus(AudioType.Sound).Enabled = false;
            Assert.That(f.IsPlaying(sound), Is.False);
            Assert.That(f.TryPlay(AudioPlayDesc.Clip(AudioType.Sound, clip), out _), Is.EqualTo(AudioPlayError.BusDisabled));
            Assert.That(f.IsPlaying(music), Is.True);
            f.Audio.Bus(AudioType.Sound).Enabled = true;
            f.Play(AudioPlayDesc.Clip(AudioType.Sound, clip));
        }

        [UnityTest]
        public IEnumerator EmitterCanReplayAfterNaturalCompletionAndReleasesOnDisable()
        {
            using var f = new AudioFixture();
            var clip = f.Clip("a", 0.02f);
            var host = f.Resources.Keep(new GameObject("emitter"));
            host.SetActive(false);
            var emitter = host.AddComponent<AudioEmitter>();
            AudioFixture.Set(emitter, "m_Clip", clip);
            var mode = typeof(AudioEmitter).GetNestedType("AudioEmitterClipMode", System.Reflection.BindingFlags.NonPublic);
            AudioFixture.Set(emitter, "m_ClipMode", Enum.ToObject(mode, 1));
            AudioFixture.Set(emitter, "m_Loop", false);
            host.SetActive(true);
            AudioHandle first = emitter.Handle;
            Assert.That(emitter.IsPlaying, Is.True);
            var agent = f.Agent(first);
            f.Source(first).Stop();
            double deadline = Time.realtimeSinceStartupAsDouble + 2;
            while (AudioSettings.dspTime <= agent.EndDsp && Time.realtimeSinceStartupAsDouble < deadline) yield return null;
            f.Tick();
            Assert.That(emitter.IsPlaying, Is.False);
            emitter.Play();
            Assert.That(emitter.Handle, Is.Not.EqualTo(first));
            Assert.That(emitter.IsPlaying, Is.True);
            host.SetActive(false);
            f.Tick(1);
            f.CheckIdle();
            yield return null;
        }

        [UnityTest]
        public IEnumerator EmitterRebindsAfterTheServiceIsRecreatedWithoutTouchingNewVoices()
        {
            using var f = new AudioFixture();
            var clip = f.Clip("a");
            var host = f.Resources.Keep(new GameObject("emitter"));
            host.SetActive(false);
            var emitter = host.AddComponent<AudioEmitter>();
            AudioFixture.Set(emitter, "m_Clip", clip);
            var mode = typeof(AudioEmitter).GetNestedType("AudioEmitterClipMode", System.Reflection.BindingFlags.NonPublic);
            AudioFixture.Set(emitter, "m_ClipMode", Enum.ToObject(mode, 1));
            host.SetActive(true);
            Assert.That(emitter.IsPlaying, Is.True);

            f.Reinitialize();
            Assert.That(emitter.IsPlaying, Is.False);
            // 新服务的句柄表从头分配，这个声源很可能拿到与 Emitter 旧句柄相同的值
            AudioHandle other = f.Play(AudioPlayDesc.Clip(AudioType.Ambient, clip).Looping());
            emitter.Play();
            Assert.That(emitter.IsPlaying, Is.True);
            Assert.That(f.Agent(emitter.Handle), Is.Not.Null, "plays on the recreated service");
            Assert.That(emitter.Handle, Is.Not.EqualTo(other));
            emitter.Stop();
            Assert.That(f.IsPlaying(other), Is.True, "the old handle never reaches voices of the new service");
            f.Audio.Stop(other, AudioFade.Immediate);
            host.SetActive(false);
            f.Tick(1);
            f.CheckIdle();
            yield return null;
        }

        [UnityTest]
        public IEnumerator ServiceShutdownAfterExternalSourceDestroyReleasesEverySource()
        {
            using var f = new AudioFixture();
            var clip = f.Clip("a");
            AudioHandle handle = f.Play(AudioPlayDesc.Clip(AudioType.Sound, clip).Looping());
            Object.Destroy(f.Source(handle).gameObject);
            yield return null;
            AppServices.Unregister(f.Audio);
            yield return null;
            Assert.That(f.Root.GetComponentsInChildren<AudioSource>(true), Is.Empty);
            Assert.That(f.Root, Is.Not.Null, "A borrowed root must survive service shutdown.");
        }
    }
}
