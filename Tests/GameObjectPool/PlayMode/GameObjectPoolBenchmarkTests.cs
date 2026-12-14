using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using NUnit.Framework;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.TestTools;
using Debug = UnityEngine.Debug;

namespace AlicizaX.GameObjectPool.Tests
{
    /// <summary>
    /// 命中路径基准：只输出数据，不做计时断言（计时断言在不同机器上不可靠）。
    /// 手动运行：Test Runner 中选中后 Run Selected（Explicit），结果以 "GOPBENCH" 前缀写到 Console。
    /// <para>
    /// floor 是任何对象池都省不掉的引擎开销（SetParent + SetActive 往返）。各场景与 floor 在同一轮内交替执行，
    /// vsFloor 取每轮差值的中位数，即对象池自身的开销；它能抵消编辑器里轮与轮之间的漂移，比直接比较绝对耗时可靠。
    /// </para>
    /// </summary>
    [Explicit, Category("Benchmark")]
    public sealed class GameObjectPoolBenchmarkTests : GameObjectPoolFixture
    {
        private const string Version = "new";
        private const int Ops = 5000;
        private const int Runs = 25;
        private const int Burst = 250;
        private const int WarmupCount = 400;
        private const int WarmupRuns = 3;

        [UnityTest]
        public IEnumerator HitPathBenchmark()
        {
            GameObject flat = Prefab("bench/flat");
            GameObject deep = Prefab("bench/deep");
            AddHierarchy(deep);
            Catalog(
                Entry("bench/flat", minIdle: 1, hard: 512, idle: 600f),
                Entry("bench/deep", minIdle: 1, hard: 512, idle: 600f));
            Transform parent = Keep(new GameObject("bench-parent")).transform;
            Transform rawRoot = Keep(new GameObject("bench-raw-root")).transform;
            var position = new Vector3(1f, 2f, 3f);
            Quaternion rotation = Quaternion.Euler(0f, 90f, 0f);
            var live = new GameObject[Burst];

            foreach (GameObject prefab in new[] { flat, deep })
            {
                string location = prefab == flat ? "bench/flat" : "bench/deep";
                string label = prefab == flat ? "flat" : "deep";
                Service.LoadPrefab(location);
                Service.Despawn(MustSpawn(location));
                PoolKey key = Service.Resolve(location);
                GameObject raw = Keep(UnityEngine.Object.Instantiate(prefab, rawRoot, false));
                raw.SetActive(false);
                Transform rawTransform = raw.transform;

                RunInterleaved(label,
                    ("floor", () =>
                    {
                        for (int i = 0; i < Ops; i++)
                        {
                            rawTransform.SetParent(parent, false);
                            raw.SetActive(true);
                            raw.SetActive(false);
                            rawTransform.SetParent(rawRoot, false);
                        }
                    }),
                    ("path-hit", () =>
                    {
                        for (int i = 0; i < Ops; i++) Service.Despawn(Service.Spawn(location, parent));
                    }),
                    ("path-hit+manual-pose", () =>
                    {
                        for (int i = 0; i < Ops; i++)
                        {
                            GameObject instance = Service.Spawn(location, parent);
                            instance.transform.SetPositionAndRotation(position, rotation);
                            Service.Despawn(instance);
                        }
                    }),
                    ("burst-250", () =>
                    {
                        for (int round = 0; round < Ops / Burst; round++)
                        {
                            for (int i = 0; i < Burst; i++) live[i] = Service.Spawn(location, parent);
                            for (int i = 0; i < Burst; i++) Service.Despawn(live[i]);
                        }
                    }),
                    ("key-hit", () =>
                    {
                        for (int i = 0; i < Ops; i++) Service.Despawn(Service.Spawn(key, parent));
                    }),
                    ("key-pose-hit", () =>
                    {
                        for (int i = 0; i < Ops; i++) Service.Despawn(Service.Spawn(key, position, rotation, parent));
                    }));
            }

            yield return null;
        }

