using System;
using System.Reflection.Emit;
using AlicizaX.Audio.Runtime;
using AlicizaX.Resource.Runtime;
using NUnit.Framework;
using UnityEngine;

namespace AlicizaX.Audio.Tests
{
    public sealed class AudioValueTypeTests
    {
        [Test]
        public void RecordManagedOptionAndLeaseSizes()
        {
            foreach (var type in new[] { typeof(AudioPlayDesc), typeof(AudioSpatialOptions), typeof(Vector3), typeof(AssetLease<AudioClip>) })
            {
                var method = new DynamicMethod("AudioStructSize", typeof(int), Type.EmptyTypes);
                var il = method.GetILGenerator();
                il.Emit(OpCodes.Sizeof, type);
                il.Emit(OpCodes.Ret);
                int size = ((Func<int>)method.CreateDelegate(typeof(Func<int>)))();
                TestContext.WriteLine($"STRUCT,{type.Name},{size}");
                Assert.That(size, Is.InRange(1, 96));
            }
        }

        [Test]
        public void HandleAndFadeAreSmallValueTypes()
        {
            Assert.That(SizeOf(typeof(AudioHandle)), Is.EqualTo(8));
            Assert.That(SizeOf(typeof(AudioFade)), Is.EqualTo(4));
            Assert.That(default(AudioHandle).IsValid, Is.False);
            Assert.That(default(AudioHandle), Is.EqualTo(AudioHandle.None));
            Assert.That(default(AudioFade).IsImmediate, Is.True);
            Assert.That(AudioFade.Seconds(0.5f).Resolve(2f), Is.EqualTo(0.5f));
            Assert.That(AudioFade.PlayDefault.Resolve(2f), Is.EqualTo(2f));
            Assert.That(((AudioFade)0.25f).Resolve(2f), Is.EqualTo(0.25f));
        }

        private static int SizeOf(Type type)
        {
            var method = new DynamicMethod("AudioStructSize", typeof(int), Type.EmptyTypes);
            var il = method.GetILGenerator();
            il.Emit(OpCodes.Sizeof, type);
            il.Emit(OpCodes.Ret);
            return ((Func<int>)method.CreateDelegate(typeof(Func<int>)))();
        }
    }
}
