using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ACopy.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class GentleBackups : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "MaxMbPerSecond",
                table: "Targets",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "VerifyEveryDays",
                table: "Targets",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "RawBytes",
                table: "Runs",
                type: "INTEGER",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MaxMbPerSecond",
                table: "Targets");

            migrationBuilder.DropColumn(
                name: "VerifyEveryDays",
                table: "Targets");

            migrationBuilder.DropColumn(
                name: "RawBytes",
                table: "Runs");
        }
    }
}
