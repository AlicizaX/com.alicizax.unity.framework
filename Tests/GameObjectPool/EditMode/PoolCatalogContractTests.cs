using AlicizaX;
using NUnit.Framework;
using UnityEngine;

namespace AlicizaX.GameObjectPool.Tests
{
    public sealed class PoolCatalogContractTests
    {
        [TestCase(null, "")]
        [TestCase("", "")]
        [TestCase("   ", "")]
        [TestCase("Assets/Bundles/UI/Window.prefab", "UI/Window")]
        [TestCase(" Assets/Bundles/UI/Window.prefab ", "UI/Window")]
        [TestCase("Assets/Bundle/Foo/Bar.prefab", "Foo/Bar")]
        [TestCase("assets/bundles/UI/Window.PREFAB", "UI/Window")]
        [TestCase(@"UI\A\B.prefab", "UI/A/B")]
        [TestCase("UI/A/B/", "UI/A/B")]
        [TestCase("UI/A/B///", "UI/A/B")]
        [TestCase("UI/A.B/C.prefab", "UI/A.B/C")]
        [TestCase("UI/A.B", "UI/A")]
        [TestCase("/", "")]
        [TestCase("\\\\", "")]
        public void NormalizeLocationStripsPrefixExtensionSlashAndWhitespace(string input, string expected)
        {
            Assert.That(PoolEntry.NormalizeLocation(input), Is.EqualTo(expected));
        }

        [Test]
        public void NormalizeClampsCapacityMinIdleAndIdleSeconds()
        {
            var clamped = GameObjectPoolFixture.Entry("fx/a", minIdle: -3, hard: 0, idle: -1f);
            Assert.That(clamped.minIdle, Is.EqualTo(0));
            Assert.That(clamped.hardCapacity, Is.EqualTo(1));
            Assert.That(clamped.idleSeconds, Is.Zero);
            var overMin = GameObjectPoolFixture.Entry("fx/b", minIdle: 20, hard: 3, idle: 4f);
            Assert.That(overMin.hardCapacity, Is.EqualTo(3));
            Assert.That(overMin.minIdle, Is.EqualTo(3));
            Assert.That(overMin.idleSeconds, Is.EqualTo(4f));
            Assert.That(GameObjectPoolFixture.Entry("fx/c", idle: float.NaN).idleSeconds, Is.Zero);
            var never = GameObjectPoolFixture.Entry("fx/d", idle: GameObjectPoolFixture.Never);
            Assert.That(never.idleSeconds, Is.EqualTo(float.PositiveInfinity));
        }

        [Test]
        public void GlobStarMatchesOneSegmentAndQuestionAndStarMatchInsideSegment()
        {
            var star = PoolGlobMatcher.Compile("fx/*/hit");
            Assert.That(star.IsLiteralPattern, Is.False);
            Assert.That(star.IsMatch("fx/a/hit"), Is.True);
            Assert.That(star.IsMatch("fx/a/b/hit"), Is.False);
            Assert.That(star.IsMatch("fx/hit"), Is.False);
            var pattern = PoolGlobMatcher.Compile("fx/h?t*");
            Assert.That(pattern.IsMatch("fx/hit"), Is.True);
            Assert.That(pattern.IsMatch("fx/hatXX"), Is.True);
            Assert.That(pattern.IsMatch("fx/ht"), Is.False);
            Assert.That(pattern.IsMatch("fx/h/t"), Is.False);
        }

        [Test]
        public void GlobRecursiveMatchesZeroOrMoreSegmentsAndCollapsesConsecutiveMarkers()
        {
            var matcher = PoolGlobMatcher.Compile("fx/**/hit");
            Assert.That(matcher.IsMatch("fx/hit"), Is.True);
            Assert.That(matcher.IsMatch("fx/a/hit"), Is.True);
            Assert.That(matcher.IsMatch("fx/a/b/hit"), Is.True);
            Assert.That(matcher.IsMatch("fx/a/miss"), Is.False);
            var collapsed = PoolGlobMatcher.Compile("fx/**/**/hit");
            Assert.That(collapsed.IsMatch("fx/hit"), Is.True);
            Assert.That(collapsed.IsMatch("fx/a/b/hit"), Is.True);
            var emptySeg = PoolGlobMatcher.Compile("fx//a");
            Assert.That(emptySeg.IsMatch("fx/a"), Is.True);
            Assert.That(PoolGlobMatcher.Compile("").IsValid, Is.False);
            Assert.That(PoolGlobMatcher.Compile(null).IsMatch("x"), Is.False);
        }

