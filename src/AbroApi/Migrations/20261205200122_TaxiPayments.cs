using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace AbroApi.Migrations
{
    /// <inheritdoc />
    public partial class TaxiPayments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Mode",
                table: "DriverTrips",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "minibus");

            migrationBuilder.AddColumn<Guid>(
                name: "VehicleId",
                table: "DriverTrips",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Fare",
                table: "DriverSeats",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "Label",
                table: "DriverSeats",
                type: "character varying(60)",
                maxLength: 60,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "PaymentId",
                table: "DriverSeats",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Status",
                table: "DriverSeats",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "pending");

            migrationBuilder.CreateTable(
                name: "PaymentEvents",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    TransactionId = table.Column<Guid>(type: "uuid", nullable: true),
                    DriverId = table.Column<Guid>(type: "uuid", nullable: true),
                    TripId = table.Column<Guid>(type: "uuid", nullable: true),
                    SeatNumber = table.Column<int>(type: "integer", nullable: true),
                    Kind = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    Actor = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: false),
                    Detail = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    At = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PaymentEvents", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PaymentTransactions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Provider = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    ProviderRef = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    OrderRef = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    DriverId = table.Column<Guid>(type: "uuid", nullable: true),
                    TripId = table.Column<Guid>(type: "uuid", nullable: true),
                    SeatNumber = table.Column<int>(type: "integer", nullable: true),
                    Amount = table.Column<int>(type: "integer", nullable: false),
                    Recipient = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    Payer = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    Status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Reason = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    PaidAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ReceivedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    MatchedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    MatchedBy = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    Raw = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PaymentTransactions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PaymentTransactions_Users_DriverId",
                        column: x => x.DriverId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "Vehicles",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    DriverId = table.Column<Guid>(type: "uuid", nullable: false),
                    Plate = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Kind = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Seats = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ArchivedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Vehicles", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Vehicles_Users_DriverId",
                        column: x => x.DriverId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_DriverTrips_VehicleId",
                table: "DriverTrips",
                column: "VehicleId");

            migrationBuilder.CreateIndex(
                name: "IX_DriverSeats_PaymentId",
                table: "DriverSeats",
                column: "PaymentId");

            migrationBuilder.CreateIndex(
                name: "IX_PaymentEvents_DriverId_At",
                table: "PaymentEvents",
                columns: new[] { "DriverId", "At" });

            migrationBuilder.CreateIndex(
                name: "IX_PaymentEvents_TransactionId",
                table: "PaymentEvents",
                column: "TransactionId");

            migrationBuilder.CreateIndex(
                name: "IX_PaymentTransactions_DriverId_ReceivedAt",
                table: "PaymentTransactions",
                columns: new[] { "DriverId", "ReceivedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_PaymentTransactions_Provider_ProviderRef",
                table: "PaymentTransactions",
                columns: new[] { "Provider", "ProviderRef" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PaymentTransactions_Status_ReceivedAt",
                table: "PaymentTransactions",
                columns: new[] { "Status", "ReceivedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_PaymentTransactions_TripId_SeatNumber",
                table: "PaymentTransactions",
                columns: new[] { "TripId", "SeatNumber" });

            migrationBuilder.CreateIndex(
                name: "IX_Vehicles_DriverId",
                table: "Vehicles",
                column: "DriverId");

            migrationBuilder.AddForeignKey(
                name: "FK_DriverSeats_PaymentTransactions_PaymentId",
                table: "DriverSeats",
                column: "PaymentId",
                principalTable: "PaymentTransactions",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_DriverTrips_Vehicles_VehicleId",
                table: "DriverTrips",
                column: "VehicleId",
                principalTable: "Vehicles",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            // Existing seats: each takes its trip's fare; ticked seats count
            // as paid (cash) or unverified (telebirr/bank, never verified).
            migrationBuilder.Sql("""
                UPDATE "DriverSeats" s SET "Fare" = t."FarePerSeat"
                FROM "DriverTrips" t WHERE t."Id" = s."TripId";
                UPDATE "DriverSeats" SET "Status" = CASE
                    WHEN "PaidAt" IS NULL THEN 'pending'
                    WHEN "Method" = 'cash' THEN 'paid'
                    ELSE 'unverified' END;
                INSERT INTO "Vehicles" ("Id", "DriverId", "Plate", "Kind", "Seats", "CreatedAt")
                SELECT gen_random_uuid(), u."Id", u."VehiclePlate", 'minibus', 12, now()
                FROM "Users" u
                WHERE u."Role" = 'driver' AND coalesce(u."VehiclePlate", '') <> '';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_DriverSeats_PaymentTransactions_PaymentId",
                table: "DriverSeats");

            migrationBuilder.DropForeignKey(
                name: "FK_DriverTrips_Vehicles_VehicleId",
                table: "DriverTrips");

            migrationBuilder.DropTable(
                name: "PaymentEvents");

            migrationBuilder.DropTable(
                name: "PaymentTransactions");

            migrationBuilder.DropTable(
                name: "Vehicles");

            migrationBuilder.DropIndex(
                name: "IX_DriverTrips_VehicleId",
                table: "DriverTrips");

            migrationBuilder.DropIndex(
                name: "IX_DriverSeats_PaymentId",
                table: "DriverSeats");

            migrationBuilder.DropColumn(
                name: "Mode",
                table: "DriverTrips");

            migrationBuilder.DropColumn(
                name: "VehicleId",
                table: "DriverTrips");

            migrationBuilder.DropColumn(
                name: "Fare",
                table: "DriverSeats");

            migrationBuilder.DropColumn(
                name: "Label",
                table: "DriverSeats");

            migrationBuilder.DropColumn(
                name: "PaymentId",
                table: "DriverSeats");

            migrationBuilder.DropColumn(
                name: "Status",
                table: "DriverSeats");
        }
    }
}
