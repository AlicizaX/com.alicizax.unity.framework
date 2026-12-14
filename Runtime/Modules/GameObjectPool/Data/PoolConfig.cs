using System;
using UnityEngine;

namespace AlicizaX
{
    /// <summary>
    /// 对象池规则。回收策略只有一种：优先复用最近归还的实例，超出 <see cref="minIdle"/> 的空闲实例
    /// 在空闲 <see cref="idleSeconds"/> 秒后按归还先后销毁。
    /// </summary>
    [Serializable]
    public sealed class PoolEntry
    {
        public const string DefaultGroup = "DefaultGroup";
        public const string DefaultEntryName = "PoolRule";
        public const float DefaultIdleSeconds = 15f;

        public string entryName = DefaultEntryName;
        public string group = DefaultGroup;
        public string assetPath = string.Empty;

        [Tooltip("始终保留的最少空闲实例数，不受空闲超时影响。")]
        [Min(0)]
        public int minIdle;

        [Tooltip("实例总数上限（含在场实例）。达到后 Spawn 返回 null。")]
        [Min(1)]
        public int hardCapacity = 16;

        [Tooltip("超出 minIdle 的空闲实例空闲多少秒后销毁。0 = 下一帧销毁；Infinity = 永不因超时销毁，只在 Flush / 低内存时回收。")]
        [Min(0f)]
        public float idleSeconds = DefaultIdleSeconds;

        [Tooltip("池中实例全部销毁后是否释放 Prefab 资源。释放后的下一次同步 Spawn 会同步加载。")]
        public bool unloadPrefab = true;

        public int priority;

        public void Normalize()
        {
            entryName = string.IsNullOrWhiteSpace(entryName) ? DefaultEntryName : entryName.Trim();
            group = string.IsNullOrWhiteSpace(group) ? DefaultGroup : group.Trim();
            assetPath = NormalizeLocation(assetPath);
            hardCapacity = Mathf.Max(1, hardCapacity);
            minIdle = Mathf.Clamp(minIdle, 0, hardCapacity);
            idleSeconds = float.IsNaN(idleSeconds) || idleSeconds < 0f ? 0f : idleSeconds;
        }

        public static int CompareByPriority(PoolEntry left, PoolEntry right)
        {
            if (ReferenceEquals(left, right))
            {
                return 0;
            }

            if (left == null)
            {
                return 1;
            }

            if (right == null)
            {
                return -1;
            }

            int priorityCompare = right.priority.CompareTo(left.priority);
            if (priorityCompare != 0)
            {
                return priorityCompare;
            }

            int leftLength = left.assetPath == null ? 0 : left.assetPath.Length;
            int rightLength = right.assetPath == null ? 0 : right.assetPath.Length;
            int pathLengthCompare = rightLength.CompareTo(leftLength);
            if (pathLengthCompare != 0)
            {
                return pathLengthCompare;
            }

            return string.Compare(left.group, right.group, StringComparison.Ordinal);
        }

        public static string NormalizeLocation(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return string.Empty;
            }

            int start = 0;
            int end = value.Length - 1;
            while (start <= end && char.IsWhiteSpace(value[start]))
            {
                start++;
            }

            while (end >= start && char.IsWhiteSpace(value[end]))
            {
                end--;
            }

            while (end >= start && (value[end] == '/' || value[end] == '\\'))
            {
                end--;
            }

            if (end < start)
            {
                return string.Empty;
            }

            bool hasBackslash = false;
            for (int i = start; i <= end; i++)
            {
                if (value[i] == '\\')
                {
                    hasBackslash = true;
                    break;
                }
            }

            string normalized = start == 0 && end == value.Length - 1
                ? value
                : value.Substring(start, end - start + 1);
            if (hasBackslash)
            {
                normalized = normalized.Replace('\\', '/');
            }

            int lastSlash = normalized.LastIndexOf('/');
            int extension = normalized.LastIndexOf('.');
            if (extension > lastSlash)
            {
                normalized = normalized.Substring(0, extension);
            }

            if (normalized.StartsWith("Assets/Bundles/", StringComparison.OrdinalIgnoreCase))
            {
                normalized = normalized.Substring("Assets/Bundles/".Length);
            }
            else if (normalized.StartsWith("Assets/Bundle/", StringComparison.OrdinalIgnoreCase))
            {
                normalized = normalized.Substring("Assets/Bundle/".Length);
            }

            return normalized;
        }
    }
}
