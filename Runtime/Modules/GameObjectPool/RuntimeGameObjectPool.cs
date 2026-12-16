using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Text;
using Cysharp.Threading.Tasks;
using UnityEngine;

namespace AlicizaX
{
    /// <summary>
    /// 单个 location 的实例池。
    /// 复用：优先取最近归还的实例（空闲链表尾部）。
    /// 回收：超出 minIdle 的空闲实例在空闲 idleSeconds 后从最早归还的一端销毁，每次维护最多销毁 <see cref="TrimPerTick"/> 个。
    /// </summary>
    internal sealed class RuntimeGameObjectPool
    {
        private enum SlotState : byte
        {
            Free = 0,
            Inactive = 1,
            Active = 2
        }

        private struct Slot
        {
            public GameObject instance;
            public Transform transform;
            public GameObjectPoolHandle handle;
            public IGameObjectPoolable[] poolables;
            public float spawnTime;
            public float lastReleaseTime;
            public int prevInactive;
            public int nextInactive;
            public SlotState state;
            public bool ownsVisibility;
        }

        private const int InitialSlotCapacity = 8;
        // 预热收编（挂回池节点 + Awake/OnEnable + 停用 + 登记）每帧的主线程预算。
        private const float WarmupFrameBudgetSeconds = 0.001f;
        // 单个异步实例化操作的规模，按 Prefab 组件数折算成实例数。Unity 在操作完成那一帧一次性集成整个操作，
        // 操作越大那一帧越重；而每次提交都要在主线程快照一遍源对象，操作越小提交开销占比越高。
        // 1024 个组件实例在编辑器里集成约 0.7ms；上限防止极简 Prefab 一次克隆过多。
        private const int WarmupComponentsPerOperation = 1024;
        private const int WarmupMaxInstancesPerOperation = 64;
        internal const int TrimPerTick = 16;
        private static readonly Comparison<GameObjectPoolInstanceSnapshot> InstanceComparer = CompareInstanceSnapshot;
        private static readonly List<IGameObjectPoolable> s_PoolableBuffer = new List<IGameObjectPoolable>(8);
        private static readonly List<Component> s_ComponentBuffer = new List<Component>(32);

        private readonly GameObjectPoolService _service;
        private readonly IPrefabLoader _loader;
        private readonly PoolCompiledRule _rule;
        private readonly int _poolIndex;
        private readonly string _location;
        private readonly Transform _root;
        private GameObject _prefab;
        private bool _prefabIsRect;
        // 不带位姿 Spawn 时还原的 Prefab 根位姿；RectTransform 根记录的是 anchoredPosition3D。
        private Vector3 _prefabPosition;
        private Quaternion _prefabRotation = Quaternion.identity;
        private Vector3 _prefabScale = Vector3.one;
        private UniTaskCompletionSource<GameObject> _prefabLoadCompletionSource;
        private bool _isShuttingDown;
        private int _loadVersion;
        // 进行中的预热；Flush/Shutdown 置空并丢弃它，预热循环据此得知自己已被作废。
        private WarmupPipeline _warmup;
        private Slot[] _slots = new Slot[InitialSlotCapacity];
        private int[] _freeSlots = new int[InitialSlotCapacity];
        private int _freeSlotCount;
        private int _slotCount;
        private int _inactiveHead = -1;
        private int _inactiveTail = -1;
        private int _activeCount;
        private int _inactiveCount;
        private int _totalCount;
        private int _spawnCount;
        private int _despawnCount;
        private int _hitCount;
        private int _missCount;
        private int _expandCount;
        private int _destroyCount;
        private int _coldLoadCount;
        private int _peakActive;

        internal int MaintenanceHeapIndex = -1;

        public string Location => _location;
        public string Group => _rule.Group;
        public int TotalCount => _totalCount;
        public int ActiveCount => _activeCount;
        public int InactiveCount => _inactiveCount;
        public bool IsPrefabLoaded => _prefab != null;
        public float NextMaintenanceAt => _service.GetMaintenanceDueTime(MaintenanceHeapIndex);

        public RuntimeGameObjectPool(
            GameObjectPoolService service,
            int poolIndex,
            in PoolCompiledRule rule,
            string location,
            IPrefabLoader loader,
            Transform inactiveRoot)
        {
            _service = service;
            _poolIndex = poolIndex;
            _rule = rule;
            _location = location;
            _loader = loader;
            _root = inactiveRoot;
        }

