using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using AlicizaX.Audio.Runtime;
using AudioType = AlicizaX.Audio.Runtime.AudioType;
using AlicizaX.Resource.Runtime;
using AlicizaX.Resource.Tests;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.Audio;
using Object = UnityEngine.Object;

[assembly: InternalsVisibleTo("AlicizaX.Framework.Audio.Editor.Tests")]

namespace AlicizaX.Audio.Tests
{
    public abstract class AudioTestBase
    {
        [TearDown]
        public void ReleaseAudioFixture() => AudioFixture.Active?.Dispose();
    }

    /// <summary>可控的平台：时间由测试推进，可模拟浏览器出声门控和移动端输出开关。</summary>
    internal sealed class ManualAudioPlatform : AudioPlatform
    {
        public double Dsp = 100d;
        public float Realtime = 10f;
        public float DeltaTime = 0.02f;
        public int SampleRate = 48000;
        public bool Gated;
        public bool OutputRunning = true;
        public bool MobileOutput;
        public bool EditorPaused;
        public bool AppActive = true;
        public bool ResetOutputResult = true;
        public int Stops;
        public int Starts;
        public int OutputResetAttempts;
        public int RealtimeReads;
        public Action OnTryResetOutput;
        public AudioDataLoadState? ClipLoadStateOverride;
        public AudioClipLoadType? ClipLoadTypeOverride;
        public bool ClipLoadAudioDataResult = true;
        public int ClipLoadAudioDataCalls;
        public Func<AudioClip, bool> OnLoadClipAudioData;

        internal override double DspTime => Dsp;

        internal override float RealtimeSinceStartup
        {
            get
            {
                RealtimeReads++;
                return Realtime;
            }
        }

        internal override float UnscaledDeltaTime => DeltaTime;
        internal override int OutputSampleRate => SampleRate;
        internal override bool GatesOutput => Gated;
        internal override bool HasMobileOutput => MobileOutput;
        internal override bool IsEditorPaused => EditorPaused;
        internal override bool IsAppActive => AppActive;
        internal override bool IsOutputRunning() => OutputRunning;
        internal override void StopMobileOutput() => Stops++;
        internal override void StartMobileOutput() => Starts++;
        internal override bool TryResetOutput()
        {
            OutputResetAttempts++;
            OnTryResetOutput?.Invoke();
            return ResetOutputResult;
        }

        internal override AudioDataLoadState GetClipLoadState(AudioClip clip) => ClipLoadStateOverride ?? clip.loadState;
        internal override AudioClipLoadType GetClipLoadType(AudioClip clip) => ClipLoadTypeOverride ?? clip.loadType;
        internal override bool LoadClipAudioData(AudioClip clip)
        {
            ClipLoadAudioDataCalls++;
            return OnLoadClipAudioData != null ? OnLoadClipAudioData(clip) : ClipLoadAudioDataResult;
        }

        /// <summary>推进时间；<paramref name="dspRunning"/> 为 false 时模拟挂起，dspTime 不动。</summary>
        public void Advance(float seconds, bool dspRunning = true)
        {
            Realtime += seconds;
            if (dspRunning) Dsp += seconds;
        }
    }

    internal sealed class AudioFixture : IDisposable
    {
        internal static AudioFixture Active;
        internal readonly ResourceFixture Resources = new ResourceFixture(true);
        internal AudioService Audio { get; private set; }
        internal readonly AudioGroupConfig[] Groups = new AudioGroupConfig[AudioTypes.Count];
        internal readonly AudioMixer Mixer;
        internal readonly GameObject Root;
        internal readonly AudioListener Listener;
        internal readonly AudioServiceConfig Config;
        private readonly float listenerVolume = AudioListener.volume;
        private readonly bool listenerPause = AudioListener.pause;
        private readonly string[] mixerParameters = new string[AudioTypes.Count];
        private readonly float[] mixerVolumes = new float[AudioTypes.Count];
        private bool disposed;
        internal int ClipCount => Audio.ClipTable.Count;
        internal AudioClipCacheEntry FirstEntry => Audio.ClipTable.AllHead;
        internal ControlledLoader Loader => Resources.Loader;

        // 构造时传 initialize: false，设置后再调用 Reinitialize
        internal AudioCapabilities? Capabilities;
        internal AudioPlatform Platform;

