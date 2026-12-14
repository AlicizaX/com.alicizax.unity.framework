using System;
using System.Text.RegularExpressions;
using AlicizaX.Audio.Runtime;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using AudioType = AlicizaX.Audio.Runtime.AudioType;

namespace AlicizaX.Audio.Tests
{
    public sealed class AudioCacheTests : AudioTestBase
    {
        [TestCase(AudioCachePolicy.None, 0)]
        [TestCase(AudioCachePolicy.Ttl, 1)]
        [TestCase(AudioCachePolicy.Pin, 1)]
        public void PreloadReportsLoadSuccessRegardlessOfRetention(AudioCachePolicy policy, int retained)
        {
            using var f = new AudioFixture();
            f.Clip("clip");
            Assert.That(f.Audio.Preload("clip", policy), Is.True);
            Assert.That(f.ClipCount, Is.EqualTo(retained));
            f.Audio.ClearCache(true);
            Assert.That(f.Loader.LiveHandles, Is.Zero);
        }

        [Test]
        public void NewEntriesTakeTheirFirstUseTimeFromTheInjectedPlatform()
        {
            using var f = new AudioFixture(initialize: false);
            f.Platform = new ManualAudioPlatform { Realtime = 123456f };
            f.Reinitialize();
            f.Clip("a");
            f.Loader.CompleteImmediately = false;
            // 播放路径只在创建条目时记一次时间，加载完成、声源释放前不会再更新
            AudioHandle handle = f.Play(AudioPlayDesc.Address(AudioType.Sound, "a").LoadAsync());
            Assert.That(f.Entry("a").LastUseTime, Is.EqualTo(123456f));
            f.Loader.Complete("a");
            f.Tick();
            f.Audio.Stop(handle, AudioFade.Immediate);
            f.Audio.ClearCache(true);
            Assert.That(f.Loader.LiveHandles, Is.Zero);
        }

        [Test]
        public void CacheHitsUseTheFrameClockWithoutReadingThePlatformClock()
        {
            var platform = new ManualAudioPlatform();
            using var f = new AudioFixture(initialize: false);
            f.Platform = platform;
            f.Reinitialize();
            f.Clip("a");
            Assert.That(f.Audio.Preload("a"), Is.True);
            AudioClipCacheEntry entry = f.Entry("a");
            f.Tick();
            float frame = platform.Realtime;

            // 帧内平台时钟继续走，缓存仍记本帧开头的时间；命中、引用、释放都不读平台时钟
            platform.Realtime += 5f;
            int reads = platform.RealtimeReads;
            for (int i = 0; i < 100; i++)
            {
                Assert.That(f.Audio.Preload("a"), Is.True);
                f.Audio.ClipCache.Retain(entry);
                f.Audio.ClipCache.Release(entry);
            }

            Assert.That(platform.RealtimeReads, Is.EqualTo(reads));
            Assert.That(entry.LastUseTime, Is.EqualTo(frame));
            f.CheckOwnership();

            // 下一帧推进时钟后，过期仍按 TTL 计算
            platform.Realtime = frame + f.Config.ClipCacheTtl - 1f;
            f.Tick();
            Assert.That(f.ClipCount, Is.EqualTo(1));
            f.Tick(2f);
            Assert.That(f.ClipCount, Is.Zero);
            Assert.That(f.Loader.LiveHandles, Is.Zero);
        }

        [Test]
        public void CapacityEvictsLeastRecentlyUsedIdleEntry()
        {
            using var f = new AudioFixture(2);
            foreach (string key in new[] { "a", "b", "c" }) f.Clip(key);
            f.Audio.Preload("a", AudioCachePolicy.Ttl);
            f.Audio.Preload("b", AudioCachePolicy.Ttl);
            f.Audio.Preload("a", AudioCachePolicy.Ttl);
            f.Audio.Preload("c", AudioCachePolicy.Ttl);
            Assert.That(f.Entry("b"), Is.Null);
            Assert.That(f.Entry("a"), Is.Not.Null);
            Assert.That(f.Loader.LiveHandles, Is.EqualTo(2));
            f.CheckCache();
        }

        [Test]
        public void PinnedCapacityRejectsNewLoadsWithoutLeaking()
        {
            using var f = new AudioFixture(1);
            f.Clip("pin"); f.Clip("new");
            Assert.That(f.Audio.Preload("pin", AudioCachePolicy.Pin), Is.True);
            Assert.That(f.Audio.Preload("new"), Is.False);
            Assert.That(f.Loader.Loads, Is.EqualTo(1));
            f.Audio.ClearCache();
            Assert.That(f.ClipCount, Is.EqualTo(1));
            Assert.That(f.Audio.Unload("pin"), Is.True);
            Assert.That(f.Loader.LiveHandles, Is.Zero);
        }

