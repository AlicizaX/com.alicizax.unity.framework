namespace AlicizaX
{
    /// <summary>
    /// 预解析的对象池键。由 <see cref="IGameObjectPoolService.Resolve"/> 得到，命中时 Spawn 只做一次整数比较和数组下标，
    /// 不再对路径字符串做哈希查找。
    /// <para>
    /// 它不持有任何池或资源的生命周期：不需要释放，可以长期缓存（包括 static 字段），不会把 Prefab 钉在内存里。
    /// LoadCatalog 重建池之后旧键自动退回按路径解析，结果依然正确，只是失去快速路径；重新 Resolve 即可恢复。
    /// </para>
    /// 字符串可以隐式转换为 PoolKey（每次按路径解析），所以所有接受 PoolKey 的 API 也可以直接传路径。
    /// </summary>
    public readonly struct PoolKey
    {
        /// <summary>创建键时传入的原始 location。</summary>
        public readonly string Location;
        internal readonly int PoolIndex;
        internal readonly int CatalogVersion;

        internal PoolKey(string location, int poolIndex, int catalogVersion)
        {
            Location = location;
            PoolIndex = poolIndex;
            CatalogVersion = catalogVersion;
        }

        public static implicit operator PoolKey(string location)
        {
            return new PoolKey(location, -1, 0);
        }

        public override string ToString()
        {
            return Location ?? string.Empty;
        }
    }
}
