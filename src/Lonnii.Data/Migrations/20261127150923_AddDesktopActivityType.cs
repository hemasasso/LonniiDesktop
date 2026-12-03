using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lonnii.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddDesktopActivityType : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "desktop_activity_type",
                table: "groupes",
                type: "TEXT",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "desktop_services_stock",
                table: "groupes",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            // Every espace already here keeps the app it had and is never asked; only new ones start null.
            migrationBuilder.Sql("UPDATE groupes SET desktop_activity_type = 'commerce';");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "desktop_activity_type",
                table: "groupes");

            migrationBuilder.DropColumn(
                name: "desktop_services_stock",
                table: "groupes");
        }
    }
}
