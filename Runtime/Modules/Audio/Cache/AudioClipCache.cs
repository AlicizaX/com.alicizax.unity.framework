using System;
using System.Threading;
using AlicizaX.Resource.Runtime;
using Cysharp.Threading.Tasks;
using UnityEngine;

namespace AlicizaX.Audio.Runtime
{
    /// <summary>
    /// 按地址缓存的 AudioClip：加载、引用计数，以及 TTL / Pin / LRU 淘汰。槽位、哈希与链表由 <see cref="AudioClipCacheTable"/> 维护。
    /// </summary>
    internal sealed class AudioClipCache
    {
        private readonly AudioClipCacheTable _table;
        private readonly float _ttl;
        private readonly AudioCachePolicy _defaultPolicy;
        private readonly bool _syncLoad;
        private readonly int _mainThreadId;
        private IResourceService _resources;
        private bool _disposed;

        /// <summary>
        /// 缓存时钟：服务每帧开头推进一次，条目的最后使用时间一律取它。
        /// 命中、引用和释放因此不读平台时钟；TTL 的精度为一帧，同时保证 LRU 上的时间单调不减。
        /// </summary>
        private float _now;

        internal AudioClipCache(AudioServiceConfig config, bool syncLoad, float now, int mainThreadId)
        {
            _table = new AudioClipCacheTable(Mathf.Max(1, config.ClipCacheCapacity));
            _ttl = Mathf.Max(0f, config.ClipCacheTtl);
            _defaultPolicy = ResolvePolicy(config.DefaultClipCachePolicy, AudioCachePolicy.Ttl);
            _syncLoad = syncLoad;
            _now = now;
            _mainThreadId = mainThreadId;
        }

        internal AudioClipCacheTable Table => _table;
        internal float Ttl => _ttl;
        internal AudioCachePolicy DefaultPolicy => _defaultPolicy;

        internal void Bind(IResourceService resources)
        {
            _resources = resources;
        }

        internal bool Preload(string address, AudioCachePolicy policy)
        {
            AudioDiagnostics.AssertMainThread(_mainThreadId);
            if (!TryPrepare(address, policy, out AudioClipCacheEntry entry))
            {
                return false;
            }

            if (entry.IsLoaded)
            {
                return true;
            }

            if (entry.Loading)
            {
                return false;
            }

            if (!_syncLoad)
            {
                BeginLoad(entry, true);
                return entry.IsLoaded;
            }

            return BeginLoad(entry, false);
        }

        internal UniTask<bool> PreloadAsync(string address, AudioCachePolicy policy, CancellationToken cancellationToken)
        {
            AudioDiagnostics.AssertMainThread(_mainThreadId);
            if (cancellationToken.IsCancellationRequested)
            {
                return UniTask.FromCanceled<bool>(cancellationToken);
            }

            if (!TryPrepare(address, policy, out AudioClipCacheEntry entry))
            {
                return UniTask.FromResult(false);
            }

            if (entry.IsLoaded)
            {
                return UniTask.FromResult(true);
            }

            // 取消只结束这次等待，加载照常进行
            var completion = new AudioSignal(cancellationToken);
            AudioLoadRequest request = MemoryPool.Acquire<AudioLoadRequest>();
            request.Completion = completion;
            entry.AddPending(request);
            if (!entry.Loading)
            {
                BeginLoad(entry, true);
            }

            return completion.Task;
        }

        internal bool Unload(string address, bool force)
        {
            AudioDiagnostics.AssertMainThread(_mainThreadId);
            if (string.IsNullOrEmpty(address) || !_table.TryGet(address, AudioClipCacheTable.Hash(address), out AudioClipCacheEntry entry))
            {
                return false;
            }

            // force 只放宽到“仅有预加载等待者”的条目，声源依赖的资源始终保留
            if (!CanUnload(entry) && (!force || entry.RefCount != 0 || HasAgentWaiter(entry)))
            {
                return false;
            }

            Remove(entry);
            return true;
        }

        internal void Clear(bool force)
        {
            AudioDiagnostics.AssertMainThread(_mainThreadId);
            AudioClipCacheEntry entry = _table.AllHead;
            while (entry != null)
            {
                AudioClipCacheEntry next = entry.AllNext;
                if ((force || !entry.Pinned) && CanUnload(entry))
                {
                    Remove(entry);
                }

                entry = next;
            }
        }

        /// <summary>找到或创建地址对应的条目；缓存已满且无可淘汰条目时返回 null。</summary>
        internal AudioClipCacheEntry Resolve(string address, AudioCachePolicy policy)
        {
            AudioCachePolicy resolved = ResolvePolicy(policy, _defaultPolicy);
            AudioClipCacheEntry entry = GetOrCreate(address, resolved);
            if (entry != null)
            {
                UpgradePolicy(entry, resolved);
            }

            return entry;
        }

