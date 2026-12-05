using Microsoft.EntityFrameworkCore;

namespace Drive.Api.Data;

/// <summary>
/// Records <c>Nodes.CreatedByDeviceId</c> for files with no version that lack it: made before the column existed, or by
/// an API revision that does not write it and was still serving after the migration ran. The maker is the device of the
/// change that announced the node while the feed still holds it, otherwise the device of its first upload session. Only
/// rows still missing a maker are written, so running it again changes nothing that is already recorded.
/// </summary>
public static class MakerBackfill
{
    public static async Task<int> RunAsync(DriveDbContext db, CancellationToken ct) =>
        await db.Database.ExecuteSqlRawAsync(Sql, ct).ConfigureAwait(false);

    private const string Sql = """
        UPDATE n SET CreatedByDeviceId = COALESCE(
            (SELECT TOP 1 c.OriginDeviceId FROM Changes c
             WHERE c.MountId = n.MountId AND c.NodeId = n.Id AND c.Kind = 0
             ORDER BY c.Seq),
            (SELECT TOP 1 s.DeviceId FROM UploadSessions s
             WHERE s.NodeId = n.Id
             ORDER BY s.CreatedAt))
        FROM Nodes n
        WHERE n.Kind = 0 AND n.CurrentVersionId IS NULL AND n.DeletedAt IS NULL AND n.CreatedByDeviceId IS NULL
          AND (EXISTS (SELECT 1 FROM Changes c WHERE c.MountId = n.MountId AND c.NodeId = n.Id AND c.Kind = 0)
               OR EXISTS (SELECT 1 FROM UploadSessions s WHERE s.NodeId = n.Id))
        """;
}
