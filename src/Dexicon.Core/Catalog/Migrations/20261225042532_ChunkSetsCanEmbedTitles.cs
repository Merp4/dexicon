using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Dexicon.Core.Catalog.Migrations;

/// <summary>
/// Give each chunk set a choice of embedding a file's chunks under its title (<c>TitleContext</c>, D-60).
///
/// Null for existing sets, which are embedded without titles as before, so the upgrade re-embeds nothing
/// (D-60 gives one exception).
/// A version without this migration ignores the column and leaves it null in the sets it creates. Under a
/// built-in template with <c>{title}</c> it embeds the files of a set with titles on without them, at the set's next refresh.
/// </summary>
public partial class _20261225042532_ChunkSetsCanEmbedTitles : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "TitleContext",
            table: "chunk_sets",
            type: "INTEGER",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "TitleContext",
            table: "chunk_sets");
    }
}
