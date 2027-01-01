using Smoke.Animation;
using Smoke.Audio;
using Smoke.Graphics.Abstractions;
using Smoke.Mathematics;
using Smoke.Navigation;
using Smoke.Physics;
using Smoke.UI;
using System.Buffers;
using System.Numerics;
using System.Text.Json;

namespace Smoke.Inspection;

// ---- 1. Physics ----

public sealed record PhysicsBodyInspection(
    string EntityId,
    bool Available,
    string? UnavailableReason,
    string? ShapeKind,
    Vector3? Position,
    BoundingBox3? CollisionBounds,
    string? CollisionLayer,
    string? CollisionMask,
    bool IsTrigger,
    bool? IsGrounded = null,
    Vector3? GroundNormal = null,
    float? CapsuleHeight = null,
    float? CapsuleRadius = null);

public sealed record PhysicsSubsystemInspection(
    bool Available,
    string? UnavailableReason,
    IReadOnlyList<PhysicsBodyInspection> Bodies);

public static class PhysicsInspectionProvider
{
    public static PhysicsSubsystemInspection Unavailable(string reason) =>
        new(false, reason, []);

    public static PhysicsSubsystemInspection Capture(
        PhysicsWorld? world,
        IReadOnlyList<(string EntityId, PhysicsBodyId BodyId)>? bodies = null,
        IReadOnlyList<(string EntityId, CharacterController Character)>? characters = null)
    {
        if (world is null)
            return Unavailable("PhysicsWorld provider was not supplied.");

        var results = new List<PhysicsBodyInspection>((bodies?.Count ?? 0) + (characters?.Count ?? 0));

        if (bodies is not null)
        {
            for (var i = 0; i < bodies.Count; i++)
            {
                var (id, bodyId) = bodies[i];
                if (world.TryGetBodyInfo(bodyId, out var info))
                {
                    results.Add(new PhysicsBodyInspection(
                        EntityId: id,
                        Available: true,
                        UnavailableReason: null,
                        ShapeKind: info.ShapeKind,
                        Position: info.Position,
                        CollisionBounds: new BoundingBox3(info.BoundsMin, info.BoundsMax),
                        CollisionLayer: info.Layer.ToString(),
                        CollisionMask: info.Mask.ToString(),
                        IsTrigger: info.IsTrigger));
                }
                else
                {
                    results.Add(new PhysicsBodyInspection(
                        EntityId: id,
                        Available: false,
                        UnavailableReason: "Physics body handle is not active in the inspected world.",
                        ShapeKind: null,
                        Position: null,
                        CollisionBounds: null,
                        CollisionLayer: null,
                        CollisionMask: null,
                        IsTrigger: false));
                }
            }
        }

        if (characters is not null)
        {
            for (var i = 0; i < characters.Count; i++)
            {
                var (id, character) = characters[i];
                var state = character.State;
                var radius = character.Settings.Radius;
                var height = character.Height;
                var feet = state.Position;
                var bounds = new BoundingBox3(
                    new Vector3(feet.X - radius, feet.Y, feet.Z - radius),
                    new Vector3(feet.X + radius, feet.Y + height, feet.Z + radius));
                results.Add(new PhysicsBodyInspection(
                    EntityId: id,
                    Available: true,
                    UnavailableReason: null,
                    ShapeKind: "capsule",
                    Position: feet + Vector3.UnitY * (height * 0.5f),
                    CollisionBounds: bounds,
                    CollisionLayer: Smoke.Physics.CollisionLayer.Character.ToString(),
                    CollisionMask: CollisionFilter.DefaultCharacter.Mask.ToString(),
                    IsTrigger: false,
                    IsGrounded: state.IsGrounded,
                    GroundNormal: state.GroundNormal,
                    CapsuleHeight: height,
                    CapsuleRadius: radius));
            }
        }

        results.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.EntityId, b.EntityId));
        return new PhysicsSubsystemInspection(true, null, results);
    }
}

// ---- 2. Camera Line-of-Sight & Visibility Evidence ----

public enum LineOfSightStatus
{
    Unavailable,
    Clear,
    Obstructed
}

public sealed record CameraSightlineInspection(
    string EntityId,
    LineOfSightStatus LineOfSight,
    string? UnavailableReason,
    Vector3 Origin,
    IReadOnlyList<Vector3> SampledTargetPoints,
    float? BlockerDistance,
    Vector3? BlockerHitPoint,
    string? BlockerLayer,
    bool PixelEvidenceAvailable = false,
    string PixelEvidenceNote = "Physical raycast alone does not prove full rasterized pixel occlusion.");

public static class CameraVisibilityInspector
{
    public static CameraSightlineInspection EvaluateLineOfSight(
        string entityId,
        PhysicsWorld? world,
        Vector3 cameraEye,
        IReadOnlyList<Vector3> targetSamplePoints,
        CollisionLayer layerMask = CollisionLayer.All & ~CollisionLayer.Trigger,
        CharacterController? ignoredCharacter = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entityId);
        ArgumentNullException.ThrowIfNull(targetSamplePoints);

        if (world is null)
        {
            return new CameraSightlineInspection(
                entityId,
                LineOfSightStatus.Unavailable,
                "PhysicsWorld provider was not supplied for physical line-of-sight queries.",
                cameraEye,
                [.. targetSamplePoints],
                null,
                null,
                null);
        }

        if (targetSamplePoints.Count == 0)
        {
            return new CameraSightlineInspection(
                entityId,
                LineOfSightStatus.Unavailable,
                "No target sample points were provided.",
                cameraEye,
                [],
                null,
                null,
                null);
        }

