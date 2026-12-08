using System.Globalization;
using System.Reflection;
using System.Text;
using SandUp.Application;

namespace SandUp.Infrastructure;

// Appends diagnostics to <directory>/sandup-errors.log and keeps one previous file once the size limit is reached.
// Total disk use therefore stays below roughly twice the limit. Failures to write are ignored by design.
public sealed class RollingFileErrorSink : IErrorSink
{
    public const string FileName = "sandup-errors.log";
    public const string PreviousFileName = "sandup-errors.1.log";
    private static readonly string Version =
        typeof(RollingFileErrorSink).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
    private readonly object gate = new();
    private readonly string directory;
    private readonly long maxBytes;
    private readonly Func<DateTimeOffset> now;

    public RollingFileErrorSink(string directory, long maxBytes = 1024 * 1024, Func<DateTimeOffset>? now = null)
    {
        if (maxBytes < 1024) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        this.directory = Path.GetFullPath(directory);
        this.maxBytes = maxBytes;
        this.now = now ?? (() => DateTimeOffset.Now);
    }

    public string CurrentPath => Path.Combine(directory, FileName);

    public void Write(string area, string message, Exception? error)
    {
        var entry = Format(area, message, error);
        var bytes = Encoding.UTF8.GetByteCount(entry);
        lock (gate)
        {
            try
            {
                Directory.CreateDirectory(directory);
                var current = new FileInfo(CurrentPath);
                if (current.Exists && current.Length + bytes > maxBytes)
                    File.Move(current.FullName, Path.Combine(directory, PreviousFileName), overwrite: true);
                using var stream = new FileStream(CurrentPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                using var writer = new StreamWriter(stream, new UTF8Encoding(false));
                writer.Write(entry);
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                // A full disk or locked file must not turn a recoverable failure into a crash.
            }
        }
    }

    private string Format(string area, string message, Exception? error)
    {
        var text = new StringBuilder()
            .Append(now().ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz", CultureInfo.InvariantCulture))
            .Append(" [").Append(Clean(area)).Append("] v").Append(Version).Append(' ')
            .Append(error?.GetType().FullName ?? "Message").Append(": ").Append(Clean(message)).AppendLine();
        if (error is not null)
            foreach (var line in error.ToString().Split('\n').Skip(1))
                if (line.Trim().Length > 0) text.Append("    ").AppendLine(line.TrimEnd('\r'));
        return text.ToString();
    }

    private static string Clean(string value) => value.ReplaceLineEndings(" ").Trim();
}