        internal AudioFixture(int capacity = 8, float ttl = 30, int voices = 8, int initialVoices = 0,
            AudioCachePolicy policy = AudioCachePolicy.Ttl, bool initialize = true, int streams = 0, int initialStreams = 0)
        {
            Assert.That(AppServices.IsAvailable, Is.False, "Tests must not take over a running service registry.");
            Active = this;
            MemoryPoolRegistry.InitializeMainThread();
            Root = Resources.Keep(new GameObject("Audio audit"));
            Listener = Root.AddComponent<AudioListener>();
            Mixer = UnityEngine.Resources.Load<AudioMixer>("AudioMixer");
            Assert.That(Mixer, Is.Not.Null);
            for (int i = 0; i < Groups.Length; i++)
            {
                mixerParameters[i] = ((AudioType)i) + "Volume";
                Assert.That(Mixer.GetFloat(mixerParameters[i], out mixerVolumes[i]), Is.True);
                var group = new AudioGroupConfig { AudioType = (AudioType)i };
                Set(group, "m_MixerGroup", Mixer.FindMatchingGroups(((AudioType)i).ToString())[0]);
                Set(group, "m_MaxSourceCount", voices);
                Set(group, "m_InitialSourceCount", initialVoices);
                Set(group, "m_MaxStreamCount", streams);
                Set(group, "m_InitialStreamCount", initialStreams);
                Set(group, "m_SerializedVersion", AudioGroupConfig.CurrentVersion);
                Groups[i] = group;
            }
            Config = new AudioServiceConfig { ClipCacheCapacity = capacity, ClipCacheTtl = ttl, DefaultClipCachePolicy = policy };
            Resources.Service.IdleAssetCapacity = 0;
            AppServices.GetOrCreateRegistry().Register<IResourceService>(Resources.Service);
            if (initialize) Reinitialize();
        }

        internal void Reinitialize(Transform root = null)
        {
            Shutdown();
            var service = new AudioService(Groups, Listener, root != null ? root : Root.transform, Mixer, Config,
                Capabilities ?? AudioPlatform.CompiledCapabilities, Platform);
            Audio = AppServices.Register<IAudioService>(service) as AudioService;
        }

        internal void Shutdown()
        {
            if (Audio != null) AppServices.Unregister(Audio);
        }
        internal AudioClip Clip(string address, float seconds = 1)
        {
            var clip = Resources.Keep(AudioClip.Create(address, (int)(8000 * seconds), 1, 8000, false));
            Loader.Assets.Add(address, clip);
            return clip;
        }
        internal AudioClip DirectClip(string name, float seconds = 1, int frequency = 8000) =>
            Resources.Keep(AudioClip.Create(name, Mathf.Max(1, (int)(frequency * seconds)), 1, frequency, false));
        internal AudioClipCacheEntry Entry(string address)
        {
            for (var entry = FirstEntry; entry != null; entry = entry.AllNext)
                if (entry.Address == address) return entry;
            return null;
        }
        internal AudioAgent Agent(AudioHandle handle)
        {
            if (!handle.IsValid) return null;
            foreach (var agent in Audio.Handles.Agents)
                if (agent != null && agent.Handle == handle.Value) return agent;
            return null;
        }
        internal AudioSource Source(AudioHandle handle) => Agent(handle)?.Source;
        internal bool IsPlaying(AudioHandle handle) => Audio.GetState(handle) != AudioPlaybackState.None;

        /// <summary>播放并断言成功。</summary>
        internal AudioHandle Play(in AudioPlayDesc desc)
        {
            bool played = Audio.TryPlay(in desc, out AudioHandle handle, out AudioPlayError error);
            Assert.That(error, Is.EqualTo(AudioPlayError.None));
            Assert.That(played && handle.IsValid, Is.True);
            return handle;
        }

