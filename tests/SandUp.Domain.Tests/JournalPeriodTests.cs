using SandUp.Domain;

namespace SandUp.Domain.Tests;

public sealed class JournalPeriodTests
{
    [Theory]
    [InlineData(2025, 12, 29, "2026-W01", 2025, 12, 29)]
    [InlineData(2027, 1, 1, "2026-W53", 2026, 12, 28)]
    [InlineData(2027, 1, 4, "2027-W01", 2027, 1, 4)]
    public void IsoWeekUsesTheWeekYear(int year, int month, int day, string key, int mondayYear, int mondayMonth, int mondayDate)
    {
        var period = PeriodKey.For(PeriodKind.Week, new(year, month, day));
        Assert.Equal(key, period.Key);
        Assert.Equal(new DateOnly(mondayYear, mondayMonth, mondayDate), period.Range().Start);
        Assert.Equal(7, period.Range().Days().Count());
        Assert.True(PeriodKey.TryParse(PeriodKind.Week, key, out var parsed));
        Assert.Equal(period, parsed);
    }

    [Fact]
    public void PeriodKeysAndLeapYearRangesAreCanonical()
    {
        Assert.False(PeriodKey.TryParse(PeriodKind.Week, "2025-W53", out _));
        Assert.True(PeriodKey.TryParse(PeriodKind.Month, "2024-02", out var feb));
        Assert.Equal(29, feb.Range().Days().Count());
        Assert.Equal("2026-12", PeriodKey.For(PeriodKind.Month, new(2026, 12, 1)).Key);
        Assert.Equal(DateOnly.MaxValue, PeriodKey.For(PeriodKind.Week, DateOnly.MaxValue).Range().End);
        Assert.Equal("#63aa82", JournalScore.Find(1)!.Color);
        Assert.Null(JournalScore.Find(null));
    }

    [Fact]
    public void AssessmentDistinguishesZeroFromMissingAndCapsCompletedRounds()
    {
        var today = new DateOnly(2026, 12, 3);
        var day = DailyEntry.Empty(today.AddDays(-1));
        Assert.Null(DailyAssessment.For(day, 0, today));
        Assert.Equal(0, DailyAssessment.For(day with { SelfFulfillment = 0 }, 0, today)!.Total);
        Assert.Equal(25, DailyAssessment.For(day with { SelfFulfillment = 0 }, 30, today)!.Total);
        Assert.Null(DailyAssessment.For(day with { SelfFulfillment = 100 }, 4, day.Date));
        Assert.Equal("#63aa82", JournalScore.Band(0)!.Color);
        Assert.Equal("#fdb8bf", JournalScore.Band(59)!.Color);
        Assert.Null(JournalScore.Band(null));
    }

    [Fact]
    public void CalendarHierarchyUsesTheSelectedDayInAnIsoWeekSpanningTwoMonths()
    {
        var december = new DateOnly(2026, 12, 31);
        var january = december.AddDays(1);
        var week = PeriodKey.For(PeriodKind.Week, january);
        Assert.Equal("2026-W53", week.Key);
        var month = week.Parent(january)!.Value;
        Assert.Equal("2027-01", month.Key);
        Assert.Equal("2026-12", week.Parent(december)!.Value.Key);
        Assert.Contains(week, month.ChildPeriods());
        var year = month.Parent(january)!.Value;
        Assert.Equal("2027", year.Key);
        Assert.Equal(12, year.ChildPeriods().Length);
        Assert.Contains(month, year.ChildPeriods());
        Assert.Null(year.Parent(january));
    }

