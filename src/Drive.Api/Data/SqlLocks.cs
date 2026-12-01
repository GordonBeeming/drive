using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Drive.Api.Data;

public static class SqlLocks
{
    /// <summary>
    /// Takes an exclusive application lock that lasts until the current transaction ends. Two requests naming
    /// the same resource run one after the other, whichever replica they land on.
    /// </summary>
    public static async Task AcquireForTransactionAsync(DriveDbContext db, string resource, CancellationToken ct)
    {
        var transaction = db.Database.CurrentTransaction?.GetDbTransaction()
            ?? throw new InvalidOperationException("An application lock for a transaction needs a transaction.");
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DECLARE @result int;
            EXEC @result = sp_getapplock @Resource = @name, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 15000;
            SELECT @result;
            """;
        var name = command.CreateParameter();
        name.ParameterName = "@name";
        name.Value = resource;
        command.Parameters.Add(name);
        var result = Convert.ToInt32(await command.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
        if (result < 0)
        {
            throw new TimeoutException($"The lock '{resource}' was not granted.");
        }
    }
}
