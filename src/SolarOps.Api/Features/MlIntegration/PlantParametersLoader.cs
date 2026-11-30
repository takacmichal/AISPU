using Microsoft.EntityFrameworkCore;
using SolarOps.Api.Features.FveDesigns;
using SolarOps.Api.Features.Installations;
using SolarOps.Api.Infrastructure.Errors;
using SolarOps.Api.Infrastructure.Persistence;

namespace SolarOps.Api.Features.MlIntegration;

internal sealed record PlantParameters(string Name, MlPlant Plant, double RatedPowerW, double? AcLimitW);

/// <summary>
/// Parameters of an installation from its design. Shared by the analysis and the fault risk (#471), so both use the
/// same rated power. 404 for a missing installation, 409 (<see cref="DomainException"/>) when the design is not complete.
/// </summary>
internal sealed class PlantParametersLoader(AppDbContext db)
{
    public async Task<PlantParameters> LoadAsync(Guid installationId, CancellationToken ct)
    {
        var installation = await db.Set<Installation>()
            .AsNoTracking()
            .Where(i => i.Id == installationId)
            .Select(i => new { i.Name, i.SupplyPointId, i.PlannedPowerKwp })
            .FirstOrDefaultAsync(ct)
            ?? throw new NotFoundException("Installation", installationId);

        // The same design as the weather refresh: the newest one with coordinates at the supply point.
        var design = await db.Set<FveDesign>()
            .AsNoTracking()
            .Where(d => d.SupplyPointId == installation.SupplyPointId && d.Latitude != null && d.Longitude != null)
            .OrderByDescending(d => d.CreatedAt)
            .FirstOrDefaultAsync(ct)
            ?? throw new DomainException("The installation has no FVE design with coordinates, so it cannot be analysed.");

        var plane = MlInputBuilder.LargestPlane(design.RoofPlanes)
            ?? throw new DomainException("The FVE design of the installation has no roof plane, so it cannot be analysed.");

        // The approved configuration, otherwise the latest one; a design without a saved configuration falls back to the planned power.
        var version = await db.Set<FveDesignVersion>()
            .AsNoTracking()
            .Where(v => v.DesignId == design.Id && (design.ApprovedVersionNumber == null || v.VersionNumber == design.ApprovedVersionNumber))
            .OrderByDescending(v => v.VersionNumber)
            .FirstOrDefaultAsync(ct);

        var dcKwp = version?.DcPowerKwp ?? (double?)installation.PlannedPowerKwp;
        if (dcKwp is not > 0)
        {
            throw new DomainException("The power of the installation is not known, so it cannot be analysed.");
        }

        return new PlantParameters(
            installation.Name,
            new MlPlant(design.Latitude!.Value, design.Longitude!.Value, dcKwp.Value, plane.TiltDeg, plane.AzimuthDeg, version?.DcAcRatio),
            dcKwp.Value * 1000,
            version is null ? null : version.AcPowerKw * 1000);
    }
}