        float? closestBlockerDist = null;
        Vector3? closestBlockerPoint = null;
        string? closestBlockerLayer = null;
        var anyClear = false;

        for (var i = 0; i < targetSamplePoints.Count; i++)
        {
            var target = targetSamplePoints[i];
            var delta = target - cameraEye;
            var dist = delta.Length();
            if (dist <= 1e-5f)
            {
                anyClear = true;
                continue;
            }

            if (world.Raycast(cameraEye, delta / dist, dist - 1e-3f, layerMask, ignoredCharacter, out var hit))
            {
                if (closestBlockerDist is null || hit.Distance < closestBlockerDist.Value)
                {
                    closestBlockerDist = hit.Distance;
                    closestBlockerPoint = hit.Position;
                    closestBlockerLayer = hit.Layer.ToString();
                }
            }
            else
            {
                anyClear = true;
            }
        }

        return new CameraSightlineInspection(
            entityId,
            anyClear ? LineOfSightStatus.Clear : LineOfSightStatus.Obstructed,
            null,
            cameraEye,
            [.. targetSamplePoints],
            closestBlockerDist,
            closestBlockerPoint,
            closestBlockerLayer);
    }
}

// ---- 3. Navigation ----

public enum NavigationInspectionStatus
{
    Unavailable,
    EmptyWorld,
    Complete,
    Partial,
    NoPath,
    Truncated,
    BudgetExhausted,
    StartProjectionFailed,
    GoalProjectionFailed
}

public sealed record NavigationRouteInspection(
    string Id,
    NavigationInspectionStatus Status,
    string? UnavailableReason,
    NavMeshPathStatus? PlanStatus,
    NavMeshPathFlags PlanFlags,
    Vector3 Origin,
    Vector3 Target,
    float ProjectionTolerance,
    Vector3? ProjectedOrigin,
    Vector3? ProjectedTarget,
    int WaypointCount,
    int MaxWaypoints,
    int VisitedNodes,
    float? WaypointPathLengthMeters)
{
    /// <summary>Euclidean distance between <see cref="Origin"/> and <see cref="ProjectedOrigin"/>, when projected.</summary>
    public float? OriginDeviation => ProjectedOrigin is { } projected ? Vector3.Distance(Origin, projected) : null;

    /// <summary>Euclidean distance between <see cref="Target"/> and <see cref="ProjectedTarget"/>, when projected.</summary>
    public float? TargetDeviation => ProjectedTarget is { } projected ? Vector3.Distance(Target, projected) : null;

    /// <summary>True when the route satisfies both the navigation contract and the caller's projection tolerance.</summary>
    public bool IsComplete => Status == NavigationInspectionStatus.Complete;

    /// <summary>True when the polygon corridor reached the projected goal polygon.</summary>
    public bool ReachedGoalPolygon => (PlanFlags & NavMeshPathFlags.ReachedGoalPolygon) != 0;

    /// <summary>True when the last written waypoint is the terminal point of the planned corridor.</summary>
    public bool ContainsTerminalPoint => (PlanFlags & NavMeshPathFlags.ContainsTerminalPoint) != 0;

    /// <summary>True when the query terminated due to an iteration or buffer limit rather than proven unreachability.</summary>
    public bool IsResourceLimited => Status is NavigationInspectionStatus.BudgetExhausted or NavigationInspectionStatus.Truncated;

    /// <summary>Total path length in metres when <see cref="IsComplete"/> is true; otherwise <see langword="null"/>.</summary>
    public float? CompletePathLengthMeters => IsComplete ? WaypointPathLengthMeters : null;

    /// <summary>Prefix length in metres when waypoints were produced for a non-complete route; otherwise <see langword="null"/>.</summary>
    public float? PartialPrefixLengthMeters => !IsComplete && WaypointCount > 0 ? WaypointPathLengthMeters : null;

    /// <summary>Machine-readable reason explaining why the route is not complete, or <see langword="null"/> when complete.</summary>
    public string? IncompletenessReason => Status switch
    {
        NavigationInspectionStatus.Complete => null,
        NavigationInspectionStatus.Unavailable => "provider_unavailable",
        NavigationInspectionStatus.EmptyWorld => "empty_world",
        NavigationInspectionStatus.StartProjectionFailed =>
            PlanStatus == NavMeshPathStatus.StartProjectionFailed ? "start_projection_failed" : "start_projection_out_of_tolerance",
        NavigationInspectionStatus.GoalProjectionFailed =>
            PlanStatus == NavMeshPathStatus.GoalProjectionFailed ? "goal_projection_failed" : "goal_projection_out_of_tolerance",
        NavigationInspectionStatus.BudgetExhausted => "iteration_budget_exhausted",
        NavigationInspectionStatus.Truncated =>
            (PlanFlags & NavMeshPathFlags.CorridorTruncated) != 0 ? "corridor_truncated" :
            (PlanFlags & NavMeshPathFlags.InternalBufferTooSmall) != 0 ? "internal_buffer_too_small" :
            (PlanFlags & NavMeshPathFlags.DestinationBufferTooSmall) != 0 ? "destination_buffer_too_small" :
            "truncated",
        NavigationInspectionStatus.NoPath => "no_path",
        NavigationInspectionStatus.Partial => "corridor_partial",
        _ => "unknown"
    };
}

public sealed record NavigationSubsystemInspection(
    bool Available,
    string? UnavailableReason,
    IReadOnlyList<NavigationRouteInspection> Routes);

