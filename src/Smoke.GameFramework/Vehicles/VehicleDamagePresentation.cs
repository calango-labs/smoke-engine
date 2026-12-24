using Smoke.Graphics.Abstractions;

namespace Smoke.Vehicles;

/// <summary>Projects damage state into the compact mesh-instance surface and dent data.</summary>
public readonly record struct VehicleDamagePresentation(
    MeshDent Dent, uint Dust, uint Stains, MeshDent SecondaryDent = default, int ActiveDentCount = 0)
{
    public static VehicleDamagePresentation FromDamage(in VehicleDamageState state)
    {
        uint dust = 0, stains = 0;
        var deepest = 0f;
        var secondDeepest = 0f;
        var dent = default(MeshDent);
        var secondaryDent = default(MeshDent);
        var activeDents = 0;
        for (var i = 0; i < 6; i++)
        {
            ref readonly var zone = ref state.Zones[i];
            var stain = i == (int)VehicleImpactZone.Front
                ? MathF.Max(zone.BloodDebris01, state.WindshieldBloodDebris01) : zone.BloodDebris01;
            dust |= (uint)MathF.Round(zone.MudDust01 * 15f) << (i * 4);
            stains |= (uint)MathF.Round(stain * 15f) << (i * 4);
            if (zone.Damage01 <= 0.05f)
                continue;
            activeDents++;
            var candidate = new MeshDent(zone.DentPoint, zone.DentInward, 0.95f, zone.Damage01 * MeshDent.MaximumDepth);
            if (zone.Damage01 > deepest)
            {
                secondDeepest = deepest;
                secondaryDent = dent;
                deepest = zone.Damage01;
                dent = candidate;
            }
            else if (zone.Damage01 > secondDeepest)
            {
                secondDeepest = zone.Damage01;
                secondaryDent = candidate;
            }
        }
        return new(dent, dust, stains, secondaryDent, activeDents);
    }

    public ViewportMeshInstance Apply(in ViewportMeshInstance pose, bool meshUsesChassisCoordinates) => pose with
    {
        Dent = meshUsesChassisCoordinates ? Dent : default,
        SurfaceDust = Dust,
        SurfaceStains = Stains
    };

    public static uint UniformSurface(float level) => (uint)MathF.Round(Math.Clamp(level, 0f, 1f) * 15f) * 0x111111u;
}
