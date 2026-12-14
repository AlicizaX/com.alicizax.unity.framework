using System.Threading;
using AlicizaX.Resource.Runtime;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.Audio;

namespace AlicizaX.Audio.Runtime
{
    /// <summary>
    /// 音频服务的实现。行为分支统一读实例上的 <see cref="Capabilities"/>，不直接读编译期常量，测试可借此注入降级后的能力。
    /// </summary>
    internal sealed unsafe class AudioService : ServiceBase, IAudioService, IServiceTickable
    {
        private const int StreamReleaseDrainTimeoutMs = 100;

        private readonly AudioGroupConfig[] _configs;
        private readonly int[] _streamCounts = new int[AudioTypes.Count];
        private readonly AudioCategory[] _categories = new AudioCategory[AudioTypes.Count];
        private readonly AudioHandleTable _handleTable;
        private readonly AudioClipCache _cache;
        private readonly AudioMasterBus _master;
        private readonly AudioMixer _audioMixer;
        private readonly AudioListener _listener;
        private readonly Transform _instanceRoot;
        private readonly AudioCapabilities _caps;
        private readonly AudioPlatform _platform;
        private readonly AudioDiagnosticsState _diagnostics = new AudioDiagnosticsState();
        private readonly AudioStreamReleaseQueue _streamReleaseQueue;
        private readonly int _mainThreadId;
        private readonly bool _occlusionUsed;
        private AudioClip _streamCarrier;
        private int _audioResetPending;
        private bool _outputSuspended;
        private AudioSignal _endSignalHead;
        private AudioSignal _endSignalTail;
        private bool _flushingEndSignals;
        private bool _disposed;

        internal AudioService(AudioGroupConfig[] groupConfigs, AudioListener listener, Transform instanceRoot, AudioMixer audioMixer,
            AudioServiceConfig serviceConfig)
            : this(groupConfigs, listener, instanceRoot, audioMixer, serviceConfig, AudioPlatform.CompiledCapabilities, new AudioPlatform())
        {
        }

        /// <summary>测试用：注入降级后的能力与可控的平台。能力只允许降级，否则抛出异常。</summary>
        internal AudioService(AudioGroupConfig[] groupConfigs, AudioListener listener, Transform instanceRoot, AudioMixer audioMixer,
            AudioServiceConfig serviceConfig, in AudioCapabilities capabilities, AudioPlatform platform)
        {
            if (audioMixer == null)
            {
                throw new GameFrameworkException("AudioMixer is not assigned. Please assign an AudioMixer in the inspector.");
            }

            if (listener == null)
            {
                throw new GameFrameworkException("AudioListener is not assigned. Please assign an AudioListener in the inspector.");
            }

            if (instanceRoot == null)
            {
                throw new GameFrameworkException("Audio instance root is invalid.");
            }

            serviceConfig ??= new AudioServiceConfig();
            _caps = AudioCapabilities.Downgrade(in capabilities);
            _mainThreadId = Thread.CurrentThread.ManagedThreadId;
            _configs = BuildConfigMap(groupConfigs);
            _platform = platform ?? new AudioPlatform();
            _outputSuspended = _platform.GatesOutput;

            int totalVoices = 0;
            int totalStreams = 0;
            for (int i = 0; i < _configs.Length; i++)
            {
                _streamCounts[i] = _configs[i].GetEffectiveMaxStreamCount(_caps.Streams);
                totalVoices += _configs[i].MaxSourceCount + _streamCounts[i];
                totalStreams += _streamCounts[i];
                _occlusionUsed |= _configs[i].OcclusionEnabled;
            }

            _handleTable = new AudioHandleTable(totalVoices);
            _cache = new AudioClipCache(serviceConfig, _caps.SyncLoad, _platform.RealtimeSinceStartup, _mainThreadId);
            _streamReleaseQueue = new AudioStreamReleaseQueue(totalStreams * 2);
            _listener = listener;
            _instanceRoot = instanceRoot;
            _audioMixer = audioMixer;
            _master = new AudioMasterBus(this, _platform, serviceConfig.StopMobileOutputWhenSilent);
        }

