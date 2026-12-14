using UnityEngine;

namespace AlicizaX.Audio.Runtime
{
    /// <summary>
    /// 常用播放写法。失败时返回 <see cref="AudioHandle.None"/>；需要失败原因时直接调用 <see cref="IAudioService.TryPlay"/>。
    /// </summary>
    public static class AudioServiceExtensions
    {
        public static AudioHandle Play(this IAudioService service, in AudioPlayDesc desc)
        {
            return service.TryPlay(in desc, out AudioHandle handle, out _) ? handle : AudioHandle.None;
        }

        public static AudioHandle Play(this IAudioService service, AudioType type, AudioClip clip, float volume = 1f)
        {
            return service.Play(AudioPlayDesc.Clip(type, clip).WithVolume(volume));
        }

        public static AudioHandle Play(this IAudioService service, AudioType type, string address, float volume = 1f)
        {
            return service.Play(AudioPlayDesc.Address(type, address).WithVolume(volume));
        }

        public static AudioHandle PlayAt(this IAudioService service, AudioType type, AudioClip clip, Vector3 position, float volume = 1f)
        {
            return service.Play(AudioPlayDesc.Clip(type, clip).At(position).WithVolume(volume));
        }

        public static AudioHandle PlayAt(this IAudioService service, AudioType type, string address, Vector3 position, float volume = 1f)
        {
            return service.Play(AudioPlayDesc.Address(type, address).At(position).WithVolume(volume));
        }

        public static AudioHandle PlayOn(this IAudioService service, AudioType type, AudioClip clip, Transform target, float volume = 1f)
        {
            return service.Play(AudioPlayDesc.Clip(type, clip).Follow(target).WithVolume(volume));
        }

        public static AudioHandle PlayOn(this IAudioService service, AudioType type, string address, Transform target, float volume = 1f)
        {
            return service.Play(AudioPlayDesc.Address(type, address).Follow(target).WithVolume(volume));
        }
    }
}
