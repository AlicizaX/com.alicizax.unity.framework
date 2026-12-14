using UnityEngine;
using UnityEngine.Audio;

namespace AlicizaX.Audio.Runtime
{
    internal enum AudioPayloadKind : byte
    {
        None = 0,
        Clip,
        Address,
        StreamBuffer,
        Stream,
        Resource
    }

    /// <summary><see cref="AudioPlayDesc"/> 的内容，只在模块内部读取。</summary>
    internal struct AudioPlayData
    {
        public AudioType Type;
        public AudioPayloadKind Kind;
        public object Payload;
        public Transform FollowTarget;
        public Vector3 Position;
        public bool Spatial;
        public bool Follow;
        public bool Loop;
        public bool HasSpatialOverride;
        public AudioLoadMode LoadMode;
        public AudioCachePolicy CachePolicy;
        public float Volume;
        public float Pitch;
        public int Priority;
        public float FadeInSeconds;
        public float FadeOutSeconds;
        public AudioSpatialOptions SpatialOptions;
    }

    /// <summary>
    /// 一次播放的描述：用工厂方法指定来源，链式设置其余参数，再交给 <see cref="IAudioService.TryPlay"/>。
    /// <code>audio.TryPlay(AudioPlayDesc.Address(AudioType.Sound, "hit").At(pos).WithPitch(1.2f), out var h, out var err);</code>
    /// 不调用 <see cref="At"/> 或 <see cref="Follow"/> 时为 2D 播放。
    /// </summary>
    public readonly struct AudioPlayDesc
    {
        internal readonly AudioPlayData Data;

        private AudioPlayDesc(in AudioPlayData data)
        {
            Data = data;
        }

        private static AudioPlayDesc Create(AudioType type, AudioPayloadKind kind, object payload)
        {
            return new AudioPlayDesc(new AudioPlayData
            {
                Type = type,
                Kind = kind,
                Payload = payload,
                Volume = 1f,
                Pitch = 1f
            });
        }

        public static AudioPlayDesc Clip(AudioType type, AudioClip clip) => Create(type, AudioPayloadKind.Clip, clip);

        /// <summary>按地址播放，资源由服务缓存加载。</summary>
        public static AudioPlayDesc Address(AudioType type, string address) => Create(type, AudioPayloadKind.Address, address);

        /// <summary>播放原生环形缓冲（推荐）：生产者可在任一线程写入，消费端不经过托管代码。</summary>
        public static AudioPlayDesc Stream(AudioType type, AudioStreamBuffer buffer) => Create(type, AudioPayloadKind.StreamBuffer, buffer);

        /// <summary>播放托管流，<see cref="IAudioStream.Read"/> 在音频线程上调用。</summary>
        public static AudioPlayDesc Stream(AudioType type, IAudioStream stream) => Create(type, AudioPayloadKind.Stream, stream);

#if ALICIZAX_AUDIO_RESOURCE
        /// <summary>播放 AudioResource（如 AudioRandomContainer）。时长未知，每帧检查是否结束。</summary>
        public static AudioPlayDesc Resource(AudioType type, AudioResource resource) => Create(type, AudioPayloadKind.Resource, resource);
#endif

        public AudioType Type => Data.Type;

        /// <summary>在世界坐标处播放（3D）。</summary>
        public AudioPlayDesc At(Vector3 position)
        {
            AudioPlayData data = Data;
            data.Spatial = true;
            data.Follow = false;
            data.FollowTarget = null;
            data.Position = position;
            return new AudioPlayDesc(data);
        }

        /// <summary>跟随 <paramref name="target"/> 播放（3D）。目标销毁或失活时播放结束。</summary>
        public AudioPlayDesc Follow(Transform target, Vector3 localOffset = default)
        {
            AudioPlayData data = Data;
            data.Spatial = true;
            data.Follow = true;
            data.FollowTarget = target;
            data.Position = localOffset;
            return new AudioPlayDesc(data);
        }

        public AudioPlayDesc Looping(bool loop = true)
        {
            AudioPlayData data = Data;
            data.Loop = loop;
            return new AudioPlayDesc(data);
        }

        /// <summary>线性音量 0..1。</summary>
        public AudioPlayDesc WithVolume(float volume)
        {
            AudioPlayData data = Data;
            data.Volume = volume;
            return new AudioPlayDesc(data);
        }

        /// <summary>音高，范围 (0, 3]。流固定为 1。</summary>
        public AudioPlayDesc WithPitch(float pitch)
        {
            AudioPlayData data = Data;
            data.Pitch = pitch;
            return new AudioPlayDesc(data);
        }

        /// <summary>播放优先级 1..256，越大越不容易被抢占；0 表示使用分类配置。</summary>
        public AudioPlayDesc WithPriority(int priority)
        {
            AudioPlayData data = Data;
            data.Priority = priority;
            return new AudioPlayDesc(data);
        }

        /// <summary>淡入时长，同时作为 <see cref="AudioFade.PlayDefault"/> 的淡出时长（0 表示 0.15 秒）。</summary>
        public AudioPlayDesc WithFade(float fadeInSeconds, float fadeOutSeconds = 0f)
        {
            AudioPlayData data = Data;
            data.FadeInSeconds = fadeInSeconds;
            data.FadeOutSeconds = fadeOutSeconds;
            return new AudioPlayDesc(data);
        }

        /// <summary>覆盖分类配置里的 3D 参数。</summary>
        public AudioPlayDesc WithSpatial(in AudioSpatialOptions spatial)
        {
            AudioPlayData data = Data;
            data.HasSpatialOverride = true;
            data.SpatialOptions = spatial;
            return new AudioPlayDesc(data);
        }

        /// <summary>地址始终异步加载，默认为 <see cref="AudioLoadMode.Auto"/>。</summary>
        public AudioPlayDesc LoadAsync()
        {
            AudioPlayData data = Data;
            data.LoadMode = AudioLoadMode.Async;
            return new AudioPlayDesc(data);
        }

        public AudioPlayDesc WithLoadMode(AudioLoadMode mode)
        {
            AudioPlayData data = Data;
            data.LoadMode = mode;
            return new AudioPlayDesc(data);
        }

        /// <summary>地址的缓存策略，默认使用服务配置。</summary>
        public AudioPlayDesc WithCache(AudioCachePolicy policy)
        {
            AudioPlayData data = Data;
            data.CachePolicy = policy;
            return new AudioPlayDesc(data);
        }
    }
}
