#if UNITY_EDITOR
using System;
using System.Collections;
using System.Reflection;
using AlicizaX.Audio.Runtime;
using AlicizaX.Resource.Runtime;
using Cysharp.Threading.Tasks;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace AlicizaX.Audio.Tests
{
    public sealed class AudioLoadPerformanceTests : AudioTestBase
    {
        [UnityTest]
        public IEnumerator NewAudioAddressesReuseStorageWhenResourceLeasesAreAlreadyResident()
        {
            using var f = new AudioFixture(16);
            var leases = new AssetLease<AudioClip>[1024];
            var names = new string[leases.Length];
            for (int i = 0; i < names.Length; i++)
            {
                names[i] = "resident-" + i;
                f.Clip(names[i], 0.001f);
                leases[i] = f.Resources.Service.LoadLease<AudioClip>(names[i]);
            }
            try
            {
                MemoryPool<AudioClipCacheEntry>.Instance.Trim(0);
                int loaded = 0;
                yield return AllocationCapture.Measure("audio-cold-cache-entry", 1,
                    () => { if (f.Audio.Preload(names[0], AudioCachePolicy.Ttl)) loaded++; },
                    sample => Assert.That(sample.Bytes, Is.LessThanOrEqualTo(16384)), true);
                yield return AllocationCapture.Measure("audio-entry-demand-growth", 15, () =>
                {
                    for (int i = 1; i < 16; i++) if (f.Audio.Preload(names[i], AudioCachePolicy.Ttl)) loaded++;
                }, sample => Assert.That(sample.Bytes, Is.LessThanOrEqualTo(15 * 512)));
                Assert.That(loaded, Is.EqualTo(16));
                yield return AllocationCapture.Measure("audio-1008-new-addresses", 1008, () =>
                {
                    for (int i = 16; i < names.Length; i++) if (f.Audio.Preload(names[i], AudioCachePolicy.Ttl)) loaded++;
                }, sample => Assert.That(sample.Bytes, Is.Zero));
                Assert.That(loaded, Is.EqualTo(names.Length));
                Assert.That(f.ClipCount, Is.EqualTo(16));
                int hits = 0;
                // 已加载的地址：PreloadAsync 直接返回已完成的 UniTask，不分配
                yield return AllocationCapture.Measure("audio-cached-async-preload", 10000, () =>
                {
                    for (int i = 0; i < 10000; i++) if (f.Audio.PreloadAsync(names[1023], AudioCachePolicy.Ttl).GetAwaiter().GetResult()) hits++;
                }, sample => Assert.That(sample.Bytes, Is.Zero));
                Assert.That(hits, Is.EqualTo(10000));
                Assert.That(f.Loader.Loads, Is.EqualTo(1024));
                f.CheckCache();
            }
            finally
            {
                foreach (var lease in leases) lease.Dispose();
            }
        }

        [UnityTest]
        public IEnumerator PreloadCompletionBatchDispatchDoesNotAllocate()
        {
            using var f = new AudioFixture();
            f.Clip("a");
            f.Loader.CompleteImmediately = false;
            var complete = (Func<AudioClipCacheEntry, bool, AudioLoadRequest>)Delegate.CreateDelegate(
                typeof(Func<AudioClipCacheEntry, bool, AudioLoadRequest>), typeof(AudioClipCache).GetMethod("CompleteRequests", BindingFlags.NonPublic | BindingFlags.Static));
            var dispatch = (Action<AudioLoadRequest, bool>)Delegate.CreateDelegate(
                typeof(Action<AudioLoadRequest, bool>), typeof(AudioClipCache).GetMethod("CompletePreloads", BindingFlags.NonPublic | BindingFlags.Static));

            // 一次归还 1024 个请求会让对象池空闲表扩容（仅首次），先预热，只测分发本身
            var warm = new AudioLoadRequest[1024];
            for (int i = 0; i < warm.Length; i++) warm[i] = MemoryPool.Acquire<AudioLoadRequest>();
            for (int i = 0; i < warm.Length; i++) MemoryPool.Release(warm[i]);

            // 在真实条目上挂 1024 个等待者，等待对象在测量区间外分配；失败时条目由夹具回收
            var waiters = new UniTask<bool>[1024];
            for (int i = 0; i < waiters.Length; i++) waiters[i] = f.Audio.PreloadAsync("a", AudioCachePolicy.Ttl);
            var entry = f.Entry("a");
            Assert.That(entry.CountPending(), Is.EqualTo(waiters.Length));
            yield return AllocationCapture.Measure("audio-dispatch-1024-preloads", 1024,
                () => dispatch(complete(entry, true), true), sample => Assert.That(sample.Bytes, Is.Zero));
            foreach (var waiter in waiters)
            {
                Assert.That(waiter.Status, Is.EqualTo(UniTaskStatus.Succeeded));
                Assert.That(waiter.GetAwaiter().GetResult(), Is.True);
            }
        }

        [UnityTest]
        public IEnumerator SuspendedLoadsAndRepeatedCancellationHaveMeasuredCosts()
        {
            using var f = new AudioFixture(16);
            f.Clip("a");
            f.Loader.CompleteImmediately = false;
            for (int pass = 0; pass < 3; pass++)
            {
                var waiters = new UniTask<bool>[65];
                yield return AllocationCapture.Measure("audio-pending-first-waiter-pass-" + pass, 1,
                    () => waiters[0] = f.Audio.PreloadAsync("a", AudioCachePolicy.Ttl),
                    sample => Assert.That(sample.Bytes - sample.BackendBytes, Is.LessThanOrEqualTo(pass == 0 ? 16384 : 512)));
                // 每个等待者只分配一个等待对象；请求节点来自对象池，稳态不分配
                yield return AllocationCapture.Measure("audio-pending-64-waiters-pass-" + pass, 64, () =>
                {
                    for (int i = 1; i < waiters.Length; i++) waiters[i] = f.Audio.PreloadAsync("a", AudioCachePolicy.Ttl);
                }, sample => { if (pass > 0) Assert.That(sample.Allocations, Is.LessThanOrEqualTo(64)); });
                f.Loader.Complete("a");
                yield return AudioFixture.Frames();
                foreach (var waiter in waiters) Assert.That(waiter.GetAwaiter().GetResult(), Is.True);
                f.Audio.Unload("a");
            }
            var desc = AudioPlayDesc.Address(AlicizaX.Audio.Runtime.AudioType.Sound, "a").Looping().LoadAsync();
            for (int pass = 0; pass < 3; pass++)
            {
                yield return AllocationCapture.Measure("audio-cancel-miss-pass-" + pass, 1, () =>
                {
                    AudioHandle handle = f.Audio.Play(desc);
                    f.Audio.Stop(handle);
                }, sample => Assert.That(sample.Bytes - sample.BackendBytes, Is.LessThanOrEqualTo(pass == 0 ? 16384 : 128)));
                yield return AudioFixture.Frames();
                Assert.That(f.Loader.LiveHandles, Is.Zero);
            }
        }

        [UnityTest]
        public IEnumerator CacheMaintenanceCostIsProportionalToReleasedEntries()
        {
            foreach (int capacity in new[] { 16, 256, 4096 })
            {
                using var f = new AudioFixture(capacity, ttl: 1);
                for (int i = 0; i < capacity; i++)
                {
                    string name = "expiry-" + i;
                    f.Clip(name, 0.001f);
                    f.Audio.Preload(name, AudioCachePolicy.Ttl);
                }
                for (var entry = f.FirstEntry; entry != null; entry = entry.AllNext) entry.LastUseTime -= 5;
                yield return AllocationCapture.Measure("audio-expire-" + capacity, capacity,
                    () => f.Tick(), sample => Assert.That(sample.Bytes, Is.Zero));
                Assert.That(f.ClipCount, Is.Zero);
                Assert.That(f.Loader.LiveHandles, Is.Zero);
                yield return AllocationCapture.Measure("audio-idle-tick-capacity-" + capacity, 10000, () =>
                {
                    for (int i = 0; i < 10000; i++) f.Tick();
                }, sample => Assert.That(sample.Bytes, Is.Zero));
            }
        }
    }
}
#endif
