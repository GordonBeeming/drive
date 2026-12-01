using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Drive.Api.Migrations;

/// <inheritdoc />
public partial class _20261201183011_NodeNameKeys : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_Nodes_MountId_ParentId_Name",
            table: "Nodes");

        migrationBuilder.AddColumn<string>(
            name: "NameKey",
            table: "Nodes",
            type: "nvarchar(510)",
            maxLength: 510,
            nullable: false,
            defaultValue: "",
            collation: "Latin1_General_100_BIN2");

        // Rows that predate the key. LOWER is exact for ASCII names; the migrate verb re-keys any other name with the
        // full folding (NodeNames.Key) right after this migration. Live siblings that fold to one key (the old index
        // allowed them) keep their first and get the node id appended on the rest, so the unique index can be built
        // without losing a row; they remain visibly distinct to the clients that already held them.
        migrationBuilder.Sql("UPDATE Nodes SET NameKey = LOWER(Name)");
        migrationBuilder.Sql(@"
            WITH ranked AS (
                SELECT Id, ROW_NUMBER() OVER (PARTITION BY MountId, ParentId, NameKey ORDER BY CreatedAt, Id) AS rn
                FROM Nodes WHERE DeletedAt IS NULL)
            UPDATE n SET NameKey = n.NameKey + N'#' + CONVERT(nvarchar(36), n.Id)
            FROM Nodes n JOIN ranked r ON r.Id = n.Id
            WHERE r.rn > 1");

        migrationBuilder.CreateIndex(
            name: "IX_Nodes_MountId_ParentId_NameKey",
            table: "Nodes",
            columns: new[] { "MountId", "ParentId", "NameKey" },
            unique: true,
            filter: "[DeletedAt] IS NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_Nodes_MountId_ParentId_NameKey",
            table: "Nodes");

        migrationBuilder.DropColumn(
            name: "NameKey",
            table: "Nodes");

        migrationBuilder.CreateIndex(
            name: "IX_Nodes_MountId_ParentId_Name",
            table: "Nodes",
            columns: new[] { "MountId", "ParentId", "Name" },
            unique: true,
            filter: "[DeletedAt] IS NULL");
    }
}
