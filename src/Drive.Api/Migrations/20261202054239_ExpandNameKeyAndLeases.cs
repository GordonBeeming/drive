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

        migrationBuilder.AddColumn<string>(
            name: "NameKey",
            table: "Nodes",
            type: "nvarchar(510)",
            maxLength: 510,
            nullable: false,
            defaultValue: "",
            collation: "Latin1_General_100_BIN2");

        migrationBuilder.CreateIndex(
            name: "IX_Nodes_KeylessNames",
            table: "Nodes",
            column: "Id",
            filter: "[NameKey] = ''");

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
