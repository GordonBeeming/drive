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

    private sealed class KeyedRow
    {
        public Guid Id { get; set; }

        public string Name { get; set; } = string.Empty;

        public string NameKey { get; set; } = string.Empty;

        public DateTimeOffset UpdatedAt { get; set; }
    }

    /// <summary>What <see cref="ReconcileAsync"/> found.</summary>
    /// <param name="Corrected">Live nodes whose key did not match their name and was rewritten.</param>
    /// <param name="RecentlyChanged">Of those, how many had been changed since the given instant, which means a writer that does not maintain keys is still running.</param>
    public sealed record ReconcileResult(int Corrected, int RecentlyChanged);

    /// <summary>
    /// Makes every live node's key the key of its current name. The backfill only fills empty keys, but an older API
    /// revision that renames a node leaves the key of the old name behind, which after the cutover would reserve a name the
    /// node no longer has and let its real name be taken twice. Rows are read in key order of their ids, in batches, and
    /// only the rows that differ are written, so it is safe to repeat and to stop part way.
    /// </summary>
    public static async Task<ReconcileResult> ReconcileAsync(DriveDbContext db, int batchSize, DateTimeOffset changedSince, CancellationToken ct)
    {
        var corrected = 0;
        var recent = 0;
        var last = Guid.Empty;
        while (true)
        {
            var after = last;
            var rows = await db.Database.SqlQuery<KeyedRow>(
                $"SELECT TOP ({batchSize}) Id, Name, NameKey, UpdatedAt FROM Nodes WHERE DeletedAt IS NULL AND Id > {after} AND NameKey <> N'' ORDER BY Id").ToListAsync(ct).ConfigureAwait(false);
            if (rows.Count == 0)
            {
                return new ReconcileResult(corrected, recent);
            }

            last = rows[^1].Id;
            var wrong = rows.Where(r => !string.Equals(r.NameKey, NodeNames.Key(r.Name), StringComparison.Ordinal)).ToList();
            if (wrong.Count == 0)
            {
                continue;
            }

            var json = JsonSerializer.Serialize(wrong.Select(r => new { id = r.Id, k = NodeNames.Key(r.Name) }));
            await db.Database.ExecuteSqlAsync($"""
                UPDATE n SET NameKey = j.k
                FROM Nodes n
                JOIN OPENJSON({json}) WITH (id uniqueidentifier '$.id', k nvarchar(510) '$.k') AS j ON n.Id = j.id
                """, ct).ConfigureAwait(false);
            corrected += wrong.Count;
            recent += wrong.Count(r => r.UpdatedAt > changedSince);
        }
    }
}