        public AudioCapabilities Capabilities => _caps;
        public IAudioBus Master => _master;

        internal AudioPlatform Platform => _platform;
        internal AudioClipCache ClipCache => _cache;
        internal AudioClipCacheTable ClipTable => _cache.Table;
        internal AudioHandleTable Handles => _handleTable;
        internal AudioDiagnosticsState Diagnostics => _diagnostics;
        internal AudioStreamReleaseQueue StreamReleaseQueue => _streamReleaseQueue;
        internal AudioMasterBus MasterBus => _master;

        /// <summary>浏览器出声门控中：一次性音效被拒绝，循环音照常创建。</summary>
        internal bool OutputSuspended => _outputSuspended;
        internal bool MasterPaused => _master.Paused;
        internal bool Disposed => _disposed;
        internal Transform InstanceRoot => _instanceRoot;

        internal Transform ListenerTransform => _listener != null && _listener.enabled && _listener.gameObject.activeInHierarchy
            ? _listener.transform
            : null;

        /// <summary>Filter 后端所有流共用的全 1 单声道循环 clip；其他后端不创建。</summary>
        internal AudioClip StreamCarrier => _streamCarrier;

        internal AudioCategory GetCategory(AudioType type) => _categories[(int)type];

        protected override void OnInitialize()
        {
            _cache.Bind(Require<IResourceService>());
            _instanceRoot.localScale = Vector3.one;

            int totalStreams = 0;
            for (int i = 0; i < _streamCounts.Length; i++)
            {
                totalStreams += _streamCounts[i];
            }

            if (totalStreams > 0 && _caps.StreamBackend == AudioStreamBackend.Filter)
            {
                // 提前创建，第一路流开播时不再分配
                _streamCarrier = CreateStreamCarrier(_platform.OutputSampleRate);
            }

            int globalIndexOffset = 0;
            for (int i = 0; i < _categories.Length; i++)
            {
                _categories[i] = new AudioCategory(this, _configs[i], _audioMixer, _instanceRoot, globalIndexOffset, _streamCounts[i]);
                globalIndexOffset += _configs[i].MaxSourceCount + _streamCounts[i];
            }

            AudioSystemEvents.Attach(this);
            _diagnostics.ReportVoiceBudget(globalIndexOffset, AudioSettings.GetConfiguration().numRealVoices);
        }

        protected override void OnDispose()
        {
            _disposed = true;
            AudioSystemEvents.Detach(this);
            for (int i = 0; i < _categories.Length; i++)
            {
                _categories[i]?.StopAllImmediate();
            }

            // 流声源已全部断开，仍在读取中的环形缓冲等读取结束再释放
            _streamReleaseQueue.Drain(StreamReleaseDrainTimeoutMs);
            for (int i = 0; i < _categories.Length; i++)
            {
                _categories[i]?.DestroyRoot();
            }

            _cache.Shutdown();
            _streamCarrier.SafeDestroySelf();
            _streamCarrier = null;
            _master.Restore();
            FlushEndSignals();
        }

        public IAudioBus Bus(AudioType type)
        {
            int index = (int)type;
            if ((uint)index >= (uint)_categories.Length)
            {
                throw new System.ArgumentOutOfRangeException(nameof(type));
            }

            return _categories[index];
        }

        public bool TryPlay(in AudioPlayDesc desc, out AudioHandle handle, out AudioPlayError error)
        {
            AudioDiagnostics.AssertMainThread(_mainThreadId);
            error = PlayCore(in desc.Data, out ulong value);
            handle = new AudioHandle(value);
            if (error != AudioPlayError.None)
            {
                _diagnostics.ReportPlayFailure(error, desc.Data.Type, _platform.RealtimeSinceStartup);
            }

            FlushEndSignals();
            return error == AudioPlayError.None;
        }

