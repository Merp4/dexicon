using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Dexicon.Core.Catalog.Migrations;

/// <summary>
/// Record when each chunk set's latest pass over every source started (<c>SourcesCoveredUtc</c>), so a set that
/// no pass has finished can be refused as the default.
///
/// Null for existing sets, which are judged by <c>LastIndexedUtc</c> until their next pass. A set that has only
/// had passes with embedding failures has neither, and can be promoted after one more pass. A version without
/// this migration ignores the column.
/// </summary>
public partial class _20261225201122_ChunkSetsRecordCoveredSources : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTime>(
            name: "SourcesCoveredUtc",
            table: "chunk_sets",
            type: "TEXT",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "SourcesCoveredUtc",
            table: "chunk_sets");
    }
}
