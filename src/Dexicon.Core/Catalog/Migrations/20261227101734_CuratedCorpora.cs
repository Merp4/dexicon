using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Dexicon.Core.Catalog.Migrations;

/// <inheritdoc />
public partial class _20261227101734_CuratedCorpora : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "selections",
            columns: table => new
            {
                SourceId = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                Criteria = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: false),
                Rules = table.Column<string>(type: "TEXT", nullable: false),
                RulesVersion = table.Column<int>(type: "INTEGER", nullable: false),
                CriteriaVersion = table.Column<int>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_selections", x => x.SourceId);
                table.ForeignKey(
                    name: "FK_selections_sources_SourceId",
                    column: x => x.SourceId,
                    principalTable: "sources",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "selection_closeness",
            columns: table => new
            {
                SourceId = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                Path = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: false),
                MadeFrom = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                Vector = table.Column<byte[]>(type: "BLOB", nullable: false),
                Score = table.Column<double>(type: "REAL", nullable: false),
                CriteriaVersion = table.Column<int>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_selection_closeness", x => new { x.SourceId, x.Path });
                table.ForeignKey(
                    name: "FK_selection_closeness_selections_SourceId",
                    column: x => x.SourceId,
                    principalTable: "selections",
                    principalColumn: "SourceId",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "selection_decisions",
            columns: table => new
            {
                Sequence = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                SourceId = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                Path = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: false),
                Sha256 = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                Verdict = table.Column<string>(type: "TEXT", maxLength: 20, nullable: true),
                Method = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                ActorId = table.Column<string>(type: "TEXT", maxLength: 40, nullable: true),
                ActorName = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                RulesVersion = table.Column<int>(type: "INTEGER", nullable: false),
                CriteriaVersion = table.Column<int>(type: "INTEGER", nullable: false),
                EvaluatedFor = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                Rule = table.Column<int>(type: "INTEGER", nullable: true),
                Reason = table.Column<string>(type: "TEXT", maxLength: 300, nullable: true),
                DecidedUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_selection_decisions", x => x.Sequence);
                table.ForeignKey(
                    name: "FK_selection_decisions_selections_SourceId",
                    column: x => x.SourceId,
                    principalTable: "selections",
                    principalColumn: "SourceId",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "selection_inputs",
            columns: table => new
            {
                SourceId = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                CorpusId = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_selection_inputs", x => new { x.SourceId, x.CorpusId });
                table.ForeignKey(
                    name: "FK_selection_inputs_corpora_CorpusId",
                    column: x => x.CorpusId,
                    principalTable: "corpora",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_selection_inputs_selections_SourceId",
                    column: x => x.SourceId,
                    principalTable: "selections",
                    principalColumn: "SourceId",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_selection_decisions_SourceId_Path_Sequence",
            table: "selection_decisions",
            columns: new[] { "SourceId", "Path", "Sequence" });

        migrationBuilder.CreateIndex(
            name: "IX_selection_inputs_CorpusId",
            table: "selection_inputs",
            column: "CorpusId");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "selection_closeness");

        migrationBuilder.DropTable(
            name: "selection_decisions");

        migrationBuilder.DropTable(
            name: "selection_inputs");

        migrationBuilder.DropTable(
            name: "selections");
    }
}