        /// <summary>声源等待条目就绪：已加载则立即开播，否则登记等待并按需发起加载。</summary>
        internal void Attach(AudioClipCacheEntry entry, AudioAgent agent, bool async)
        {
            if (entry.IsLoaded)
            {
                agent.OnClipReady(entry);
                return;
            }

            AudioLoadRequest request = MemoryPool.Acquire<AudioLoadRequest>();
            request.Agent = agent;
            entry.AddPending(request);
            agent.SetLoadRequest(request);
            if (entry.Loading)
            {
                return;
            }

            try
            {
                BeginLoad(entry, async);
            }
            catch (Exception exception)
            {
                Log.Exception(exception);
            }
        }

        internal void CancelLoadRequest(AudioLoadRequest request)
        {
            AudioClipCacheEntry entry = request.Entry;
            entry.RemovePending(request);
            MemoryPool.Release(request);
            if (entry.PendingHead == null && entry.RefCount == 0 && !entry.Pinned)
            {
                Remove(entry);
            }
        }

        internal void Retain(AudioClipCacheEntry entry)
        {
            entry.RefCount++;
            _table.RemoveFromLru(entry);
        }

        internal void Release(AudioClipCacheEntry entry)
        {
            if (--entry.RefCount != 0 || entry.Loading)
            {
                return;
            }

            if (!entry.CacheAfterUse || !entry.IsLoaded)
            {
                Remove(entry);
                return;
            }

            entry.LastUseTime = _now;
            if (!entry.Pinned)
            {
                _table.AddToLruTail(entry);
            }
        }

        /// <summary>每帧开头调用：本帧内的使用都记为这一时刻。</summary>
        internal void AdvanceClock(float now)
        {
            _now = now;
        }

        /// <summary>每帧结尾调用，这样本帧内释放的条目也参与本帧的过期判断。</summary>
        internal void EvictExpired()
        {
            while (_table.LruHead != null && _now - _table.LruHead.LastUseTime >= _ttl)
            {
                Remove(_table.LruHead);
            }
        }

        internal void Shutdown()
        {
            _disposed = true;
            while (_table.AllHead != null)
            {
                Remove(_table.AllHead);
            }
        }

        internal void FillDebugInfo(AudioServiceDebugInfo info)
        {
            info.ClipCacheCount = _table.Count;
            info.ClipCacheCapacity = _table.Capacity;
            info.ClipCacheTtl = _ttl;
            info.DefaultCachePolicy = _defaultPolicy;
            info.LoadingClipCount = 0;
            info.CachePolicyNoneCount = 0;
            info.CachePolicyTtlCount = 0;
            info.CachePolicyPinCount = 0;
            for (AudioClipCacheEntry entry = _table.AllHead; entry != null; entry = entry.AllNext)
            {
                if (entry.Loading)
                {
                    info.LoadingClipCount++;
                }

                switch (entry.CachePolicy)
                {
                    case AudioCachePolicy.None:
                        info.CachePolicyNoneCount++;
                        break;
                    case AudioCachePolicy.Pin:
                        info.CachePolicyPinCount++;
                        break;
                    default:
                        info.CachePolicyTtlCount++;
                        break;
                }
            }
        }

        private bool TryPrepare(string address, AudioCachePolicy policy, out AudioClipCacheEntry entry)
        {
            entry = null;
            if (_disposed || string.IsNullOrEmpty(address))
            {
                return false;
            }

            entry = Resolve(address, policy);
            if (entry == null)
            {
                return false;
            }

            entry.LastUseTime = _now;
            _table.MoveLruToTail(entry);
            return true;
        }

        private bool OnLoadCompleted(AudioClipCacheEntry entry, ulong version, AssetLease<AudioClip> lease)
        {
            if (entry.Version != version)
            {
                lease.Dispose();
                return false;
            }

            entry.Loading = false;
            AudioClip clip = lease.Asset;
            bool success = clip != null;
            if (success)
            {
                entry.Lease = lease;
                entry.Clip = clip;
            }
            else
            {
                lease.Dispose();
            }

            Retain(entry);
            AudioLoadRequest preloads = CompleteRequests(entry, success);
            Release(entry);
            CompletePreloads(preloads, success);
            return success;
        }

