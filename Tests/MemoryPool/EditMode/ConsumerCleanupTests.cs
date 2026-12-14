using AlicizaX.Audio.Runtime;
using AlicizaX.Resource.Tests;
using System.Threading;
using Cysharp.Threading.Tasks;
using NUnit.Framework;
using UnityEngine;

namespace AlicizaX.MemoryPoolTests
{
    public sealed class ConsumerCleanupTests : PoolFixture
    {
        private struct PoolEvent : IEmptyEventArgs { }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(65)]
        public void AudioCacheReturnReleasesItsResourceAndEveryPendingRequest(int pendingCount)
        {
            Use<AudioClipCacheEntry>();
            Use<AudioLoadRequest>();
            using var f = new ResourceFixture();
            f.Service.IdleAssetCapacity = 0;
            var clip = f.Keep(AudioClip.Create("pool-clip", 128, 1, 8000, false));
            f.Loader.Assets.Add("clip", clip);
            var entry = MemoryPool.Acquire<AudioClipCacheEntry>();
            entry.Clip = clip;
            entry.Lease = f.Service.LoadLease<AudioClip>("clip");
            var requests = new AudioLoadRequest[pendingCount];
            var completions = new UniTask<bool>[pendingCount];
            for (int i = 0; i < requests.Length; i++)
            {
                requests[i] = MemoryPool.Acquire<AudioLoadRequest>();
                var signal = new AudioSignal(CancellationToken.None);
                completions[i] = signal.Task;
                requests[i].Completion = signal;
                entry.AddPending(requests[i]);
            }
            MemoryPool.Release(entry);
            Assert.That(f.Loader.LiveHandles, Is.Zero);
            Assert.That(Info<AudioClipCacheEntry>().LeasedCount, Is.Zero);
            Assert.That(Info<AudioLoadRequest>().LeasedCount, Is.Zero);
            Assert.That(entry.Clip, Is.Null);
            Assert.That(entry.PendingHead, Is.Null);
            foreach (var request in requests)
            {
                Assert.That(request.Entry, Is.Null);
                Assert.That(request.Next, Is.Null);
                Assert.That(request.Completion, Is.Null);
            }

            // 归还条目时挂着的 PreloadAsync 等待者必须以 false 结束，不能永远挂起
            foreach (var completion in completions)
            {
                Assert.That(completion.Status, Is.EqualTo(UniTaskStatus.Succeeded));
                Assert.That(completion.GetAwaiter().GetResult(), Is.False);
            }
        }

        [Test]
        public void ReturningUiEventProxyUnsubscribesEveryListenerBeforeReuse()
        {
            Use<EventListenerProxy>();
            var proxy = MemoryPool.Acquire<EventListenerProxy>();
            int calls = 0;
            try
            {
                for (int i = 0; i < 65; i++)
                {
                    int listener = i;
                    proxy.AddUIEvent<PoolEvent>(() => { Assert.That(listener, Is.LessThan(65)); calls++; });
                }
                EventBus.Publish<PoolEvent>();
                Assert.That(calls, Is.EqualTo(65));
                MemoryPool.Release(proxy);
                Assert.That(EventBus.GetEmptySubscriberCount<PoolEvent>(), Is.Zero);
                EventBus.Publish<PoolEvent>();
                Assert.That(calls, Is.EqualTo(65));
                proxy = MemoryPool.Acquire<EventListenerProxy>();
                proxy.AddUIEvent<PoolEvent>(() => calls++);
                EventBus.Publish<PoolEvent>();
                Assert.That(calls, Is.EqualTo(66));
                MemoryPool.Release(proxy);
                Assert.That(Info<EventListenerProxy>().LeasedCount, Is.Zero);
            }
            finally { EventBus.ClearEmpty<PoolEvent>(); }
        }
    }
}