        /// <summary>播放并返回错误码（成功时为 None）。</summary>
        internal AudioPlayError TryPlay(in AudioPlayDesc desc, out AudioHandle handle)
        {
            bool played = Audio.TryPlay(in desc, out handle, out AudioPlayError error);
            Assert.That(played, Is.EqualTo(error == AudioPlayError.None));
            Assert.That(handle.IsValid, Is.EqualTo(played));
            return error;
        }
        internal void CheckActive(AudioType type, int active, int created = -1)
        {
            var info = new AudioCategoryDebugInfo();
            Audio.FillCategoryDebugInfo((int)type, info);
            Assert.That(info.ActiveCount, Is.EqualTo(active));
            if (created >= 0) Assert.That(info.CreatedCount, Is.EqualTo(created));
            Assert.That(info.FreeCount + info.ActiveCount, Is.EqualTo(info.CreatedCount));
        }
        internal void Tick(float delta = 0.02f)
        {
            Resources.Service.ProcessFrame(Time.unscaledTime);
            if (Platform is ManualAudioPlatform manual)
            {
                manual.Advance(delta);
                Audio.Advance(delta, manual.Realtime);
                return;
            }
            Audio.Advance(delta, Time.realtimeSinceStartup);
        }
        internal void CheckIdle()
        {
            var info = new AudioServiceDebugInfo();
            Audio.FillServiceDebugInfo(info);
            Assert.That(info.ActiveAgentCount, Is.Zero);
            for (var entry = FirstEntry; entry != null; entry = entry.AllNext)
            {
                Assert.That(entry.RefCount, Is.Zero, entry.Address);
                Assert.That(entry.CountPending(), Is.Zero, entry.Address);
            }
        }
        internal void CheckCache()
        {
            int count = 0;
            AudioClipCacheEntry previous = null;
            var seen = new System.Collections.Generic.HashSet<AudioClipCacheEntry>();
            for (var entry = FirstEntry; entry != null; entry = entry.AllNext)
            {
                Assert.That(seen.Add(entry), Is.True, "Cache cycle or duplicate entry.");
                Assert.That(entry.AllPrev, Is.SameAs(previous));
                Assert.That(entry.RefCount, Is.GreaterThanOrEqualTo(0));
                if (entry.InLru)
                {
                    Assert.That(entry.RefCount, Is.Zero);
                    Assert.That(entry.Loading, Is.False);
                    Assert.That(entry.Pinned, Is.False);
                    Assert.That(entry.PendingHead, Is.Null);
                }
                previous = entry;
                count++;
            }
            Assert.That(count, Is.EqualTo(ClipCount));
            Assert.That(count, Is.LessThanOrEqualTo(Audio.ClipTable.Capacity));
            var table = Audio.ClipTable;
            Assert.That(previous, Is.SameAs(table.AllTail));
            var lru = new HashSet<AudioClipCacheEntry>();
            previous = null;
            for (var entry = table.LruHead; entry != null; entry = entry.LruNext)
            {
                Assert.That(lru.Add(entry), Is.True, "LRU cycle or duplicate.");
                Assert.That(seen.Contains(entry) && entry.InLru, Is.True);
                Assert.That(entry.LruPrev, Is.SameAs(previous));
                if (previous != null) Assert.That(entry.LastUseTime, Is.GreaterThanOrEqualTo(previous.LastUseTime));
                previous = entry;
            }
            Assert.That(previous, Is.SameAs(table.LruTail));
            foreach (var entry in seen) Assert.That(entry.InLru, Is.EqualTo(lru.Contains(entry)));
            var slots = table.Entries;
            var buckets = table.Buckets;
            var hashed = new HashSet<AudioClipCacheEntry>();
            for (int bucket = 0; bucket < buckets.Length; bucket++)
                for (int slot = buckets[bucket]; slot >= 0; slot = slots[slot].HashNextIndex)
                {
                    Assert.That(slot, Is.LessThan(slots.Length));
                    var entry = slots[slot];
                    Assert.That(entry, Is.Not.Null);
                    Assert.That(hashed.Add(entry) && seen.Contains(entry), Is.True, "Hash cycle or detached entry.");
                    Assert.That(entry.SlotIndex, Is.EqualTo(slot));
                    Assert.That(entry.AddressHash & (buckets.Length - 1), Is.EqualTo(bucket));
                }
            Assert.That(hashed.SetEquals(seen), Is.True);
            var freeSlots = table.FreeSlots;
            int freeCount = table.FreeCount;
            var free = new HashSet<int>();
            for (int i = 0; i < freeCount; i++)
            {
                int slot = freeSlots[i];
                Assert.That(free.Add(slot), Is.True);
                Assert.That(slots[slot], Is.Null);
            }
            Assert.That(freeCount + count, Is.EqualTo(slots.Length));
        }
        internal IEnumerable<AudioVoicePool> Pools()
        {
            for (int t = 0; t < AudioTypes.Count; t++)
            {
                var category = Audio.GetCategory((AudioType)t);
                yield return category.ClipPool;
                if (category.StreamPool != null) yield return category.StreamPool;
            }
        }
        internal void CheckOwnership()
        {
            CheckCache();
            var references = new Dictionary<AudioClipCacheEntry, int>();
            var pending = new HashSet<AudioLoadRequest>();
            var handles = Audio.Handles.Agents;
            var occupied = new HashSet<AudioAgent>();
            var globalIndices = new HashSet<int>();
            foreach (var pool in Pools())
            {
                var agents = pool.Agents;
                for (int i = 0; i < pool.CreatedCount; i++)
                {
                    var agent = agents[i];
                    Assert.That(agent.Index, Is.EqualTo(i), "agent index mirrors its partition slot");
                    Assert.That(agent.Kind, Is.EqualTo(pool.Kind), "voice kind is fixed by its pool");
                    Assert.That(globalIndices.Add(agent.GlobalIndex), Is.True);
                    if (i >= pool.ActiveCount)
                    {
                        Assert.That(agent.IsPlayingState, Is.False);
                        Assert.That(agent.Handle, Is.Zero);
                        Assert.That(agent.PriorityNext, Is.Null);
                        Assert.That(agent.PlayingClip, Is.Null);
                        Assert.That(agent.ClipEntry, Is.Null);
                        Assert.That(agent.LoadRequest, Is.Null);
                        if (agent.Port != null) Assert.That(agent.Port.IsAttached, Is.False, "free stream voice keeps no stream");
                        continue;
                    }

                    Assert.That(occupied.Add(agent), Is.True);
                    Assert.That(agent.IsPlayingState, Is.True);
                    Assert.That(agent.Handle, Is.Not.Zero);
                    Assert.That(handles[agent.GlobalIndex], Is.SameAs(agent));
                    var entry = agent.ClipEntry;
                    if (entry != null) references[entry] = references.TryGetValue(entry, out int n) ? n + 1 : 1;
                    var request = agent.LoadRequest;
                    if (request != null) Assert.That(pending.Add(request), Is.True);
                }
                for (int i = pool.CreatedCount; i < agents.Length; i++) Assert.That(agents[i], Is.Null);
                var priorityAgents = new HashSet<AudioAgent>();
                var tails = Read<AudioAgent[]>(pool, "_priorityTails");
                var masks = Read<uint[]>(pool, "_priorityMasks");
                uint groups = 0;
                for (int priority = 0; priority < tails.Length; priority++)
                {
                    var tail = tails[priority];
                    Assert.That((masks[priority >> 5] & (1U << (priority & 31))) != 0, Is.EqualTo(tail != null));
                    if (tail == null) continue;
                    groups |= 1U << (priority >> 5);
                    var agent = tail;
                    do
                    {
                        Assert.That(priorityAgents.Add(agent), Is.True, "Priority cycle crosses lists.");
                        Assert.That(occupied.Contains(agent), Is.True);
                        Assert.That(agent.PlaybackPriority, Is.EqualTo(priority));
                        Assert.That(agent.PriorityNext.PriorityPrev, Is.SameAs(agent));
                        agent = agent.PriorityNext;
                    } while (agent != tail);
                }
                Assert.That(priorityAgents.Count, Is.EqualTo(pool.ActiveCount));
                Assert.That(Read<uint>(pool, "_priorityGroups"), Is.EqualTo(groups));
            }
            int liveHandles = 0;
            foreach (var agent in handles) if (agent != null) { liveHandles++; Assert.That(occupied.Contains(agent), Is.True); }
            Assert.That(liveHandles, Is.EqualTo(occupied.Count));
            for (var entry = FirstEntry; entry != null; entry = entry.AllNext)
            {
                Assert.That(entry.RefCount, Is.EqualTo(references.TryGetValue(entry, out int n) ? n : 0), entry.Address);
                AudioLoadRequest previous = null;
                var requests = new HashSet<AudioLoadRequest>();
                for (var request = entry.PendingHead; request != null; request = request.Next)
                {
                    Assert.That(requests.Add(request), Is.True);
                    Assert.That(request.Entry, Is.SameAs(entry));
                    Assert.That(request.Prev, Is.SameAs(previous));
                    if (request.Agent != null) Assert.That(pending.Remove(request), Is.True);
                    previous = request;
                }
                Assert.That(entry.PendingTail, Is.SameAs(previous));
            }
            Assert.That(pending, Is.Empty, "Agent retained a detached load request.");
        }
        internal static void CheckAudioPoolsReleased()
        {
            var infos = new MemoryPoolInfo[MemoryPool.Count];
            int count = MemoryPool.GetInfos(infos);
            for (int i = 0; i < count; i++)
                if (infos[i].Type.Namespace == typeof(AudioService).Namespace)
                    Assert.That(infos[i].LeasedCount, Is.Zero, infos[i].Type.Name);
        }
        internal static T Read<T>(object instance, string name) =>
            (T)instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(instance);
        internal static void Set(object instance, string name, object value) =>
            instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(instance, value);
        internal static void Call(object instance, string name) =>
            instance.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic).Invoke(instance, null);
        internal static IEnumerator Frames(int count = 3)
        {
            for (int i = 0; i < count; i++) yield return null;
        }
        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            Active = null;
            try
            {
                Shutdown();
                if (Audio != null) Assert.That(ClipCount, Is.Zero);
                CheckAudioPoolsReleased();
            }
            finally
            {
                try { AppServices.Shutdown(); }
                finally
                {
                    AudioListener.volume = listenerVolume;
                    AudioListener.pause = listenerPause;
                    try
                    {
                        if (Mixer != null)
                            for (int i = 0; i < mixerParameters.Length; i++)
                                if (mixerParameters[i] != null) Mixer.SetFloat(mixerParameters[i], mixerVolumes[i]);
                    }
                    finally { Resources.Dispose(); }
                }
            }
        }
    }
}
