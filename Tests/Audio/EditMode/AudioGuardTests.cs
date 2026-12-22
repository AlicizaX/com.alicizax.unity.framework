using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using AlicizaX.Audio.Runtime;
using NUnit.Framework;
using UnityEngine;
using AudioType = AlicizaX.Audio.Runtime.AudioType;

namespace AlicizaX.Audio.Tests
{
    /// <summary>能力注入、源码守卫、配置迁移与 Entry 预制体检查。</summary>
    public sealed class AudioGuardTests : AudioTestBase
    {
        private static string PackageRoot => UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(AudioService).Assembly).resolvedPath;

        [Test]
        public void DefaultCapabilitiesMatchTheCompiledOnesAndInjectionCanOnlyDowngrade()
        {
            AudioCapabilities compiled = AudioPlatform.CompiledCapabilities;
            using (var f = new AudioFixture())
            {
                Assert.That(f.Audio.Capabilities, Is.EqualTo(compiled));
            }

            var profiles = new[]
            {
                // WebGL
                new AudioCapabilities(false, AudioStreamBackend.None, false, false, false),
                // Android / iOS 与桌面能力相同
                new AudioCapabilities(compiled.Streams, compiled.StreamBackend, compiled.LowPassOcclusion, compiled.SyncLoad, compiled.Resources),
                new AudioCapabilities(compiled.Streams, compiled.StreamBackend, compiled.LowPassOcclusion, false, false),
            };
            foreach (var profile in profiles)
            {
                using var f = new AudioFixture(streams: 2, initialize: false);
                f.Capabilities = profile;
                f.Reinitialize();
                Assert.That(f.Audio.Capabilities, Is.EqualTo(profile), profile.ToString());
                for (int t = 0; t < AudioTypes.Count; t++)
                    Assert.That(f.Audio.GetCategory((AudioType)t).StreamPool != null, Is.EqualTo(profile.Streams));
            }

            var upgrades = new List<AudioCapabilities>
            {
                // 不能换成未编译进来的后端
                new AudioCapabilities(true, compiled.StreamBackend == AudioStreamBackend.Generator ? AudioStreamBackend.Filter : AudioStreamBackend.Generator,
                    compiled.LowPassOcclusion, compiled.SyncLoad, compiled.Resources),
            };
            if (!compiled.Resources) upgrades.Add(new AudioCapabilities(compiled.Streams, compiled.StreamBackend, compiled.LowPassOcclusion, compiled.SyncLoad, true));
            if (!compiled.SyncLoad) upgrades.Add(new AudioCapabilities(compiled.Streams, compiled.StreamBackend, compiled.LowPassOcclusion, true, compiled.Resources));
            foreach (var upgrade in upgrades)
            {
                using var f = new AudioFixture(initialize: false);
                f.Capabilities = upgrade;
                Assert.Throws<ArgumentException>(() => f.Reinitialize(), upgrade.ToString());
            }
        }

        // 允许出现 #if 的文件及各自可用的符号；AudioComponent 的 UNITY_EDITOR 只包裹 Reset / OnValidate。
        private static readonly Dictionary<string, string[]> ConditionalWhitelist = new Dictionary<string, string[]>
        {
            ["Core/AudioPlatform.cs"] = new[]
            {
                "ALICIZAX_AUDIO_RESOURCE", "ALICIZAX_AUDIO_GENERATOR", "ALICIZAX_AUDIO_FORCE_FILTER", "UNITY_WEBGL", "UNITY_ANDROID", "UNITY_IOS", "UNITY_EDITOR"
            },
            ["Core/AudioDiagnostics.cs"] = new[] { "UNITY_EDITOR", "UNITY_ASSERTIONS", "UNITY_ENABLE_CHECKS", "ENABLE_PROFILER", "UNITY_INCLUDE_INSTRUMENTATION" },
            ["Stream/Backend/AudioStreamPort.Filter.cs"] = new[] { "UNITY_WEBGL", "ALICIZAX_AUDIO_GENERATOR", "ALICIZAX_AUDIO_FORCE_FILTER" },
            ["Stream/Backend/AudioStreamPort.Unsupported.cs"] = new[] { "UNITY_WEBGL" },
            ["Stream/Backend/AudioStreamPort.Generator.cs"] = new[]
            {
                "UNITY_WEBGL", "ALICIZAX_AUDIO_GENERATOR", "ALICIZAX_AUDIO_FORCE_FILTER", "ALICIZAX_AUDIO_GENERATOR_6000_7",
                "ALICIZAX_BURST", "ALICIZAX_BURST_BUILTIN", "ALICIZAX_AUDIO_DISABLE_BURST", "ALICIZAX_AUDIO_REALTIME_BURST"
            },
            ["Stream/Backend/AudioStreamCallbackGenerator.cs"] = new[]
            {
                "UNITY_WEBGL", "ALICIZAX_AUDIO_GENERATOR", "ALICIZAX_AUDIO_FORCE_FILTER", "ALICIZAX_AUDIO_GENERATOR_6000_7"
            },
            ["Api/AudioPlayDesc.cs"] = new[] { "ALICIZAX_AUDIO_RESOURCE" },
            ["Components/AudioComponent.cs"] = new[] { "UNITY_EDITOR" },
        };

