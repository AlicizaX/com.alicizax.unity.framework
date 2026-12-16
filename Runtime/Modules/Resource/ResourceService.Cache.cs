using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;
using YooAsset;

namespace AlicizaX.Resource.Runtime
{
    internal sealed partial class ResourceService
    {
        private float _idleAssetExpireTime = 60f;
        private int _idleAssetCapacity = 256;
        private int _idleReleaseCountPerTick = 16;
        private int _idleHead = -1;
        private int _idleTail = -1;
        private int _idleCount;

        public float IdleAssetExpireTime
        {
            get => _idleAssetExpireTime;
            set => _idleAssetExpireTime = value < 0f ? 0f : value;
        }

        public int IdleAssetCapacity
        {
            get => _idleAssetCapacity;
            set
            {
                _idleAssetCapacity = value < 0 ? 0 : value;
                while (_idleCount > _idleAssetCapacity)
                    ReleaseIdleHead();
            }
        }

        public int IdleReleaseCountPerTick
        {
            get => _idleReleaseCountPerTick;
            set => _idleReleaseCountPerTick = value < 0 ? 0 : value;
        }

        private void AddIdle(int assetId, ref AssetRecord record)
        {
            record.State = ResourceAssetState.Idle;
            record.IdleSince = _now;
            record.IdlePrevious = _idleTail;
            record.IdleNext = -1;
            if (_idleTail >= 0)
                Record(_idleTail).IdleNext = assetId;
            else
                _idleHead = assetId;
            _idleTail = assetId;
            if (++_idleCount > _idleAssetCapacity)
                ReleaseIdleHead();
        }

        private void RemoveIdle(int assetId, ref AssetRecord record)
        {
            if (record.IdlePrevious >= 0)
                Record(record.IdlePrevious).IdleNext = record.IdleNext;
            else
                _idleHead = record.IdleNext;
            if (record.IdleNext >= 0)
                Record(record.IdleNext).IdlePrevious = record.IdlePrevious;
            else
                _idleTail = record.IdlePrevious;
            _idleCount--;
        }

        private void ReleaseIdleHead()
        {
            int assetId = _idleHead;
            ref AssetRecord record = ref Record(assetId);
            RemoveIdle(assetId, ref record);
            ReleaseStorage(ref record);
        }

        private void ReleaseExpiredIdleAssets()
        {
            for (int released = 0; released < _idleReleaseCountPerTick && _idleHead >= 0; released++)
            {
                if (_now - Record(_idleHead).IdleSince < _idleAssetExpireTime)
                    return;
                ReleaseIdleHead();
            }
        }

        // ---------------- 未使用资源回收 ----------------
        // 一轮回收：卸载无引用的资源包 →（Full）Resources.UnloadUnusedAssets →（Full）按最小间隔 GC。
        // 同一时刻只有一轮在途；在途期间到来的请求并入下一轮。下一轮在本轮结束后才发起资源包卸载，
        // 所以一定覆盖请求方调用前释放的资源。轮次由 ProcessFrame 推进。
        // 完成源只在有人等待时创建：不等待的回收（周期、低内存、UnloadUnusedAssets）不产生托管分配。

        // 进行中这一轮。
        private bool _unloadActive;
        private ResourceUnloadLevel _activeUnloadLevel;
        private UniTaskCompletionSource _activeUnloadCompletion;
        private AsyncOperation _systemUnloadOperation;
        // 下一轮：尚未发起，后来的请求并入它，力度取最大。
        private bool _unloadQueued;
        private ResourceUnloadLevel _queuedUnloadLevel;
        private UniTaskCompletionSource _queuedUnloadCompletion;
        private float _lastUnloadTime;
        private bool _unloadClockStarted;
        private float _lastGCTime = float.NegativeInfinity;
        private bool _gcPending;

        /// <summary>周期回收无引用资源包的间隔（秒）；不大于 0 表示关闭周期回收。</summary>
        public float UnloadUnusedAssetsInterval { get; set; }

        /// <summary>Full 级回收是否执行 Resources.UnloadUnusedAssets。</summary>
        public bool UseSystemUnloadUnusedAssets { get; set; } = true;

        /// <summary>两次 GC 的最小间隔（秒）。间隔内的 Full 请求把 GC 推迟到间隔满足后执行一次。</summary>
        public float MinGCCollectInterval { get; set; } = 30f;

        internal float UnloadUnusedAssetsElapsed => _now - _lastUnloadTime;

        internal bool IsUnloadingUnusedAssets => _unloadActive;

        internal bool IsGCCollectPending => _gcPending;

        public UniTask UnloadUnusedAssetsAsync(ResourceUnloadLevel level = ResourceUnloadLevel.IdleAssets,
            CancellationToken cancellationToken = default)
        {
            if (_state == ServiceState.Shutdown)
                return UniTask.CompletedTask;

            EnqueueUnload(level);
            _queuedUnloadCompletion ??= new UniTaskCompletionSource();
            UniTask task = _queuedUnloadCompletion.Task;
            if (!_unloadActive)
                StartQueuedUnload();
            return cancellationToken.CanBeCanceled ? task.AttachExternalCancellation(cancellationToken) : task;
        }

