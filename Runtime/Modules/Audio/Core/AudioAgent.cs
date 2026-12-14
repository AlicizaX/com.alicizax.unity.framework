using AlicizaX;
using Cysharp.Threading.Tasks;
using UnityEngine;
using Object = UnityEngine.Object;

namespace AlicizaX.Audio.Runtime
{
    /// <summary>
    /// 池化声源。类型（clip 或流）在创建时固定，流声源创建时一次搭好滤波链。
    /// <list type="bullet">
    /// <item>一次性音效按 dspTime 判断结束：预计结束前不调用原生接口，之后每帧检查一次 isPlaying。</item>
    /// <item>pitch、spatialBlend、rolloff、距离、priority 只在值变化时写入。</item>
    /// <item>暂停期间淡变冻结，恢复时顺延预计结束时间。</item>
    /// </list>
    /// </summary>
    internal sealed unsafe class AudioAgent
    {
        internal const float DefaultFadeOutSeconds = 0.15f;
        private const string ClipSourceObjectName = "AudioSource";
        private const string StreamSourceObjectName = "AudioStreamSource";

        private readonly AudioService _service;
        private readonly AudioCategory _category;
        private readonly AudioVoicePool _pool;
        private readonly AudioVoiceKind _kind;
        private GameObject _host;
        private Transform _transform;
        private AudioSource _source;
        private AudioLowPassFilter _lowPassFilter;
        private AudioStreamPort _port;

        private AudioPayloadKind _payload;
        private AudioClip _playingClip;
        private AudioClipCacheEntry _clipEntry;
        private AudioLoadRequest _loadRequest;
        private Transform _followTarget;
        private Vector3 _followOffset;
        private AudioAgentRuntimeState _state;
        private bool _follow;
        private bool _spatial;
        private bool _occluded;
        private bool _loop;
        private bool _pausedSelf;
        private bool _pausedByBus;
        private ulong _handle;
        private AudioRamp _volume;
        private AudioRamp _envelope;
        private float _fadeOutSeconds;
        private float _nextOcclusionCheckTime;
        private float _pitch;
        private int _playbackPriority;
        private double _startDsp;
        private double _endDsp;
        private double _pausedDsp;
        private double _pausedTotal;
        private double _lastRestartDsp;
        private AudioSignal _endHead;
        private AudioSignal _endTail;

        // 已写入原生声源的属性值，用于去重
        private float _appliedPitch;
        private float _appliedSpatialBlend;
        private float _appliedMinDistance;
        private float _appliedMaxDistance;
        private int _appliedRolloff;
        private int _appliedPriority;

        internal int Index;
        internal AudioAgent PriorityPrev;
        internal AudioAgent PriorityNext;

        internal AudioAgent(AudioService service, AudioCategory category, AudioVoicePool pool, AudioVoiceKind kind, int index, int globalIndex)
        {
            _service = service;
            _category = category;
            _pool = pool;
            _kind = kind;
            Index = index;
            GlobalIndex = globalIndex;
            CreateSource();
        }

        internal int GlobalIndex { get; }
        internal ulong Handle => _handle;
        internal bool IsPlayingState => _state != AudioAgentRuntimeState.Free;
        internal AudioAgentRuntimeState State => _state;
        internal int PlaybackPriority => _playbackPriority;
        internal AudioVoiceKind Kind => _kind;
        internal bool Paused => _pausedSelf || _pausedByBus;
        internal AudioCategory Category => _category;

        // 供测试与调试面板读取
        internal AudioSource Source => _source;
        internal AudioLowPassFilter LowPassFilter => _lowPassFilter;
        internal AudioStreamPort Port => _port;
        internal AudioClip PlayingClip => _playingClip;
        internal AudioClipCacheEntry ClipEntry => _clipEntry;
        internal AudioLoadRequest LoadRequest => _loadRequest;
        internal double EndDsp => _endDsp;
        internal double StartDsp => _startDsp;

        internal int EndSignalCount
        {
            get
            {
                int count = 0;
                for (AudioSignal node = _endHead; node != null; node = node.Next)
                {
                    count++;
                }

                return count;
            }
        }