        public bool Stop(AudioHandle handle, AudioFade fade = default)
        {
            AudioDiagnostics.AssertMainThread(_mainThreadId);
            AudioAgent agent = _handleTable.Resolve(handle.Value);
            if (agent == null)
            {
                return false;
            }

            agent.Stop(fade);
            FlushEndSignals();
            return true;
        }

        public bool SetVolume(AudioHandle handle, float volume, float fadeSeconds = 0f)
        {
            AudioDiagnostics.AssertMainThread(_mainThreadId);
            AudioAgent agent = _handleTable.Resolve(handle.Value);
            if (agent == null)
            {
                return false;
            }

            agent.SetVolume(volume, fadeSeconds);
            return true;
        }

        public bool SetPaused(AudioHandle handle, bool paused)
        {
            AudioDiagnostics.AssertMainThread(_mainThreadId);
            AudioAgent agent = _handleTable.Resolve(handle.Value);
            if (agent == null)
            {
                return false;
            }

            agent.SetPausedSelf(paused);
            return true;
        }

        public AudioPlaybackState GetState(AudioHandle handle)
        {
            AudioAgent agent = _handleTable.Resolve(handle.Value);
            if (agent == null)
            {
                return AudioPlaybackState.None;
            }

            if (agent.State == AudioAgentRuntimeState.FadingOut)
            {
                return AudioPlaybackState.Stopping;
            }

            if (agent.Paused || _master.Paused)
            {
                return AudioPlaybackState.Paused;
            }

            return agent.State == AudioAgentRuntimeState.Loading ? AudioPlaybackState.Loading : AudioPlaybackState.Playing;
        }

        public UniTask WaitForEndAsync(AudioHandle handle, CancellationToken cancellationToken = default)
        {
            AudioDiagnostics.AssertMainThread(_mainThreadId);
            if (cancellationToken.IsCancellationRequested)
            {
                return UniTask.FromCanceled(cancellationToken);
            }

            AudioAgent agent = _handleTable.Resolve(handle.Value);
            if (agent == null)
            {
                return UniTask.CompletedTask;
            }

            var signal = new AudioSignal(cancellationToken);
            agent.AddEndSignal(signal);
            return signal.VoidTask;
        }

        public bool Preload(string address, AudioCachePolicy policy = AudioCachePolicy.Ttl) => _cache.Preload(address, policy);

        public UniTask<bool> PreloadAsync(string address, AudioCachePolicy policy = AudioCachePolicy.Ttl, CancellationToken cancellationToken = default)
        {
            return _cache.PreloadAsync(address, policy, cancellationToken);
        }

        public bool Unload(string address, bool force = false) => _cache.Unload(address, force);

        public void ClearCache(bool force = false) => _cache.Clear(force);

        void IServiceTickable.Tick(float deltaTime)
        {
            Advance(_platform.UnscaledDeltaTime, _platform.RealtimeSinceStartup);
        }

        /// <summary>每帧推进一次；测试直接调用以控制时间。</summary>
        internal void Advance(float unscaledDeltaTime, float now)
        {
            AudioDiagnostics.AssertMainThread(_mainThreadId);
            if (_disposed)
            {
                return;
            }

            // 服务根节点的 Update 排在业务脚本之前，所以本帧业务代码对缓存的使用都记为 now
            _cache.AdvanceClock(now);
            if (Interlocked.Exchange(ref _audioResetPending, 0) != 0)
            {
                RecoverFromAudioReset();
            }

            if (_platform.GatesOutput)
            {
                UpdateOutputGate();
            }

            if (_streamReleaseQueue.Count > 0)
            {
                _streamReleaseQueue.Poll();
            }

            _master.Update(unscaledDeltaTime);
            if (!_master.Paused)
            {
                Transform listener = _occlusionUsed ? ListenerTransform : null;
                double dspNow = _platform.DspTime;
                for (int i = 0; i < _categories.Length; i++)
                {
                    _categories[i].Update(unscaledDeltaTime, now, dspNow, listener);
                }
            }

            _cache.EvictExpired();
            FlushEndSignals();
        }

