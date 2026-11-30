using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace SolarOps.Api.Features.Maintenance;

internal sealed class MaintenanceRecommendationConfiguration : IEntityTypeConfiguration<MaintenanceRecommendation>
{
    public void Configure(EntityTypeBuilder<MaintenanceRecommendation> builder)
    {
        builder.ToTable("maintenance_recommendations");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).ValueGeneratedNever();
        builder.Property(x => x.State).HasConversion<string>().HasMaxLength(20);
        builder.Property(x => x.Action).HasConversion<string>().HasMaxLength(30);
        builder.Property(x => x.Rule).HasConversion<string>().HasMaxLength(30);
        builder.Property(x => x.LikelyCause).HasConversion<string>().HasMaxLength(20);
        builder.Property(x => x.Priority).HasConversion<string>().HasMaxLength(20);
        builder.Property(x => x.ModelVersion).HasMaxLength(MaintenanceRiskAssessment.ModelVersionMaxLength);
        builder.Property(x => x.ExpectedLossEur).HasPrecision(16, 2);
        builder.Property(x => x.CostEur).HasPrecision(16, 2);
        builder.Property(x => x.BenefitEur).HasPrecision(16, 2);
        builder.Property(x => x.NetBenefitEur).HasPrecision(16, 2);
        builder.Property(x => x.Rationale).HasMaxLength(MaintenanceRecommendation.RationaleMaxLength);
        builder.Property(x => x.RejectionReason).HasMaxLength(MaintenanceRecommendation.ReasonMaxLength);
        builder.Property(x => x.CalculationJson).HasColumnName("calculation").HasColumnType("jsonb");

        // Optimistic concurrency: two people, or a person and the daily evaluation, cannot change it at once.
        builder.Property<uint>("xmin").IsRowVersion();

        // At most one proposed recommendation per installation; decided ones stay as history.
        builder.HasIndex(x => x.InstallationId)
            .IsUnique()
            .HasFilter("state = 'Proposed'")
            .HasDatabaseName("ux_maintenance_recommendations_proposed");
        builder.HasIndex(x => new { x.InstallationId, x.CreatedAt });
    }
}
