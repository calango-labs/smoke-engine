using System.Numerics;

namespace Smoke.Graphics.Abstractions;

/// <summary>Solar direction for a time, latitude and declination in world coordinates.</summary>
public static class SolarPosition
{
    private const float DegreesToRadians = MathF.PI / 180f;

    /// <summary>Unit vector toward the sun at the given hour (0-24), which may point below the horizon at night.</summary>
    public static Vector3 Direction(float hours, float latitudeDegrees, float declinationDegrees)
    {
        var hourAngle = (hours - 12f) * 15f * DegreesToRadians;
        var latitude = latitudeDegrees * DegreesToRadians;
        var declination = declinationDegrees * DegreesToRadians;
        var sinElevation = MathF.Sin(latitude) * MathF.Sin(declination) +
            MathF.Cos(latitude) * MathF.Cos(declination) * MathF.Cos(hourAngle);
        sinElevation = Math.Clamp(sinElevation, -1f, 1f);
        var cosElevation = MathF.Sqrt(MathF.Max(1f - sinElevation * sinElevation, 0f));

        // Azimuth from north, clockwise: east in the morning (negative hour angle), west in the afternoon.
        var cosAzimuth = cosElevation < 1e-4f
            ? 1f
            : Math.Clamp((MathF.Sin(declination) - sinElevation * MathF.Sin(latitude)) / (cosElevation * MathF.Cos(latitude)), -1f, 1f);
        var azimuth = MathF.Acos(cosAzimuth);
        if (MathF.Sin(hourAngle) > 0f)
            azimuth = 2f * MathF.PI - azimuth;

        return new Vector3(cosElevation * MathF.Sin(azimuth), sinElevation, -cosElevation * MathF.Cos(azimuth));
    }
}
