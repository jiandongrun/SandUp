using SandUp.Domain;

namespace SandUp.Domain.Tests;

public sealed class ChinaHolidayCalendarTests
{
    [Fact]
    public void OfficialSchedulesCoverRestDaysAndMakeupWorkdaysAcrossMonths()
    {
        Assert.Equal(new ChinaHoliday("春节", false), ChinaHolidayCalendar.Find(new(2025, 2, 4)));
        Assert.Equal(new ChinaHoliday("国庆节、中秋节", false), ChinaHolidayCalendar.Find(new(2025, 10, 8)));
        Assert.Equal(new ChinaHoliday("国庆节", true), ChinaHolidayCalendar.Find(new(2026, 10, 10)));
        Assert.Equal(new ChinaHoliday("春节", true), ChinaHolidayCalendar.Find(new(2027, 1, 31)));
        Assert.Equal(new ChinaHoliday("端午节", false), ChinaHolidayCalendar.Find(new(2027, 6, 9)));
        Assert.Null(ChinaHolidayCalendar.Find(new(2026, 10, 11)));
        Assert.Null(ChinaHolidayCalendar.Find(new(2028, 1, 1)));
        foreach (var (year, rest, work) in new[] { (2025, 28, 5), (2026, 33, 6), (2027, 29, 5) })
        {
            var days = new PeriodKey(PeriodKind.Year, year, 1).Range().Days().Select(ChinaHolidayCalendar.Find).ToArray();
            Assert.Equal(rest, days.Count(day => day is { IsMakeupWorkday: false }));
            Assert.Equal(work, days.Count(day => day is { IsMakeupWorkday: true }));
        }
    }
}
