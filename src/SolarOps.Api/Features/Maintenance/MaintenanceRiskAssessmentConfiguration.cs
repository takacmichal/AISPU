using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace SolarOps.Api.Features.Maintenance;

internal sealed class MaintenanceRiskAssessmentConfiguration : IEntityTypeConfiguration<MaintenanceRiskAssessment>
{
    public void Configure(EntityTypeBuilder<MaintenanceRiskAssessment> builder)
    {
        builder.ToTable("maintenance_risk_assessments");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).ValueGeneratedNever();
        builder.Property(x => x.LikelyCause).HasConversion<string>().HasMaxLength(20);
        builder.Property(x => x.ModelVersion).HasMaxLength(MaintenanceRiskAssessment.ModelVersionMaxLength);
        builder.Ignore(x => x.Probabilities);

        // One assessment per day; also serves the latest assessment and the history of an installation.
        builder.HasIndex(x => new { x.InstallationId, x.Day }).IsUnique();
    }
}
