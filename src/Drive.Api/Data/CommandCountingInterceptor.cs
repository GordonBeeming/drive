using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Drive.Api.Data;

/// <summary>Counts the SQL commands each <see cref="DriveDbContext"/> runs, so a request's database cost can be logged.</summary>
public sealed class CommandCountingInterceptor : DbCommandInterceptor
{
    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Count(eventData);
        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Count(eventData);
        return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
    {
        Count(eventData);
        return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
    }

    private static void Count(CommandEventData eventData)
    {
        if (eventData.Context is DriveDbContext context)
        {
            context.CommandCount++;
        }
    }
}