    [Fact]
    public void MoonPhaseComputesKnownPhasesAndIlluminationRange()
    {
        var newMoon = MoonPhase.For(new DateOnly(2000, 1, 6));
        Assert.Equal("新月", newMoon.Name);
        Assert.InRange(newMoon.Illumination, 0, 0.05);

        var fullMoon = MoonPhase.For(new DateOnly(2000, 1, 21));
        Assert.Equal("满月", fullMoon.Name);
        Assert.InRange(fullMoon.Illumination, 0.95, 1.0);

        var totalEclipse = MoonPhase.For(new DateOnly(2026, 3, 3));
        Assert.Equal("满月", totalEclipse.Name);
        Assert.Equal(LunarEclipseKind.Total, totalEclipse.Eclipse);
        Assert.Equal("月全食", totalEclipse.SpecialEvent);

        var partialEclipse = MoonPhase.For(new DateOnly(2026, 8, 28));
        Assert.Equal("满月", partialEclipse.Name);
        Assert.Equal(LunarEclipseKind.Partial, partialEclipse.Eclipse);
        Assert.Equal("月偏食", partialEclipse.SpecialEvent);

        var supermoon = MoonPhase.For(new DateOnly(2026, 12, 24));
        Assert.Equal("满月", supermoon.Name);
        Assert.True(supermoon.IsSupermoon);
        Assert.Equal("超级满月", supermoon.SpecialEvent);

        var micromoon = MoonPhase.For(new DateOnly(2026, 5, 31));
        Assert.Equal("满月", micromoon.Name);
        Assert.True(micromoon.IsMicromoon);
        Assert.Equal("微满月", micromoon.SpecialEvent);

        Assert.True(MoonPhase.For(new DateOnly(2026, 3, 20)).TerminatorTiltRad > 0.2);
        Assert.True(MoonPhase.For(new DateOnly(2026, 9, 22)).TerminatorTiltRad < -0.2);

        var sample = MoonPhase.For(new DateOnly(2026, 12, 3));
        Assert.InRange(sample.Phase, 0, 1);
        Assert.InRange(sample.Illumination, 0, 1);
        Assert.False(string.IsNullOrWhiteSpace(sample.Name));

        var seen = Enumerable.Range(0, 30)
            .Select(offset => MoonPhase.For(new DateOnly(2026, 12, 1).AddDays(offset)))
            .ToArray();
        Assert.All(seen, moon =>
        {
            Assert.InRange(moon.Phase, 0, 1);
            Assert.InRange(moon.Illumination, 0, 1);
            Assert.InRange(moon.IlluminationPercent, 0, 100);
        });
        Assert.True(seen.Select(moon => moon.Name).Distinct().Count() >= 7);
    }

    [Fact]
    public void SharedDescendantsHaveSeparateOccurrencesAndCircularTemplatesAreRejected()
    {
        var root = new LibraryTask(Guid.NewGuid(), "项目");
        var left = new LibraryTask(Guid.NewGuid(), "甲");
        var right = new LibraryTask(Guid.NewGuid(), "乙");
        var leaf = new LibraryTask(Guid.NewGuid(), "验收");
        var library = new TaskLibrary([root, left, right, leaf],
            [new(root.Id, left.Id), new(root.Id, right.Id), new(left.Id, leaf.Id), new(right.Id, leaf.Id)], []);
        var instances = library.Schedule(root.Id, null);
        Assert.Equal(new[] { root.Id, left.Id, leaf.Id, right.Id, leaf.Id }, instances.Select(item => item.TaskId));
        Assert.Equal(instances.Length, instances.Select(item => item.Id).Distinct().Count());
        Assert.Equal(instances[1].Id, instances[2].ParentId);
        Assert.Equal(instances[3].Id, instances[4].ParentId);
        var rightBranch = library.Schedule(right.Id, null);
        var byId = rightBranch.ToDictionary(item => item.Id);
        Assert.Equal(new[] { "乙", "项目" }, JournalItemTree.AncestorNames(rightBranch[1], byId, library));
        Assert.Equal("项目 | 乙 | 验收", JournalItemTree.DisplayPath(rightBranch[1], byId, " | ", library));
        var standalone = library.Schedule(leaf.Id, null).Single();
        Assert.Equal("项目 | 甲 | 验收", JournalItemTree.DisplayPath(standalone,
            new Dictionary<Guid, JournalItem> { [standalone.Id] = standalone }, " | ", library));
        var invalid = new TaskLibrary(library.Tasks, library.Links.Add(new(leaf.Id, root.Id)), []);
        Assert.Throws<ArgumentException>(() => invalid.Schedule(root.Id, null));
    }

    [Fact]
    public void JournalItemTreeOrdersHierarchicallyFormatsPathsAndRejectsInvalidParents()
    {
        var rootA = new JournalItem(Guid.NewGuid(), "学习 D2L");
        var childA1 = new JournalItem(Guid.NewGuid(), "第一章", ParentId: rootA.Id);
        var grandA1 = new JournalItem(Guid.NewGuid(), "练习题", ParentId: childA1.Id);
        var rootB = new JournalItem(Guid.NewGuid(), "写论文");

        JournalItemTree.Validate([rootA, rootB, childA1, grandA1]);
        var ordered = JournalItemTree.OrderTree([rootA, rootB, childA1, grandA1]);
        Assert.Equal([(rootA, 0), (childA1, 1), (grandA1, 2), (rootB, 0)], ordered.ToArray());

        var byId = ordered.ToDictionary(entry => entry.Item.Id, entry => entry.Item);
        Assert.Equal("学习 D2L", JournalItemTree.DisplayPath(rootA, byId));
        Assert.Equal("学习 D2L · 第一章 · 练习题", JournalItemTree.DisplayPath(grandA1, byId));

        Assert.Throws<ArgumentException>(() => JournalItemTree.Validate([rootA with { ParentId = rootA.Id }]));
        Assert.Throws<ArgumentException>(() => JournalItemTree.Validate([rootA with { ParentId = Guid.NewGuid() }]));
        Assert.Throws<ArgumentException>(() => JournalItemTree.Validate([rootA with { ParentId = childA1.Id }, childA1]));
    }
}
