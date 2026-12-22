using UnityEngine;

namespace AlicizaX.Audio.Runtime
{
    /// <summary>声源类型，创建时固定。clip 声源不挂流组件。</summary>
    internal enum AudioVoiceKind : byte
    {
        Clip = 0,
        Stream = 1
    }

    /// <summary>
    /// 一个分类中同一类型声源的池。数组前段为活跃声源、后段为空闲声源，移除时与末尾交换；
    /// 活跃声源按优先级挂在侵入式环形链表上，用位图找最低优先级，O(1) 抢占，抢占只发生在池内。
    /// </summary>
    internal sealed class AudioVoicePool
    {
        internal const int MaxPlaybackPriority = 256;

        private static readonly byte[] BitIndices =
        {
            0, 1, 28, 2, 29, 14, 24, 3, 30, 22, 20, 15, 25, 17, 4, 8,
            31, 27, 13, 23, 21, 19, 16, 7, 26, 12, 18, 6, 11, 5, 10, 9
        };

        private readonly AudioService _service;
        private readonly AudioCategory _category;
        private readonly AudioAgent[] _agents;
        private readonly AudioAgent[] _priorityTails = new AudioAgent[MaxPlaybackPriority + 1];
        private readonly uint[] _priorityMasks = new uint[(MaxPlaybackPriority >> 5) + 1];
        private readonly int _globalIndexOffset;
        private uint _priorityGroups;
        private int _createdCount;
        private int _activeCount;

        internal AudioVoicePool(AudioService service, AudioCategory category, AudioVoiceKind kind, int capacity, int initialCount, int globalIndexOffset)
        {
            _service = service;
            _category = category;
            Kind = kind;
            _agents = new AudioAgent[capacity];
            _globalIndexOffset = globalIndexOffset;
            Prewarm(initialCount);
        }

        internal AudioVoiceKind Kind { get; }
        internal int Capacity => _agents.Length;
        internal int CreatedCount => _createdCount;
        internal int ActiveCount => _activeCount;
        internal AudioAgent[] Agents => _agents;

        /// <summary>取一个空闲声源；池满时抢占优先级不高于 <paramref name="priority"/> 且最早开始的声源，否则返回 null。</summary>
        internal AudioAgent Acquire(int priority)
        {
            if (_activeCount == _createdCount)
            {
                if (_createdCount == _agents.Length)
                {
                    return StealAgent(priority);
                }

                CreateAgent();
            }

            return _agents[_activeCount++];
        }

        internal void Prewarm(int count)
        {
            int target = Mathf.Min(count, _agents.Length);
            while (_createdCount < target)
            {
                CreateAgent();
            }
        }

        internal void Update(float deltaTime, float now, double dspNow, uint tickSequence, Transform listener)
        {
            for (int i = _activeCount - 1; i >= 0; i--)
            {
                _agents[i].Update(deltaTime, now, dspNow, tickSequence, listener);
            }
        }

        internal void StopAll(AudioFade fade)
        {
            for (int i = _activeCount - 1; i >= 0; i--)
            {
                _agents[i].Stop(fade);
            }
        }

        internal void SetBusPaused(bool paused, double dspNow)
        {
            for (int i = _activeCount - 1; i >= 0; i--)
            {
                _agents[i].SetPausedByBus(paused, dspNow);
            }
        }

        internal void SetMasterPaused(bool paused, double dspNow)
        {
            for (int i = _activeCount - 1; i >= 0; i--)
            {
                _agents[i].SetPausedByMaster(paused, dspNow);
            }
        }

        internal void RebaseClock(double delta)
        {
            for (int i = _activeCount - 1; i >= 0; i--)
            {
                _agents[i].RebaseClock(delta);
            }
        }

        /// <summary>重绑全部已创建的流声源（含空闲预热声源）的载波 clip，防止旧载波销毁后残留空引用。</summary>
        internal void RebindStreamCarrier(AudioClip carrier)
        {
            for (int i = 0; i < _createdCount; i++)
            {
                _agents[i].RebindStreamCarrier(carrier);
            }
        }

