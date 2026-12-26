using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Dexicon.Core.Catalog.Migrations;

/// <summary>
/// Index <c>jobs</c> by state and corpus, which every search and every <c>/healthz</c> poll filters on to find the
/// live jobs. On a catalogue of 148,977 jobs that read went through all of them. A version without this migration
/// ignores the index.
/// </summary>
public partial class _20261226004809_JobsHaveAStateIndex : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(
            name: "IX_jobs_State_CorpusId",
            table: "jobs",
            columns: new[] { "State", "CorpusId" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_jobs_State_CorpusId",
            table: "jobs");
    }
}
