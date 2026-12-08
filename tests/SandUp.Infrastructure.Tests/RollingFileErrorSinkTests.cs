using SandUp.Application;
using SandUp.Infrastructure;

namespace SandUp.Infrastructure.Tests;

public sealed class RollingFileErrorSinkTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("SandUp-log-tests-").FullName;

    [Fact]
    public void WritesFormattedDiagnosticsAndRotatesOnceLimitIsExceeded()
    {
        var clock = new DateTimeOffset(2026, 12, 3, 21, 0, 0, TimeSpan.FromHours(8));
        var sink = new RollingFileErrorSink(directory, maxBytes: 1024, now: () => clock);

        try { throw new InvalidOperationException("first failure"); }
        catch (Exception error) { sink.Write("store.commit", error.Message, error); }

        Assert.True(File.Exists(sink.CurrentPath));
        var initial = File.ReadAllText(sink.CurrentPath);
        Assert.Contains("[store.commit]", initial);
        Assert.Contains("System.InvalidOperationException: first failure", initial);
        Assert.Contains(nameof(WritesFormattedDiagnosticsAndRotatesOnceLimitIsExceeded), initial);

        var filler = new string('x', 300);
        for (int i = 0; i < 6; i++)
        {
            clock = clock.AddSeconds(1);
            sink.Write("journal.operation", $"entry-{i}-{filler}", null);
        }

        var previousPath = Path.Combine(directory, RollingFileErrorSink.PreviousFileName);
        Assert.True(File.Exists(previousPath));
        Assert.True(new FileInfo(sink.CurrentPath).Length <= 1024);
        Assert.Contains("entry-5-", File.ReadAllText(sink.CurrentPath));
    }

    [Fact]
    public void UnwritableDirectoryAndThrowingSinkNeverEscapeToCallers()
    {
        var fileInTheWay = Path.Combine(directory, "blocked");
        File.WriteAllText(fileInTheWay, "occupied");
        var blockedSink = new RollingFileErrorSink(fileInTheWay);
        blockedSink.Write("app.startup", "cannot write here", new IOException("blocked"));

        var previous = ErrorLog.Sink;
        try
        {
            ErrorLog.Sink = new ThrowingSink();
            ErrorLog.Report("ui.observer", new InvalidOperationException("boom"));
        }
        finally
        {
            ErrorLog.Sink = previous;
        }
    }

    private sealed class ThrowingSink : IErrorSink
    {
        public void Write(string area, string message, Exception? error) => throw new IOException("disk full");
    }

    public void Dispose() => Directory.Delete(directory, recursive: true);
}
