using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using UnityEngine;

namespace AlicizaX.UI.Runtime
{
    [DisallowMultipleComponent]
    [AddComponentMenu("Game Framework/UI Sequence Transition")]
    public sealed class UISequenceTransition : MonoBehaviour, IUITransition
    {
        [SerializeField] private UISequenceBindingMode bindingMode;
        [SerializeField] private bool useUnscaledTime = true;
        [SerializeField] private List<UISequenceClip> openClips = new();
        [SerializeField] private List<UISequenceClip> closeClips = new();
        private UISequencePlayer _player;
        private int _clipRevision;

        internal bool FollowsHolder => bindingMode == UISequenceBindingMode.FollowHolder;

        internal List<UISequenceClip> GetClips(bool opening) => opening ? openClips : closeClips;

        private void OnValidate() => _clipRevision++;

        private void Reset()
        {
            bindingMode = TryGetComponent<UIHolderObjectBase>(out _)
                ? UISequenceBindingMode.FollowHolder
                : UISequenceBindingMode.Manual;
        }

        public UniTask Open(bool snap) => Play(true, snap);

        public UniTask Close(bool snap) => Play(false, snap);

        public void PlayOpen() => Open(false).Forget();

        public void PlayClose() => Close(false).Forget();

        private UniTask Play(bool opening, bool snap)
        {
            _player ??= new UISequencePlayer(this);
            return _player.Play(GetClips(opening), _clipRevision, opening, snap, useUnscaledTime);
        }
    }
}
