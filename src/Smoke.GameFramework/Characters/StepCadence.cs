namespace Smoke.Characters;

/// <summary>Advances a cyclic phase and reports when it crosses a step boundary.</summary>
public static class StepCadence
{
    public static bool Advance(ref float phase, ref int lastStep, float deltaPhase, float phasePerStep)
    {
        phase += deltaPhase;
        var step = (int)MathF.Floor(phase / phasePerStep);
        if (step == lastStep)
            return false;

        lastStep = step;
        return true;
    }
}