        /// <summary>
        /// 预热基准：记录预热期间每帧 PlayerLoop 的主线程耗时（不含编辑器自身开销），
        /// 输出总帧数、相对空闲帧多出来的主线程总耗时、单帧峰值。结果以 "GOPWARM" 前缀写到 Console。
        /// 第一轮只用来预热 JIT，之后每种 Prefab 测 <see cref="WarmupRuns"/> 轮取中位数。
        /// </summary>
        [UnityTest]
        public IEnumerator WarmupBenchmark()
        {
            GameObject flat = Prefab("bench/flat");
            GameObject deep = Prefab("bench/deep");
            AddHierarchy(deep);
            Catalog(
                Entry("bench/flat", hard: WarmupCount, idle: 600f),
                Entry("bench/deep", hard: WarmupCount, idle: 600f));
            using ProfilerRecorder playerLoop = ProfilerRecorder.StartNew(ProfilerCategory.Internal, "PlayerLoop");
            var frames = new List<double>(256);
            foreach (string location in new[] { "bench/flat", "bench/deep" })
            {
                var extra = new double[WarmupRuns];
                var peak = new double[WarmupRuns];
                var count = new double[WarmupRuns];
                for (int run = -1; run < WarmupRuns; run++)
                {
                    Service.LoadPrefab(location);
                    frames.Clear();
                    for (int i = 0; i < 15; i++)
                    {
                        yield return null;
                        frames.Add(playerLoop.LastValue / 1000000.0);
                    }

                    frames.Sort();
                    double idle = frames[frames.Count / 2];
                    frames.Clear();
                    var awaiter = Service.WarmupAsync(location, WarmupCount).GetAwaiter();
                    while (!awaiter.IsCompleted && frames.Count < 4000)
                    {
                        yield return null;
                        frames.Add(playerLoop.LastValue / 1000000.0);
                    }

                    awaiter.GetResult();
                    // LastValue 是上一帧的耗时：再等一帧才能计入完成那一帧。
                    yield return null;
                    frames.Add(playerLoop.LastValue / 1000000.0);
                    Assert.That(RuntimePool(location).InactiveCount, Is.EqualTo(WarmupCount));
                    Service.Flush(location);
                    if (run < 0)
                    {
                        continue;
                    }

                    foreach (double ms in frames)
                    {
                        extra[run] += Math.Max(0, ms - idle);
                        peak[run] = Math.Max(peak[run], ms);
                    }

                    count[run] = frames.Count;
                }

                Array.Sort(extra);
                Array.Sort(peak);
                Array.Sort(count);
                Debug.Log($"GOPWARM|{Version}|{location}|count={WarmupCount}|frames={count[WarmupRuns / 2]:F0}|mainThreadExtra={extra[WarmupRuns / 2]:F1}ms|peakFrame={peak[WarmupRuns / 2]:F2}ms|recorder={playerLoop.Valid}");
            }
        }

        private static void RunInterleaved(string prefab, params (string name, Action body)[] scenarios)
        {
            for (int s = 0; s < scenarios.Length; s++) scenarios[s].body();
            var samples = new double[scenarios.Length][];
            for (int s = 0; s < scenarios.Length; s++) samples[s] = new double[Runs];
            var clock = new Stopwatch();
            for (int run = 0; run < Runs; run++)
            {
                for (int s = 0; s < scenarios.Length; s++)
                {
                    clock.Restart();
                    scenarios[s].body();
                    clock.Stop();
                    samples[s][run] = clock.Elapsed.TotalMilliseconds * 1000000.0 / Ops;
                }
            }

            // 先按轮次配对算出与 floor 的差值，再排序各自的样本，避免排序破坏配对。
            var overheadMedians = new double[scenarios.Length];
            var overhead = new double[Runs];
            for (int s = 0; s < scenarios.Length; s++)
            {
                for (int run = 0; run < Runs; run++) overhead[run] = samples[s][run] - samples[0][run];
                Array.Sort(overhead);
                overheadMedians[s] = overhead[Runs / 2];
            }

            for (int s = 0; s < scenarios.Length; s++)
            {
                Array.Sort(samples[s]);
                Debug.Log($"GOPBENCH|{Version}|{prefab}|{scenarios[s].name}|median={samples[s][Runs / 2]:F0}ns|best={samples[s][0]:F0}ns|vsFloor={overheadMedians[s]:F0}ns");
            }
        }

        private static void AddHierarchy(GameObject root)
        {
            for (int i = 0; i < 10; i++)
            {
                var child = new GameObject("c" + i);
                child.transform.SetParent(root.transform, false);
                child.AddComponent<MeshFilter>();
                child.AddComponent<MeshRenderer>();
                for (int j = 0; j < 2; j++)
                {
                    new GameObject("g" + j).transform.SetParent(child.transform, false);
                }
            }
        }
    }
}