        internal int PoolIndex => _poolIndex;

        /// <summary>按 Prefab 根节点自身的本地位姿（UI 为 anchoredPosition）挂到 parent 下，等价于 Instantiate(prefab, parent)。</summary>
        public GameObject Spawn(Transform parent)
        {
            return SpawnCore(parent, false, default, default);
        }

        /// <summary>以世界坐标位姿挂到 parent 下，等价于 Instantiate(prefab, position, rotation, parent)。</summary>
        public GameObject Spawn(Vector3 position, Quaternion rotation, Transform parent)
        {
            return SpawnCore(parent, true, position, rotation);
        }

        public async UniTask<GameObject> SpawnAsync(Transform parent, CancellationToken cancellationToken)
        {
            return await LoadPrefabAsync(cancellationToken) == null ? null : SpawnCore(parent, false, default, default);
        }

        public async UniTask<GameObject> SpawnAsync(Vector3 position, Quaternion rotation, Transform parent, CancellationToken cancellationToken)
        {
            return await LoadPrefabAsync(cancellationToken) == null ? null : SpawnCore(parent, true, position, rotation);
        }

        /// <summary>
        /// 同步取得 Prefab。异步加载在途时同样直接同步加载，异步结果回来后会归还重复的租约。
        /// </summary>
        public GameObject LoadPrefab()
        {
            if (_prefab == null)
            {
                AdoptPrefab(_loader.LoadPrefab(_location));
            }

            return _prefab;
        }

        public async UniTask<GameObject> LoadPrefabAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_prefab != null)
            {
                return _prefab;
            }

            int loadVersion = _loadVersion;
            UniTaskCompletionSource<GameObject> completion = _prefabLoadCompletionSource;
            if (completion == null)
            {
                completion = new UniTaskCompletionSource<GameObject>();
                _prefabLoadCompletionSource = completion;
                RunPrefabLoadAsync(loadVersion, _loader, _location, completion).Forget();
            }

            await completion.Task.AttachExternalCancellation(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (_isShuttingDown || loadVersion != _loadVersion)
            {
                throw new OperationCanceledException();
            }

            return _prefab;
        }

        /// <summary>
        /// 预热到至少 count 个空闲实例。
        /// <para>
        /// 克隆交给 InstantiateAsync 在工作线程完成，结果先落在未激活的暂存节点（不执行 Awake、不渲染），
        /// 再按每帧 <see cref="WarmupFrameBudgetSeconds"/> 的预算挂到池节点：Awake/OnEnable 仍在预热期间执行，随后立即停用。
        /// 异步操作按 Prefab 组件数切块、一次只在途一块（见 <see cref="WarmupPipeline"/>），每帧至多集成一块。
        /// </para>
        /// 同一池的预热串行执行；Flush 作废进行中的预热；取消令牌只保留已收编的实例。
        /// </summary>
        public async UniTask WarmupAsync(int count, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int loadVersion = _loadVersion;
            int target = Mathf.Min(Mathf.Max(0, count), _rule.HardCapacity);
            if (target <= 0 || _inactiveCount >= target)
            {
                return;
            }

            if (await LoadPrefabAsync(cancellationToken) == null)
            {
                return;
            }

            // 等上一次预热结束，再按最新的空闲数计算缺口。
            while (_warmup != null)
            {
                await UniTask.Yield(PlayerLoopTiming.Update, cancellationToken);
                ThrowIfReloaded(loadVersion);
            }

            int batch = Mathf.Min(target - _inactiveCount, _rule.HardCapacity - _totalCount);
            if (batch <= 0 || _prefab == null)
            {
                return;
            }

            var pipeline = new WarmupPipeline(batch, WarmupInstancesPerOperation());
            _warmup = pipeline;
            try
            {
                Transform staging = _service.StagingRoot;
                float frameStart = Time.realtimeSinceStartup;
                while (true)
                {
                    ThrowIfReloaded(loadVersion);
                    // 被 Flush 作废，或预热期间 Spawn 扩容占满了容量：剩余部分在 finally / Flush 中丢弃。
                    if (!ReferenceEquals(_warmup, pipeline) || _totalCount >= _rule.HardCapacity)
                    {
                        return;
                    }

                    pipeline.Submit(_prefab, staging);
                    if (pipeline.TryTake(out GameObject instance))
                    {
                        if (instance != null)
                        {
                            // 挂到激活的池节点下：Awake/OnEnable 在此执行，把首次激活的成本提前付在预热期间。
                            instance.transform.SetParent(_root, false);
                            ParkInactive(TrackInstance(instance), Time.unscaledTime);
                        }

                        if (Time.realtimeSinceStartup - frameStart < WarmupFrameBudgetSeconds)
                        {
                            continue;
                        }
                    }
                    else if (pipeline.IsDrained)
                    {
                        return;
                    }

                    await UniTask.Yield(PlayerLoopTiming.Update, cancellationToken);
                    frameStart = Time.realtimeSinceStartup;
                }
            }
            finally
            {
                if (ReferenceEquals(_warmup, pipeline))
                {
                    _warmup = null;
                    pipeline.Discard();
                    AdvanceMaintenance(Time.unscaledTime);
                }
            }
        }