public static class NavigationInspectionProvider
{
    private const int StackAllocWaypointLimit = 256;

    public static NavigationSubsystemInspection Unavailable(string reason) =>
        new(false, reason, []);

    public static NavigationRouteInspection QueryRoute(
        string id,
        NavMeshQuery? query,
        Vector3 origin,
        Vector3 target,
        float projectionTolerance = 1.0f,
        NavMeshFilterConfig? filter = null,
        int maxWaypoints = 256)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (!float.IsFinite(projectionTolerance) || projectionTolerance <= 0f)
            throw new ArgumentOutOfRangeException(nameof(projectionTolerance), projectionTolerance, "Projection tolerance must be finite and positive.");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxWaypoints);
        if (!float.IsFinite(origin.X) || !float.IsFinite(origin.Y) || !float.IsFinite(origin.Z))
            throw new ArgumentOutOfRangeException(nameof(origin), "Origin coordinates must be finite.");
        if (!float.IsFinite(target.X) || !float.IsFinite(target.Y) || !float.IsFinite(target.Z))
            throw new ArgumentOutOfRangeException(nameof(target), "Target coordinates must be finite.");

        if (query is null)
        {
            return new NavigationRouteInspection(
                Id: id,
                Status: NavigationInspectionStatus.Unavailable,
                UnavailableReason: "NavMeshQuery provider was not supplied.",
                PlanStatus: null,
                PlanFlags: NavMeshPathFlags.None,
                Origin: origin,
                Target: target,
                ProjectionTolerance: projectionTolerance,
                ProjectedOrigin: null,
                ProjectedTarget: null,
                WaypointCount: 0,
                MaxWaypoints: maxWaypoints,
                VisitedNodes: 0,
                WaypointPathLengthMeters: null);
        }

        var extents = new Vector3(projectionTolerance);
        Vector3[]? rented = null;
        Span<Vector3> buffer = maxWaypoints <= StackAllocWaypointLimit
            ? stackalloc Vector3[maxWaypoints]
            : (rented = ArrayPool<Vector3>.Shared.Rent(maxWaypoints)).AsSpan(0, maxWaypoints);

        try
        {
            var result = query.PlanPath(origin, target, buffer, extents, in filter);
            float? length = null;
            if (result.Count > 0)
            {
                var sum = 0f;
                for (var i = 1; i < result.Count; i++)
                    sum += Vector3.Distance(buffer[i - 1], buffer[i]);
                length = sum;
            }

            var status = ClassifyStatus(result, origin, target, projectionTolerance);
            string? unavailableReason = status == NavigationInspectionStatus.EmptyWorld
                ? "Navigation world has no walkable polygons."
                : null;

            return new NavigationRouteInspection(
                Id: id,
                Status: status,
                UnavailableReason: unavailableReason,
                PlanStatus: result.Status,
                PlanFlags: result.Flags,
                Origin: origin,
                Target: target,
                ProjectionTolerance: projectionTolerance,
                ProjectedOrigin: result.ProjectedStart,
                ProjectedTarget: result.ProjectedGoal,
                WaypointCount: result.Count,
                MaxWaypoints: maxWaypoints,
                VisitedNodes: result.VisitedNodes,
                WaypointPathLengthMeters: length);
        }
        finally
        {
            if (rented is not null)
                ArrayPool<Vector3>.Shared.Return(rented);
        }
    }

    private static NavigationInspectionStatus ClassifyStatus(
        in NavMeshPathResult result,
        Vector3 origin,
        Vector3 target,
        float projectionTolerance)
    {
        if (result.Status == NavMeshPathStatus.EmptyWorld)
            return NavigationInspectionStatus.EmptyWorld;

        if (result.Status == NavMeshPathStatus.StartProjectionFailed ||
            result.ProjectedStart is not { } projectedOrigin ||
            Vector3.Distance(origin, projectedOrigin) > projectionTolerance)
        {
            return NavigationInspectionStatus.StartProjectionFailed;
        }

        if (result.Status == NavMeshPathStatus.GoalProjectionFailed ||
            result.ProjectedGoal is not { } projectedTarget ||
            Vector3.Distance(target, projectedTarget) > projectionTolerance)
        {
            return NavigationInspectionStatus.GoalProjectionFailed;
        }

        if (result.IsComplete)
            return NavigationInspectionStatus.Complete;

        if (result.IterationBudgetExhausted)
            return NavigationInspectionStatus.BudgetExhausted;

        if (result.CorridorTruncated)
            return NavigationInspectionStatus.Truncated;

        if (result.ReachedGoalPolygon && (result.DestinationBufferTooSmall || result.InternalBufferTooSmall))
            return NavigationInspectionStatus.Truncated;

        if (result.Status == NavMeshPathStatus.NoPath)
            return NavigationInspectionStatus.NoPath;

        return NavigationInspectionStatus.Partial;
    }

    internal static string FormatInspectionStatus(NavigationInspectionStatus status) => status switch
    {
        NavigationInspectionStatus.Unavailable => "unavailable",
        NavigationInspectionStatus.EmptyWorld => "empty_world",
        NavigationInspectionStatus.Complete => "complete",
        NavigationInspectionStatus.Partial => "partial",
        NavigationInspectionStatus.NoPath => "no_path",
        NavigationInspectionStatus.Truncated => "truncated",
        NavigationInspectionStatus.BudgetExhausted => "budget_exhausted",
        NavigationInspectionStatus.StartProjectionFailed => "start_projection_failed",
        NavigationInspectionStatus.GoalProjectionFailed => "goal_projection_failed",
        _ => throw new InvalidOperationException($"Unsupported navigation inspection status: {status}.")
    };

    internal static string FormatPlanStatus(NavMeshPathStatus status) => status switch
    {
        NavMeshPathStatus.EmptyWorld => "empty_world",
        NavMeshPathStatus.DestinationEmpty => "destination_empty",
        NavMeshPathStatus.StartProjectionFailed => "start_projection_failed",
        NavMeshPathStatus.GoalProjectionFailed => "goal_projection_failed",
        NavMeshPathStatus.NoPath => "no_path",
        NavMeshPathStatus.Complete => "complete",
        NavMeshPathStatus.Partial => "partial",
        _ => throw new InvalidOperationException($"Unsupported navigation path status: {status}.")
    };

    internal static void WritePlanFlagsArray(Utf8JsonWriter writer, NavMeshPathFlags flags)
    {
        writer.WriteStartArray("planFlags");
        if ((flags & NavMeshPathFlags.CorridorPartial) != 0) writer.WriteStringValue("corridor_partial");
        if ((flags & NavMeshPathFlags.IterationBudgetExhausted) != 0) writer.WriteStringValue("iteration_budget_exhausted");
        if ((flags & NavMeshPathFlags.CorridorTruncated) != 0) writer.WriteStringValue("corridor_truncated");
        if ((flags & NavMeshPathFlags.DestinationBufferTooSmall) != 0) writer.WriteStringValue("destination_buffer_too_small");
        if ((flags & NavMeshPathFlags.InternalBufferTooSmall) != 0) writer.WriteStringValue("internal_buffer_too_small");
        if ((flags & NavMeshPathFlags.ReachedGoalPolygon) != 0) writer.WriteStringValue("reached_goal_polygon");
        if ((flags & NavMeshPathFlags.ContainsTerminalPoint) != 0) writer.WriteStringValue("contains_terminal_point");
        writer.WriteEndArray();
    }

    internal static string FormatPlanFlagsString(NavMeshPathFlags flags)
    {
        if (flags == NavMeshPathFlags.None)
            return "none";

        var parts = new List<string>(7);
        if ((flags & NavMeshPathFlags.CorridorPartial) != 0) parts.Add("corridor_partial");
        if ((flags & NavMeshPathFlags.IterationBudgetExhausted) != 0) parts.Add("iteration_budget_exhausted");
        if ((flags & NavMeshPathFlags.CorridorTruncated) != 0) parts.Add("corridor_truncated");
        if ((flags & NavMeshPathFlags.DestinationBufferTooSmall) != 0) parts.Add("destination_buffer_too_small");
        if ((flags & NavMeshPathFlags.InternalBufferTooSmall) != 0) parts.Add("internal_buffer_too_small");
        if ((flags & NavMeshPathFlags.ReachedGoalPolygon) != 0) parts.Add("reached_goal_polygon");
        if ((flags & NavMeshPathFlags.ContainsTerminalPoint) != 0) parts.Add("contains_terminal_point");
        return string.Join(",", parts);
    }
}

