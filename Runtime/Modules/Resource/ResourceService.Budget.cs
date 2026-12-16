using System.Collections.Generic;
using UnityEngine;
using YooAsset;

namespace AlicizaX.Resource.Runtime
{
    internal sealed partial class ResourceService
    {
        // ---------------- 加载预算 ----------------
        // 稳态：YooAsset 时间片取 OperationTimeSlice，后台加载优先级与异步上传时间片归项目设置。
        // 加载期：至少一个作用域未退出时整体切到 LoadingBudget；进入时记下引擎的两项设置，全部退出时还原。

        private readonly HashSet<int> _loadingBudgetScopes = new HashSet<int>();
        private int _nextLoadingBudgetScope;
        private long _operationTimeSlice = ResourceLoadBudget.MinOperationTimeSlice;
        private ResourceLoadBudget _loadingBudget = ResourceLoadBudget.Default;
        private ThreadPriority _savedBackgroundLoadingPriority;
        private int _savedAsyncUploadTimeSlice;

        public long OperationTimeSlice
        {
            get => _operationTimeSlice;
            set
            {
                _operationTimeSlice = value < ResourceLoadBudget.MinOperationTimeSlice ? ResourceLoadBudget.MinOperationTimeSlice : value;
                if (!IsLoadingBudgetActive)
                    ApplyCurrentOperationTimeSlice();
            }
        }

        public ResourceLoadBudget LoadingBudget
        {
            get => _loadingBudget;
            set
            {
                _loadingBudget = value.Sanitized();
                if (IsLoadingBudgetActive)
                    ApplyLoadingBudget();
            }
        }

        public bool IsLoadingBudgetActive => _loadingBudgetScopes.Count > 0;

        public ResourceLoadBudgetScope EnterLoadingBudget()
        {
            if (_state == ServiceState.Shutdown)
                return default;

            int id = ++_nextLoadingBudgetScope;
            if (id == 0)
                id = ++_nextLoadingBudgetScope;
            _loadingBudgetScopes.Add(id);
            if (_loadingBudgetScopes.Count == 1)
            {
                _savedBackgroundLoadingPriority = Application.backgroundLoadingPriority;
                _savedAsyncUploadTimeSlice = QualitySettings.asyncUploadTimeSlice;
                ApplyLoadingBudget();
            }

            return new ResourceLoadBudgetScope(this, id);
        }

        internal void ExitLoadingBudget(int id)
        {
            if (_loadingBudgetScopes.Remove(id) && _loadingBudgetScopes.Count == 0)
                RestoreSteadyBudget();
        }

        private void ApplyCurrentOperationTimeSlice()
        {
            YooAssets.SetAsyncOperationMaxTimeSlice(IsLoadingBudgetActive ? _loadingBudget.operationTimeSlice : _operationTimeSlice);
        }

        private void ApplyLoadingBudget()
        {
            YooAssets.SetAsyncOperationMaxTimeSlice(_loadingBudget.operationTimeSlice);
            Application.backgroundLoadingPriority = _loadingBudget.backgroundLoadingPriority;
            QualitySettings.asyncUploadTimeSlice = _loadingBudget.asyncUploadTimeSlice;
        }

        private void RestoreSteadyBudget()
        {
            YooAssets.SetAsyncOperationMaxTimeSlice(_operationTimeSlice);
            Application.backgroundLoadingPriority = _savedBackgroundLoadingPriority;
            QualitySettings.asyncUploadTimeSlice = _savedAsyncUploadTimeSlice;
        }

        /// <summary>关闭时强制退出全部作用域并还原引擎设置；之后迟到的 Dispose 无效果。</summary>
        private void AbortLoadingBudget()
        {
            if (_loadingBudgetScopes.Count == 0)
                return;
            _loadingBudgetScopes.Clear();
            RestoreSteadyBudget();
        }
    }
}
