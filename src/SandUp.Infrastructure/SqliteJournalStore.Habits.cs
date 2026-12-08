using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SandUp.Domain;

namespace SandUp.Infrastructure;

public sealed partial class SqliteJournalStore
{
    internal static void InstallHabitSchedules(SqliteConnection db, SqliteTransaction tx)
    {
        Execute(db, tx, """
            ALTER TABLE habit_definitions ADD COLUMN frequency INTEGER NOT NULL DEFAULT 0 CHECK(frequency IN (0,1,2));
            CREATE TABLE daily_habit_overrides (
                date TEXT NOT NULL REFERENCES daily_entries(date) ON DELETE CASCADE,
                habit_id TEXT NOT NULL REFERENCES habit_definitions(habit_id),
                included INTEGER NOT NULL CHECK(included IN (0,1)), PRIMARY KEY(date,habit_id));
            """);
        foreach (var habit in JournalHabit.Defaults.Where(habit => habit.Frequency != HabitFrequency.Daily))
            Execute(db, tx, "UPDATE habit_definitions SET frequency=$p2 WHERE habit_id=$p0 AND name=$p1",
                Id(habit.Id), habit.Name, (int)habit.Frequency);
        RefreshUpcomingHabitTargets(db, tx, DateOnly.FromDateTime(DateTime.Now));
    }

    public Task<ImmutableArray<JournalHabit>> ReadHabitsAsync() => Run(false, ReadHabits);

    private static ImmutableArray<JournalHabit> ReadHabits(SqliteConnection db, SqliteTransaction tx) =>
        ReadRows(db, tx, "SELECT habit_id,name,status,frequency FROM habit_definitions ORDER BY rowid",
            row => new JournalHabit(ReadId(row, 0), row.GetString(1), (HabitStatus)row.GetInt32(2),
                (HabitFrequency)row.GetInt32(3))).ToImmutableArray();

    public Task SaveHabitAsync(JournalHabit habit) => Run(true, (db, tx) =>
    {
        if (habit.Id == Guid.Empty || string.IsNullOrWhiteSpace(habit.Name)) throw new ArgumentException("请填写习惯名称。");
        if (!Enum.IsDefined(habit.Status) || habit.Frequency is not (HabitFrequency.Daily or HabitFrequency.Weekdays))
            throw new ArgumentException("请选择有效的重复规则。");
        WriteHabit(db, tx, habit);
        RefreshUpcomingHabitTargets(db, tx, today());
        return 0;
    });

    public Task<DailyEntry> AddDayHabitAsync(DateOnly date, string name) => Run(true, (db, tx) =>
    {
        name = name.Trim();
        if (name.Length == 0) throw new ArgumentException("请填写习惯名称。");
        var day = ReadDay(db, tx, date);
        var habits = ReadHabits(db, tx);
        var prior = (day.HabitOverrides ?? []).Select(change => change.HabitId).ToHashSet();
        var habit = habits.FirstOrDefault(item => item.Frequency == HabitFrequency.Once && prior.Contains(item.Id) &&
            item.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) ??
            habits.FirstOrDefault(item => item.Frequency != HabitFrequency.Once && item.Status != HabitStatus.Removed &&
                item.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (habit is null)
        {
            habit = new JournalHabit(Guid.NewGuid(), name, Frequency: HabitFrequency.Once);
            WriteHabit(db, tx, habit);
            habits = habits.Add(habit);
        }
        return ChangeDayHabit(db, tx, day, habits, habit.Id, included: true, asOf: today());
    });

    public Task<DailyEntry> CancelDayHabitAsync(DateOnly date, Guid habitId) => Run(true, (db, tx) =>
        ChangeDayHabit(db, tx, ReadDay(db, tx, date), ReadHabits(db, tx), habitId, included: false, asOf: today()));

    private static DailyEntry ChangeDayHabit(SqliteConnection db, SqliteTransaction tx, DailyEntry day,
        ImmutableArray<JournalHabit> habits, Guid habitId, bool included, DateOnly asOf)
    {
        var targets = day.HabitsForDay(habits, asOf);
        if (targets.Contains(habitId) == included) return day;
        var overrides = (day.HabitOverrides ?? []).Where(change => change.HabitId != habitId);
        return WriteDay(db, tx, day with
        {
            HabitTargets = included ? targets.Add(habitId) : targets.Remove(habitId),
            HabitOverrides = [.. overrides, new(habitId, included)]
        }, asOf, import: false)!;
    }

    private static void WriteHabit(SqliteConnection db, SqliteTransaction tx, JournalHabit habit) => Execute(db, tx, """
        INSERT INTO habit_definitions(habit_id,name,status,frequency) VALUES($p0,$p1,$p2,$p3)
        ON CONFLICT(habit_id) DO UPDATE SET name=excluded.name,status=excluded.status,frequency=excluded.frequency
        """, Id(habit.Id), habit.Name.Trim(), (int)habit.Status, (int)habit.Frequency);

    private static void RefreshUpcomingHabitTargets(SqliteConnection db, SqliteTransaction tx, DateOnly asOf)
    {
        var habits = ReadHabits(db, tx);
        foreach (var entry in ReadEntries(db, tx, new(asOf, DateOnly.MaxValue)))
        {
            var targets = entry.HabitsForDay(habits, asOf);
            if (entry.HabitTargets is { } previous && targets.SequenceEqual(previous)) continue;
            Execute(db, tx, """
                INSERT INTO daily_assessments(date,self_fulfillment,habit_targets) VALUES($p0,$p1,$p2)
                    ON CONFLICT(date) DO UPDATE SET habit_targets=excluded.habit_targets;
                UPDATE daily_entries SET revision=revision+1 WHERE date=$p0;
                """, Date(entry.Date), entry.SelfFulfillment, JsonSerializer.Serialize(targets));
        }
    }
}
