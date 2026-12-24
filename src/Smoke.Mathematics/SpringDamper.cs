using System.Numerics;
using System.Runtime.CompilerServices;

namespace Smoke.Mathematics;

/// <summary>
/// Unconditionally stable, zero-allocation analytical solver for the damped harmonic oscillator
/// (<c>x'' + 2ζω_n x' + ω_n² (x - target) = 0</c>), supporting underdamped, critically damped,
/// and overdamped regimes for arbitrary positive time steps.
/// </summary>
public static class SpringDamper
{
    private const float CriticalEpsilon = 1e-4f;

    /// <summary>
    /// Computes the exact 2×2 state-transition matrix advancing <c>(dx, v)</c> by <paramref name="dt"/>
    /// for natural angular frequency <paramref name="omega"/> and damping ratio <paramref name="zeta"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ComputeTransition(
        float omega,
        float zeta,
        float dt,
        out float posPos,
        out float posVel,
        out float velPos,
        out float velVel)
    {
        if (omega <= 0f || dt <= 0f || !float.IsFinite(omega) || !float.IsFinite(zeta) || !float.IsFinite(dt))
        {
            posPos = 1f;
            posVel = 0f;
            velPos = 0f;
            velVel = 1f;
            return;
        }

        if (zeta < 0f)
            zeta = 0f;

        if (zeta > 1f + CriticalEpsilon)
        {
            // Overdamped: two distinct negative real roots r1, r2.
            var root = MathF.Sqrt(zeta * zeta - 1f);
            var r1 = -omega * (zeta - root);
            var r2 = -omega * (zeta + root);
            var exp1 = MathF.Exp(r1 * dt);
            var exp2 = MathF.Exp(r2 * dt);
            var invDiff = 1f / (r1 - r2);

            posPos = (r1 * exp2 - r2 * exp1) * invDiff;
            posVel = (exp1 - exp2) * invDiff;
            velPos = r1 * r2 * (exp2 - exp1) * invDiff;
            velVel = (r1 * exp1 - r2 * exp2) * invDiff;
        }
        else if (zeta < 1f - CriticalEpsilon)
        {
            // Underdamped: decaying sinusoid at damped frequency omegaD.
            var omegaD = omega * MathF.Sqrt(1f - zeta * zeta);
            var decay = MathF.Exp(-zeta * omega * dt);
            var (sin, cos) = MathF.SinCos(omegaD * dt);
            var invOmegaD = 1f / omegaD;
            var zetaOmega = zeta * omega;

            posPos = decay * (cos + zetaOmega * invOmegaD * sin);
            posVel = decay * (sin * invOmegaD);
            velPos = -decay * (omega * omega * invOmegaD * sin);
            velVel = decay * (cos - zetaOmega * invOmegaD * sin);
        }
        else
        {
            // Critically damped: fastest non-oscillatory return to target.
            var decay = MathF.Exp(-omega * dt);
            var omegaDt = omega * dt;

            posPos = decay * (1f + omegaDt);
            posVel = decay * dt;
            velPos = -decay * (omega * omegaDt);
            velVel = decay * (1f - omegaDt);
        }
    }

    /// <summary>Converts raw spring stiffness <c>k</c> and damping <c>c</c> (unit mass) into <c>(ω_n, ζ)</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryFromStiffnessDamping(float stiffness, float damping, out float omega, out float zeta)
    {
        if (!float.IsFinite(stiffness) || !float.IsFinite(damping) || stiffness <= 0f)
        {
            omega = 0f;
            zeta = 1f;
            return false;
        }

        omega = MathF.Sqrt(stiffness);
        zeta = MathF.Max(0f, damping) / (2f * omega);
        return true;
    }

    /// <summary>Steps a scalar spring defined by stiffness <c>k</c> and damping <c>c</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Step(ref float value, ref float velocity, float target, float stiffness, float damping, float dt)
    {
        if (dt <= 0f || !float.IsFinite(dt) || !TryFromStiffnessDamping(stiffness, damping, out var omega, out var zeta))
            return;

        ComputeTransition(omega, zeta, dt, out var pp, out var pv, out var vp, out var vv);
        var dx = value - target;
        var v = velocity;
        value = target + pp * dx + pv * v;
        velocity = vp * dx + vv * v;
    }

    /// <summary>Steps a 2D vector spring defined by stiffness <c>k</c> and damping <c>c</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Step(ref Vector2 value, ref Vector2 velocity, Vector2 target, float stiffness, float damping, float dt)
    {
        if (dt <= 0f || !float.IsFinite(dt) || !TryFromStiffnessDamping(stiffness, damping, out var omega, out var zeta))
            return;

        ComputeTransition(omega, zeta, dt, out var pp, out var pv, out var vp, out var vv);
        var dx = value - target;
        var v = velocity;
        value = target + dx * pp + v * pv;
        velocity = dx * vp + v * vv;
    }

    /// <summary>Steps a 3D vector spring defined by stiffness <c>k</c> and damping <c>c</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Step(ref Vector3 value, ref Vector3 velocity, Vector3 target, float stiffness, float damping, float dt)
    {
        if (dt <= 0f || !float.IsFinite(dt) || !TryFromStiffnessDamping(stiffness, damping, out var omega, out var zeta))
            return;

        ComputeTransition(omega, zeta, dt, out var pp, out var pv, out var vp, out var vv);
        var dx = value - target;
        var v = velocity;
        value = target + dx * pp + v * pv;
        velocity = dx * vp + v * vv;
    }

    /// <summary>Steps a scalar spring defined by angular frequency <paramref name="angularFrequency"/> and <paramref name="dampingRatio"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void StepDampingRatio(ref float value, ref float velocity, float target, float angularFrequency, float dampingRatio, float dt)
    {
        if (dt <= 0f || !float.IsFinite(dt) || angularFrequency <= 0f)
            return;

        ComputeTransition(angularFrequency, dampingRatio, dt, out var pp, out var pv, out var vp, out var vv);
        var dx = value - target;
        var v = velocity;
        value = target + pp * dx + pv * v;
        velocity = vp * dx + vv * v;
    }

    /// <summary>Steps a 3D vector spring defined by angular frequency and damping ratio.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void StepDampingRatio(ref Vector3 value, ref Vector3 velocity, Vector3 target, float angularFrequency, float dampingRatio, float dt)
    {
        if (dt <= 0f || !float.IsFinite(dt) || angularFrequency <= 0f)
            return;

        ComputeTransition(angularFrequency, dampingRatio, dt, out var pp, out var pv, out var vp, out var vv);
        var dx = value - target;
        var v = velocity;
        value = target + dx * pp + v * pv;
        velocity = dx * vp + v * vv;
    }

    /// <summary>
    /// Critically damped scalar smoothing with approximate convergence time <paramref name="smoothTimeSeconds"/>.
    /// Zero overshoot and unconditionally stable for any positive <paramref name="dt"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void StepCriticallyDamped(ref float value, ref float velocity, float target, float smoothTimeSeconds, float dt)
    {
        if (dt <= 0f || !float.IsFinite(dt))
            return;
        if (smoothTimeSeconds <= 1e-5f || !float.IsFinite(smoothTimeSeconds))
        {
            value = target;
            velocity = 0f;
            return;
        }

        var omega = 2f / smoothTimeSeconds;
        ComputeTransition(omega, 1f, dt, out var pp, out var pv, out var vp, out var vv);
        var dx = value - target;
        var v = velocity;
        value = target + pp * dx + pv * v;
        velocity = vp * dx + vv * v;
    }

    /// <summary>Critically damped 3D vector smoothing with zero overshoot.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void StepCriticallyDamped(ref Vector3 value, ref Vector3 velocity, Vector3 target, float smoothTimeSeconds, float dt)
    {
        if (dt <= 0f || !float.IsFinite(dt))
            return;
        if (smoothTimeSeconds <= 1e-5f || !float.IsFinite(smoothTimeSeconds))
        {
            value = target;
            velocity = Vector3.Zero;
            return;
        }

        var omega = 2f / smoothTimeSeconds;
        ComputeTransition(omega, 1f, dt, out var pp, out var pv, out var vp, out var vv);
        var dx = value - target;
        var v = velocity;
        value = target + dx * pp + v * pv;
        velocity = dx * vp + v * vv;
    }

    /// <summary>Critically damped angular smoothing along the shortest arc in radians.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void StepAngleCriticallyDamped(ref float angleRadians, ref float angularVelocity, float targetAngleRadians, float smoothTimeSeconds, float dt)
    {
        if (dt <= 0f || !float.IsFinite(dt))
            return;

        var delta = targetAngleRadians - angleRadians;
        var wrappedDelta = MathF.Atan2(MathF.Sin(delta), MathF.Cos(delta));
        var unwrappedTarget = angleRadians + wrappedDelta;
        StepCriticallyDamped(ref angleRadians, ref angularVelocity, unwrappedTarget, smoothTimeSeconds, dt);
    }
}
