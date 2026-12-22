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
        private const double OneShotMinRemainingSeconds = 0.05d;
        private const float OneShotMinResumeLengthSeconds = 0.25f;
        private const byte MaxLoopReloadAttempts = 3;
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
        private bool _pausedByMaster;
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
        private uint _lastRestartTick;
        private bool _resetWhilePaused;
        private int _pausedSamplePosition;
        private bool _pendingRestartAfterLoad;
        private byte _reloadAttempts;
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
        internal bool Paused => _pausedSelf || _pausedByBus || _pausedByMaster;
        private bool LocalPaused => _pausedSelf || _pausedByBus;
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
            _pausedByMaster = _service.MasterPaused;
            _pausedTotal = 0d;
            _endDsp = double.PositiveInfinity;
            _lastRestartDsp = double.NegativeInfinity;
            _lastRestartTick = 0U;
            _resetWhilePaused = false;
            _pausedSamplePosition = 0;
            _pendingRestartAfterLoad = false;
            _reloadAttempts = 0;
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
            if (seconds <= 0f || _state == AudioAgentRuntimeState.Loading || _envelope.Value <= 0f || Paused)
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

        internal void SetPausedSelf(bool paused, double dspNow)
        {
            bool wasLocal = LocalPaused;
            bool wasEffective = Paused;
            _pausedSelf = paused;
            ApplyPauseTransition(wasLocal, wasEffective, dspNow);
        }

        internal void SetPausedByBus(bool paused, double dspNow)
        {
            bool wasLocal = LocalPaused;
            bool wasEffective = Paused;
            _pausedByBus = paused;
            ApplyPauseTransition(wasLocal, wasEffective, dspNow);
        }

        internal void SetPausedByMaster(bool paused, double dspNow)
        {
            bool wasLocal = LocalPaused;
            bool wasEffective = Paused;
            _pausedByMaster = paused;
            ApplyPauseTransition(wasLocal, wasEffective, dspNow);
        }

        /// <summary>
        /// 原地更新跟随目标与本地偏移，保持当前声源和流持续播放；
        /// 允许目标暂时处于非激活态并在同帧随后激活，下一帧 Update 按常规跟随规则检查活跃性。
        /// </summary>
        internal bool SetFollowTarget(Transform target, Vector3 offset)
        {
            if (_state == AudioAgentRuntimeState.Free || _source == null || target == null)
            {
                return false;
            }

            if (!_spatial)
            {
                _spatial = true;
                AudioGroupConfig config = _category.Config;
                SetRolloff(config.RolloffMode);
                SetMinDistance(config.MinDistance);
                SetMaxDistance(config.MaxDistance);
                SetSpatialBlend(config.SpatialBlend);
            }

            _follow = true;
            _followTarget = target;
            _followOffset = offset;
            _nextOcclusionCheckTime = 0f;
            if (_transform != null)
            {
                _transform.position = target.TransformPoint(offset);
            }

            return true;
        }

        internal void RebindStreamCarrier(AudioClip carrier)
        {
            if (_kind == AudioVoiceKind.Stream && _port != null)
            {
                _port.RebindCarrier(carrier);
            }
        }

        /// <summary>
        /// 音频设备重置导致 dspTime 基准跳变时平移全部时间戳（包含暂停中的声源），不污染累计暂停时长。
        /// </summary>
        internal void RebaseClock(double delta)
        {
            if (_state == AudioAgentRuntimeState.Free || _state == AudioAgentRuntimeState.Loading)
            {
                return;
            }

            _startDsp += delta;
            if (!double.IsPositiveInfinity(_endDsp))
            {
                _endDsp += delta;
            }

            if (Paused)
            {
                _pausedDsp += delta;
            }

            if (!double.IsNegativeInfinity(_lastRestartDsp))
            {
                _lastRestartDsp += delta;
            }
        }

        internal void Update(float deltaTime, float now, double dspNow, uint tickSequence, Transform listener)
        {
            if (_source == null)
            {
                // 宿主被外部销毁：先于跟随位置写入立即回收，下次播放时重建
                StopImmediate(true);
                return;
            }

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

                if (!CheckContinuousVoice(dspNow, tickSequence))
                {
                    return;
                }
            }
            else if (_payload == AudioPayloadKind.Resource)
            {
                // 循环 AudioResource 走连续声源恢复；非循环时长未知，每帧检查
                if (_loop)
                {
                    if (!CheckContinuousVoice(dspNow, tickSequence))
                    {
                        return;
                    }
                }
                else if (!IsSourcePlaying())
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
                if (!CheckContinuousVoice(dspNow, tickSequence))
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
        /// 设备切换或出声门控解除后的恢复。
        /// 暂停中的声源仅打标等待解除暂停时重启；正在播放的先检查 isPlaying，仍在播放时不做重复启动。
        /// </summary>
        internal void OnAudioReset(double dspNow, int sampleRate, uint tickSequence, AudioClip streamCarrier)
        {
            if (_state == AudioAgentRuntimeState.Free || _state == AudioAgentRuntimeState.Loading || _source == null)
            {
                return;
            }

            if (Paused)
            {
                _resetWhilePaused = true;
                if (_kind == AudioVoiceKind.Stream && _port != null)
                {
                    _port.OnAudioReset(sampleRate, streamCarrier);
                }

                return;
            }

            if (IsSourcePlaying())
            {
                if (_kind == AudioVoiceKind.Stream && _port != null)
                {
                    _port.OnAudioReset(sampleRate, streamCarrier);
                }

                return;
            }

            _lastRestartDsp = dspNow;
            _lastRestartTick = tickSequence;
            Restart(dspNow, sampleRate, streamCarrier, usePausedPosition: false);
        }

        /// <summary>
        /// 循环音、循环 AudioResource 和流每帧检查一次 isPlaying。宿主被外部禁用时回收；宿主仍启用却没在播放，
        /// 说明声源被系统停掉且没有收到设备变化事件，按 <see cref="OnAudioReset"/> 的方式续播。
        /// 出声门控期间不检查，由门控解除时统一恢复。返回 false 表示已回收。
        /// </summary>
        private bool CheckContinuousVoice(double dspNow, uint tickSequence)
        {
            if (_service.OutputSuspended)
            {
                return true;
            }

            if (_pendingRestartAfterLoad)
            {
                return PollPendingLoopReload(dspNow, tickSequence);
            }

            if (IsSourcePlaying())
            {
                return true;
            }

            if (!_source.isActiveAndEnabled)
            {
                StopImmediate(true);
                return false;
            }

            // 同帧已由 OnAudioReset 处理，跳过同帧二次重启
            if (_lastRestartTick == tickSequence)
            {
                return true;
            }

            // dspTime 不前进（输出设备不可用）时不重试，避免每帧调用 Play()
            if (dspNow > _lastRestartDsp)
            {
                _lastRestartDsp = dspNow;
                _lastRestartTick = tickSequence;
                Restart(dspNow, _service.Platform.OutputSampleRate, _service.StreamCarrier, usePausedPosition: false);
            }

            return true;
        }

        private bool PollPendingLoopReload(double dspNow, uint tickSequence)
        {
            if (_playingClip == null)
            {
                StopImmediate(true);
                return false;
            }

            AudioDataLoadState loadState = _service.Platform.GetClipLoadState(_playingClip);
            if (loadState == AudioDataLoadState.Loading)
            {
                return true;
            }

            if (loadState == AudioDataLoadState.Failed)
            {
                StopImmediate(true);
                return false;
            }

            if (loadState == AudioDataLoadState.Unloaded)
            {
                if (dspNow <= _lastRestartDsp)
                {
                    return true;
                }

                _lastRestartDsp = dspNow;
                _lastRestartTick = tickSequence;
                if (_reloadAttempts >= MaxLoopReloadAttempts)
                {
                    StopImmediate(true);
                    return false;
                }

                // 即使单次 LoadAudioData 返回 false（例如设备切换瞬态期），也按 3 次重试配额等待下次 dsp 推进重试
                _reloadAttempts++;
                _service.Platform.LoadClipAudioData(_playingClip);
                return true;
            }

            _pendingRestartAfterLoad = false;
            _reloadAttempts = 0;
            if (!_source.isActiveAndEnabled)
            {
                StopImmediate(true);
                return false;
            }

            _lastRestartDsp = dspNow;
            _lastRestartTick = tickSequence;
            _source.timeSamples = ClampClipSamplePosition(_playingClip, EstimateLoopPosition(dspNow));
            _source.Play();
            _service.Diagnostics.CountRecoverPlay();
            return true;
        }

        private void Restart(double dspNow, int sampleRate, AudioClip streamCarrier, bool usePausedPosition)
        {
            if (_source == null || !_source.isActiveAndEnabled)
            {
                StopImmediate(true);
                return;
            }

            if (_kind == AudioVoiceKind.Stream)
            {
                _port.OnAudioReset(sampleRate, streamCarrier);
                _source.Play();
                _service.Diagnostics.CountRecoverPlay();
                return;
            }

            if (_payload == AudioPayloadKind.Resource)
            {
                if (_loop)
                {
                    _source.Play();
                    _service.Diagnostics.CountRecoverPlay();
                }
                else
                {
                    StopImmediate(true);
                }

                return;
            }

            if (_loop)
            {
                RestartLoopClip(dspNow, usePausedPosition);
                return;
            }

            // 非循环一次性音效：已临近结束、正在淡出、流式加载、未加载或长度过短时立即回收，避免僵尸槽位；
            // 其余中长已加载音效（>= 0.25s）从原进度无缝续播（容忍亚毫秒级反向抖动并夹到 0）。
            AudioClip clip = _playingClip;
            if (clip == null
                || _state == AudioAgentRuntimeState.FadingOut
                || _service.Platform.GetClipLoadType(clip) == AudioClipLoadType.Streaming
                || _service.Platform.GetClipLoadState(clip) != AudioDataLoadState.Loaded
                || clip.length < OneShotMinResumeLengthSeconds
                || dspNow >= _endDsp - OneShotMinRemainingSeconds
                || dspNow < _startDsp + AudioService.ClockJumpBackwardThreshold)
            {
                StopImmediate(true);
                return;
            }

            int samplePos = usePausedPosition
                ? ResolvePausedSamplePosition(clip, dspNow)
                : EstimateOneShotPosition(dspNow, clip);
            if (samplePos >= clip.samples - 1)
            {
                StopImmediate(true);
                return;
            }

            _source.timeSamples = ClampClipSamplePosition(clip, samplePos);
            _source.Play();
            _service.Diagnostics.CountRecoverPlay();
        }

        private void RestartLoopClip(double dspNow, bool usePausedPosition)
        {
            AudioClip clip = _playingClip;
            if (clip == null)
            {
                StopImmediate(true);
                return;
            }

            AudioDataLoadState loadState = _service.Platform.GetClipLoadState(clip);
            if (loadState != AudioDataLoadState.Loaded)
            {
                if (loadState == AudioDataLoadState.Failed)
                {
                    StopImmediate(true);
                    return;
                }

                if (loadState == AudioDataLoadState.Unloaded)
                {
                    if (_reloadAttempts >= MaxLoopReloadAttempts)
                    {
                        StopImmediate(true);
                        return;
                    }

                    _reloadAttempts++;
                    _service.Platform.LoadClipAudioData(clip);
                }

                _pendingRestartAfterLoad = true;
                return;
            }

            _pendingRestartAfterLoad = false;
            _reloadAttempts = 0;
            int samplePos = usePausedPosition
                ? ResolvePausedSamplePosition(clip, dspNow)
                : EstimateLoopPosition(dspNow);
            _source.timeSamples = ClampClipSamplePosition(clip, samplePos);
            _source.Play();
            _service.Diagnostics.CountRecoverPlay();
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

        private int EstimateOneShotPosition(double dspNow, AudioClip clip)
        {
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
            return position >= samples ? samples : (int)position;
        }

        private int ResolvePausedSamplePosition(AudioClip clip, double dspNow)
        {
            if (_pausedSamplePosition > 0 && _pausedSamplePosition < clip.samples)
            {
                return _pausedSamplePosition;
            }

            return _loop ? EstimateLoopPosition(dspNow) : EstimateOneShotPosition(dspNow, clip);
        }

        private static int ClampClipSamplePosition(AudioClip clip, int sample)
        {
            int samples = clip.samples;
            if (samples <= 1 || sample <= 0)
            {
                return 0;
            }

            return sample >= samples ? samples - 1 : sample;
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
            _pausedByMaster = false;
            _lastRestartTick = 0U;
            _resetWhilePaused = false;
            _pausedSamplePosition = 0;
            _pendingRestartAfterLoad = false;
            _reloadAttempts = 0;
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
            if (LocalPaused)
            {
                _source.Pause();
            }

            if (Paused)
            {
                _pausedDsp = _startDsp;
                _pausedSamplePosition = 0;
            }
        }

        private void ApplyPauseTransition(bool wasLocalPaused, bool wasEffectivePaused, double dspNow)
        {
            if (_state == AudioAgentRuntimeState.Free)
            {
                return;
            }

            bool localPaused = LocalPaused;
            bool effectivePaused = Paused;

            // 1. 统一按 EffectivePaused 边沿冻结时钟、顺延 _endDsp/_pausedTotal，彻底消除 Handle/Bus/Master 非 LIFO 交错偏差
            if (effectivePaused != wasEffectivePaused)
            {
                if (effectivePaused)
                {
                    _pausedDsp = dspNow;
                    if (_pendingRestartAfterLoad)
                    {
                        _pendingRestartAfterLoad = false;
                        _resetWhilePaused = true;
                    }

                    if (_state != AudioAgentRuntimeState.Loading && _source != null && _kind == AudioVoiceKind.Clip && _playingClip != null)
                    {
                        _pausedSamplePosition = ClampClipSamplePosition(_playingClip, _source.timeSamples);
                    }
                }
                else if (_state != AudioAgentRuntimeState.Loading)
                {
                    double pausedFor = dspNow - _pausedDsp;
                    if (pausedFor > 0d)
                    {
                        _endDsp += pausedFor;
                        _pausedTotal += pausedFor;
                    }
                }
            }

            if (_state == AudioAgentRuntimeState.Loading || _source == null)
            {
                return;
            }

            // 2. 驱动底层 AudioSource：本地暂停位由 _source.Pause/UnPause 管理，全局暂停由 AudioListener.pause 管理
            if (localPaused && !wasLocalPaused)
            {
                _source.Pause();
            }
            else if (!localPaused && wasLocalPaused && !_resetWhilePaused)
            {
                _source.UnPause();
            }

            if (!effectivePaused && wasEffectivePaused && _resetWhilePaused)
            {
                _resetWhilePaused = false;
                _lastRestartDsp = dspNow;
                _lastRestartTick = _service.TickSequence;
                Restart(dspNow, _service.Platform.OutputSampleRate, _service.StreamCarrier, usePausedPosition: true);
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