// ---- 4. Animation ----

public sealed record AnimationJointInspection(
    string JointName,
    int JointIndex,
    Vector3 LocalTranslation,
    Quaternion LocalRotation,
    Vector3 WorldPosition,
    Quaternion WorldRotation);

public sealed record AnimationEntityInspection(
    string EntityId,
    bool Available,
    string? UnavailableReason,
    string? ClipName,
    float? ClipTimeSeconds,
    bool InTransition,
    string? TransitionTargetClip,
    float? TransitionWeight,
    IReadOnlyList<AnimationJointInspection> Joints);

public sealed record AnimationSubsystemInspection(
    bool Available,
    string? UnavailableReason,
    IReadOnlyList<AnimationEntityInspection> Entities);

public static class AnimationInspectionProvider
{
    public static AnimationSubsystemInspection Unavailable(string reason) =>
        new(false, reason, []);

    /// <summary>
    /// Captures already-evaluated local and model joint transforms without triggering extra animation evaluation.
    /// </summary>
    public static AnimationEntityInspection CaptureFromEvaluatedPose(
        string entityId,
        Skeleton? skeleton,
        ReadOnlySpan<JointTransform> localPose,
        ReadOnlySpan<Matrix4x4> modelTransforms,
        Matrix4x4 entityWorldMatrix,
        string? clipName,
        float clipTimeSeconds,
        IReadOnlyList<string> selectedJointNames,
        bool inTransition = false,
        string? transitionTargetClip = null,
        float? transitionWeight = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entityId);
        if (skeleton is null || localPose.Length != skeleton.JointCount || modelTransforms.Length != skeleton.JointCount)
        {
            return new AnimationEntityInspection(
                entityId, false, "Skeleton or evaluated pose buffers are unavailable or mismatched.",
                clipName, clipTimeSeconds, inTransition, transitionTargetClip, transitionWeight, []);
        }

        var joints = new List<AnimationJointInspection>(selectedJointNames.Count);
        for (var i = 0; i < selectedJointNames.Count; i++)
        {
            var name = selectedJointNames[i];
            var index = skeleton.IndexOf(name);
            if (index < 0)
                continue;

            var local = localPose[index];
            var worldMatrix = modelTransforms[index] * entityWorldMatrix;
            Matrix4x4.Decompose(worldMatrix, out _, out var worldRot, out var worldPos);
            joints.Add(new AnimationJointInspection(
                name,
                index,
                local.Translation,
                local.Rotation,
                worldPos,
                worldRot));
        }

