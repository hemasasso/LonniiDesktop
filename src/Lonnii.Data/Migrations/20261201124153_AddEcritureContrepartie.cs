using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lonnii.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddEcritureContrepartie : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "contrepartie_de_id",
                table: "bilan_ecritures",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_bilan_ecritures_contrepartie_de_id",
                table: "bilan_ecritures",
                column: "contrepartie_de_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_bilan_ecritures_contrepartie_de_id",
                table: "bilan_ecritures");

            migrationBuilder.DropColumn(
                name: "contrepartie_de_id",
                table: "bilan_ecritures");
        }
    }
}