        internal bool HasActivePlayingVoice()
        {
            for (int i = 0; i < _activeCount; i++)
            {
                AudioAgent agent = _agents[i];
                if (agent.State != AudioAgentRuntimeState.Free && agent.State != AudioAgentRuntimeState.Loading && !agent.Paused)
                {
                    return true;
                }
            }

            return false;
        }

        internal void OnAudioReset(double dspNow, int sampleRate, uint tickSequence, AudioClip streamCarrier)
        {
            for (int i = _activeCount - 1; i >= 0; i--)
            {
                _agents[i].OnAudioReset(dspNow, sampleRate, tickSequence, streamCarrier);
            }
        }

        internal bool TryGetAgent(int index, out AudioAgent agent)
        {
            if ((uint)index >= (uint)_createdCount)
            {
                agent = null;
                return false;
            }

            agent = _agents[index];
            return true;
        }

        internal void MarkOccupied(AudioAgent agent)
        {
            int priority = agent.PlaybackPriority;
            AudioAgent tail = _priorityTails[priority];
            if (tail == null)
            {
                agent.PriorityPrev = agent;
                agent.PriorityNext = agent;
                _priorityMasks[priority >> 5] |= 1U << (priority & 31);
                _priorityGroups |= 1U << (priority >> 5);
            }
            else
            {
                AudioAgent head = tail.PriorityNext;
                agent.PriorityPrev = tail;
                agent.PriorityNext = head;
                tail.PriorityNext = agent;
                head.PriorityPrev = agent;
            }

            _priorityTails[priority] = agent;
        }

        internal void MarkFree(AudioAgent agent)
        {
            RemovePriority(agent);
            int lastIndex = --_activeCount;
            int index = agent.Index;
            AudioAgent last = _agents[lastIndex];
            _agents[index] = last;
            last.Index = index;
            _agents[lastIndex] = agent;
            agent.Index = lastIndex;
        }

        /// <summary>服务释放时立即停止全部声源。GameObject 由分类统一销毁。</summary>
        internal void Shutdown()
        {
            StopAll(AudioFade.Immediate);
            System.Array.Clear(_agents, 0, _createdCount);
            _createdCount = 0;
        }

        private AudioAgent StealAgent(int priority)
        {
            int group = LowestSetBit(_priorityGroups);
            int lowestPriority = (group << 5) + LowestSetBit(_priorityMasks[group]);
            if (lowestPriority > priority)
            {
                return null;
            }

            // 同优先级下抢占最早开始的：环形链表尾的下一个即最早加入的
            AudioAgent candidate = _priorityTails[lowestPriority].PriorityNext;
            RemovePriority(candidate);
            return candidate;
        }

        private void CreateAgent()
        {
            int index = _createdCount++;
            var agent = new AudioAgent(_service, _category, this, Kind, index, _globalIndexOffset + index);
            _agents[index] = agent;
        }

        private void RemovePriority(AudioAgent agent)
        {
            int priority = agent.PlaybackPriority;
            AudioAgent next = agent.PriorityNext;
            if (ReferenceEquals(next, agent))
            {
                _priorityTails[priority] = null;
                int group = priority >> 5;
                _priorityMasks[group] &= ~(1U << (priority & 31));
                if (_priorityMasks[group] == 0U)
                {
                    _priorityGroups &= ~(1U << group);
                }
            }
            else
            {
                AudioAgent previous = agent.PriorityPrev;
                previous.PriorityNext = next;
                next.PriorityPrev = previous;
                if (ReferenceEquals(_priorityTails[priority], agent))
                {
                    _priorityTails[priority] = previous;
                }
            }

            agent.PriorityPrev = null;
            agent.PriorityNext = null;
        }

        private static int LowestSetBit(uint mask)
        {
            return BitIndices[unchecked(((mask & (0U - mask)) * 0x077CB531U) >> 27)];
        }
    }
}
