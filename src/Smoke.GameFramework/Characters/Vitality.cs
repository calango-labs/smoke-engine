namespace Smoke.Characters;

/// <summary>Applies damage to a living health value and reports a newly depleted value.</summary>
public static class Vitality
{
    public static bool ApplyDamage(ref float health, float damage)
    {
        if (!(damage > 0f) || !(health > 0f))
            return false;

        health = MathF.Max(0f, health - damage);
        return health == 0f;
    }

    public static float ApplyRate(float value, float signedRate, float deltaSeconds, float maximum) =>
        Math.Clamp(value + signedRate * deltaSeconds, 0f, maximum);
}
