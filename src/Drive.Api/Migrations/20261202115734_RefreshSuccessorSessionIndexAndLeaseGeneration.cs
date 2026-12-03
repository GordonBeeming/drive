using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Drive.Api.Migrations;

/// <inheritdoc />
public partial class _20261202115734_RefreshSuccessorSessionIndexAndLeaseGeneration : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "SuccessorId",
            table: "RefreshTokens",
            type: "uniqueidentifier",
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "LeaseGeneration",
            table: "Changes",
            type: "bigint",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_UploadSessions_MountId_DeviceId_State",
            table: "UploadSessions",
            columns: new[] { "MountId", "DeviceId", "State" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_UploadSessions_MountId_DeviceId_State",
            table: "UploadSessions");

        migrationBuilder.DropColumn(
            name: "SuccessorId",
            table: "RefreshTokens");

        migrationBuilder.DropColumn(
            name: "LeaseGeneration",
            table: "Changes");
    }
}