        /// <summary>
        /// 开始一次播放。参数校验、能力判断、缓存条目解析和流的占用已由服务完成。
        /// 返回新句柄；同步加载失败时声源已被回收，返回 0。
        /// </summary>
        internal ulong Play(in AudioPlayData data, float volume, float pitch, int playbackPriority, bool startPaused,
            AudioClipCacheEntry entry, AudioRingHeader* ring, bool asyncLoad)
        {
            if (_state != AudioAgentRuntimeState.Free)
            {
                // 被抢占：池已把它移出优先级链表，直接复用
                StopImmediate(false);
            }

            EnsureSource();
            _handle = _service.Handles.Allocate(this);
            _state = AudioAgentRuntimeState.Loading;
            _payload = data.Kind;
            _volume = new AudioRamp(volume);
            _envelope = new AudioRamp(0f, 1f, data.FadeInSeconds);
            _fadeOutSeconds = data.FadeOutSeconds > 0f ? data.FadeOutSeconds : DefaultFadeOutSeconds;
            _loop = data.Loop;
            _spatial = data.Spatial;
            _follow = data.Follow;
            _followTarget = data.FollowTarget;
            _followOffset = data.Position;
            _pitch = _kind == AudioVoiceKind.Stream ? 1f : pitch;
            _pausedSelf = false;
            _pausedByBus = startPaused;
            _pausedTotal = 0d;
            _endDsp = double.PositiveInfinity;
            _lastRestartDsp = double.NegativeInfinity;
            _nextOcclusionCheckTime = 0f;
            _playbackPriority = playbackPriority;

            ApplySourceSettings(in data);
            _pool.MarkOccupied(this);

            ulong handle = _handle;
            switch (data.Kind)
            {
                case AudioPayloadKind.Clip:
                    StartClip((AudioClip)data.Payload);
                    break;
                case AudioPayloadKind.Address:
                    _service.ClipCache.Attach(entry, this, asyncLoad);
                    break;
                case AudioPayloadKind.StreamBuffer:
                    _port.Attach(ring);
                    StartStream();
                    break;
                case AudioPayloadKind.Stream:
                    _port.Attach((IAudioStream)data.Payload);
                    StartStream();
                    break;
                case AudioPayloadKind.Resource:
                    AudioPlatform.AssignResource(_source, (Object)data.Payload);
                    _source.loop = _loop;
                    BeginPlayback();
                    break;
            }

            // 同步加载失败时声源已在 Attach 内回收，甚至可能被失败回调里的续体重新占用，此时返回 0。
            return _handle == handle ? handle : 0UL;
        }

        internal void OnClipReady(AudioClipCacheEntry entry)
        {
            _loadRequest = null;
            _clipEntry = entry;
            _service.ClipCache.Retain(entry);
            StartClip(entry.Clip);
        }

        internal void OnClipLoadFailed()
        {
            _loadRequest = null;
            StopImmediate(true);
        }

        internal void SetLoadRequest(AudioLoadRequest request)
        {
            _loadRequest = request;
        }

        internal void Stop(AudioFade fade)
        {
            float seconds = fade.Resolve(_fadeOutSeconds);
            if (seconds <= 0f || _state == AudioAgentRuntimeState.Loading || _envelope.Value <= 0f || Paused || _service.MasterPaused)
            {
                // 暂停期间淡变冻结，淡出无法完成，直接停止
                StopImmediate(true);
                return;
            }

            _envelope = new AudioRamp(_envelope.Value, 0f, seconds);
            _state = AudioAgentRuntimeState.FadingOut;
        }

        internal void SetVolume(float volume, float fadeSeconds)
        {
            float target = Mathf.Clamp01(volume);
            if (fadeSeconds > 0f && _state != AudioAgentRuntimeState.Loading)
            {
                _volume = new AudioRamp(_volume.Value, target, fadeSeconds);
                return;
            }

            _volume = new AudioRamp(target);
            if (_state != AudioAgentRuntimeState.Loading)
            {
                ApplyRuntimeVolume();
            }
        }

