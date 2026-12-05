using System;
using Drive.Api.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Drive.Api.Migrations;

/// <inheritdoc />
[DbContext(typeof(DriveDbContext))]
[Migration("20261205000000_NodeCreatedByDevice")]
public partial class _20261205000000_NodeCreatedByDevice : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Nullable and never read by an older API revision, so this is safe while one is still serving, before or after
        // the name-key cutover.
        migrationBuilder.AddColumn<Guid>(
            name: "CreatedByDeviceId",
            table: "Nodes",
            type: "uniqueidentifier",
            nullable: true);

        // Only a file with no version yet is ever judged by its maker, so only those are filled: from the change that
        // announced the node while the feed still holds it, otherwise from the device of its first upload session. A
        // node neither names stays unknown, and then only a device already holding its lease keeps it.
        migrationBuilder.Sql(@"
            UPDATE n SET CreatedByDeviceId = COALESCE(
                (SELECT TOP 1 c.OriginDeviceId FROM Changes c
                 WHERE c.MountId = n.MountId AND c.NodeId = n.Id AND c.Kind = 0
                 ORDER BY c.Seq),
                (SELECT TOP 1 s.DeviceId FROM UploadSessions s
                 WHERE s.NodeId = n.Id
                 ORDER BY s.CreatedAt))
            FROM Nodes n
            WHERE n.Kind = 0 AND n.CurrentVersionId IS NULL AND n.DeletedAt IS NULL AND n.CreatedByDeviceId IS NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "CreatedByDeviceId", table: "Nodes");
    }
}
