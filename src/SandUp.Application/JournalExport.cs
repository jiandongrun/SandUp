using System.Collections.Immutable;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using SandUp.Domain;

namespace SandUp.Application;

public static class JournalExport
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public static async Task WriteAsync(IJournalStore store, int year, string path)
    {
        var backup = await store.ReadBackupAsync(year).ConfigureAwait(false);
        var target = Path.GetFullPath(path);
        var temporary = Path.Combine(Path.GetDirectoryName(target)!, $".sandup-journal-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
                await JsonSerializer.SerializeAsync(file, new
                {
                    version = 5,
                    backup.Year,
                    DailyEntries = backup.DailyEntries.Select(day => day with { Tasks = WithLibraryIds(day.Tasks) }),
                    backup.Habits,
                    Plans = backup.Plans.Select(plan => plan with { Goals = WithLibraryIds(plan.Goals) }),
                    backup.ScoredDays,
                    backup.LibraryTasks, backup.TaskLinks
                }, Options)
                    .ConfigureAwait(false);
            File.Move(temporary, target, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
                try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static ImmutableArray<JournalItem> WithLibraryIds(ImmutableArray<JournalItem> items) =>
        items.Select(item => item with { LibraryId = item.TaskId }).ToImmutableArray();
}
