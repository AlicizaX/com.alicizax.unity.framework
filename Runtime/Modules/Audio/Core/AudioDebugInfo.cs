using UnityEngine;

namespace AlicizaX.Audio.Runtime
{
    /// <summary>调试面板读取的服务快照。分类、声源与缓存条目的快照见下方同类对象。</summary>
    internal sealed class AudioServiceDebugInfo
    {
        public bool Initialized;
        public bool Muted;
        public bool Paused;
        public float Volume;
        public AudioCapabilities Capabilities;
        public bool RealtimeBurst;
        public bool OutputSuspended;
        public int CategoryCount;
        public int TotalSourceCount;
        public int ActiveAgentCount;
        public int HandleCapacity;
        public int ClipCacheCount;
        public int ClipCacheCapacity;
        public float ClipCacheTtl;
        public AudioCachePolicy DefaultCachePolicy;
        public int LoadingClipCount;
        public int CachePolicyNoneCount;
        public int CachePolicyTtlCount;
        public int CachePolicyPinCount;
        public AudioListener Listener;
        public Transform InstanceRoot;
    }

    internal sealed class AudioCategoryDebugInfo
    {
        public AudioType Type;
        public bool Enabled;
        public bool Muted;
        public bool Paused;
        public float Volume;
        public int Capacity;
        public int CreatedCount;
        public int ActiveCount;
        public int FreeCount;
        public int StreamCapacity;
        public int StreamActiveCount;
    }

    internal sealed class AudioAgentDebugInfo
    {
        public AudioType Type;
        public AudioVoiceKind Kind;
        public AudioAgentRuntimeState State;
        public bool Paused;
        public int Index;
        public ulong Handle;
        public string Address;
        public AudioClip Clip;
        public bool Spatial;
        public bool Occluded;
        public float Volume;
        public float MinDistance;
        public float MaxDistance;
    }

    internal sealed class AudioClipCacheDebugInfo
    {
        public string Address;
        public AudioClip Clip;
        public int RefCount;
        public int PendingCount;
        public AudioCachePolicy CachePolicy;
        public bool Loading;
        public bool Pinned;
        public bool InLru;
        public bool IsLoaded;
        public float LastUseTime;
    }
}