        /// <summary>可能在音频线程上触发，只置标志，下一帧统一恢复。</summary>
        internal void OnAudioConfigurationChanged(bool deviceWasChanged)
        {
            Volatile.Write(ref _audioResetPending, 1);
        }

        internal void OnLowMemory()
        {
            if (!_disposed)
            {
                _cache.Clear(false);
            }
        }

        /// <summary>设备切换与出声门控解除共用的恢复：补播被系统停掉的循环音和流。</summary>
        internal void RecoverFromAudioReset()
        {
            double dspNow = _platform.DspTime;
            int sampleRate = _platform.OutputSampleRate;
            for (int i = 0; i < _categories.Length; i++)
            {
                _categories[i].OnAudioReset(dspNow, sampleRate);
            }
        }

        internal void StopAllCategories(AudioFade fade)
        {
            for (int i = 0; i < _categories.Length; i++)
            {
                _categories[i].StopAll(fade);
            }

            FlushEndSignals();
        }

        internal void PrewarmAllCategories(int clipVoices, int streamVoices)
        {
            for (int i = 0; i < _categories.Length; i++)
            {
                _categories[i].Prewarm(clipVoices, streamVoices);
            }
        }

        internal void ShiftAllAgents(double seconds)
        {
            for (int i = 0; i < _categories.Length; i++)
            {
                _categories[i].ShiftTime(seconds);
            }
        }

        /// <summary>
        /// 播放结束通知先入队，在公开调用返回前统一完成：等待者的续体可能重入服务，不能在声源回收的中途执行。
        /// </summary>
        internal void QueueEndSignals(AudioSignal head, AudioSignal tail)
        {
            if (_endSignalTail == null)
            {
                _endSignalHead = head;
            }
            else
            {
                _endSignalTail.Next = head;
            }

            _endSignalTail = tail;
        }

        // 续体重入时新入队的通知在同一轮继续分发；某个续体抛异常时，剩余通知留到下一次公开调用。
        private void FlushEndSignals()
        {
            if (_flushingEndSignals || _endSignalHead == null)
            {
                return;
            }

            _flushingEndSignals = true;
            try
            {
                while (_endSignalHead != null)
                {
                    AudioSignal signal = _endSignalHead;
                    _endSignalHead = signal.Next;
                    if (_endSignalHead == null)
                    {
                        _endSignalTail = null;
                    }

                    signal.Next = null;
                    signal.Complete(true);
                }
            }
            finally
            {
                _flushingEndSignals = false;
            }
        }

        /// <summary>浏览器出声门控：输出停止时拒绝一次性音效，恢复时补播被丢弃的循环音。</summary>
        private void UpdateOutputGate()
        {
            bool suspended = !_platform.IsOutputRunning();
            if (suspended == _outputSuspended)
            {
                return;
            }

            _outputSuspended = suspended;
            _diagnostics.ReportOutputGate(suspended);
            if (!suspended)
            {
                RecoverFromAudioReset();
            }
        }

