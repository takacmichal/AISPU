using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SolarOps.Api.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMaintenanceRecommendations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "maintenance_recommendations",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    installation_id = table.Column<Guid>(type: "uuid", nullable: false),
                    assessment_id = table.Column<Guid>(type: "uuid", nullable: false),
                    day = table.Column<DateOnly>(type: "date", nullable: false),
                    state = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    action = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    rule = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    likely_cause = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    risk = table.Column<double>(type: "double precision", nullable: false),
                    risk_threshold = table.Column<double>(type: "double precision", nullable: false),
                    model_version = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    alert_probability = table.Column<double>(type: "double precision", nullable: false),
                    daily_energy_kwh = table.Column<double>(type: "double precision", nullable: false),
                    rain_expected = table.Column<bool>(type: "boolean", nullable: false),
                    planned_visit_on = table.Column<DateOnly>(type: "date", nullable: true),
                    expected_loss_kwh = table.Column<double>(type: "double precision", nullable: false),
                    expected_loss_eur = table.Column<decimal>(type: "numeric(16,2)", precision: 16, scale: 2, nullable: false),
                    cost_eur = table.Column<decimal>(type: "numeric(16,2)", precision: 16, scale: 2, nullable: false),
                    benefit_eur = table.Column<decimal>(type: "numeric(16,2)", precision: 16, scale: 2, nullable: false),
                    net_benefit_eur = table.Column<decimal>(type: "numeric(16,2)", precision: 16, scale: 2, nullable: false),
                    due_on = table.Column<DateOnly>(type: "date", nullable: false),
                    priority = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    rationale = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    calculation = table.Column<string>(type: "jsonb", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_maintenance_recommendations", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_maintenance_recommendations_installation_id_created_at",
                table: "maintenance_recommendations",
                columns: new[] { "installation_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ux_maintenance_recommendations_proposed",
                table: "maintenance_recommendations",
                column: "installation_id",
                unique: true,
                filter: "state = 'Proposed'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "maintenance_recommendations");
        }
    }
}