        private int WarmupInstancesPerOperation()
        {
            _prefab.GetComponentsInChildren(true, s_ComponentBuffer);
            int components = s_ComponentBuffer.Count;
            s_ComponentBuffer.Clear();
            return Mathf.Clamp(WarmupComponentsPerOperation / Mathf.Max(1, components), 1, WarmupMaxInstancesPerOperation);
        }

        /// <summary>作废进行中的预热：取消在途的异步实例化，销毁已克隆但未收编的实例。</summary>
        private void AbandonWarmup()
        {
            WarmupPipeline pipeline = _warmup;
            if (pipeline != null)
            {
                _warmup = null;
                pipeline.Discard();
            }
        }

        internal void Despawn(int slotIndex)
        {
            ref Slot slot = ref _slots[slotIndex];
            if (slot.state != SlotState.Active)
            {
                throw new InvalidOperationException(ZString.Format("[GameObjectPool] Instance is not spawned. Location:{0}", _location));
            }

            GameObject instance = slot.instance;
            IGameObjectPoolable[] poolables = slot.poolables;
            bool ownsVisibility = slot.ownsVisibility;
            for (int i = 0; i < poolables.Length; i++)
            {
                poolables[i].OnDespawn();
            }

            if (!ownsVisibility)
            {
                instance.SetActive(false);
            }

            _despawnCount++;
            _activeCount--;
            float now = Time.unscaledTime;
            ParkInactive(slotIndex, now);
            AdvanceMaintenance(now);
        }

        internal void RemoveDestroyedSlot(int slotIndex)
        {
            ref Slot slot = ref _slots[slotIndex];
            if (slot.state == SlotState.Active)
            {
                _activeCount--;
            }
            else
            {
                RemoveFromInactive(slotIndex);
            }

            IGameObjectPoolable[] poolables = slot.poolables;
            slot.handle.Detach();
            FreeSlot(slotIndex);
            _totalCount--;
            _destroyCount++;
#if UNITY_EDITOR || ENABLE_PROFILER || UNITY_INCLUDE_INSTRUMENTATION
            Log.Warning(ZString.Format(
                "[GameObjectPool] Pooled object destroyed outside pool. Rule:{0}, Location:{1}",
                _rule.EntryName,
                _location));
#endif
            InvokeOnPooledDestroy(poolables);
            RescheduleMaintenance(Time.unscaledTime);
        }

        /// <summary>到期维护：销毁已超时的空闲实例（受每次预算限制），池空时释放 Prefab。</summary>
        public void ExecuteMaintenance(float now)
        {
            for (int budget = TrimPerTick; budget > 0 && IsHeadExpired(now); budget--)
            {
                DestroyTrackedInstance(_inactiveHead);
            }

            ReleasePrefabIfEmpty();
            RescheduleMaintenance(now);
        }

        /// <summary>同步回收：立即销毁超出 minIdle 的全部空闲实例，不受超时与预算限制，池空时释放 Prefab。</summary>
        public void Flush()
        {
            AbandonWarmup();
            while (_inactiveCount > _rule.MinIdle)
            {
                DestroyTrackedInstance(_inactiveHead);
            }

            ReleasePrefabIfEmpty();
            RescheduleMaintenance(Time.unscaledTime);
        }