        internal void SetPausedSelf(bool paused)
        {
            bool wasPaused = Paused;
            _pausedSelf = paused;
            ApplyPauseTransition(wasPaused);
        }

        internal void SetPausedByBus(bool paused)
        {
            bool wasPaused = Paused;
            _pausedByBus = paused;
            ApplyPauseTransition(wasPaused);
        }

        /// <summary>
        /// Master 暂停期间 dspTime 照常前进，恢复时顺延未自行暂停的声源。
        /// 自行暂停的声源在自身恢复时按完整暂停时长顺延，这里不重复计算。
        /// </summary>
        internal void ShiftTime(double seconds)
        {
            if (_state == AudioAgentRuntimeState.Free || _state == AudioAgentRuntimeState.Loading || Paused)
            {
                return;
            }

            _endDsp += seconds;
            _pausedTotal += seconds;
        }

        internal void Update(float deltaTime, float now, double dspNow, Transform listener)
        {
            if (_follow)
            {
                if (_followTarget == null || !_followTarget.gameObject.activeInHierarchy)
                {
                    StopImmediate(true);
                    return;
                }

                _transform.position = _followTarget.TransformPoint(_followOffset);
            }

            if (_state == AudioAgentRuntimeState.Loading || Paused)
            {
                return;
            }

            if (_source == null)
            {
                // 宿主被外部销毁：回收，下次播放时重建
                StopImmediate(true);
                return;
            }

            if (_kind == AudioVoiceKind.Stream)
            {
                if (_port.Ended)
                {
                    StopImmediate(true);
                    return;
                }

                if (AudioStreamPort.RealtimeBurst && _port.ManagedFallback)
                {
                    _service.Diagnostics.ReportRealtimeFallback();
                }

                if (!CheckContinuousVoice(dspNow))
                {
                    return;
                }
            }
            else if (_payload == AudioPayloadKind.Resource)
            {
                // AudioResource 时长未知，每帧检查
                if (!IsSourcePlaying())
                {
                    StopImmediate(true);
                    return;
                }
            }
            else if (_playingClip == null)
            {
                // clip 被外部销毁（托管侧判断，无原生调用）
                StopImmediate(true);
                return;
            }
            else if (_loop)
            {
                if (!CheckContinuousVoice(dspNow))
                {
                    return;
                }
            }
            else if (dspNow >= _endDsp && !IsSourcePlaying())
            {
                // 过了预计结束时间才检查 isPlaying，兼容虚拟化等造成的偏差
                StopImmediate(true);
                return;
            }

            bool volumeChanged = false;
            if (_spatial && listener != null && _category.Config.OcclusionEnabled && now >= _nextOcclusionCheckTime)
            {
                volumeChanged = UpdateOcclusion(now, listener);
            }

            volumeChanged |= _volume.Advance(deltaTime);
            if (_envelope.Advance(deltaTime))
            {
                volumeChanged = true;
                if (!_envelope.Active)
                {
                    if (_state == AudioAgentRuntimeState.FadingOut)
                    {
                        StopImmediate(true);
                        return;
                    }

                    _state = AudioAgentRuntimeState.Playing;
                }
            }

            if (volumeChanged)
            {
                ApplyRuntimeVolume();
            }
        }

        /// <summary>
        /// 设备切换或出声门控解除后的恢复。先检查 isPlaying，声源仍在播放时不做处理。
        /// </summary>
        internal void OnAudioReset(double dspNow, int sampleRate)
        {
            if (_state == AudioAgentRuntimeState.Free || _state == AudioAgentRuntimeState.Loading || Paused || _source == null)
            {
                return;
            }

            if (IsSourcePlaying())
            {
                return;
            }

            Restart(dspNow, sampleRate);
        }

