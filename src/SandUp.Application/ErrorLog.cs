namespace SandUp.Application;

// Receives failures that the UI reduces to a short retry hint, so they can still be diagnosed later.
// Callers pass an area label and the exception only; task text, notes and memos must never be logged.
public interface IErrorSink
{
    void Write(string area, string message, Exception? error);
}

public static class ErrorLog
{
    private static IErrorSink sink = NullSink.Instance;

    public static IErrorSink Sink
    {
        get => Volatile.Read(ref sink);
        set => Volatile.Write(ref sink, value ?? NullSink.Instance);
    }

    public static void Report(string area, Exception? error, string? message = null)
    {
        try { Sink.Write(area, message ?? error?.Message ?? "", error); }
        catch { /* Logging must never change the outcome of the failing operation. */ }
    }

    private sealed class NullSink : IErrorSink
    {
        public static readonly NullSink Instance = new();
        public void Write(string area, string message, Exception? error) { }
    }
}