        [Test]
        public void CatalogExactWinsThenGlobAndCachesTheGlobHit()
        {
            var catalog = PoolCompiledCatalog.Build(new[]
            {
                GameObjectPoolFixture.Entry("fx/hit", name: "exact", priority: 0),
                GameObjectPoolFixture.Entry("fx/*", name: "glob", priority: 10)
            });
            int exact = catalog.Resolve("fx/hit");
            Assert.That(catalog.GetRule(exact).EntryName, Is.EqualTo("exact"));
            int glob = catalog.Resolve("fx/miss");
            Assert.That(catalog.GetRule(glob).EntryName, Is.EqualTo("glob"));
            Assert.That(catalog.Resolve("fx/miss"), Is.EqualTo(glob));
            Assert.That(catalog.Resolve("other"), Is.EqualTo(-1));
            Assert.That(catalog.Resolve(""), Is.EqualTo(-1));
            Assert.That(catalog.Resolve(null), Is.EqualTo(-1));
        }

        [Test]
        public void DuplicateLiteralKeepsFirstAfterPrioritySort()
        {
            var catalog = PoolCompiledCatalog.Build(new[]
            {
                GameObjectPoolFixture.Entry("fx/hit", hard: 4, name: "low", priority: 1, group: "A"),
                GameObjectPoolFixture.Entry("fx/hit", hard: 8, name: "high", priority: 5, group: "B")
            });
            int index = catalog.Resolve("fx/hit");
            Assert.That(catalog.GetRule(index).EntryName, Is.EqualTo("high"));
            Assert.That(catalog.GetRule(index).HardCapacity, Is.EqualTo(8));
        }

        [Test]
        public void DuplicateLiteralEqualPriorityKeepsFirstInputAfterStableSort()
        {
            var catalog = PoolCompiledCatalog.Build(new[]
            {
                GameObjectPoolFixture.Entry("fx/hit", hard: 4, name: "first", priority: 3, group: "G"),
                GameObjectPoolFixture.Entry("fx/hit", hard: 8, name: "second", priority: 3, group: "G")
            });
            int index = catalog.Resolve("fx/hit");
            Assert.That(catalog.GetRule(index).EntryName, Is.EqualTo("first"));
            Assert.That(catalog.GetRule(index).HardCapacity, Is.EqualTo(4));
        }

        [Test]
        public void LongerPathBeatsShorterWhenPriorityTiesAndGroupBreaksRemainingTies()
        {
            var catalog = PoolCompiledCatalog.Build(new[]
            {
                GameObjectPoolFixture.Entry("fx/*", name: "short", priority: 1, group: "Z"),
                GameObjectPoolFixture.Entry("fx/ui/*", name: "long", priority: 1, group: "A")
            });
            Assert.That(catalog.GetRule(catalog.Resolve("fx/ui/a")).EntryName, Is.EqualTo("long"));
            Assert.That(catalog.GetRule(catalog.Resolve("fx/a")).EntryName, Is.EqualTo("short"));
        }

        [Test]
        public void NullEmptyAndExtensionlessEntriesAreSkippedAndEmptyCatalogResolvesNothing()
        {
            var catalog = PoolCompiledCatalog.Build(new[]
            {
                null,
                new PoolEntry { assetPath = "" },
                GameObjectPoolFixture.Entry("fx/ok")
            });
            Assert.That(catalog.RuleCount, Is.EqualTo(1));
            Assert.That(catalog.Resolve("fx/ok"), Is.GreaterThanOrEqualTo(0));
            var empty = PoolCompiledCatalog.Build(null);
            Assert.That(empty.Resolve("fx/ok"), Is.EqualTo(-1));
        }

        [Test]
        public void CompareByPriorityOrdersDescendingPriorityThenPathLengthThenGroup()
        {
            var low = GameObjectPoolFixture.Entry("aa", priority: 1, group: "b");
            var high = GameObjectPoolFixture.Entry("aa", priority: 2, group: "a");
            Assert.That(PoolEntry.CompareByPriority(high, low), Is.LessThan(0));
            Assert.That(PoolEntry.CompareByPriority(null, low), Is.GreaterThan(0));
            Assert.That(PoolEntry.CompareByPriority(low, null), Is.LessThan(0));
            Assert.That(PoolEntry.CompareByPriority(low, low), Is.Zero);
        }
    }
}