        private AudioPlayError PlayCore(in AudioPlayData data, out ulong handle)
        {
            handle = 0UL;
            if (_disposed)
            {
                return AudioPlayError.ServiceDisposed;
            }

            int index = (int)data.Type;
            if ((uint)index >= (uint)_categories.Length)
            {
                return AudioPlayError.InvalidType;
            }

            if (!HasPayload(in data))
            {
                return AudioPlayError.InvalidPayload;
            }

            if (data.Follow && data.FollowTarget == null)
            {
                return AudioPlayError.InvalidArgument;
            }

            float volume = data.Volume;
            float pitch = data.Pitch;
            if (!ValidateArguments(ref volume, ref pitch))
            {
                return AudioPlayError.InvalidArgument;
            }

            bool stream = data.Kind == AudioPayloadKind.StreamBuffer || data.Kind == AudioPayloadKind.Stream;
            if (stream && !_caps.Streams)
            {
                return AudioPlayError.StreamsNotSupported;
            }

            if (data.Kind == AudioPayloadKind.Resource && !_caps.Resources)
            {
                return AudioPlayError.ResourceNotSupported;
            }

            AudioCategory category = _categories[index];
            if (!_master.Enabled || !category.Enabled)
            {
                return AudioPlayError.BusDisabled;
            }

            AudioVoicePool pool = category.PoolFor(stream);
            if (pool == null)
            {
                return AudioPlayError.StreamVoicesDisabled;
            }

            if (_outputSuspended && !stream && !data.Loop)
            {
                return AudioPlayError.OutputSuspended;
            }

            if (data.Kind != AudioPayloadKind.Address)
            {
                return PlayOnVoice(in data, volume, pitch, category, pool, null, out handle);
            }

            AudioClipCacheEntry entry = _cache.Resolve((string)data.Payload, data.CachePolicy);
            if (entry == null)
            {
                return AudioPlayError.CacheFull;
            }

            // 调用期间持有条目的引用：被抢占的声源可能持有该地址的最后一个引用，否则条目会在新声源挂上前被回收。
            // 拿不到声源或加载失败时由这次 Release 移除空条目；服务在续体中被释放时条目已回收，版本号随之变化。
            ulong version = entry.Version;
            _cache.Retain(entry);
            try
            {
                return PlayOnVoice(in data, volume, pitch, category, pool, entry, out handle);
            }
            finally
            {
                if (entry.Version == version)
                {
                    _cache.Release(entry);
                }
            }
        }

        private AudioPlayError PlayOnVoice(in AudioPlayData data, float volume, float pitch, AudioCategory category, AudioVoicePool pool,
            AudioClipCacheEntry entry, out ulong handle)
        {
            handle = 0UL;
            AudioRingHeader* ring = null;
            if (data.Kind == AudioPayloadKind.StreamBuffer)
            {
                ring = ((AudioStreamBuffer)data.Payload).Ring;
                if (!AudioRing.TryAcquireConsumer(ring))
                {
                    return AudioPlayError.StreamAlreadyPlaying;
                }
            }

            int priority = ResolvePriority(data.Priority, category.Config);
            AudioAgent agent = pool.Acquire(priority);
            if (agent == null)
            {
                if (ring != null)
                {
                    AudioRing.ReleaseConsumer(ring);
                }

                return AudioPlayError.NoVoice;
            }

            bool asyncLoad = data.LoadMode == AudioLoadMode.Async || !_caps.SyncLoad;
            ulong value = agent.Play(in data, volume, pitch, priority, category.Paused, entry, ring, asyncLoad);
            if (value == 0UL)
            {
                // 同步加载失败，声源已被回收
                return AudioPlayError.LoadFailed;
            }

            handle = value;
            return AudioPlayError.None;
        }

        private static bool HasPayload(in AudioPlayData data)
        {
            switch (data.Kind)
            {
                case AudioPayloadKind.Clip:
                case AudioPayloadKind.Resource:
                    return data.Payload is Object unityObject && unityObject != null;
                case AudioPayloadKind.Address:
                    return data.Payload is string address && address.Length > 0;
                case AudioPayloadKind.StreamBuffer:
                    return data.Payload is AudioStreamBuffer buffer && !buffer.IsDisposed;
                case AudioPayloadKind.Stream:
                    return data.Payload is IAudioStream;
                default:
                    return false;
            }
        }