        [Test]
        public void TtlExpiresOnlyIdleEntriesAndTouchRenewsDeadline()
        {
            using var f = new AudioFixture(ttl: 10);
            f.Clip("old"); f.Clip("recent"); f.Clip("pin");
            f.Audio.Preload("old", AudioCachePolicy.Ttl);
            f.Audio.Preload("recent", AudioCachePolicy.Ttl);
            f.Audio.Preload("pin", AudioCachePolicy.Pin);
            f.Entry("old").LastUseTime -= 20;
            f.Entry("recent").LastUseTime -= 20;
            f.Audio.Preload("recent", AudioCachePolicy.Ttl);
            f.Tick();
            Assert.That(f.Entry("old"), Is.Null);
            Assert.That(f.Entry("recent"), Is.Not.Null);
            Assert.That(f.Entry("pin"), Is.Not.Null);
        }

        [Test]
        public void LoadExceptionRemovesEntryAndAllowsRetry()
        {
            using var f = new AudioFixture(1);
            f.Clip("a");
            f.Loader.ThrowOnLoad = true;
            Assert.Throws<InvalidOperationException>(() => f.Audio.Preload("a"));
            Assert.That(f.ClipCount, Is.Zero);
            f.Loader.ThrowOnLoad = false;
            Assert.That(f.Audio.Preload("a"), Is.True);
        }

        [Test]
        public void SyncPlayLoaderExceptionReportsLoadFailedAndReleasesTheVoice()
        {
            using var f = new AudioFixture(1);
            f.Clip("a");
            f.Loader.ThrowOnLoad = true;
            LogAssert.Expect(LogType.Exception, new Regex("InvalidOperationException: controlled load failure"));
            Assert.That(f.TryPlay(AudioPlayDesc.Address(AudioType.Sound, "a"), out AudioHandle failed), Is.EqualTo(AudioPlayError.LoadFailed));
            Assert.That(failed, Is.EqualTo(AudioHandle.None));
            Assert.That(f.ClipCount, Is.Zero);
            f.CheckActive(AudioType.Sound, 0);
            f.CheckOwnership();
            f.Loader.ThrowOnLoad = false;
            AudioHandle handle = f.Audio.Play(AudioType.Sound, "a");
            Assert.That(handle.IsValid, Is.True);
            Assert.That(f.IsPlaying(handle), Is.True);
            f.CheckActive(AudioType.Sound, 1);
            f.CheckOwnership();
        }

        [TestCase(null)]
        [TestCase("")]
        public void InvalidAddressesDoNotCreateEntries(string address)
        {
            using var f = new AudioFixture();
            Assert.That(f.Audio.Preload(address), Is.False);
            var task = f.Audio.PreloadAsync(address, AudioCachePolicy.Pin);
            Assert.That(task.Status, Is.EqualTo(Cysharp.Threading.Tasks.UniTaskStatus.Succeeded));
            Assert.That(task.GetAwaiter().GetResult(), Is.False);
            Assert.That(f.Audio.Unload(address), Is.False);
            Assert.That(f.Loader.Loads, Is.Zero);
        }

        [Test]
        public void LowMemoryClearsTtlAndPreservesExplicitPins()
        {
            using var f = new AudioFixture();
            f.Clip("ttl"); f.Clip("pin");
            f.Audio.Preload("ttl", AudioCachePolicy.Ttl);
            f.Audio.Preload("pin", AudioCachePolicy.Pin);
            AudioFixture.Call(f.Audio, "OnLowMemory");
            Assert.That(f.Entry("ttl"), Is.Null);
            Assert.That(f.Entry("pin"), Is.Not.Null);
        }

        [Test]
        public void ResourceIdleCacheIsASeparateRetentionLayer()
        {
            using var f = new AudioFixture();
            f.Resources.Service.IdleAssetCapacity = 4;
            f.Clip("a");
            f.Audio.Preload("a");
            f.Audio.Unload("a");
            f.Resources.AssertNoReferences("a");
            Assert.That(f.Loader.LiveHandles, Is.EqualTo(1));
            f.Resources.Service.UnloadUnusedAssets(true);
            Assert.That(f.Loader.LiveHandles, Is.Zero);
        }

        [Test]
        public void AudioLowMemoryClearsAudioEntriesWhileResourceIdlePolicyRemainsSeparate()
        {
            using var f = new AudioFixture();
            f.Resources.Service.IdleAssetCapacity = 4;
            f.Clip("low-memory");
            Assert.That(f.Audio.Preload("low-memory", AudioCachePolicy.Ttl), Is.True);
            AudioFixture.Call(f.Audio, "OnLowMemory");
            Assert.That(f.ClipCount, Is.Zero);
            Assert.That(f.Loader.LiveHandles, Is.EqualTo(1));
            f.Resources.Service.UnloadUnusedAssets(true);
            Assert.That(f.Loader.LiveHandles, Is.Zero);
        }

        [TestCase(1)]
        [TestCase(64)]
        [TestCase(1024)]
        public void CacheChurnMaintainsBoundedOwnership(int capacity)
        {
            using var f = new AudioFixture(capacity);
            for (int i = 0; i < capacity * 3; i++)
            {
                string key = "clip-" + i;
                f.Clip(key, 0.01f);
                Assert.That(f.Audio.Preload(key, AudioCachePolicy.Ttl), Is.True);
            }
            f.CheckCache();
            Assert.That(f.Loader.LiveHandles, Is.EqualTo(capacity));
            f.Audio.ClearCache(true);
            Assert.That(f.Loader.LiveHandles, Is.Zero);
        }
    }
}