        public void Shutdown()
        {
            _isShuttingDown = true;
            _loadVersion++;
            _prefabLoadCompletionSource?.TrySetCanceled();
            _prefabLoadCompletionSource = null;
            _service.ScheduleMaintenance(this, float.MaxValue);
            // 先停掉异步实例化，再释放 Prefab：不能让进行中的克隆引用已释放的资源。
            AbandonWarmup();

            for (int i = 0; i < _slotCount; i++)
            {
                Slot released = _slots[i];
                if (released.state == SlotState.Free)
                {
                    continue;
                }

                _slots[i] = default;
                released.handle.Detach();
                InvokeOnPooledDestroy(released.poolables);
                released.instance.SafeDestroySelf();
                _destroyCount++;
            }

            _slotCount = 0;
            _freeSlotCount = 0;
            _inactiveHead = -1;
            _inactiveTail = -1;
            _activeCount = 0;
            _inactiveCount = 0;
            _totalCount = 0;
            if (_prefab != null)
            {
                _loader.UnloadPrefab(_prefab);
                _prefab = null;
            }
        }

        public GameObjectPoolSnapshot CreateSnapshot(bool includeInstances)
        {
            float now = Time.unscaledTime;
            float nextMaintenanceAt = NextMaintenanceAt;
            var snapshot = MemoryPool.Acquire<GameObjectPoolSnapshot>();
            snapshot.entryName = _rule.EntryName;
            snapshot.group = _rule.Group;
            snapshot.location = _location;
            snapshot.minIdle = _rule.MinIdle;
            snapshot.hardCapacity = _rule.HardCapacity;
            snapshot.idleSeconds = _rule.IdleSeconds;
            snapshot.unloadPrefab = _rule.UnloadPrefab;
            snapshot.totalCount = _totalCount;
            snapshot.activeCount = _activeCount;
            snapshot.inactiveCount = _inactiveCount;
            snapshot.prefabLoaded = _prefab != null;
            snapshot.nextMaintenanceIn = nextMaintenanceAt >= float.MaxValue ? -1f : Mathf.Max(0f, nextMaintenanceAt - now);
            snapshot.spawnCount = _spawnCount;
            snapshot.despawnCount = _despawnCount;
            snapshot.hitCount = _hitCount;
            snapshot.missCount = _missCount;
            snapshot.expandCount = _expandCount;
            snapshot.destroyCount = _destroyCount;
            snapshot.coldLoadCount = _coldLoadCount;
            snapshot.peakActive = _peakActive;
            if (includeInstances)
            {
                FillInstances(snapshot, now);
            }

            return snapshot;
        }

        public void FillInstances(GameObjectPoolSnapshot snapshot)
        {
            FillInstances(snapshot, Time.unscaledTime);
        }

        private GameObject SpawnCore(Transform parent, bool worldPose, Vector3 position, Quaternion rotation)
        {
            if (_prefab == null && !TryColdLoad())
            {
                return null;
            }

            _spawnCount++;
            int slotIndex = _inactiveTail;
            if (slotIndex >= 0)
            {
                RemoveFromInactive(slotIndex);
                _hitCount++;
            }
            else
            {
                _missCount++;
                slotIndex = CreateTrackedInstance();
                if (slotIndex < 0)
                {
                    return null;
                }
            }

            ref Slot slot = ref _slots[slotIndex];
            slot.state = SlotState.Active;
            GameObject instance = slot.instance;
            Transform transform = slot.transform;
            IGameObjectPoolable[] poolables = slot.poolables;
            if (++_activeCount > _peakActive)
            {
                _peakActive = _activeCount;
            }

            // 先摆好父节点与位姿再激活：OnEnable、粒子 playOnAwake、拖尾都只会看到目标位置。
            transform.SetParent(parent, false);
            if (worldPose)
            {
                transform.SetPositionAndRotation(position, rotation);
            }
            else if (_prefabIsRect)
            {
                // UI 的位置相对锚点：还原 anchoredPosition 才与 Instantiate 一致，写 localPosition 会在非居中锚点下错位。
                var rect = (RectTransform)transform;
                rect.anchoredPosition3D = _prefabPosition;
                rect.localRotation = _prefabRotation;
            }
            else
            {
                transform.SetLocalPositionAndRotation(_prefabPosition, _prefabRotation);
            }

            transform.localScale = _prefabScale;
            if (!instance.activeSelf)
            {
                instance.SetActive(true);
            }

            var context = new PoolSpawnContext(_location, _rule.Group, parent, (uint)Time.frameCount);
            try
            {
                for (int i = 0; i < poolables.Length; i++)
                {
                    poolables[i].OnSpawn(in context);
                }
            }
            catch
            {
                if (_slots[slotIndex].state == SlotState.Active && ReferenceEquals(_slots[slotIndex].instance, instance))
                {
                    _activeCount--;
                    float now = Time.unscaledTime;
                    ParkInactive(slotIndex, now);
                    instance.SetActive(false);
                    AdvanceMaintenance(now);
                }

                throw;
            }

            return instance;
        }

