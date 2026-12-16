using System;
using System.Threading;
using Cysharp.Threading.Tasks;
using Object = UnityEngine.Object;

namespace AlicizaX.Resource.Runtime
{
    public readonly struct AssetRef<T> where T : Object
    {
        internal readonly int Id;

        internal AssetRef(int id)
        {
            Id = id;
        }

        public bool IsValid => Id != 0;
    }

    public readonly struct AssetLease<T> : IDisposable where T : Object
    {
        public readonly T Asset;
        private readonly ResourceService _service;
        private readonly int _entry;
        private readonly uint _generation;

        internal AssetLease(ResourceService service, int entry, uint generation, T asset)
        {
            _service = service;
            _entry = entry;
            _generation = generation;
            Asset = asset;
        }

        public bool IsValid => _service != null && _service.IsLeaseAlive(_entry, _generation);

        public void Dispose()
        {
            _service?.ReleaseLease(_entry, _generation);
        }
    }

    public readonly struct ResourceScope : IDisposable
    {
        internal readonly ResourceService Service;
        internal readonly int Index;
        internal readonly uint Generation;

        internal ResourceScope(ResourceService service, int index, uint generation)
        {
            Service = service;
            Index = index;
            Generation = generation;
        }

        public bool IsAlive => Service != null && Service.IsScopeAlive(Index, Generation);

        public T Load<T>(AssetRef<T> key) where T : Object
        {
            return Service.LoadIntoScope<T>(this, key.Id);
        }

        public T Load<T>(string location, string packageName = null) where T : Object
        {
            return Service.LoadIntoScope<T>(this, Service.KeyId<T>(location, packageName));
        }

        public UniTask<T> LoadAsync<T>(AssetRef<T> key, CancellationToken cancellationToken = default) where T : Object
        {
            return Service.LoadIntoScopeAsync<T>(this, key.Id, cancellationToken);
        }

        public UniTask<T> LoadAsync<T>(string location, CancellationToken cancellationToken = default, string packageName = null) where T : Object
        {
            return Service.LoadIntoScopeAsync<T>(this, Service.KeyId<T>(location, packageName), cancellationToken);
        }

        public void Dispose()
        {
            Service?.DisposeScope(Index, Generation);
        }
    }

    internal enum ResourceAssetState : byte
    {
        Released = 0,
        Loading = 1,
        Active = 2,
        Idle = 3,
    }

    internal struct ResourceAssetInfo
    {
        public int AssetId;
        public string Package;
        public string Location;
        public string TypeName;
        public bool SubAssets;
        public ResourceAssetState State;
        public int RefCount;
        public float IdleSeconds;
    }

    internal enum ResourceScopeSource : byte
    {
        Manual = 0,
        Instance = 1,
        Binding = 2,
    }

    internal struct ResourceScopeInfo
    {
        public int Index;
        public uint Generation;
        public ResourceScopeSource Source;
        public string Name;
        public int EntryCount;
        public int BindingCount;
        public bool HasOwner;
        public UnityEngine.GameObject OwnerObject;
    }

    /// <summary>
    /// 有遮罩的加载期使用的每帧加载预算（见 <see cref="IResourceService.EnterLoadingBudget"/>）。
    /// 三项分别限制：YooAsset 异步操作的 CPU 时间、主线程集成后台加载结果的时间、纹理/网格异步上传的时间。
    /// 放大它们换取吞吐，代价是单帧变长——只应在画面被遮罩盖住时使用。
    /// </summary>
    [Serializable]
    public struct ResourceLoadBudget : IEquatable<ResourceLoadBudget>
    {
        /// <summary>YooAsset 允许的最小时间片；更小的值会被它钳制并告警，这里提前钳制。</summary>
        public const long MinOperationTimeSlice = 10;

        public const int MinUploadTimeSlice = 1;

        public const int MaxUploadTimeSlice = 33;

        [UnityEngine.Tooltip("YooAsset 每帧异步操作时间片（毫秒），不小于 10。")]
        public long operationTimeSlice;

        [UnityEngine.Tooltip("Application.backgroundLoadingPriority：主线程每帧集成异步加载结果的上限（High 50ms、Normal 10ms、BelowNormal 4ms、Low 2ms）。")]
        public UnityEngine.ThreadPriority backgroundLoadingPriority;

        [UnityEngine.Tooltip("QualitySettings.asyncUploadTimeSlice：每帧异步上传纹理/网格的时间（毫秒，1~33）。")]
        public int asyncUploadTimeSlice;

        public ResourceLoadBudget(long operationTimeSlice, UnityEngine.ThreadPriority backgroundLoadingPriority, int asyncUploadTimeSlice)
        {
            this.operationTimeSlice = operationTimeSlice;
            this.backgroundLoadingPriority = backgroundLoadingPriority;
            this.asyncUploadTimeSlice = asyncUploadTimeSlice;
        }

        /// <summary>默认加载预算：30ms / High / 8ms。</summary>
        public static ResourceLoadBudget Default => new ResourceLoadBudget(30, UnityEngine.ThreadPriority.High, 8);

        /// <summary>钳制到引擎与 YooAsset 接受的范围。</summary>
        internal ResourceLoadBudget Sanitized()
        {
            UnityEngine.ThreadPriority priority = backgroundLoadingPriority;
            if (priority is not (UnityEngine.ThreadPriority.Low or UnityEngine.ThreadPriority.BelowNormal
                or UnityEngine.ThreadPriority.Normal or UnityEngine.ThreadPriority.High))
                priority = UnityEngine.ThreadPriority.Normal;
            return new ResourceLoadBudget(
                operationTimeSlice < MinOperationTimeSlice ? MinOperationTimeSlice : operationTimeSlice,
                priority,
                asyncUploadTimeSlice < MinUploadTimeSlice ? MinUploadTimeSlice
                    : asyncUploadTimeSlice > MaxUploadTimeSlice ? MaxUploadTimeSlice : asyncUploadTimeSlice);
        }

        public bool Equals(ResourceLoadBudget other) =>
            operationTimeSlice == other.operationTimeSlice &&
            backgroundLoadingPriority == other.backgroundLoadingPriority &&
            asyncUploadTimeSlice == other.asyncUploadTimeSlice;

        public override bool Equals(object obj) => obj is ResourceLoadBudget other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(operationTimeSlice, (int)backgroundLoadingPriority, asyncUploadTimeSlice);

        public override string ToString() =>
            $"{operationTimeSlice}ms / {backgroundLoadingPriority} / upload {asyncUploadTimeSlice}ms";
    }

    /// <summary><see cref="IResourceService.EnterLoadingBudget"/> 的作用域；Dispose 退出，重复 Dispose 无效果。</summary>
    public readonly struct ResourceLoadBudgetScope : IDisposable
    {
        private readonly ResourceService _service;
        private readonly int _id;

        internal ResourceLoadBudgetScope(ResourceService service, int id)
        {
            _service = service;
            _id = id;
        }

        public void Dispose() => _service?.ExitLoadingBudget(_id);
    }

    internal struct ResourceStats
    {
        public int AssetCount;
        public int LoadingCount;
        public int IdleCount;
        public int ReferenceCount;
        public int ScopeCount;
        public int ScopeEntryCount;
        public int LeaseCount;
        public int BindingCount;
        public int BindingReferenceCount;
        public int WaiterCount;
        public long HitCount;
        public long IdleHitCount;
        public long JoinCount;
        public long MissCount;
    }
}