        joints.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.JointName, b.JointName));
        return new AnimationEntityInspection(
            entityId, true, null,
            clipName, clipTimeSeconds, inTransition, transitionTargetClip, transitionWeight, joints);
    }
}

// ---- 5. Materials, Textures, Lights & Shadows ----

public enum ResourceLoadState
{
    Unavailable,
    Loaded,
    Fallback,
    Missing
}

public sealed record TextureResourceInspection(
    string Id,
    ResourceLoadState State,
    int? Width,
    int? Height,
    bool IsFallback,
    string? Detail = null);

public sealed record MaterialResourceInspection(
    string Id,
    ResourceLoadState State,
    bool UsesFallbackTexture,
    string? BaseColorTextureId = null,
    string? Detail = null);

public sealed record ShadowStateInspection(
    bool ShadowsEnabled,
    int CascadeCount,
    float ShadowDistance);

public sealed record RenderingResourcesInspection(
    bool Available,
    string? UnavailableReason,
    DirectionalLight? PrimaryLight,
    int LocalLightCount,
    ShadowStateInspection? Shadows,
    IReadOnlyList<MaterialResourceInspection> Materials,
    IReadOnlyList<TextureResourceInspection> Textures);

public static class RenderingInspectionProvider
{
    public static RenderingResourcesInspection Unavailable(string reason) =>
        new(false, reason, null, 0, null, [], []);

    public static RenderingResourcesInspection Capture(
        IViewportRenderer? renderer,
        int localLightCount = 0,
        IReadOnlyList<MaterialResourceInspection>? materials = null,
        IReadOnlyList<TextureResourceInspection>? textures = null)
    {
        if (renderer is null)
            return Unavailable("IViewportRenderer provider was not supplied.");

        var shadows = new ShadowStateInspection(
            renderer.ShadowsEnabled,
            renderer.ShadowCascadeCount,
            renderer.ShadowDistance);

        var matList = materials is not null ? materials.OrderBy(m => m.Id, StringComparer.Ordinal).ToArray() : [];
        var texList = textures is not null ? textures.OrderBy(t => t.Id, StringComparer.Ordinal).ToArray() : [];

        return new RenderingResourcesInspection(
            Available: true,
            UnavailableReason: null,
            PrimaryLight: renderer.Light,
            LocalLightCount: localLightCount,
            Shadows: shadows,
            Materials: matList,
            Textures: texList);
    }
}

// ---- 6. Audio ----

public sealed record AudioSourceInspection(
    string Id,
    bool IsPlaying,
    Vector3? Position,
    float Volume,
    float Pitch,
    float Occlusion,
    float? MinDistance = null,
    float? MaxDistance = null);

public sealed record AudioSignalMeasurement(
    int SampledFrames,
    int SampleRate,
    float PeakAmplitude,
    float RmsAmplitude,
    bool HasNonSilentSignal);

public sealed record AudioSubsystemInspection(
    bool Available,
    string? UnavailableReason,
    string? BackendName,
    int? SampleRate,
    int ActiveVoiceCount,
    Vector3? ListenerPosition,
    IReadOnlyList<AudioSourceInspection> Sources,
    AudioSignalMeasurement? HeadlessSignal = null);

public static class AudioInspectionProvider
{
    public static AudioSubsystemInspection Unavailable(string reason) =>
        new(false, reason, null, null, 0, null, [], null);

    public static AudioSubsystemInspection Capture(
        IAudioEngine? audio,
        IReadOnlyList<(string Id, AudioVoiceHandle Handle, Vector3? Position, float Volume, float Pitch, float Occlusion, float? MinDistance, float? MaxDistance)>? sources = null,
        AudioSignalMeasurement? headlessSignal = null)
    {
        if (audio is null)
            return Unavailable("IAudioEngine provider was not supplied.");

        var stats = audio.GetStats();
        var list = new List<AudioSourceInspection>(sources?.Count ?? 0);
        if (sources is not null)
        {
            for (var i = 0; i < sources.Count; i++)
            {
                var s = sources[i];
                list.Add(new AudioSourceInspection(
                    s.Id,
                    audio.IsPlaying(s.Handle),
                    s.Position,
                    s.Volume,
                    s.Pitch,
                    s.Occlusion,
                    s.MinDistance,
                    s.MaxDistance));
            }
        }

        list.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Id, b.Id));
        return new AudioSubsystemInspection(
            Available: true,
            UnavailableReason: null,
            BackendName: audio.BackendName,
            SampleRate: audio.SampleRate,
            ActiveVoiceCount: stats.ActiveVoices,
            ListenerPosition: audio.Listener.Position,
            Sources: list,
            HeadlessSignal: headlessSignal);
    }

    /// <summary>
    /// Renders a headless stereo mix buffer from <see cref="AudioEngine"/> and measures actual Peak/RMS amplitude.
    /// Does not touch physical audio hardware.
    /// </summary>
    public static AudioSignalMeasurement MeasureHeadlessSignal(AudioEngine engine, int frameCount = 512)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frameCount);

        var buffer = new float[checked(frameCount * 2)];
        engine.RenderHeadless(buffer);

        var peak = 0f;
        double sumSq = 0.0;
        for (var i = 0; i < buffer.Length; i++)
        {
            var sample = MathF.Abs(buffer[i]);
            if (sample > peak)
                peak = sample;
            sumSq += (double)buffer[i] * buffer[i];
        }

        var rms = (float)Math.Sqrt(sumSq / buffer.Length);
        return new AudioSignalMeasurement(frameCount, engine.SampleRate, peak, rms, peak > 1e-6f);
    }
}