        /// <summary>同步 Spawn 遇到未加载的 Prefab 时同步加载，而不是返回 null。计入 ColdLoad 供调试面板提示预加载。</summary>
        private bool TryColdLoad()
        {
            if (LoadPrefab() == null)
            {
                return false;
            }

            _coldLoadCount++;
            return true;
        }

        private void AdoptPrefab(GameObject prefab)
        {
            _prefab = prefab;
            if (prefab == null)
            {
                return;
            }

            Transform transform = prefab.transform;
            _prefabIsRect = transform is RectTransform;
            _prefabPosition = _prefabIsRect ? ((RectTransform)transform).anchoredPosition3D : transform.localPosition;
            _prefabRotation = transform.localRotation;
            _prefabScale = transform.localScale;
        }

        private void ReleasePrefabIfEmpty()
        {
            // 预热的异步实例化仍在克隆这个 Prefab 时不能释放（Flush 会先作废预热）。
            if (_prefab != null && _totalCount == 0 && _rule.UnloadPrefab && _warmup == null)
            {
                _loader.UnloadPrefab(_prefab);
                _prefab = null;
            }
        }

        private void ThrowIfReloaded(int loadVersion)
        {
            if (_isShuttingDown || loadVersion != _loadVersion)
            {
                throw new OperationCanceledException();
            }
        }

        private void ParkInactive(int slotIndex, float now)
        {
            ref Slot slot = ref _slots[slotIndex];
            slot.state = SlotState.Inactive;
            slot.lastReleaseTime = now;
            Transform transform = slot.transform;
            AddToInactiveTail(slotIndex);
            transform.SetParent(_root, false);
        }

        private int CreateTrackedInstance()
        {
            if (_totalCount >= _rule.HardCapacity)
            {
#if UNITY_EDITOR || ENABLE_PROFILER || UNITY_INCLUDE_INSTRUMENTATION
                Log.Warning(ZString.Format(
                    "[GameObjectPool] HardCapacity reached. Rule:{0}, Location:{1}, Hard:{2}",
                    _rule.EntryName,
                    _location,
                    _rule.HardCapacity));
#endif
                return -1;
            }

            // 克隆到未激活的暂存节点：Awake/OnEnable 推迟到 SpawnCore 挂好父节点与位姿后的那一次激活，
            // 不会先在池节点下激活、停用、再激活（带 Animator 的实例每次 OnEnable 都要 Rebind）。
            return TrackInstance(UnityEngine.Object.Instantiate(_prefab, _service.StagingRoot, false));
        }

        /// <summary>
        /// 登记一个新实例：停用、挂句柄、收集回调组件。返回的槽位处于 Inactive，由调用方决定入空闲链表或直接借出。
        /// 实例可能在激活的池节点下（预热收编，Awake 已执行）或在未激活的暂存节点下（Spawn 未命中，此时停用不触发任何回调）。
        /// </summary>
        private int TrackInstance(GameObject instance)
        {
#if UNITY_EDITOR
            instance.name = ZString.Format("{0}[Pool]", _prefab.name);
#endif
            instance.SetActive(false);
            GameObjectPoolHandle handle = instance.GetComponent<GameObjectPoolHandle>();
            if (handle == null)
            {
                handle = instance.AddComponent<GameObjectPoolHandle>();
            }

            IGameObjectPoolable[] poolables = CollectPoolables(instance);
            float now = Time.unscaledTime;
            int slotIndex = AllocSlot();
            ref Slot slot = ref _slots[slotIndex];
            slot.instance = instance;
            slot.transform = instance.transform;
            slot.handle = handle;
            slot.poolables = poolables;
            slot.spawnTime = now;
            slot.lastReleaseTime = now;
            slot.prevInactive = -1;
            slot.nextInactive = -1;
            slot.state = SlotState.Inactive;
            slot.ownsVisibility = instance.TryGetComponent(out IGameObjectPoolVisibilityOwner _);
            handle.Bind(this, slotIndex);
            _totalCount++;
            _expandCount++;
            return slotIndex;
        }