        /// <summary>
        /// 循环音和流每帧检查一次 isPlaying。宿主被外部禁用时回收；宿主仍启用却没在播放，
        /// 说明声源被系统停掉且没有收到设备变化事件，按 <see cref="OnAudioReset"/> 的方式续播。
        /// 出声门控期间不检查，由门控解除时统一恢复。返回 false 表示已回收。
        /// </summary>
        private bool CheckContinuousVoice(double dspNow)
        {
            if (_service.OutputSuspended || IsSourcePlaying())
            {
                return true;
            }

            if (!_source.isActiveAndEnabled)
            {
                StopImmediate(true);
                return false;
            }

            // dspTime 不前进（输出设备不可用）时不重试，避免每帧调用 Play()
            if (dspNow > _lastRestartDsp)
            {
                _lastRestartDsp = dspNow;
                Restart(dspNow, _service.Platform.OutputSampleRate);
            }

            return true;
        }

        private void Restart(double dspNow, int sampleRate)
        {
            if (_kind == AudioVoiceKind.Stream)
            {
                _port.OnAudioReset(sampleRate);
                _source.Play();
                _service.Diagnostics.CountRecoverPlay();
                return;
            }

            if (_loop && _playingClip != null)
            {
                // BGM 从原来的位置续播
                _source.timeSamples = EstimateLoopPosition(dspNow);
                _source.Play();
                _service.Diagnostics.CountRecoverPlay();
            }

            // 一次性音效不续播，过了预计结束时间后按正常流程回收
        }

        /// <summary>((dspNow - start - pausedTotal) × pitch × frequency) mod samples。</summary>
        internal int EstimateLoopPosition(double dspNow)
        {
            AudioClip clip = _playingClip;
            int samples = clip.samples;
            if (samples <= 0)
            {
                return 0;
            }

            double elapsed = dspNow - _startDsp - _pausedTotal;
            if (elapsed <= 0d)
            {
                return 0;
            }

            double position = elapsed * _pitch * clip.frequency;
            return (int)(position % samples);
        }

        /// <summary>
        /// 登记一个结束等待者，按登记顺序完成。
        /// 登记前先摘掉已取消的等待者，否则循环音上反复取消的等待会无限累积。
        /// </summary>
        internal void AddEndSignal(AudioSignal signal)
        {
            AudioSignal kept = null;
            AudioSignal node = _endHead;
            while (node != null)
            {
                AudioSignal next = node.Next;
                if (node.UnsafeGetStatus() == UniTaskStatus.Pending)
                {
                    kept = node;
                }
                else
                {
                    if (kept == null)
                    {
                        _endHead = next;
                    }
                    else
                    {
                        kept.Next = next;
                    }

                    node.Next = null;
                }

                node = next;
            }

            _endTail = kept;
            if (_endTail == null)
            {
                _endHead = signal;
            }
            else
            {
                _endTail.Next = signal;
            }

            _endTail = signal;
        }

        internal void FillDebugInfo(AudioAgentDebugInfo info)
        {
            info.Type = _category.Type;
            info.Kind = _kind;
            info.State = _state;
            info.Paused = Paused;
            info.Index = Index;
            info.Handle = _handle;
            info.Address = _clipEntry != null ? _clipEntry.Address : null;
            info.Spatial = _spatial;
            info.Occluded = _occluded;
            bool hasSource = _source != null;
            info.Clip = hasSource && _kind == AudioVoiceKind.Clip ? _source.clip : null;
            info.Volume = hasSource ? _source.volume : 0f;
            info.MinDistance = hasSource ? _source.minDistance : 0f;
            info.MaxDistance = hasSource ? _source.maxDistance : 0f;
        }

        /// <summary>立即停止并回收。<paramref name="notifyPool"/> 为 false 表示被抢占后直接复用。</summary>
        internal void StopImmediate(bool notifyPool)
        {
            if (_state == AudioAgentRuntimeState.Free)
            {
                return;
            }

            // 先断流再停止声源：Detach 返回后音频线程不会再发起新的读取
            if (_port != null)
            {
                _port.Detach(_service.StreamReleaseQueue);
            }

            if (_source != null)
            {
                _source.Stop();
                if (_kind == AudioVoiceKind.Clip)
                {
                    _source.clip = null;
                }
            }

            CancelLoadRequest();
            ReleaseClip();
            _service.Handles.Release(this);

            if (notifyPool)
            {
                _pool.MarkFree(this);
            }

            _state = AudioAgentRuntimeState.Free;
            _handle = 0UL;
            _payload = AudioPayloadKind.None;
            _playingClip = null;
            _followTarget = null;
            _follow = false;
            _pausedSelf = false;
            _pausedByBus = false;
            if (_occluded)
            {
                _occluded = false;
                if (_lowPassFilter != null)
                {
                    _lowPassFilter.enabled = false;
                }
            }

            if (_endHead != null)
            {
                _service.QueueEndSignals(_endHead, _endTail);
                _endHead = null;
                _endTail = null;
            }
        }

