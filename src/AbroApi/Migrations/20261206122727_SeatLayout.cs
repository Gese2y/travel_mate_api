using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AbroApi.Migrations
{
    /// <inheritdoc />
    public partial class SeatLayout : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "SeatLayout",
                table: "DriverTrips",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "SeatLayout",
                table: "DriverTrips");
        }
    }
}
