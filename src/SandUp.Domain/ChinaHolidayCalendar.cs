using System.Collections.Frozen;

namespace SandUp.Domain;

public sealed record ChinaHoliday(string Name, bool IsMakeupWorkday);

public static class ChinaHolidayCalendar
{
    private static readonly FrozenDictionary<DateOnly, ChinaHoliday> Dates = Build();

    public static ChinaHoliday? Find(DateOnly date) => Dates.GetValueOrDefault(date);

    private static FrozenDictionary<DateOnly, ChinaHoliday> Build()
    {
        var days = new Dictionary<DateOnly, ChinaHoliday>();

        // 国办发明电〔2024〕12号 https://www.forestry.gov.cn/c/www/szxx/594663.jhtml
        Add("元旦", new(2025, 1, 1), new(2025, 1, 1));
        Add("春节", new(2025, 1, 28), new(2025, 2, 4), new(2025, 1, 26), new(2025, 2, 8));
        Add("清明节", new(2025, 4, 4), new(2025, 4, 6));
        Add("劳动节", new(2025, 5, 1), new(2025, 5, 5), new DateOnly(2025, 4, 27));
        Add("端午节", new(2025, 5, 31), new(2025, 6, 2));
        Add("国庆节、中秋节", new(2025, 10, 1), new(2025, 10, 8), new(2025, 9, 28), new(2025, 10, 11));

        // 国办发明电〔2025〕7号 https://www.beijing.gov.cn/zhengce/zhengcefagui/202511/t20251104_4258873.html
        Add("元旦", new(2026, 1, 1), new(2026, 1, 3), new DateOnly(2026, 1, 4));
        Add("春节", new(2026, 2, 15), new(2026, 2, 23), new(2026, 2, 14), new(2026, 2, 28));
        Add("清明节", new(2026, 4, 4), new(2026, 4, 6));
        Add("劳动节", new(2026, 5, 1), new(2026, 5, 5), new DateOnly(2026, 5, 9));
        Add("端午节", new(2026, 6, 19), new(2026, 6, 21));
        Add("中秋节", new(2026, 9, 25), new(2026, 9, 27));
        Add("国庆节", new(2026, 10, 1), new(2026, 10, 7), new(2026, 9, 20), new(2026, 10, 10));

        // 国办发明电〔2026〕10号 https://www.dxh.gov.cn/ZWGK/zc_zwgk/ZFWJ/TZGG/202611/t20261106_2875104.shtml
        Add("元旦", new(2027, 1, 1), new(2027, 1, 3));
        Add("春节", new(2027, 2, 5), new(2027, 2, 13), new(2027, 1, 31), new(2027, 2, 14));
        Add("清明节", new(2027, 4, 3), new(2027, 4, 5));
        Add("劳动节", new(2027, 5, 1), new(2027, 5, 5), new DateOnly(2027, 5, 8));
        Add("端午节", new(2027, 6, 9), new(2027, 6, 9));
        Add("中秋节", new(2027, 9, 15), new(2027, 9, 15));
        Add("国庆节", new(2027, 10, 1), new(2027, 10, 7), new(2027, 9, 26), new(2027, 10, 9));

        return days.ToFrozenDictionary();

        void Add(string name, DateOnly first, DateOnly last, params DateOnly[] makeupDays)
        {
            var rest = new ChinaHoliday(name, IsMakeupWorkday: false);
            for (var date = first; date <= last; date = date.AddDays(1)) days.Add(date, rest);
            var work = new ChinaHoliday(name, IsMakeupWorkday: true);
            foreach (var date in makeupDays) days.Add(date, work);
        }
    }
}