        private static readonly string[] ForbiddenTokens =
        {
            "DEVELOPMENT_BUILD", "UNITY_STANDALONE", "Activator.CreateInstance", "Type.GetType", "MakeGenericType", "GetMethod(", "GetField(", ".Invoke("
        };

        // 时钟、应用活跃态与输出重置只能经 AudioPlatform 访问，测试注入的平台才能覆盖全部环境分支
        private const string PlatformFile = "Core/AudioPlatform.cs";
        private static readonly string[] PlatformTokens =
        {
            "AudioSettings.dspTime", "AudioSettings.outputSampleRate", "AudioSettings.Reset",
            "Time.realtimeSinceStartup", "Time.unscaledDeltaTime",
            "Application.isFocused", "Application.runInBackground", "EditorApplication.isPaused"
        };

        private static readonly Regex Directive = new Regex(@"^\s*#\s*(if|elif|else|endif|define)\b(.*)$");
        private static readonly Regex Symbol = new Regex(@"[A-Za-z_][A-Za-z0-9_]*");
        private static readonly Regex MutableStaticField = new Regex(
            @"^\s*(?:(?:private|internal|public|protected)\s+)*static\s+(?!readonly\b|class\b|extern\b)(?!.*\bconst\b)(?!.*\boperator\b)[\w<>\[\],\.\s\*]+?\s+\w+\s*(?:=[^>].*)?;\s*$");

        [Test]
        public void AudioSourcesStayInsideTheMacroWhitelistAndAvoidReflection()
        {
            string root = Path.Combine(PackageRoot, "Runtime/Modules/Audio");
            var problems = new List<string>();
            foreach (string path in Directory.GetFiles(root, "*.cs", SearchOption.AllDirectories))
            {
                string relative = path.Substring(root.Length + 1).Replace('\\', '/');
                string[] lines = File.ReadAllLines(path);
                ConditionalWhitelist.TryGetValue(relative, out string[] allowed);
                var burstBlocks = new Stack<bool>(); // 每层 #if 是否处在 ALICIZAX_AUDIO_REALTIME_BURST 分支内
                bool hasMutableStatic = false;
                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i];
                    string code = StripComment(line);
                    var directive = Directive.Match(line);
                    if (directive.Success)
                    {
                        string kind = directive.Groups[1].Value;
                        string condition = StripComment(directive.Groups[2].Value);
                        if (kind == "if" || kind == "elif")
                        {
                            if (allowed == null)
                            {
                                problems.Add($"{relative}:{i + 1} #{kind} outside the whitelist");
                            }
                            else
                            {
                                foreach (Match symbol in Symbol.Matches(condition))
                                    if (!allowed.Contains(symbol.Value)) problems.Add($"{relative}:{i + 1} symbol {symbol.Value} not allowed here");
                            }
                        }

                        bool inBurst = condition.Trim() == "ALICIZAX_AUDIO_REALTIME_BURST";
                        switch (kind)
                        {
                            case "if": burstBlocks.Push(inBurst); break;
                            case "elif":
                            case "else": if (burstBlocks.Count > 0) { burstBlocks.Pop(); burstBlocks.Push(false); } break;
                            case "endif": if (burstBlocks.Count > 0) burstBlocks.Pop(); break;
                            case "define":
                                if (relative != "Stream/Backend/AudioStreamPort.Generator.cs") problems.Add($"{relative}:{i + 1} #define outside the Generator backend");
                                break;
                        }

                        continue;
                    }

                    foreach (string token in ForbiddenTokens)
                        if (code.Contains(token)) problems.Add($"{relative}:{i + 1} forbidden token {token}");

                    if (relative != PlatformFile)
                    {
                        foreach (string token in PlatformTokens)
                            if (code.Contains(token)) problems.Add($"{relative}:{i + 1} {token} must be read through AudioPlatform");
                    }

                    // 只检查代码中的 using 与特性，不检查字符串
                    if (code.Contains("using Unity.Burst") || code.TrimStart().StartsWith("[Burst"))
                    {
                        if (!relative.EndsWith(".Generator.cs") || !burstBlocks.Contains(true))
                            problems.Add($"{relative}:{i + 1} Burst outside the ALICIZAX_AUDIO_REALTIME_BURST block of the Generator backend");
                    }

                    hasMutableStatic |= MutableStaticField.IsMatch(code);
                }

