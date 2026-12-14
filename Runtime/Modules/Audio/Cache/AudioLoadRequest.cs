using AlicizaX;

namespace AlicizaX.Audio.Runtime
{
    /// <summary>缓存条目上的一个等待者：等待开播的声源，或一次异步预加载。</summary>
    internal sealed class AudioLoadRequest : MemoryObject
    {
        public AudioClipCacheEntry Entry;
        public AudioLoadRequest Prev;
        public AudioLoadRequest Next;
        public AudioAgent Agent;
        public AudioSignal Completion;

        public override void Clear()
        {
            Entry = null;
            Prev = null;
            Next = null;
            Agent = null;
            Completion = null;
        }
    }
}
