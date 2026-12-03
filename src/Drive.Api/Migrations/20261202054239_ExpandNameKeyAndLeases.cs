using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Drive.Api.Migrations;

/// <inheritdoc />
public partial class _20261202054239_ExpandNameKeyAndLeases : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "ChunkCount",
            table: "UploadSessions",
            type: "int",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<long>(
            name: "LeaseGeneration",
            table: "UploadSessions",
            type: "bigint",
            nullable: false,
            defaultValue: 0L);

        migrationBuilder.AddColumn<Guid>(
            name: "PreviousHolderId",
            table: "UploadSessions",
            type: "uniqueidentifier",
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "LeaseGeneration",
            table: "Nodes",
            type: "bigint",
            nullable: false,
            defaultValue: 0L);

        // A database that already ran the earlier one-step version of this change (which also added this column) has
        // it, with keys filled in; the column is added only where it is missing.
        migrationBuilder.Sql(@"
            IF COL_LENGTH('Nodes', 'NameKey') IS NULL
                ALTER TABLE [Nodes] ADD [NameKey] nvarchar(510) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [DF_Nodes_NameKey] DEFAULT N''");

        migrationBuilder.Sql(@"
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Nodes_KeylessNames' AND object_id = OBJECT_ID('Nodes'))
                CREATE INDEX [IX_Nodes_KeylessNames] ON [Nodes] ([Id]) WHERE [NameKey] = N''");

        // Expand only: every column has a default an older API revision never needs to know about. Leases that exist
        // are generation 1, so the first change of holder after the upgrade is 2.
        migrationBuilder.Sql("UPDATE Nodes SET LeaseGeneration = 1 WHERE EXISTS (SELECT 1 FROM Leases l WHERE l.NodeId = Nodes.Id)");
        migrationBuilder.Sql(@"
            UPDATE s SET ChunkCount = (SELECT COUNT(*) FROM UploadSessionChunks u WHERE u.SessionId = s.Id)
            FROM UploadSessions s WHERE s.State = 0");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_Nodes_KeylessNames",
            table: "Nodes");

        migrationBuilder.DropColumn(
            name: "ChunkCount",
            table: "UploadSessions");

        migrationBuilder.DropColumn(
            name: "LeaseGeneration",
            table: "UploadSessions");

        migrationBuilder.DropColumn(
            name: "PreviousHolderId",
            table: "UploadSessions");

        migrationBuilder.DropColumn(
            name: "LeaseGeneration",
            table: "Nodes");

        migrationBuilder.DropColumn(
            name: "NameKey",
            table: "Nodes");
    }
}