        private void EnsureSource()
        {
            if (_source == null)
            {
                if (_host != null)
                {
                    _host.SafeDestroySelf();
                }

                CreateSource();
            }
            else if (!_source.isActiveAndEnabled)
            {
                _host.SetActive(true);
                _source.enabled = true;
            }
        }

        private void CreateSource()
        {
            AudioGroupConfig config = _category.Config;
            _host = new GameObject(_kind == AudioVoiceKind.Stream ? StreamSourceObjectName : ClipSourceObjectName);
            _transform = _host.transform;
            _transform.SetParent(_category.InstanceRoot, false);
            _source = _host.AddComponent<AudioSource>();
            _source.playOnAwake = false;
            _source.outputAudioMixerGroup = config.MixerGroup;
            _source.dopplerLevel = _kind == AudioVoiceKind.Stream ? 0f : config.DopplerLevel;
            _source.spread = config.Spread;
            _source.reverbZoneMix = config.ReverbZoneMix;
            _lowPassFilter = null;
            _port = null;
            if (_kind == AudioVoiceKind.Stream)
            {
                // 组件顺序即滤波链顺序：端口必须排在低通之前，低通才能作用于流
                _port = AudioStreamPort.Create(_source, _service.StreamCarrier, _service.Platform);
            }

            if (_service.Capabilities.LowPassOcclusion && config.OcclusionEnabled)
            {
                _lowPassFilter = _host.AddComponent<AudioLowPassFilter>();
                _lowPassFilter.cutoffFrequency = config.OcclusionLowPassCutoff;
                _lowPassFilter.enabled = false;
            }

            _appliedPitch = float.NaN;
            _appliedSpatialBlend = float.NaN;
            _appliedMinDistance = float.NaN;
            _appliedMaxDistance = float.NaN;
            _appliedRolloff = -1;
            _appliedPriority = -1;
        }

        private void StartClip(AudioClip clip)
        {
            if (_source == null || clip == null)
            {
                StopImmediate(true);
                return;
            }

            _playingClip = clip;
            _source.clip = clip;
            _source.loop = _loop;
            BeginPlayback();
            if (!_loop)
            {
                _endDsp = _startDsp + clip.length / _pitch;
            }
        }

        private void StartStream()
        {
            BeginPlayback();
        }

        private void BeginPlayback()
        {
            _state = _envelope.Active ? AudioAgentRuntimeState.FadingIn : AudioAgentRuntimeState.Playing;
            ApplyRuntimeVolume();
            _startDsp = _service.Platform.DspTime;
            _source.Play();
            if (Paused)
            {
                _source.Pause();
                _pausedDsp = _startDsp;
            }
        }

        private void ApplyPauseTransition(bool wasPaused)
        {
            bool paused = Paused;
            if (paused == wasPaused || _state == AudioAgentRuntimeState.Free)
            {
                return;
            }

            double dspNow = _service.Platform.DspTime;
            if (paused)
            {
                _pausedDsp = dspNow;
                if (_state != AudioAgentRuntimeState.Loading && _source != null)
                {
                    _source.Pause();
                }

                return;
            }

            if (_state == AudioAgentRuntimeState.Loading)
            {
                return;
            }

            double pausedFor = dspNow - _pausedDsp;
            if (pausedFor > 0d)
            {
                _endDsp += pausedFor;
                _pausedTotal += pausedFor;
            }

            if (_source != null)
            {
                _source.UnPause();
            }
        }