                if (hasMutableStatic)
                {
                    string text = string.Join("\n", lines);
                    if (!text.Contains("[NoAutoStaticsCleanup]") && !text.Contains("[AutoStaticsCleanup]"))
                        problems.Add($"{relative} has mutable static state without a lifecycle annotation");
                }
            }

            Assert.That(problems, Is.Empty, string.Join("\n", problems));
        }

        private static string StripComment(string line)
        {
            int comment = line.IndexOf("//", StringComparison.Ordinal);
            return comment < 0 ? line : line.Substring(0, comment);
        }

        [Test]
        public void VersionZeroDataMigratesVoiceToFourStreamsAndCurrentDataIsLeftAlone()
        {
            for (int t = 0; t < AudioTypes.Count; t++)
            {
                // 旧版数据没有版本号，流字段可能是脏值
                var legacy = JsonUtility.FromJson<AudioGroupConfig>(
                    $"{{\"AudioType\":{t},\"m_InitialSourceCount\":3,\"m_MaxSourceCount\":6,\"m_InitialStreamCount\":5,\"m_MaxStreamCount\":9}}");
                Assert.That(legacy.SerializedVersion, Is.EqualTo(AudioGroupConfig.CurrentVersion));
                Assert.That(legacy.MaxStreamCount, Is.EqualTo((AudioType)t == AudioType.Voice ? AudioGroupConfig.DefaultVoiceStreamCount : 0));
                Assert.That(legacy.InitialStreamCount, Is.Zero);
                Assert.That(legacy.MaxSourceCount, Is.EqualTo(6), "clip voices are untouched");
                Assert.That(legacy.InitialSourceCount, Is.EqualTo(3));

                var current = JsonUtility.FromJson<AudioGroupConfig>(
                    $"{{\"AudioType\":{t},\"m_MaxStreamCount\":7,\"m_InitialStreamCount\":2,\"m_SerializedVersion\":{AudioGroupConfig.CurrentVersion}}}");
                current.Migrate();
                Assert.That(current.MaxStreamCount, Is.EqualTo(7));
                Assert.That(current.InitialStreamCount, Is.EqualTo(2));
                Assert.That(current.SerializedVersion, Is.EqualTo(AudioGroupConfig.CurrentVersion));
            }
        }

        [Test]
        public void EntryPrefabDeclaresStreamVoicesAndConsistentPoolSizes()
        {
            string text = File.ReadAllText(Path.Combine(PackageRoot, "Runtime/Prefabs/Entry.prefab")).Replace("\r\n", "\n");
            Assert.That(text, Does.Not.Contain("m_AgentHelperCount"));
            int start = text.IndexOf("  m_AudioGroupConfigs:\n", StringComparison.Ordinal);
            Assert.That(start, Is.GreaterThanOrEqualTo(0));
            int end = text.IndexOf("\n  m_", start + 1, StringComparison.Ordinal);
            string[] blocks = text.Substring(start, end - start).Split(new[] { "\n  - m_Name: " }, StringSplitOptions.RemoveEmptyEntries).Skip(1).ToArray();
            Assert.That(blocks.Length, Is.EqualTo(AudioTypes.Count));
            var seen = new HashSet<int>();
            foreach (string block in blocks)
            {
                int type = Field(block, "AudioType");
                Assert.That(seen.Add(type), Is.True);
                string name = ((AudioType)type).ToString();
                Assert.That(Field(block, "m_SerializedVersion"), Is.EqualTo(AudioGroupConfig.CurrentVersion), name);
                Assert.That(Field(block, "m_MaxSourceCount"), Is.GreaterThanOrEqualTo(Field(block, "m_InitialSourceCount")), name);
                Assert.That(Field(block, "m_MaxStreamCount"), Is.GreaterThanOrEqualTo(Field(block, "m_InitialStreamCount")), name);
                if ((AudioType)type == AudioType.Voice) Assert.That(Field(block, "m_MaxStreamCount"), Is.GreaterThanOrEqualTo(1));
            }
        }

        private static int Field(string block, string name)
        {
            var match = Regex.Match(block, @"\n    " + name + @": (-?\d+)\n");
            Assert.That(match.Success, Is.True, name + " is missing");
            return int.Parse(match.Groups[1].Value);
        }
    }
}
