using Smoke.Graphics.Abstractions;
using Smoke.Physics;
using System.Numerics;

namespace Smoke.Vehicles;

/// <summary>Zero-allocation particle bursts for metallic vehicle collisions, wall scrapes, and glass shatter.</summary>
public static class VehicleImpactEffects
{
    public const ushort GlassPartsMask =
        (1 << (int)VehiclePart.Windshield) |
        (1 << (int)VehiclePart.LeftHeadlight) |
        (1 << (int)VehiclePart.RightHeadlight);

    public static readonly ParticleEmitterConfig RadiatorSteam = new()
    {
        MinLifetimeSeconds = 0.75f,
        MaxLifetimeSeconds = 1.35f,
        MinSpeed = 0.25f,
        MaxSpeed = 0.65f,
        BaseDirection = Vector3.UnitY,
        SpreadRadians = 0.45f,
        SpawnRadius = 0.22f,
        Gravity = new(0f, 0.22f, 0f),
        Drag = 1.80f,
        StartScale = 0.42f,
        EndScale = 1.15f,
        StartColor = new(0.78f, 0.80f, 0.82f),
        EndColor = new(0.64f, 0.67f, 0.70f),
        StartOpacity = 0.15f
    };

    public static readonly ParticleEmitterConfig EngineSmoke = new()
    {
        MinLifetimeSeconds = 1.1f,
        MaxLifetimeSeconds = 1.9f,
        MinSpeed = 0.25f,
        MaxSpeed = 0.65f,
        BaseDirection = Vector3.UnitY,
        SpreadRadians = 0.50f,
        SpawnRadius = 0.26f,
        Gravity = new(0f, 0.26f, 0f),
        Drag = 1.70f,
        StartScale = 0.52f,
        EndScale = 1.45f,
        StartColor = new(0.18f, 0.17f, 0.16f),
        EndColor = new(0.30f, 0.29f, 0.28f),
        StartOpacity = 0.24f
    };

    public static void EmitSparks(ParticleSystem particles, Vector3 point, Vector3 outwardNormal,
        Vector3 tangentVelocity, float intensity)
    {
        var clamped = Math.Clamp(intensity, 0f, 1f);
        if (clamped <= 0.01f)
            return;
        var normal = outwardNormal.LengthSquared() > 1e-6f ? Vector3.Normalize(outwardNormal) : Vector3.UnitY;
        var tangentSpeed = tangentVelocity.Length();
        var tangentDir = tangentSpeed > 1e-3f ? tangentVelocity / tangentSpeed : Vector3.Zero;
        var direction = normal * 0.45f + tangentDir * 0.85f + Vector3.UnitY * 0.25f;
        direction = direction.LengthSquared() > 1e-6f ? Vector3.Normalize(direction) : Vector3.UnitY;
        var count = 6 + (int)MathF.Round(10f * clamped);
        var config = new ParticleEmitterConfig
        {
            MinLifetimeSeconds = 0.15f,
            MaxLifetimeSeconds = 0.42f,
            MinSpeed = 2.5f + 2.0f * clamped,
            MaxSpeed = 6.0f + 5.5f * clamped + MathF.Min(tangentSpeed * 0.35f, 4f),
            BaseDirection = direction,
            SpreadRadians = 0.55f,
            SpawnRadius = 0.06f,
            Gravity = new(0f, -9.81f, 0f),
            Drag = 0.35f,
            StartScale = 0.026f,
            EndScale = 0.008f,
            StartColor = new(1.0f, 0.82f, 0.35f),
            EndColor = new(0.95f, 0.28f, 0.06f),
            StartOpacity = 0.95f
        };
        particles.EmitBurst(point + normal * 0.03f, in config, count);
    }

    public static void EmitGlassShatter(ParticleSystem particles, Vector3 point, Vector3 outwardNormal, float intensity)
    {
        var clamped = Math.Clamp(intensity, 0f, 1f);
        if (clamped <= 0.01f)
            return;
        var normal = outwardNormal.LengthSquared() > 1e-6f ? Vector3.Normalize(outwardNormal) : Vector3.UnitY;
        var direction = normal * 0.7f + Vector3.UnitY * 0.35f;
        direction = direction.LengthSquared() > 1e-6f ? Vector3.Normalize(direction) : Vector3.UnitY;
        var count = 12 + (int)MathF.Round(6f * clamped);
        var config = new ParticleEmitterConfig
        {
            MinLifetimeSeconds = 0.35f,
            MaxLifetimeSeconds = 0.75f,
            MinSpeed = 1.6f + 1.4f * clamped,
            MaxSpeed = 4.2f + 3.2f * clamped,
            BaseDirection = direction,
            SpreadRadians = 0.85f,
            SpawnRadius = 0.14f,
            Gravity = new(0f, -9.81f, 0f),
            Drag = 0.25f,
            StartScale = 0.032f,
            EndScale = 0.015f,
            StartColor = new(0.85f, 0.93f, 0.98f),
            EndColor = new(0.65f, 0.75f, 0.82f),
            StartOpacity = 0.85f
        };
        particles.EmitBurst(point + normal * 0.04f, in config, count);
    }

    public static void EmitForImpact(ParticleSystem particles, in VehicleImpactEvent impact, in VehicleState pose,
        float chassisMassKg)
    {
        if (impact.Contact.Resistance is not (VehicleContactResistance.RigidHeavy or
            VehicleContactResistance.DestructibleMedium or VehicleContactResistance.Vehicle))
            return;

        var point = impact.Contact.WorldPoint;
        var normal = impact.Contact.WorldOutwardNormal;
        var normalizedImpulse = impact.Contact.EstimatedImpulse / MathF.Max(1f, chassisMassKg);
        var contactVelocity = pose.LinearVelocity + Vector3.Cross(pose.AngularVelocity, point - pose.Position);
        var tangentVelocity = contactVelocity - normal * Vector3.Dot(contactVelocity, normal);
        var tangentSpeed = tangentVelocity.Length();
        var impulseIntensity = normalizedImpulse >= 2.5f
            ? Math.Clamp((normalizedImpulse - 2.5f) / 14f, 0.15f, 1f)
            : 0f;
        var intensity = Math.Clamp(MathF.Max(MathF.Max(impact.Outcome.OccupantTrauma01, impulseIntensity), tangentSpeed / 12f), 0.25f, 1f);
        if (normalizedImpulse >= 1.8f || tangentSpeed >= 3.5f)
            EmitSparks(particles, point, normal, tangentVelocity, intensity);
        if ((impact.Outcome.NewlyDetachedParts & GlassPartsMask) != 0)
            EmitGlassShatter(particles, point, normal, Math.Clamp(intensity, 0.4f, 1f));
    }
}
