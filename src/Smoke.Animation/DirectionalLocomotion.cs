using System.Numerics;

namespace Smoke.Animation;

/// <summary>Per-character state of a <see cref="DirectionalLocomotion"/>.</summary>
/// <param name="Phase">The normalized cycle position of the moving clips, in [0, 1).</param>
/// <param name="StationaryTime">The clip time of the idle, in seconds.</param>
/// <param name="Velocity">The smoothed velocity that selects the blend: X to the character's left and Y forward, in model units per second.</param>
public record struct DirectionalLocomotionState(float Phase, float StationaryTime, Vector2 Velocity);

/// <summary>Movement in any direction while the character faces another, made of one speed blend per direction.</summary>
/// <remarks>
/// <para>
/// Diagonals need no clips of their own. Two directions are mixed so that their weighted strides add up to the velocity, which keeps
/// the planted feet on the ground.
/// </para>
/// <para>
/// All clips share one phase. Author them with the same foot landing at the same normalized time.
/// Advance and evaluation do not allocate. They are thread-safe with one <see cref="LocomotionWorkspace"/> per thread.
/// </para>
/// </remarks>
public sealed class DirectionalLocomotion
{
    private readonly AnimationClip _idle;

    /// <param name="forward">Clips that move toward +Z, the front of the model. Its response time smooths the velocity.</param>
    /// <param name="back">Clips that move toward -Z.</param>
    /// <param name="left">Clips that move toward +X, which is the left of a character that looks along +Z.</param>
    /// <param name="right">Clips that move toward -X.</param>
    /// <exception cref="ArgumentException">The blends have different skeletons, or do not start with the same stationary clip.</exception>
    public DirectionalLocomotion(LocomotionBlend forward, LocomotionBlend back, LocomotionBlend left, LocomotionBlend right)
    {
        ArgumentNullException.ThrowIfNull(forward);
        _idle = forward.Clips[0].Clip;
        foreach (var blend in (ReadOnlySpan<LocomotionBlend>)[forward, back, left, right])
        {
            ArgumentNullException.ThrowIfNull(blend);
            if (!ReferenceEquals(blend.Skeleton, forward.Skeleton))
                throw new ArgumentException("The four directions need the same skeleton.");
            if (!blend.Clips[0].IsStationary || !ReferenceEquals(blend.Clips[0].Clip, _idle) || blend.Clips.Length == 1)
                throw new ArgumentException("Each direction needs the same stationary first clip, followed by a moving one.");
        }
        Forward = forward;
        Back = back;
        Left = left;
        Right = right;
    }

    public LocomotionBlend Forward { get; }
    public LocomotionBlend Back { get; }
    public LocomotionBlend Left { get; }
    public LocomotionBlend Right { get; }

    /// <summary>Advances one character that moves at <paramref name="velocity"/>: X to its left and Y forward, in model units per second.</summary>
    public void Advance(ref DirectionalLocomotionState state, Vector2 velocity, float deltaSeconds)
    {
        if (!(float.IsFinite(velocity.X) && float.IsFinite(velocity.Y)))
            throw new ArgumentOutOfRangeException(nameof(velocity), "The velocity must be finite.");
        if (!(float.IsFinite(deltaSeconds) && deltaSeconds >= 0f))
            throw new ArgumentOutOfRangeException(nameof(deltaSeconds), "The time step must be non-negative and finite.");
        state.Velocity = Forward.SpeedResponseTime > 0f
            ? Vector2.Lerp(state.Velocity, velocity, 1f - MathF.Exp(-deltaSeconds / Forward.SpeedResponseTime))
            : velocity;
        Select(in state, out _, out _, out _, out _, out var cadence);
        var phase = state.Phase + cadence * deltaSeconds;
        phase -= MathF.Floor(phase);
        state.Phase = phase >= 1f ? 0f : phase;
        state.StationaryTime = _idle.WrapTime(state.StationaryTime + deltaSeconds);
    }

    /// <summary>Samples the clips of up to two directions and writes the blended local pose.</summary>
    public void EvaluateLocalPose(in DirectionalLocomotionState state, Span<JointTransform> localPose, LocomotionWorkspace workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        Select(in state, out var main, out var side, out var sideWeight, out var speed, out _);
        var shared = new LocomotionBlendState(state.Phase, state.StationaryTime, speed);
        if (sideWeight >= 1f)
        {
            side.EvaluateLocalPose(in shared, localPose, workspace);
            return;
        }
        main.EvaluateLocalPose(in shared, localPose, workspace);
        if (sideWeight <= 0f)
            return;
        side.EvaluateLocalPose(in shared, workspace.LocalPose, workspace);
        PoseBlend.Lerp(localPose, workspace.LocalPose, sideWeight, localPose);
    }

    private void Select(in DirectionalLocomotionState state, out LocomotionBlend main, out LocomotionBlend side, out float sideWeight, out float speed, out float cadence)
    {
        var (lateral, forward) = (state.Velocity.X, state.Velocity.Y);
        main = forward >= 0f ? Forward : Back;
        side = lateral >= 0f ? Left : Right;
        speed = MathF.Abs(lateral) + MathF.Abs(forward);
        // With one shared phase, each clip moves the feet by its weight times its stride. These weights and this cadence
        // make that equal to each component of the velocity, whatever the strides are.
        var mainCadence = Cadence(main, MathF.Abs(forward), speed);
        var sideCadence = Cadence(side, MathF.Abs(lateral), speed);
        cadence = mainCadence + sideCadence;
        sideWeight = cadence > 0f ? sideCadence / cadence : 0f;

        static float Cadence(LocomotionBlend blend, float component, float speed)
        {
            var (syncedSpeed, stride) = blend.GetCycle(speed);
            return stride > 0f ? component * (syncedSpeed / speed) / stride : 0f;
        }
    }
}