// ---- 7. UI / HUD ----

public sealed record UIElementInspection(
    string Id,
    string Kind,
    UIRect Bounds,
    UIRect? ClipBounds,
    bool Visible,
    bool IsScrollContainer,
    string? Text = null,
    float? MeasuredTextWidth = null,
    float? AvailableTextWidth = null,
    bool AllowsWrapping = false,
    bool HasEllipsis = false,
    bool IntentionalOverlap = false);

public sealed record UISubsystemInspection(
    bool Available,
    string? UnavailableReason,
    UIRect Viewport,
    float DpiScale,
    IReadOnlyList<UIElementInspection> Elements);

public static class UIInspectionProvider
{
    public static UISubsystemInspection Unavailable(string reason) =>
        new(false, reason, default, 1f, []);

    public static UISubsystemInspection Capture(
        UIRect viewport,
        float dpiScale,
        IReadOnlyList<UIElementInspection> elements)
    {
        ArgumentNullException.ThrowIfNull(elements);
        var sorted = elements.OrderBy(e => e.Id, StringComparer.Ordinal).ToArray();
        return new UISubsystemInspection(true, null, viewport, dpiScale, sorted);
    }

    /// <summary>Captures a resolved <see cref="UIElement"/> from an already laid-out <see cref="UIScreen"/>.</summary>
    public static UIElementInspection FromElement(
        string id,
        string kind,
        UIElement element,
        string? text = null,
        float fontSize = 16f,
        MsdfFontAtlasSet? fonts = null,
        FontRole fontRole = FontRole.FieldReportBody,
        float horizontalPadding = 0f,
        UIRect? clipBounds = null,
        bool visible = true,
        bool isScrollContainer = false,
        bool allowsWrapping = false,
        bool hasEllipsis = false,
        bool intentionalOverlap = false)
    {
        var bounds = element.Bounds;
        float? measuredWidth = null;
        float? availableWidth = null;
        if (text is not null && fonts is not null)
        {
            measuredWidth = UITextMetrics.Measure(text, fontSize, fonts.GetMetrics(fontRole));
            availableWidth = MathF.Max(0f, bounds.Width - 2f * horizontalPadding);
        }

        return new UIElementInspection(
            id,
            kind,
            bounds,
            clipBounds,
            visible,
            isScrollContainer,
            text,
            measuredWidth,
            availableWidth,
            allowsWrapping,
            hasEllipsis,
            intentionalOverlap);
    }
}

// ---- Bundle ----

/// <summary>Optional on-demand subsystem inspection payloads attached to a <see cref="SceneInspectionSnapshot"/>.</summary>
public sealed class SubsystemInspectionBundle
{
    public PhysicsSubsystemInspection? Physics { get; init; }
    public IReadOnlyList<CameraSightlineInspection>? Sightlines { get; init; }
    public NavigationSubsystemInspection? Navigation { get; init; }
    public AnimationSubsystemInspection? Animation { get; init; }
    public RenderingResourcesInspection? Rendering { get; init; }
    public AudioSubsystemInspection? Audio { get; init; }
    public UISubsystemInspection? UI { get; init; }

    internal bool HasAny =>
        Physics is not null ||
        (Sightlines is { Count: > 0 }) ||
        Navigation is not null ||
        Animation is not null ||
        Rendering is not null ||
        Audio is not null ||
        UI is not null;

