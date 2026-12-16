using System;
using AlicizaX;
using UnityEngine;
using YooAsset;

namespace AlicizaX.Resource.Runtime
{
    [DisallowMultipleComponent]
    [AddComponentMenu("Game Framework/Resource")]
    [UnityEngine.Scripting.Preserve]
    [DefaultExecutionOrder(-700)]
    public class ResourceComponent : MonoBehaviour
    {
        #region Propreties

        private ResourceService _resourceService;

        [SerializeField] private float maxUnloadUnusedAssetsInterval = 300f;

        [SerializeField] private bool useSystemUnloadUnusedAssets = true;

        [SerializeField] private float minGCCollectInterval = 30f;

        [SerializeField] private string decryptionServices = "";

        [SerializeField] public bool autoUnloadBundleWhenUnused = false;

        [SerializeField] private EPlayMode _playMode = EPlayMode.EditorSimulateMode;

        public string PackageVersion { set; get; }

        [SerializeField] private string packageName = "DefaultPackage";

        public string PackageName
        {
            get => packageName;
            set => packageName = value;
        }


        [SerializeField] public long milliseconds = 30;

        public int downloadingMaxNum = 10;


        public int DownloadingMaxNum
        {
            get => downloadingMaxNum;
            set => downloadingMaxNum = value;
        }

        [SerializeField] public int failedTryAgain = 3;

        public int FailedTryAgain
        {
            get => failedTryAgain;
            set => failedTryAgain = value;
        }


        public string ApplicableGameVersion => _resourceService.ApplicableGameVersion;


        public int InternalResourceVersion => _resourceService.InternalResourceVersion;

        /// <summary>周期回收无引用资源包的间隔（秒）；不大于 0 表示关闭周期回收。</summary>
        public float MaxUnloadUnusedAssetsInterval
        {
            get => maxUnloadUnusedAssetsInterval;
            set
            {
                maxUnloadUnusedAssetsInterval = value;
                if (_resourceService != null) _resourceService.UnloadUnusedAssetsInterval = value;
            }
        }


        public bool UseSystemUnloadUnusedAssets
        {
            get => useSystemUnloadUnusedAssets;
            set
            {
                useSystemUnloadUnusedAssets = value;
                if (_resourceService != null) _resourceService.UseSystemUnloadUnusedAssets = value;
            }
        }

        public float LastUnloadUnusedAssetsOperationElapseSeconds =>
            _resourceService != null ? _resourceService.UnloadUnusedAssetsElapsed : 0f;

        [SerializeField] private float idleAssetExpireTime = 60f;
        [SerializeField] private int idleAssetCapacity = 256;

        [SerializeField] private int expireProcessCountPerFrame = 16;

        public float IdleAssetExpireTime
        {
            get => _resourceService.IdleAssetExpireTime;
            set => _resourceService.IdleAssetExpireTime = idleAssetExpireTime = value;
        }

        public int IdleAssetCapacity
        {
            get => _resourceService.IdleAssetCapacity;
            set => _resourceService.IdleAssetCapacity = idleAssetCapacity = value;
        }

        public int ExpireProcessCountPerFrame
        {
            get => _resourceService.IdleReleaseCountPerTick;
            set => _resourceService.IdleReleaseCountPerTick = expireProcessCountPerFrame = Mathf.Max(0, value);
        }
        #endregion

        private void OnValidate()
        {
            expireProcessCountPerFrame = Mathf.Max(0, expireProcessCountPerFrame);
        }


#if UNITY_EDITOR
        public static string PrefsKey = string.Concat(Application.dataPath.GetHashCode(), "GamePlayMode");
#endif

        private void Awake()
        {
            _resourceService = new ResourceService();
            AppServices.Register<IResourceService, IResourcePackageService>(_resourceService);

            Application.lowMemory += OnLowMemory;
#if UNITY_EDITOR
            _playMode = (EPlayMode)UnityEditor.EditorPrefs.GetInt(PrefsKey, (int)EPlayMode.EditorSimulateMode);
#endif
            // Player 中的 _playMode / decryptionServices 由 ResourceComponentBuildProcessor 在构建时写入。
            _resourceService.DefaultPackageName = PackageName;
            _resourceService.DecryptionServices = decryptionServices;
            _resourceService.AutoUnloadBundleWhenUnused = autoUnloadBundleWhenUnused;
            _resourceService.PlayMode = _playMode;
            _resourceService.Milliseconds = milliseconds;
            _resourceService.DownloadingMaxNum = DownloadingMaxNum;
            _resourceService.FailedTryAgain = FailedTryAgain;
            _resourceService.Initialize();
            _resourceService.IdleAssetExpireTime = idleAssetExpireTime;
            _resourceService.IdleAssetCapacity = idleAssetCapacity;
            _resourceService.IdleReleaseCountPerTick = expireProcessCountPerFrame;
            _resourceService.UnloadUnusedAssetsInterval = maxUnloadUnusedAssetsInterval;
            _resourceService.UseSystemUnloadUnusedAssets = useSystemUnloadUnusedAssets;
            _resourceService.MinGCCollectInterval = minGCCollectInterval;
            Log.Info("ResourceModule Run Mode {0}", _playMode);
        }

        private void OnDestroy()
        {
            Application.lowMemory -= OnLowMemory;
            AppServices.Unregister(_resourceService);
            _resourceService = null;
        }

        #region 释放资源

        /// <summary>不等待的回收：true 为 Full（含 Resources.UnloadUnusedAssets 与 GC），false 为 IdleAssets。需要等待用 IResourceService.UnloadUnusedAssetsAsync。</summary>
        public void ForceUnloadUnusedAssets(bool performGCCollect)
        {
            _resourceService.ForceUnloadUnusedAssets(performGCCollect);
        }

        private void OnLowMemory()
        {
            _resourceService.OnLowMemory();
        }

        #endregion
    }
}