        private void DestroyTrackedInstance(int slotIndex)
        {
            RemoveFromInactive(slotIndex);
            ref Slot slot = ref _slots[slotIndex];
            GameObject instance = slot.instance;
            IGameObjectPoolable[] poolables = slot.poolables;
            slot.handle.Detach();
            FreeSlot(slotIndex);
            _totalCount--;
            _destroyCount++;
            InvokeOnPooledDestroy(poolables);
            instance.SafeDestroySelf();
        }

        private bool IsHeadExpired(float now)
        {
            return _inactiveCount > _rule.MinIdle && now >= IdleDeadline(_inactiveHead);
        }

        private float IdleDeadline(int slotIndex)
        {
            return _slots[slotIndex].lastReleaseTime + _rule.IdleSeconds;
        }

        private float ComputeMaintenanceDueTime(float now)
        {
            if (_inactiveCount > _rule.MinIdle)
            {
                return IdleDeadline(_inactiveHead);
            }

            if (_prefab != null && _totalCount == 0 && _rule.UnloadPrefab)
            {
                return now + _rule.IdleSeconds;
            }

            return float.MaxValue;
        }

        private void AdvanceMaintenance(float now)
        {
            float dueTime = ComputeMaintenanceDueTime(now);
            if (dueTime < NextMaintenanceAt)
            {
                _service.ScheduleMaintenance(this, dueTime);
            }
        }

        private void RescheduleMaintenance(float now)
        {
            _service.ScheduleMaintenance(this, ComputeMaintenanceDueTime(now));
        }

        private async UniTaskVoid RunPrefabLoadAsync(int loadVersion, IPrefabLoader loader, string location,
            UniTaskCompletionSource<GameObject> completionSource)
        {
            GameObject loaded = null;
            try
            {
                loaded = await loader.LoadPrefabAsync(location);
            }
            catch
            {
                loaded = null;
            }

            if (_isShuttingDown || loadVersion != _loadVersion)
            {
                if (loaded != null)
                {
                    loader.UnloadPrefab(loaded);
                }

                completionSource.TrySetCanceled();
                return;
            }

            _prefabLoadCompletionSource = null;
            if (_prefab == null)
            {
                AdoptPrefab(loaded);
            }
            else if (loaded != null)
            {
                // 在途期间同步路径已取得 Prefab，归还这份重复的租约。
                loader.UnloadPrefab(loaded);
            }

            completionSource.TrySetResult(_prefab);
        }

        private static IGameObjectPoolable[] CollectPoolables(GameObject instance)
        {
            s_PoolableBuffer.Clear();
            instance.GetComponentsInChildren(true, s_PoolableBuffer);
            IGameObjectPoolable[] poolables = s_PoolableBuffer.Count == 0 ? Array.Empty<IGameObjectPoolable>() : s_PoolableBuffer.ToArray();
            s_PoolableBuffer.Clear();
            return poolables;
        }

        private static void InvokeOnPooledDestroy(IGameObjectPoolable[] poolables)
        {
            for (int i = 0; i < poolables.Length; i++)
            {
                try
                {
                    poolables[i].OnPooledDestroy();
                }
                catch (Exception exception)
                {
                    Debug.LogException(exception);
                }
            }
        }

        private void AddToInactiveTail(int slotIndex)
        {
            ref Slot slot = ref _slots[slotIndex];
            slot.prevInactive = _inactiveTail;
            slot.nextInactive = -1;
            if (_inactiveTail >= 0)
            {
                _slots[_inactiveTail].nextInactive = slotIndex;
            }
            else
            {
                _inactiveHead = slotIndex;
            }

            _inactiveTail = slotIndex;
            _inactiveCount++;
        }

        private void RemoveFromInactive(int slotIndex)
        {
            ref Slot slot = ref _slots[slotIndex];
            int prev = slot.prevInactive;
            int next = slot.nextInactive;
            if (prev >= 0)
            {
                _slots[prev].nextInactive = next;
            }
            else
            {
                _inactiveHead = next;
            }

            if (next >= 0)
            {
                _slots[next].prevInactive = prev;
            }
            else
            {
                _inactiveTail = prev;
            }

            slot.prevInactive = -1;
            slot.nextInactive = -1;
            _inactiveCount--;
        }