        public void UnloadUnusedAssets(bool releaseIdleAssets)
        {
            RequestUnload(releaseIdleAssets ? ResourceUnloadLevel.IdleAssets : ResourceUnloadLevel.UnusedBundles);
        }

        public void ForceUnloadUnusedAssets(bool performGCCollect)
        {
            RequestUnload(performGCCollect ? ResourceUnloadLevel.Full : ResourceUnloadLevel.IdleAssets);
        }

        public void OnLowMemory()
        {
            Log.Warning("Low memory reported...");
            RequestUnload(ResourceUnloadLevel.Full);
        }

        /// <summary>不等待的回收请求。</summary>
        private void RequestUnload(ResourceUnloadLevel level)
        {
            if (_state == ServiceState.Shutdown)
                return;

            EnqueueUnload(level);
            if (!_unloadActive)
                StartQueuedUnload();
        }

        private void EnqueueUnload(ResourceUnloadLevel level)
        {
            // 释放空闲缓存只是归还句柄，立即执行：调用返回时这些资源已不再被本服务持有。
            if (level >= ResourceUnloadLevel.IdleAssets)
            {
                while (_idleHead >= 0)
                    ReleaseIdleHead();
            }

            if (!_unloadQueued)
            {
                _unloadQueued = true;
                _queuedUnloadLevel = level;
            }
            else if (level > _queuedUnloadLevel)
            {
                _queuedUnloadLevel = level;
            }
        }

        private void StartQueuedUnload()
        {
            _unloadActive = true;
            _activeUnloadLevel = _queuedUnloadLevel;
            _activeUnloadCompletion = _queuedUnloadCompletion;
            _unloadQueued = false;
            _queuedUnloadCompletion = null;
            _lastUnloadTime = _now;
            foreach (KeyValuePair<string, ResourcePackage> pair in _packages)
            {
                if (pair.Value is { InitializeStatus: EOperationStatus.Succeeded, PackageValid: true } package)
                    _unloadUnusedAssetsOperations.Add(package.UnloadUnusedAssetsAsync());
            }

            AdvanceUnload();
        }

        /// <summary>推进进行中的一轮；结束时发起排队的下一轮，最后才完成本轮（续体可能立刻再次请求回收）。</summary>
        private void AdvanceUnload()
        {
            if (!_unloadActive)
                return;

            RemoveCompletedOperations(_unloadUnusedAssetsOperations);
            if (_unloadUnusedAssetsOperations.Count > 0)
                return;

            bool full = _activeUnloadLevel == ResourceUnloadLevel.Full;
            if (full && UseSystemUnloadUnusedAssets)
            {
                if (_systemUnloadOperation == null)
                    _systemUnloadOperation = Resources.UnloadUnusedAssets();
                if (!_systemUnloadOperation.isDone)
                    return;
                _systemUnloadOperation = null;
            }

            UniTaskCompletionSource finished = _activeUnloadCompletion;
            _unloadActive = false;
            _activeUnloadCompletion = null;
            if (full)
                _gcPending = true;
            TryCollectGarbage();
            if (_unloadQueued)
                StartQueuedUnload();
            finished?.TrySetResult();
        }

        private void TryCollectGarbage()
        {
            if (!_gcPending || _unloadActive || _now - _lastGCTime < MinGCCollectInterval)
                return;

            _gcPending = false;
            _lastGCTime = _now;
            Log.Info("GC.Collect...");
            GC.Collect();
        }

        private void TickUnload()
        {
            if (!_unloadClockStarted)
            {
                // 周期回收从服务第一次被驱动时开始计时，而不是从时钟零点。
                _unloadClockStarted = true;
                _lastUnloadTime = _now;
            }

            AdvanceUnload();
            TryCollectGarbage();
            if (UnloadUnusedAssetsInterval > 0f && !_unloadActive && _now - _lastUnloadTime >= UnloadUnusedAssetsInterval)
                RequestUnload(ResourceUnloadLevel.UnusedBundles);
        }

        /// <summary>关闭时终止回收：进行中与排队的等待方收到取消。</summary>
        private void AbortUnloads()
        {
            _unloadUnusedAssetsOperations.Clear();
            _systemUnloadOperation = null;
            _gcPending = false;
            _unloadActive = false;
            _unloadQueued = false;
            UniTaskCompletionSource active = _activeUnloadCompletion;
            UniTaskCompletionSource queued = _queuedUnloadCompletion;
            _activeUnloadCompletion = null;
            _queuedUnloadCompletion = null;
            active?.TrySetCanceled();
            queued?.TrySetCanceled();
        }
    }
}
