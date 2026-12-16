using System;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;
using YooAsset;
using Object = UnityEngine.Object;

namespace AlicizaX.Resource.Runtime
{
    public interface IResourceService : IService
    {
        bool CanLoadResources { get; }

        float IdleAssetExpireTime { get; set; }

        int IdleAssetCapacity { get; set; }

        int IdleReleaseCountPerTick { get; set; }

        ResourceScope App { get; }

        ResourceScope CreateScope(string debugName = null);

        AssetRef<T> Key<T>(string location, string packageName = null) where T : Object;

        AssetLease<T> LoadLease<T>(AssetRef<T> key) where T : Object;

        AssetLease<T> LoadLease<T>(string location, string packageName = null) where T : Object;

        UniTask<AssetLease<T>> LoadLeaseAsync<T>(AssetRef<T> key, CancellationToken cancellationToken = default) where T : Object;

        UniTask<AssetLease<T>> LoadLeaseAsync<T>(string location, CancellationToken cancellationToken = default, string packageName = null) where T : Object;

        GameObject Instantiate(string location, Transform parent = null, string packageName = null);

        UniTask<GameObject> InstantiateAsync(string location, Transform parent = null, CancellationToken cancellationToken = default, string packageName = null);

        /// <summary>
        /// 回收未使用的资源，返回的任务在这一轮回收真正结束后完成。
        /// <para>力度不低于 <see cref="ResourceUnloadLevel.IdleAssets"/> 时，空闲缓存在调用时立即释放。
        /// 资源包卸载等异步部分同一时刻只有一轮在途，在途期间的请求并入下一轮，因此一定覆盖调用前释放的资源。</para>
        /// </summary>
        /// <param name="cancellationToken">只停止等待，回收照常进行。</param>
        UniTask UnloadUnusedAssetsAsync(ResourceUnloadLevel level = ResourceUnloadLevel.IdleAssets,
            CancellationToken cancellationToken = default);

        /// <summary>不等待的 <see cref="UnloadUnusedAssetsAsync"/>：true 为 IdleAssets，false 为 UnusedBundles。</summary>
        void UnloadUnusedAssets(bool releaseIdleAssets);

        void ForceUnloadAllAssets();

        /// <summary>不等待的 <see cref="UnloadUnusedAssetsAsync"/>：true 为 Full，false 为 IdleAssets。</summary>
        void ForceUnloadUnusedAssets(bool performGCCollect);

        /// <summary>低内存：按 Full 力度回收。</summary>
        void OnLowMemory();
    }

    /// <summary>回收未使用资源的力度，后一级包含前一级。</summary>
    public enum ResourceUnloadLevel : byte
    {
        /// <summary>只卸载已无引用的资源包；空闲缓存按过期时间自然回收。</summary>
        UnusedBundles = 0,

        /// <summary>先清空空闲缓存，再卸载无引用的资源包。切换主场景使用这一级。</summary>
        IdleAssets = 1,

        /// <summary>在 IdleAssets 之上再执行 Resources.UnloadUnusedAssets（可关闭）与 GC（受最小间隔限制）。低内存使用这一级。</summary>
        Full = 2,
    }

    public interface IResourcePackageService : IService
    {
        string DefaultPackageName { get; set; }

        EPlayMode PlayMode { get; set; }

        string DecryptionServices { get; set; }

        bool AutoUnloadBundleWhenUnused { get; set; }

        long Milliseconds { get; set; }

        int DownloadingMaxNum { get; set; }

        int FailedTryAgain { get; set; }

        string PackageVersion { get; set; }

        string ApplicableGameVersion { get; }

        int InternalResourceVersion { get; }

        void Initialize();

        UniTask<bool> InitPackageAsync(string packageName = "", string hostServerURL = "", string fallbackHostServerURL = "");

        string GetPackageVersion(string customPackageName = "");

        RequestPackageVersionOperation RequestPackageVersionAsync(bool appendTimeTicks = false, int timeout = 60, string customPackageName = "");

        LoadPackageManifestOperation LoadPackageManifestAsync(string packageVersion, int timeout = 60, string customPackageName = "");

        ResourceDownloaderOperation CreateResourceDownloader(string customPackageName = "");

        ClearCacheOperation ClearCacheAsync(ClearCacheOptions options, string customPackageName = "");

        ClearCacheOperation ClearAllBundleFiles(string customPackageName = "");

        HasAssetResult HasAsset(string location, string packageName = "");

        bool IsLocationValid(string location, string packageName = "");

        AssetInfo GetAssetInfo(string location, string packageName = "");

        AssetInfo[] GetAssetInfos(string resTag, string packageName = "");

        AssetInfo[] GetAssetInfos(string[] tags, string packageName = "");

        void ShutdownBackend();
    }
}