        private void FillInstances(GameObjectPoolSnapshot snapshot, float now)
        {
            snapshot.ClearInstances();
            for (int i = 0; i < _slotCount; i++)
            {
                ref Slot slot = ref _slots[i];
                if (slot.state == SlotState.Free)
                {
                    continue;
                }

                var instanceSnapshot = MemoryPool.Acquire<GameObjectPoolInstanceSnapshot>();
                instanceSnapshot.instanceName = slot.instance.name;
                instanceSnapshot.isActive = slot.state == SlotState.Active;
                instanceSnapshot.idleDuration = slot.state == SlotState.Active ? 0f : Mathf.Max(0f, now - slot.lastReleaseTime);
                instanceSnapshot.lifeDuration = Mathf.Max(0f, now - slot.spawnTime);
                instanceSnapshot.gameObject = slot.instance;
                snapshot.instances.Add(instanceSnapshot);
            }

            snapshot.instances.Sort(InstanceComparer);
        }

        private static int CompareInstanceSnapshot(GameObjectPoolInstanceSnapshot left, GameObjectPoolInstanceSnapshot right)
        {
            int state = right.isActive.CompareTo(left.isActive);
            return state != 0 ? state : string.CompareOrdinal(left.instanceName, right.instanceName);
        }

        private int AllocSlot()
        {
            if (_freeSlotCount != 0)
            {
                return _freeSlots[--_freeSlotCount];
            }

            if (_slotCount == _slots.Length)
            {
                Array.Resize(ref _slots, _slotCount << 1);
                Array.Resize(ref _freeSlots, _slotCount << 1);
            }

            return _slotCount++;
        }

        private void FreeSlot(int slotIndex)
        {
            _slots[slotIndex] = default;
            _freeSlots[_freeSlotCount++] = slotIndex;
        }

        /// <summary>
        /// 一次预热的异步实例化流水线：同一时刻只有一块在途，Unity 每帧至多集成一块；
        /// 一块的结果一交出就提交下一块，工作线程克隆下一块与主线程收编这一块重叠进行。
        /// </summary>
        private sealed class WarmupPipeline
        {
            private readonly int _instancesPerOperation;
            private int _unsubmitted;
            private AsyncInstantiateOperation<GameObject> _operation;
            // 已完成那一块的结果，_next 之前的已交出并置空。
            private GameObject[] _staged;
            private int _next;

            public WarmupPipeline(int count, int instancesPerOperation)
            {
                _unsubmitted = count;
                _instancesPerOperation = instancesPerOperation;
            }

            /// <summary>全部提交且全部交出。</summary>
            public bool IsDrained => _unsubmitted == 0 && _operation == null && _staged == null;

            public void Submit(GameObject prefab, Transform staging)
            {
                if (_operation == null && _unsubmitted > 0)
                {
                    int count = Mathf.Min(_instancesPerOperation, _unsubmitted);
                    _operation = UnityEngine.Object.InstantiateAsync(prefab, count, staging);
                    _unsubmitted -= count;
                }
            }

            /// <summary>交出下一个克隆好的实例（暂存期间被外部销毁时为 null）；在途的那一块还没完成时返回 false。</summary>
            public bool TryTake(out GameObject instance)
            {
                while (_staged == null || _next == _staged.Length)
                {
                    _staged = null;
                    if (_operation == null || !_operation.isDone)
                    {
                        instance = null;
                        return false;
                    }

                    _staged = _operation.Result;
                    _next = 0;
                    _operation = null;
                }

                instance = _staged[_next];
                _staged[_next++] = null;
                return true;
            }

            /// <summary>丢弃剩余部分：在途的操作交给 Unity 取消（会删除已创建的对象并停止其工作线程任务），已克隆未交出的实例直接销毁。</summary>
            public void Discard()
            {
                _unsubmitted = 0;
                if (_staged != null)
                {
                    DestroyFrom(_staged, _next);
                    _staged = null;
                }

                if (_operation != null)
                {
                    if (_operation.isDone)
                    {
                        DestroyFrom(_operation.Result, 0);
                    }
                    else
                    {
                        _operation.Cancel();
                    }

                    _operation = null;
                }
            }

            private static void DestroyFrom(GameObject[] instances, int start)
            {
                for (int i = start; i < instances.Length; i++)
                {
                    if (instances[i] != null)
                    {
                        instances[i].SafeDestroySelf();
                    }
                }
            }
        }
    }
}
