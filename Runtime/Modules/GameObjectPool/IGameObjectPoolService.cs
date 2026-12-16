using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;

namespace AlicizaX
{
    /// <summary>
    /// GameObject 对象池。所有 location 参数都是 <see cref="PoolKey"/>，可以直接传路径字符串；
    /// 高频调用点用 <see cref="Resolve"/> 预解析一次后缓存键。
    /// </summary>
    /// <remarks>
    /// 激活时机：Spawn 先设好 parent 与位姿再激活实例，未命中时新实例在池的失活暂存根下克隆，
    /// Awake/OnEnable 只在挂到目标 parent 后发生一次。
    /// 需要在激活前装配（换皮、填数据、挂子物体）时，把一个失活的节点当作装配根传给 parent：
    /// 实例此时 activeSelf 为 true 但不在激活层级中，Awake/OnEnable 推迟（<see cref="IGameObjectPoolable.OnSpawn"/> 仍在 Spawn 返回前调用）；
    /// 装配完后 SetParent 到真正的父节点（或激活装配根），实例只激活一次。
    /// 不要先 Spawn 到激活的父节点再改数据——那会在装配前多跑一轮 OnEnable/Animator 重绑。
    /// </remarks>
    public interface IGameObjectPoolService : IService
    {
        /// <summary>预解析路径，返回可长期缓存的键。路径未在 PoolConfig 中注册时返回的键在 Spawn 时会得到 null。</summary>
        PoolKey Resolve(string location);

        /// <summary>按 Prefab 自身的本地位姿挂到 parent 下。Prefab 未加载时同步加载。</summary>
        GameObject Spawn(PoolKey key, Transform parent = null);

        /// <summary>以世界坐标位姿挂到 parent 下；位姿在激活前设置。Prefab 未加载时同步加载。</summary>
        GameObject Spawn(PoolKey key, Vector3 position, Quaternion rotation, Transform parent = null);

        T Spawn<T>(PoolKey key, Transform parent = null) where T : Component;

        T Spawn<T>(PoolKey key, Vector3 position, Quaternion rotation, Transform parent = null) where T : Component;

        UniTask<GameObject> SpawnAsync(PoolKey key, Transform parent = null, CancellationToken cancellationToken = default);

        UniTask<GameObject> SpawnAsync(PoolKey key, Vector3 position, Quaternion rotation, Transform parent = null, CancellationToken cancellationToken = default);

        UniTask<T> SpawnAsync<T>(PoolKey key, Transform parent = null, CancellationToken cancellationToken = default) where T : Component;

        UniTask<T> SpawnAsync<T>(PoolKey key, Vector3 position, Quaternion rotation, Transform parent = null, CancellationToken cancellationToken = default) where T : Component;

        /// <summary>预加载 Prefab。Prefab 归池所有，调用方不要长期持有返回值。</summary>
        GameObject LoadPrefab(PoolKey key);

        UniTask<GameObject> LoadPrefabAsync(PoolKey key, CancellationToken cancellationToken = default);

        UniTask WarmupAsync(PoolKey key, int count, CancellationToken cancellationToken = default);

        void Despawn(GameObject instance);

        void Despawn(GameObjectPoolHandle handle);

        /// <summary>立即销毁该池超出 minIdle 的全部空闲实例；池空且允许时释放 Prefab。</summary>
        void Flush(PoolKey key);

        void FlushGroup(string group);

        void FlushAll();

        void LoadCatalog(PoolConfigScriptableObject config);

        void LoadCatalog(string poolConfigPath);
    }

    internal interface IGameObjectPoolDebugService : IService
    {
        GameObjectPoolSummarySnapshot GetDebugSummary();

        int GetDebugSnapshots(GameObjectPoolSnapshot[] snapshots);

        void FillDebugInstances(GameObjectPoolSnapshot snapshot);

        void Flush(string location);

        void FlushGroup(string group);
    }
}
