using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SolarOps.Api.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMaintenanceRiskAssessments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "precipitation_mm",
                table: "weather_forecasts",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "precipitation_mm",
                table: "production_predictions",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "temperature_c",
                table: "production_predictions",
                type: "double precision",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "maintenance_risk_assessments",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    installation_id = table.Column<Guid>(type: "uuid", nullable: false),
                    day = table.Column<DateOnly>(type: "date", nullable: false),
                    none_probability = table.Column<double>(type: "double precision", nullable: false),
                    soiling_probability = table.Column<double>(type: "double precision", nullable: false),
                    shading_probability = table.Column<double>(type: "double precision", nullable: false),
                    string_outage_probability = table.Column<double>(type: "double precision", nullable: false),
                    derating_probability = table.Column<double>(type: "double precision", nullable: false),
                    inverter_fault_probability = table.Column<double>(type: "double precision", nullable: false),
                    risk = table.Column<double>(type: "double precision", nullable: false),
                    risk_threshold = table.Column<double>(type: "double precision", nullable: false),
                    likely_cause = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    model_version = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    assessed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_maintenance_risk_assessments", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_maintenance_risk_assessments_installation_id_day",
                table: "maintenance_risk_assessments",
                columns: new[] { "installation_id", "day" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "maintenance_risk_assessments");

            migrationBuilder.DropColumn(
                name: "precipitation_mm",
                table: "weather_forecasts");

            migrationBuilder.DropColumn(
                name: "precipitation_mm",
                table: "production_predictions");

            migrationBuilder.DropColumn(
                name: "temperature_c",
                table: "production_predictions");
        }
    }
}
