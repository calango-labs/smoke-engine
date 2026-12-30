using System.Numerics;

namespace Smoke.Animation;

/// <summary>
/// Allocation-free estimator for world-space linear and angular velocities of articulated body frames
/// across animation steps, supporting animation-to-ragdoll handoff without velocity loss or double-counting.
/// </summary>
public sealed class PoseVelocityEstimator
{
    private readonly RagdollWorldPose[] _previousPoses;
    private readonly Vector3[] _linearVelocities;
    private readonly Vector3[] _angularVelocities;

    public PoseVelocityEstimator(int bodyCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bodyCount);
        _previousPoses = new RagdollWorldPose[bodyCount];
        _linearVelocities = new Vector3[bodyCount];
        _angularVelocities = new Vector3[bodyCount];
    }

    public int BodyCount => _previousPoses.Length;
    public bool HasHistory { get; private set; }
    public ReadOnlySpan<Vector3> LinearVelocities => _linearVelocities;
    public ReadOnlySpan<Vector3> AngularVelocities => _angularVelocities;

    /// <summary>Clears pose history and zeroes estimated velocities (use on teleport, spawn, or pool reuse).</summary>
    public void Reset()
    {
        HasHistory = false;
        Array.Clear(_previousPoses);
        Array.Clear(_linearVelocities);
        Array.Clear(_angularVelocities);
    }

    /// <summary>
    /// Records the latest world-space body poses sampled on a fixed simulation step and updates linear and angular
    /// velocity estimates. When no prior sample exists, <paramref name="deltaSeconds"/> is too small, or any body
    /// jumps farther than <paramref name="teleportDistanceThreshold"/>, velocities are safely zeroed.
    /// </summary>
    public void Observe(
        ReadOnlySpan<RagdollWorldPose> currentBodies,
        float deltaSeconds,
        float maxLinearSpeed = float.PositiveInfinity,
        float maxAngularSpeed = float.PositiveInfinity,
        float teleportDistanceThreshold = float.PositiveInfinity)
    {
        if (currentBodies.Length < _previousPoses.Length)
            throw new ArgumentException($"Expected at least {_previousPoses.Length} body poses.", nameof(currentBodies));
        if (!float.IsFinite(deltaSeconds) || deltaSeconds < 0f)
            throw new ArgumentOutOfRangeException(nameof(deltaSeconds), "Delta time must be finite and non-negative.");
        if (float.IsNaN(maxLinearSpeed) || maxLinearSpeed < 0f)
            throw new ArgumentOutOfRangeException(nameof(maxLinearSpeed));
        if (float.IsNaN(maxAngularSpeed) || maxAngularSpeed < 0f)
            throw new ArgumentOutOfRangeException(nameof(maxAngularSpeed));
        if (float.IsNaN(teleportDistanceThreshold) || teleportDistanceThreshold <= 0f)
            throw new ArgumentOutOfRangeException(nameof(teleportDistanceThreshold));

        var count = _previousPoses.Length;
        var teleported = false;
        if (HasHistory && float.IsFinite(teleportDistanceThreshold))
        {
            var maxDistSq = teleportDistanceThreshold * teleportDistanceThreshold;
            for (var i = 0; i < count; i++)
            {
                if (Vector3.DistanceSquared(_previousPoses[i].Position, currentBodies[i].Position) > maxDistSq)
                {
                    teleported = true;
                    break;
                }
            }
        }

        if (HasHistory && !teleported && deltaSeconds > 1e-5f)
        {
            ComputeBodyVelocities(
                _previousPoses,
                currentBodies[..count],
                deltaSeconds,
                _linearVelocities,
                _angularVelocities,
                maxLinearSpeed,
                maxAngularSpeed);
        }
        else
        {
            Array.Clear(_linearVelocities);
            Array.Clear(_angularVelocities);
        }

        currentBodies[..count].CopyTo(_previousPoses);
        HasHistory = true;
    }

    /// <summary>
    /// Computes per-body world linear and angular velocities between <paramref name="previousBodies"/> and
    /// <paramref name="currentBodies"/> separated by <paramref name="deltaSeconds"/>. Handles <c>q</c>/<c>-q</c>
    /// hemisphere equivalence, near-180-degree rotations, zero/tiny timesteps, and non-finite inputs safely.
    /// </summary>
    public static void ComputeBodyVelocities(
        ReadOnlySpan<RagdollWorldPose> previousBodies,
        ReadOnlySpan<RagdollWorldPose> currentBodies,
        float deltaSeconds,
        Span<Vector3> linearVelocities,
        Span<Vector3> angularVelocities,
        float maxLinearSpeed = float.PositiveInfinity,
        float maxAngularSpeed = float.PositiveInfinity)
    {
        var count = currentBodies.Length;
        if (previousBodies.Length < count)
            throw new ArgumentException($"Expected at least {count} previous body poses.", nameof(previousBodies));
        if (linearVelocities.Length < count)
            throw new ArgumentException($"Expected at least {count} linear velocity slots.", nameof(linearVelocities));
        if (angularVelocities.Length < count)
            throw new ArgumentException($"Expected at least {count} angular velocity slots.", nameof(angularVelocities));
        if (!float.IsFinite(deltaSeconds) || deltaSeconds < 0f)
            throw new ArgumentOutOfRangeException(nameof(deltaSeconds), "Delta time must be finite and non-negative.");
        if (float.IsNaN(maxLinearSpeed) || maxLinearSpeed < 0f)
            throw new ArgumentOutOfRangeException(nameof(maxLinearSpeed));
        if (float.IsNaN(maxAngularSpeed) || maxAngularSpeed < 0f)
            throw new ArgumentOutOfRangeException(nameof(maxAngularSpeed));

        if (deltaSeconds <= 1e-5f || !float.IsFinite(1f / deltaSeconds))
        {
            linearVelocities[..count].Clear();
            angularVelocities[..count].Clear();
            return;
        }

        var invDt = 1f / deltaSeconds;
        for (var i = 0; i < count; i++)
        {
            var prev = previousBodies[i];
            var cur = currentBodies[i];

            if (!IsFinite(prev.Position) || !IsFinite(cur.Position) ||
                !IsValidQuaternion(prev.Orientation) || !IsValidQuaternion(cur.Orientation))
            {
                linearVelocities[i] = Vector3.Zero;
                angularVelocities[i] = Vector3.Zero;
                continue;
            }

            var lin = (cur.Position - prev.Position) * invDt;
            linearVelocities[i] = ClampMagnitude(lin, maxLinearSpeed);

            var prevQ = Quaternion.Normalize(prev.Orientation);
            var curQ = Quaternion.Normalize(cur.Orientation);
            if (Quaternion.Dot(prevQ, curQ) < 0f)
                curQ = -curQ;

            // System.Numerics row-vector / Hamilton convention: q_cur = q_delta * q_prev.
            var deltaQ = Quaternion.Normalize(curQ * Quaternion.Conjugate(prevQ));
            var ang = RotationVector(deltaQ) * invDt;
            angularVelocities[i] = ClampMagnitude(ang, maxAngularSpeed);
        }
    }

    /// <summary>
    /// Computes rigid-body world velocities for bodies attached to a moving/rotating actor using
    /// <c>vBody = actorLinearVelocity + cross(actorAngularVelocity, bodyPos - actorWorldPosition)</c>.
    /// Use when no per-joint pose history is available (never add on top of world-space pose differences).
    /// </summary>
    public static void ComputeRigidActorBodyVelocities(
        Vector3 actorWorldPosition,
        Vector3 actorLinearVelocity,
        Vector3 actorAngularVelocity,
        ReadOnlySpan<RagdollWorldPose> bodyWorldPoses,
        Span<Vector3> linearVelocities,
        Span<Vector3> angularVelocities)
    {
        if (!IsFinite(actorWorldPosition) || !IsFinite(actorLinearVelocity) || !IsFinite(actorAngularVelocity))
            throw new ArgumentException("Actor position and velocities must be finite.");
        var count = bodyWorldPoses.Length;
        if (linearVelocities.Length < count)
            throw new ArgumentException($"Expected at least {count} linear velocity slots.", nameof(linearVelocities));
        if (angularVelocities.Length < count)
            throw new ArgumentException($"Expected at least {count} angular velocity slots.", nameof(angularVelocities));

        for (var i = 0; i < count; i++)
        {
            var pos = bodyWorldPoses[i].Position;
            if (!IsFinite(pos))
            {
                linearVelocities[i] = Vector3.Zero;
                angularVelocities[i] = Vector3.Zero;
                continue;
            }
            var offset = pos - actorWorldPosition;
            linearVelocities[i] = actorLinearVelocity + Vector3.Cross(actorAngularVelocity, offset);
            angularVelocities[i] = actorAngularVelocity;
        }
    }

    private static Vector3 RotationVector(Quaternion q)
    {
        if (q.W < 0f)
            q = new Quaternion(-q.X, -q.Y, -q.Z, -q.W);
        var imag = new Vector3(q.X, q.Y, q.Z);
        var sinHalf = imag.Length();
        if (sinHalf <= 1e-6f)
            return imag * 2f;
        var angle = 2f * MathF.Atan2(sinHalf, Math.Clamp(q.W, -1f, 1f));
        return imag * (angle / sinHalf);
    }

    private static Vector3 ClampMagnitude(Vector3 v, float maxLength)
    {
        var lenSq = v.LengthSquared();
        if (!float.IsFinite(lenSq))
            return Vector3.Zero;
        if (!float.IsFinite(maxLength) || lenSq <= maxLength * maxLength)
            return v;
        if (maxLength <= 0f)
            return Vector3.Zero;
        return v * (maxLength / MathF.Sqrt(lenSq));
    }

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static bool IsValidQuaternion(Quaternion q)
    {
        var lenSq = q.LengthSquared();
        return float.IsFinite(lenSq) && lenSq > 1e-8f;
    }
}
