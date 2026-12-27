using Microsoft.Data.Sqlite;

namespace Drive.Sync.Engine;

/// <summary>Identifies local writes that can resume when disk space becomes available.</summary>
public static class DiskPressure
{
    public static bool IsFull(Exception exception) => exception switch
    {
        SqliteException { SqliteErrorCode: 13 } => true, // SQLITE_FULL
        IOException { HResult: 28 or unchecked((int)0x80070027) or unchecked((int)0x80070070) } => true,
        IOException io when io.Message.EndsWith("(errno 28).", StringComparison.Ordinal) => true,
        AggregateException aggregate => aggregate.InnerExceptions.Any(IsFull),
        _ => exception.InnerException is { } inner && IsFull(inner),
    };
}
