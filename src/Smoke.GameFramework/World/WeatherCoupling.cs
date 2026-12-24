namespace Smoke.World;

/// <summary>
/// Allocation-free modulation of olfactory scent persistence/strength and acoustic propagation range
/// under rainfall.
/// </summary>
public static class WeatherSensoryModulator
{
    /// <summary>
    /// Returns a decay multiplier in [1, 4] for outdoor scent trails and carcasses under rain:
    /// dry or trace rain (&lt;= 0.10) decays at 1x; moderate-to-heavy rain (&gt;= 0.40) ramps up to 4x.
    /// </summary>
    public static float EvaluateScentDecayMultiplier(float rainIntensity01)
    {
        if (!float.IsFinite(rainIntensity01) || rainIntensity01 <= 0.10f)
            return 1f;

        if (rainIntensity01 < 0.40f)
        {
            var lowT = (rainIntensity01 - 0.10f) / 0.30f;
            return float.Lerp(1f, 2f, lowT);
        }

        var highT = Math.Clamp((rainIntensity01 - 0.40f) / 0.35f, 0f, 1f);
        return float.Lerp(2f, 4f, highT);
    }

    /// <summary>
    /// Returns a multiplier in [0.25, 1] attenuating airborne scent strength as precipitation washes out odorants.
    /// </summary>
    public static float EvaluateScentStrengthMultiplier(float rainIntensity01)
    {
        if (!float.IsFinite(rainIntensity01) || rainIntensity01 <= 0.05f)
            return 1f;

        var t = Math.Clamp((rainIntensity01 - 0.05f) / 0.70f, 0f, 1f);
        return 1f - 0.75f * t;
    }

    /// <summary>
    /// Linearly attenuates acoustic propagation radius in [0.55, 1] as ambient rain volume increases.
    /// </summary>
    public static float EvaluateAcousticRangeMultiplier(float rainIntensity01)
    {
        var clamped = float.IsFinite(rainIntensity01) ? Math.Clamp(rainIntensity01, 0f, 1f) : 0f;
        return Math.Clamp(1f - 0.45f * clamped, 0.55f, 1f);
    }
}

/// <summary>
/// Allocation-free soil moisture accumulator tracking rainfall saturation and solar/wind drying
/// for mud traction coupling.
/// </summary>
public struct SoilSaturationTracker
{
    public float Saturation01 { get; private set; }

    public void Step(
        float deltaSeconds,
        float localRainIntensity01,
        float ambientTemperatureC,
        float windSpeedMetersPerSecond)
    {
        if (!float.IsFinite(deltaSeconds) || deltaSeconds <= 0f)
            return;

        var rain = float.IsFinite(localRainIntensity01) ? Math.Clamp(localRainIntensity01, 0f, 1f) : 0f;
        if (rain > 0.02f)
        {
            Saturation01 = Math.Clamp(Saturation01 + rain * 0.08f * deltaSeconds, 0f, 1f);
            return;
        }

        var temp = float.IsFinite(ambientTemperatureC) ? ambientTemperatureC : 20f;
        var wind = float.IsFinite(windSpeedMetersPerSecond) ? MathF.Max(0f, windSpeedMetersPerSecond) : 0f;
        var dryRate = 0.012f + MathF.Max(0f, temp - 18f) * 0.001f + wind * 0.0015f;
        Saturation01 = Math.Clamp(Saturation01 - dryRate * deltaSeconds, 0f, 1f);
    }

    public void Restore(float saturation01) =>
        Saturation01 = float.IsFinite(saturation01) ? Math.Clamp(saturation01, 0f, 1f) : 0f;
}