    internal void WriteJson(Utf8JsonWriter writer)
    {
        writer.WriteStartObject("subsystems");

        if (Physics is { } physics)
        {
            writer.WriteStartObject("physics");
            writer.WriteBoolean("available", physics.Available);
            WriteNullableString(writer, "unavailableReason", physics.UnavailableReason);
            writer.WriteStartArray("bodies");
            foreach (var b in physics.Bodies)
            {
                writer.WriteStartObject();
                writer.WriteString("entityId", b.EntityId);
                writer.WriteBoolean("available", b.Available);
                WriteNullableString(writer, "unavailableReason", b.UnavailableReason);
                WriteNullableString(writer, "shapeKind", b.ShapeKind);
                WriteNullableVector3(writer, "position", b.Position);
                WriteNullableBounds(writer, "collisionBounds", b.CollisionBounds);
                WriteNullableString(writer, "collisionLayer", b.CollisionLayer);
                WriteNullableString(writer, "collisionMask", b.CollisionMask);
                writer.WriteBoolean("isTrigger", b.IsTrigger);
                if (b.IsGrounded is { } g) writer.WriteBoolean("isGrounded", g);
                if (b.GroundNormal is { } gn) WriteVector3Property(writer, "groundNormal", gn);
                if (b.CapsuleHeight is { } ch) writer.WriteNumber("capsuleHeight", ch);
                if (b.CapsuleRadius is { } cr) writer.WriteNumber("capsuleRadius", cr);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        if (Sightlines is { Count: > 0 } sightlines)
        {
            writer.WriteStartArray("sightlines");
            foreach (var s in sightlines.OrderBy(static x => x.EntityId, StringComparer.Ordinal))
            {
                writer.WriteStartObject();
                writer.WriteString("entityId", s.EntityId);
                writer.WriteString("lineOfSight", s.LineOfSight.ToString().ToLowerInvariant());
                WriteNullableString(writer, "unavailableReason", s.UnavailableReason);
                WriteVector3Property(writer, "origin", s.Origin);
                writer.WriteNumber("sampledPointCount", s.SampledTargetPoints.Count);
                if (s.BlockerDistance is { } bd) writer.WriteNumber("blockerDistance", bd); else writer.WriteNull("blockerDistance");
                WriteNullableVector3(writer, "blockerHitPoint", s.BlockerHitPoint);
                WriteNullableString(writer, "blockerLayer", s.BlockerLayer);
                writer.WriteBoolean("pixelEvidenceAvailable", s.PixelEvidenceAvailable);
                writer.WriteString("pixelEvidenceNote", s.PixelEvidenceNote);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }

        if (Navigation is { } nav)
        {
            writer.WriteStartObject("navigation");
            writer.WriteBoolean("available", nav.Available);
            WriteNullableString(writer, "unavailableReason", nav.UnavailableReason);
            writer.WriteStartArray("routes");
            foreach (var r in nav.Routes.OrderBy(static x => x.Id, StringComparer.Ordinal))
            {
                writer.WriteStartObject();
                writer.WriteString("id", r.Id);
                writer.WriteString("status", NavigationInspectionProvider.FormatInspectionStatus(r.Status));
                WriteNullableString(writer, "unavailableReason", r.UnavailableReason);
                if (r.PlanStatus is { } ps)
                    writer.WriteString("planStatus", NavigationInspectionProvider.FormatPlanStatus(ps));
                else
                    writer.WriteNull("planStatus");
                NavigationInspectionProvider.WritePlanFlagsArray(writer, r.PlanFlags);
                WriteFiniteFloatProperty(writer, "projectionTolerance", r.ProjectionTolerance);
                WriteVector3Property(writer, "origin", r.Origin);
                WriteVector3Property(writer, "target", r.Target);
                WriteNullableVector3(writer, "projectedOrigin", r.ProjectedOrigin);
                WriteNullableVector3(writer, "projectedTarget", r.ProjectedTarget);
                WriteNullableFiniteFloat(writer, "originDeviation", r.OriginDeviation);
                WriteNullableFiniteFloat(writer, "targetDeviation", r.TargetDeviation);
                writer.WriteNumber("waypointCount", r.WaypointCount);
                writer.WriteNumber("maxWaypoints", r.MaxWaypoints);
                writer.WriteNumber("visitedNodes", r.VisitedNodes);
                writer.WriteBoolean("reachedGoalPolygon", r.ReachedGoalPolygon);
                writer.WriteBoolean("containsTerminalPoint", r.ContainsTerminalPoint);
                WriteNullableFiniteFloat(writer, "completePathLengthMeters", r.CompletePathLengthMeters);
                WriteNullableFiniteFloat(writer, "partialPrefixLengthMeters", r.PartialPrefixLengthMeters);
                WriteNullableString(writer, "incompletenessReason", r.IncompletenessReason);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        if (Animation is { } anim)
        {
            writer.WriteStartObject("animation");
            writer.WriteBoolean("available", anim.Available);
            WriteNullableString(writer, "unavailableReason", anim.UnavailableReason);
            writer.WriteStartArray("entities");
            foreach (var e in anim.Entities.OrderBy(static x => x.EntityId, StringComparer.Ordinal))
            {
                writer.WriteStartObject();
                writer.WriteString("entityId", e.EntityId);
                writer.WriteBoolean("available", e.Available);
                WriteNullableString(writer, "unavailableReason", e.UnavailableReason);
                WriteNullableString(writer, "clipName", e.ClipName);
                if (e.ClipTimeSeconds is { } ct) writer.WriteNumber("clipTimeSeconds", ct); else writer.WriteNull("clipTimeSeconds");
                writer.WriteBoolean("inTransition", e.InTransition);
                WriteNullableString(writer, "transitionTargetClip", e.TransitionTargetClip);
                if (e.TransitionWeight is { } tw) writer.WriteNumber("transitionWeight", tw); else writer.WriteNull("transitionWeight");
                writer.WriteStartArray("joints");
                foreach (var j in e.Joints)
                {
                    writer.WriteStartObject();
                    writer.WriteString("name", j.JointName);
                    writer.WriteNumber("index", j.JointIndex);
                    WriteVector3Property(writer, "localTranslation", j.LocalTranslation);
                    WriteVector3Property(writer, "worldPosition", j.WorldPosition);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        if (Rendering is { } ren)
        {
            writer.WriteStartObject("rendering");
            writer.WriteBoolean("available", ren.Available);
            WriteNullableString(writer, "unavailableReason", ren.UnavailableReason);
            writer.WriteNumber("localLightCount", ren.LocalLightCount);
            if (ren.Shadows is { } sh)
            {
                writer.WriteStartObject("shadows");
                writer.WriteBoolean("enabled", sh.ShadowsEnabled);
                writer.WriteNumber("cascadeCount", sh.CascadeCount);
                writer.WriteNumber("shadowDistance", sh.ShadowDistance);
                writer.WriteEndObject();
            }
            else writer.WriteNull("shadows");

            writer.WriteStartArray("materials");
            foreach (var m in ren.Materials)
            {
                writer.WriteStartObject();
                writer.WriteString("id", m.Id);
                writer.WriteString("state", m.State.ToString().ToLowerInvariant());
                writer.WriteBoolean("usesFallbackTexture", m.UsesFallbackTexture);
                WriteNullableString(writer, "baseColorTextureId", m.BaseColorTextureId);
                WriteNullableString(writer, "detail", m.Detail);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();

            writer.WriteStartArray("textures");
            foreach (var t in ren.Textures)
            {
                writer.WriteStartObject();
                writer.WriteString("id", t.Id);
                writer.WriteString("state", t.State.ToString().ToLowerInvariant());
                if (t.Width is { } tw) writer.WriteNumber("width", tw); else writer.WriteNull("width");
                if (t.Height is { } th) writer.WriteNumber("height", th); else writer.WriteNull("height");
                writer.WriteBoolean("isFallback", t.IsFallback);
                WriteNullableString(writer, "detail", t.Detail);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        if (Audio is { } audio)
        {
            writer.WriteStartObject("audio");
            writer.WriteBoolean("available", audio.Available);
            WriteNullableString(writer, "unavailableReason", audio.UnavailableReason);
            WriteNullableString(writer, "backendName", audio.BackendName);
            if (audio.SampleRate is { } sr) writer.WriteNumber("sampleRate", sr); else writer.WriteNull("sampleRate");
            writer.WriteNumber("activeVoiceCount", audio.ActiveVoiceCount);
            WriteNullableVector3(writer, "listenerPosition", audio.ListenerPosition);
            if (audio.HeadlessSignal is { } sig)
            {
                writer.WriteStartObject("headlessSignal");
                writer.WriteNumber("sampledFrames", sig.SampledFrames);
                writer.WriteNumber("sampleRate", sig.SampleRate);
                writer.WriteNumber("peakAmplitude", sig.PeakAmplitude);
                writer.WriteNumber("rmsAmplitude", sig.RmsAmplitude);
                writer.WriteBoolean("hasNonSilentSignal", sig.HasNonSilentSignal);
                writer.WriteEndObject();
            }
            else writer.WriteNull("headlessSignal");

            writer.WriteStartArray("sources");
            foreach (var s in audio.Sources)
            {
                writer.WriteStartObject();
                writer.WriteString("id", s.Id);
                writer.WriteBoolean("isPlaying", s.IsPlaying);
                WriteNullableVector3(writer, "position", s.Position);
                writer.WriteNumber("volume", s.Volume);
                writer.WriteNumber("pitch", s.Pitch);
                writer.WriteNumber("occlusion", s.Occlusion);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        if (UI is { } ui)
        {
            writer.WriteStartObject("ui");
            writer.WriteBoolean("available", ui.Available);
            WriteNullableString(writer, "unavailableReason", ui.UnavailableReason);
            writer.WriteNumber("dpiScale", ui.DpiScale);
            WriteRect(writer, "viewport", ui.Viewport);
            writer.WriteStartArray("elements");
            foreach (var el in ui.Elements)
            {
                writer.WriteStartObject();
                writer.WriteString("id", el.Id);
                writer.WriteString("kind", el.Kind);
                WriteRect(writer, "bounds", el.Bounds);
                if (el.ClipBounds is { } clip) WriteRect(writer, "clipBounds", clip); else writer.WriteNull("clipBounds");
                writer.WriteBoolean("visible", el.Visible);
                writer.WriteBoolean("isScrollContainer", el.IsScrollContainer);
                WriteNullableString(writer, "text", el.Text);
                if (el.MeasuredTextWidth is { } mw) writer.WriteNumber("measuredTextWidth", mw); else writer.WriteNull("measuredTextWidth");
                if (el.AvailableTextWidth is { } aw) writer.WriteNumber("availableTextWidth", aw); else writer.WriteNull("availableTextWidth");
                writer.WriteBoolean("allowsWrapping", el.AllowsWrapping);
                writer.WriteBoolean("hasEllipsis", el.HasEllipsis);
                writer.WriteBoolean("intentionalOverlap", el.IntentionalOverlap);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    private static void WriteFiniteFloatProperty(Utf8JsonWriter writer, string name, float value)
    {
        if (!float.IsFinite(value))
            throw new InvalidOperationException($"Subsystem inspection property '{name}' contains a non-finite float value.");
        writer.WriteNumber(name, value == 0f ? 0f : value);
    }

    private static void WriteNullableFiniteFloat(Utf8JsonWriter writer, string name, float? value)
    {
        if (value is { } number)
            WriteFiniteFloatProperty(writer, name, number);
        else
            writer.WriteNull(name);
    }

    private static void WriteNullableString(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is null) writer.WriteNull(name);
        else writer.WriteString(name, value);
    }

    private static void WriteVector3Property(Utf8JsonWriter writer, string name, Vector3 v)
    {
        writer.WritePropertyName(name);
        writer.WriteStartArray();
        writer.WriteNumberValue(v.X == 0f ? 0f : v.X);
        writer.WriteNumberValue(v.Y == 0f ? 0f : v.Y);
        writer.WriteNumberValue(v.Z == 0f ? 0f : v.Z);
        writer.WriteEndArray();
    }

    private static void WriteNullableVector3(Utf8JsonWriter writer, string name, Vector3? value)
    {
        if (value is { } v) WriteVector3Property(writer, name, v);
        else writer.WriteNull(name);
    }

    private static void WriteNullableBounds(Utf8JsonWriter writer, string name, BoundingBox3? bounds)
    {
        if (bounds is not { } b) { writer.WriteNull(name); return; }
        writer.WriteStartObject(name);
        WriteVector3Property(writer, "min", b.Min);
        WriteVector3Property(writer, "max", b.Max);
        writer.WriteEndObject();
    }

    private static void WriteRect(Utf8JsonWriter writer, string name, UIRect r)
    {
        writer.WriteStartObject(name);
        writer.WriteNumber("x", r.X);
        writer.WriteNumber("y", r.Y);
        writer.WriteNumber("width", r.Width);
        writer.WriteNumber("height", r.Height);
        writer.WriteEndObject();
    }
}