        private static AudioLoadRequest CompleteRequests(AudioClipCacheEntry entry, bool success)
        {
            AudioLoadRequest request = entry.PendingHead;
            entry.PendingHead = null;
            entry.PendingTail = null;
            AudioLoadRequest preloadHead = null;
            AudioLoadRequest preloadTail = null;
            while (request != null)
            {
                AudioLoadRequest next = request.Next;
                request.Entry = null;
                request.Prev = null;
                request.Next = null;
                if (request.Agent != null)
                {
                    if (success)
                    {
                        request.Agent.OnClipReady(entry);
                    }
                    else
                    {
                        request.Agent.OnClipLoadFailed();
                    }
                }

                if (request.Completion == null)
                {
                    MemoryPool.Release(request);
                }
                else
                {
                    if (preloadTail == null)
                    {
                        preloadHead = request;
                    }
                    else
                    {
                        preloadTail.Next = request;
                    }

                    preloadTail = request;
                }

                request = next;
            }

            return preloadHead;
        }

        // 等待者的续体可能重入缓存，所以放在最后完成，并且先归还请求对象
        private static void CompletePreloads(AudioLoadRequest request, bool success)
        {
            while (request != null)
            {
                AudioLoadRequest next = request.Next;
                AudioSignal completion = request.Completion;
                MemoryPool.Release(request);
                completion.Complete(success);
                request = next;
            }
        }

        private AudioClipCacheEntry GetOrCreate(string address, AudioCachePolicy policy)
        {
            int hash = AudioClipCacheTable.Hash(address);
            if (_table.TryGet(address, hash, out AudioClipCacheEntry entry))
            {
                return entry;
            }

            int slot = AcquireSlot();
            if (slot < 0)
            {
                return null;
            }

            entry = MemoryPool.Acquire<AudioClipCacheEntry>();
            entry.Initialize(address, hash, policy, slot, _now);
            _table.Add(entry);
            _table.AddToAllList(entry);
            return entry;
        }

        private void UpgradePolicy(AudioClipCacheEntry entry, AudioCachePolicy policy)
        {
            if (policy == AudioCachePolicy.None)
            {
                return;
            }

            AudioCachePolicy current = entry.CachePolicy;
            if (current == AudioCachePolicy.Pin)
            {
                return;
            }

            if (policy == AudioCachePolicy.Pin)
            {
                entry.CachePolicy = AudioCachePolicy.Pin;
                _table.RemoveFromLru(entry);
                return;
            }

            if (current == AudioCachePolicy.None)
            {
                entry.CachePolicy = AudioCachePolicy.Ttl;
            }
        }

        private int AcquireSlot()
        {
            int slot = _table.AcquireSlot();
            if (slot >= 0)
            {
                return slot;
            }

            AudioClipCacheEntry victim = _table.LruHead;
            if (victim == null)
            {
                return -1;
            }

            Remove(victim);
            return _table.AcquireSlot();
        }

        private bool BeginLoad(AudioClipCacheEntry entry, bool async)
        {
            entry.Loading = true;
            ulong version = entry.Version;
            if (async)
            {
                entry.Cancellation ??= new CancellationTokenSource();
                LoadAsync(entry, version, entry.Cancellation.Token).Forget();
                return entry.IsLoaded;
            }

            AssetLease<AudioClip> lease;
            try
            {
                lease = _resources.LoadLease<AudioClip>(entry.Address);
            }
            catch
            {
                OnLoadCompleted(entry, version, default);
                throw;
            }

            return OnLoadCompleted(entry, version, lease);
        }

        private async UniTaskVoid LoadAsync(AudioClipCacheEntry entry, ulong version, CancellationToken cancellationToken)
        {
            AssetLease<AudioClip> lease;
            try
            {
                lease = await _resources.LoadLeaseAsync<AudioClip>(entry.Address, cancellationToken);
            }
            catch (Exception exception)
            {
                if (!(exception is OperationCanceledException))
                {
                    Log.Exception(exception);
                }

                OnLoadCompleted(entry, version, default);
                return;
            }

            OnLoadCompleted(entry, version, lease);
        }

        private void Remove(AudioClipCacheEntry entry)
        {
            _table.Remove(entry);
            _table.RemoveFromLru(entry);
            _table.RemoveFromAllList(entry);
            _table.ReleaseSlot(entry);
            AudioLoadRequest preloads = CompleteRequests(entry, false);
            MemoryPool.Release(entry);
            CompletePreloads(preloads, false);
        }

        private static bool CanUnload(AudioClipCacheEntry entry)
        {
            return entry.RefCount == 0 && !entry.Loading && entry.PendingHead == null;
        }

        private static bool HasAgentWaiter(AudioClipCacheEntry entry)
        {
            for (AudioLoadRequest request = entry.PendingHead; request != null; request = request.Next)
            {
                if (request.Agent != null)
                {
                    return true;
                }
            }

            return false;
        }

        private static AudioCachePolicy ResolvePolicy(AudioCachePolicy policy, AudioCachePolicy fallback)
        {
            return policy is AudioCachePolicy.None or AudioCachePolicy.Ttl or AudioCachePolicy.Pin ? policy : fallback;
        }
    }
}