        private bool IsSourcePlaying()
        {
            _service.Diagnostics.CountIsPlaying();
            return _source.isPlaying;
        }

        private void ReleaseClip()
        {
            AudioClipCacheEntry entry = _clipEntry;
            if (entry != null)
            {
                _clipEntry = null;
                _service.ClipCache.Release(entry);
            }
        }

        private void CancelLoadRequest()
        {
            AudioLoadRequest request = _loadRequest;
            if (request == null)
            {
                return;
            }

            _loadRequest = null;
            _service.ClipCache.CancelLoadRequest(request);
        }

        private void ApplySourceSettings(in AudioPlayData data)
        {
            SetPriority(AudioVoicePool.MaxPlaybackPriority - _playbackPriority);
            SetPitch(_pitch);
            if (!_spatial)
            {
                SetSpatialBlend(0f);
                return;
            }

            if (data.HasSpatialOverride)
            {
                AudioSpatialOptions spatial = data.SpatialOptions;
                float minDistance = Mathf.Max(0f, spatial.MinDistance);
                SetRolloff(spatial.RolloffMode);
                SetMinDistance(minDistance);
                SetMaxDistance(Mathf.Max(minDistance, spatial.MaxDistance));
                SetSpatialBlend(Mathf.Clamp01(spatial.SpatialBlend));
            }
            else
            {
                AudioGroupConfig config = _category.Config;
                SetRolloff(config.RolloffMode);
                SetMinDistance(config.MinDistance);
                SetMaxDistance(config.MaxDistance);
                SetSpatialBlend(config.SpatialBlend);
            }

            _transform.position = _follow ? _followTarget.TransformPoint(_followOffset) : data.Position;
        }

        private void SetPitch(float value)
        {
            if (_appliedPitch != value)
            {
                _appliedPitch = value;
                _source.pitch = value;
                _service.Diagnostics.CountPropertyWrite();
            }
        }

        private void SetSpatialBlend(float value)
        {
            if (_appliedSpatialBlend != value)
            {
                _appliedSpatialBlend = value;
                _source.spatialBlend = value;
                _service.Diagnostics.CountPropertyWrite();
            }
        }

        private void SetMinDistance(float value)
        {
            if (_appliedMinDistance != value)
            {
                _appliedMinDistance = value;
                _source.minDistance = value;
                _service.Diagnostics.CountPropertyWrite();
            }
        }

        private void SetMaxDistance(float value)
        {
            if (_appliedMaxDistance != value)
            {
                _appliedMaxDistance = value;
                _source.maxDistance = value;
                _service.Diagnostics.CountPropertyWrite();
            }
        }

        private void SetRolloff(AudioRolloffMode value)
        {
            if (_appliedRolloff != (int)value)
            {
                _appliedRolloff = (int)value;
                _source.rolloffMode = value;
                _service.Diagnostics.CountPropertyWrite();
            }
        }

        private void SetPriority(int value)
        {
            if (_appliedPriority != value)
            {
                _appliedPriority = value;
                _source.priority = value;
                _service.Diagnostics.CountPropertyWrite();
            }
        }

        private bool UpdateOcclusion(float now, Transform listener)
        {
            AudioGroupConfig config = _category.Config;
            _nextOcclusionCheckTime = now + config.OcclusionCheckInterval;
            Vector3 origin = _transform.position;
            Vector3 direction = listener.position - origin;
            float distance = direction.magnitude;
            bool occluded = distance > 0.01f
                            && Physics.Raycast(origin, direction / distance, distance, config.OcclusionMask, QueryTriggerInteraction.Ignore);
            if (_occluded == occluded)
            {
                return false;
            }

            _occluded = occluded;
            if (_lowPassFilter != null)
            {
                _lowPassFilter.enabled = occluded;
            }

            return true;
        }

        private void ApplyRuntimeVolume()
        {
            float occlusionScale = _occluded ? _category.Config.OcclusionVolumeMultiplier : 1f;
            _source.volume = _volume.Value * _envelope.Value * occlusionScale;
        }
    }
}