        /// <summary>检查构建中非法参数直接拒绝；正式构建中夹到合法范围，pitch 的合法范围是 (0, 3]。</summary>
        private static bool ValidateArguments(ref float volume, ref float pitch)
        {
            bool volumeValid = !float.IsNaN(volume) && !float.IsInfinity(volume);
            bool pitchValid = pitch > 0f && pitch <= 3f;
            if (AudioDiagnostics.Checks && (!volumeValid || !pitchValid))
            {
                AudioDiagnostics.Assert(volumeValid, $"Audio volume must be a finite number, got {volume}.");
                AudioDiagnostics.Assert(pitchValid, $"Audio pitch must be in (0, 3], got {pitch}.");
                return false;
            }

            volume = volumeValid ? Mathf.Clamp01(volume) : 1f;
            pitch = pitchValid ? pitch : float.IsNaN(pitch) || pitch <= 0f ? 1f : 3f;
            return true;
        }

        private static int ResolvePriority(int requested, AudioGroupConfig config)
        {
            return requested > 0
                ? Mathf.Min(requested, AudioVoicePool.MaxPlaybackPriority)
                : Mathf.Clamp(AudioVoicePool.MaxPlaybackPriority - config.SourcePriority, 0, AudioVoicePool.MaxPlaybackPriority);
        }

        internal void FillServiceDebugInfo(AudioServiceDebugInfo info)
        {
            info.Initialized = !_disposed;
            info.Muted = _master.Muted;
            info.Paused = _master.Paused;
            info.Volume = _master.Volume;
            info.Capabilities = _caps;
            info.RealtimeBurst = AudioStreamPort.RealtimeBurst;
            info.OutputSuspended = _outputSuspended;
            info.CategoryCount = _categories.Length;
            info.ActiveAgentCount = 0;
            info.TotalSourceCount = 0;
            for (int i = 0; i < _categories.Length; i++)
            {
                info.ActiveAgentCount += _categories[i].ActiveCount;
                info.TotalSourceCount += _categories[i].CreatedCount;
            }

            info.HandleCapacity = _handleTable.Capacity;
            _cache.FillDebugInfo(info);
            info.Listener = _listener;
            info.InstanceRoot = _instanceRoot;
        }

        internal void FillCategoryDebugInfo(int typeIndex, AudioCategoryDebugInfo info)
        {
            _categories[typeIndex].FillDebugInfo(info);
        }

        internal bool FillAgentDebugInfo(int typeIndex, int agentIndex, AudioAgentDebugInfo info)
        {
            if (!_categories[typeIndex].TryGetAgent(agentIndex, out AudioAgent agent))
            {
                return false;
            }

            agent.FillDebugInfo(info);
            return true;
        }

        private static AudioClip CreateStreamCarrier(int outputSampleRate)
        {
            const int length = 1024;
            int frequency = outputSampleRate > 0 ? outputSampleRate : 48000;
            AudioClip clip = AudioClip.Create("AudioStreamCarrier", length, 1, frequency, false);
            float[] ones = new float[length];
            for (int i = 0; i < ones.Length; i++)
            {
                ones[i] = 1f;
            }

            clip.SetData(ones, 0);
            return clip;
        }

        private static AudioGroupConfig[] BuildConfigMap(AudioGroupConfig[] configs)
        {
            if (configs == null || configs.Length == 0)
            {
                throw new GameFrameworkException("AudioGroupConfig[] is invalid.");
            }

            var map = new AudioGroupConfig[AudioTypes.Count];
            for (int i = 0; i < configs.Length; i++)
            {
                AudioGroupConfig config = configs[i];
                if (config == null)
                {
                    continue;
                }

                int index = (int)config.AudioType;
                if ((uint)index < (uint)map.Length)
                {
                    if (map[index] != null)
                    {
                        throw new GameFrameworkException("AudioGroupConfig[] contains duplicate AudioType.");
                    }

                    map[index] = config;
                }
            }

            for (int i = 0; i < map.Length; i++)
            {
                if (map[i] == null)
                {
                    throw new GameFrameworkException("AudioGroupConfig[] must contain every AudioType.");
                }

                if (map[i].MixerGroup == null)
                {
                    throw new GameFrameworkException("AudioGroupConfig.MixerGroup is invalid.");
                }
            }

            return map;
        }
    }
}
