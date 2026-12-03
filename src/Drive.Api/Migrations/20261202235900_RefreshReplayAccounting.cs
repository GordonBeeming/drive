using System;
using Drive.Api.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Drive.Api.Migrations;

/// <inheritdoc />
[DbContext(typeof(DriveDbContext))]
[Migration("20261202235900_RefreshReplayAccounting")]
public partial class _20261202235900_RefreshReplayAccounting : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Added with defaults an older API revision never writes, so the expand step is safe while it is still serving.
        migrationBuilder.AddColumn<string>(
            name: "RotatedFromAddress",
            table: "RefreshTokens",
            type: "nvarchar(max)",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "ReplayCount",
            table: "RefreshTokens",
            type: "int",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "LastReplayAt",
            table: "RefreshTokens",
            type: "datetimeoffset",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "LastReplayAt", table: "RefreshTokens");
        migrationBuilder.DropColumn(name: "ReplayCount", table: "RefreshTokens");
        migrationBuilder.DropColumn(name: "RotatedFromAddress", table: "RefreshTokens");
    }
}
