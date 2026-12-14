using System;
using System.Collections.Generic;
using UnityEngine;

namespace AlicizaX
{
    public readonly struct PoolSpawnContext
    {
        public readonly string Location;
        public readonly string Group;
        public readonly Transform Parent;
        public readonly uint SpawnFrame;

        public PoolSpawnContext(string location, string group, Transform parent, uint spawnFrame)
        {
            Location = location;
            Group = group;
            Parent = parent;
            SpawnFrame = spawnFrame;
        }
    }

    /// <summary>
    /// 实例（含子节点）上实现此接口的组件会收到池的生命周期回调。回收时池会对实例 SetActive(false)。
    /// </summary>
    public interface IGameObjectPoolable
    {
        void OnSpawn(in PoolSpawnContext context);
        void OnDespawn();
        void OnPooledDestroy();
    }

    /// <summary>
    /// 显式接管回收后的可见性：挂在实例根节点上时，池在 Despawn 时不再调用 SetActive(false)，
    /// 由该组件在 OnDespawn 中自行决定何时隐藏（例如淡出结束后）。下次 Spawn 时池仍会保证实例处于激活状态。
    /// 只有根节点上的实现生效。
    /// </summary>
    public interface IGameObjectPoolVisibilityOwner : IGameObjectPoolable
    {
    }

    public readonly struct GameObjectPoolSummarySnapshot
    {
        public readonly bool IsReady;
        public readonly int PoolCount;
        public readonly int LoadedPrefabCount;
        public readonly int TotalInstanceCount;
        public readonly int ActiveInstanceCount;
        public readonly int InactiveInstanceCount;
        public readonly int PendingMaintenanceCount;

        public GameObjectPoolSummarySnapshot(
            bool isReady,
            int poolCount,
            int loadedPrefabCount,
            int totalInstanceCount,
            int activeInstanceCount,
            int inactiveInstanceCount,
            int pendingMaintenanceCount)
        {
            IsReady = isReady;
            PoolCount = poolCount;
            LoadedPrefabCount = loadedPrefabCount;
            TotalInstanceCount = totalInstanceCount;
            ActiveInstanceCount = activeInstanceCount;
            InactiveInstanceCount = inactiveInstanceCount;
            PendingMaintenanceCount = pendingMaintenanceCount;
        }
    }

    public sealed class GameObjectPoolInstanceSnapshot : MemoryObject
    {
        public string instanceName;
        public bool isActive;
        public float idleDuration;
        public float lifeDuration;
        public GameObject gameObject;

        public override void Clear()
        {
            instanceName = null;
            isActive = false;
            idleDuration = 0f;
            lifeDuration = 0f;
            gameObject = null;
        }
    }

    public sealed class GameObjectPoolSnapshot : MemoryObject
    {
        public string entryName;
        public string group;
        public string location;
        public int minIdle;
        public int hardCapacity;
        public float idleSeconds;
        public bool unloadPrefab;
        public int totalCount;
        public int activeCount;
        public int inactiveCount;
        public bool prefabLoaded;
        public float nextMaintenanceIn;
        public int spawnCount;
        public int despawnCount;
        public int hitCount;
        public int missCount;
        public int expandCount;
        public int destroyCount;
        public int coldLoadCount;
        public int peakActive;
        internal readonly List<GameObjectPoolInstanceSnapshot> instances = new List<GameObjectPoolInstanceSnapshot>();

        public int InstanceCount => instances.Count;

        public GameObjectPoolInstanceSnapshot GetInstance(int index)
        {
            return (uint)index < (uint)instances.Count ? instances[index] : null;
        }

        public override void Clear()
        {
            entryName = null;
            group = null;
            location = null;
            minIdle = 0;
            hardCapacity = 0;
            idleSeconds = 0f;
            unloadPrefab = false;
            totalCount = 0;
            activeCount = 0;
            inactiveCount = 0;
            prefabLoaded = false;
            nextMaintenanceIn = 0f;
            spawnCount = 0;
            despawnCount = 0;
            hitCount = 0;
            missCount = 0;
            expandCount = 0;
            destroyCount = 0;
            coldLoadCount = 0;
            peakActive = 0;
            ClearInstances();
        }

        internal void ClearInstances()
        {
            for (int i = 0; i < instances.Count; i++)
            {
                MemoryPool.Release(instances[i]);
            }

            instances.Clear();
        }
    }

    [DisallowMultipleComponent]
    public sealed class GameObjectPoolHandle : MonoBehaviour
    {
        private RuntimeGameObjectPool _owner;
        private int _slotIndex = -1;

        internal int SlotIndex => _slotIndex;

        internal void Bind(RuntimeGameObjectPool owner, int slotIndex)
        {
            _owner = owner;
            _slotIndex = slotIndex;
        }

        internal void Detach()
        {
            _owner = null;
            _slotIndex = -1;
        }

        internal void Despawn()
        {
            if (_owner == null)
            {
                throw new InvalidOperationException("[GameObjectPool] Instance no longer belongs to a pool.");
            }

            _owner.Despawn(_slotIndex);
        }

        private void OnDestroy()
        {
            if (_owner != null)
            {
                _owner.RemoveDestroyedSlot(_slotIndex);
            }
        }
    }
}
