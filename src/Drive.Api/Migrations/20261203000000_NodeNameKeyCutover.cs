using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Drive.Api.Migrations;

/// <inheritdoc />
public partial class _20261203000000_NodeNameKeyCutover : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // The cutover half of an expand-then-contract change. The API revisions that are still running when this is
        // applied have already been replaced or write keys; what it must not do is make the key unique while any live
        // node still lacks one. The migrate verb fills keys before it gets here, and runs again if this stops it.
        migrationBuilder.Sql(@"
            IF EXISTS (SELECT 1 FROM Nodes WHERE NameKey = N'' AND DeletedAt IS NULL)
                THROW 51000, 'Node name keys are not backfilled yet. Run the migrate verb again: the cutover waits until no live node lacks a key.', 1;");

        // Live siblings whose names fold to one key (the old index allowed them) keep their first; the rest get the node
        // id appended after a slash. A slash cannot be in a node name, so no sibling's own key can equal a generated one.
        migrationBuilder.Sql(@"
            WITH ranked AS (
                SELECT Id, ROW_NUMBER() OVER (PARTITION BY MountId, ParentId, NameKey ORDER BY CreatedAt, Id) AS rn
                FROM Nodes WHERE DeletedAt IS NULL)
            UPDATE n SET NameKey = n.NameKey + N'/' + CONVERT(nvarchar(36), n.Id)
            FROM Nodes n JOIN ranked r ON r.Id = n.Id
            WHERE r.rn > 1");

        // Each statement tolerates the state of a database that ran the earlier one-step version of this change, which
        // had already swapped the unique index.
        migrationBuilder.Sql("DROP INDEX IF EXISTS [IX_Nodes_KeylessNames] ON [Nodes]");
        migrationBuilder.Sql("DROP INDEX IF EXISTS [IX_Nodes_MountId_ParentId_Name] ON [Nodes]");
        migrationBuilder.Sql(@"
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Nodes_MountId_ParentId_NameKey' AND object_id = OBJECT_ID('Nodes'))
                CREATE UNIQUE INDEX [IX_Nodes_MountId_ParentId_NameKey] ON [Nodes] ([MountId], [ParentId], [NameKey]) WHERE [DeletedAt] IS NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_Nodes_MountId_ParentId_NameKey",
            table: "Nodes");

        migrationBuilder.CreateIndex(
            name: "IX_Nodes_KeylessNames",
            table: "Nodes",
            column: "Id",
            filter: "[NameKey] = ''");

        migrationBuilder.CreateIndex(
            name: "IX_Nodes_MountId_ParentId_Name",
            table: "Nodes",
            columns: new[] { "MountId", "ParentId", "Name" },
            unique: true,
            filter: "[DeletedAt] IS NULL");
    }
}
