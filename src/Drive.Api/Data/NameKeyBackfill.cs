using System.Text.Json;
using Drive.Api.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Drive.Api.Data;

/// <summary>
/// Fills <c>Nodes.NameKey</c> for rows written by an API revision that did not know the column (they carry the empty
/// default). It works through the rows that still lack a key in batches, each its own statement, and a row that has a key
/// is never visited again, so a run that is interrupted is finished by running it again.
/// </summary>
public static class NameKeyBackfill
{
    private sealed class KeylessRow
    {
        public Guid Id { get; set; }

        public string Name { get; set; } = string.Empty;
    }

    public static async Task<int> RunAsync(DriveDbContext db, int batchSize, CancellationToken ct)
    {
        var total = 0;
        while (true)
        {
            var rows = await db.Database.SqlQuery<KeylessRow>(
                $"SELECT TOP ({batchSize}) Id, Name FROM Nodes WHERE NameKey = N'' ORDER BY Id").ToListAsync(ct).ConfigureAwait(false);
            if (rows.Count == 0)
            {
                return total;
            }

            var json = JsonSerializer.Serialize(rows.Select(r => new { id = r.Id, k = NodeNames.Key(r.Name) }));
            var updated = await db.Database.ExecuteSqlAsync($"""
                UPDATE n SET NameKey = j.k
                FROM Nodes n
                JOIN OPENJSON({json}) WITH (id uniqueidentifier '$.id', k nvarchar(510) '$.k') AS j ON n.Id = j.id
                WHERE n.NameKey = N''
                """, ct).ConfigureAwait(false);
            total += updated;
            if (updated == 0)
            {
                return total;
            }
        }
    }
}
