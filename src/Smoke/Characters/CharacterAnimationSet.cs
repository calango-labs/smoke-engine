using Smoke.Animation;
using Smoke.Assets;
using Smoke.Extensions;

namespace Smoke.Characters;

/// <summary>A one-shot clip played over the locomotion, such as an attack, a reload or a hit reaction.</summary>
/// <param name="Clip">A clip of the character's model.</param>
/// <param name="FadeIn">Seconds to blend from the locomotion into the clip.</param>
/// <param name="FadeOut">Seconds to blend back before the clip ends.</param>
/// <param name="Mask">The joints it moves. The whole body when null.</param>
/// <param name="Markers">Events reported in <see cref="AnimatedCharacter.Events"/> when playback reaches their normalized time.</param>
public readonly record struct CharacterAction(
    AnimationClip Clip,
    float FadeIn = 0.08f,
    float FadeOut = 0.15f,
    BoneMask? Mask = null,
    ReadOnlyMemory<AnimationMarker<int>> Markers = default);

/// <summary>
/// The clips that a kind of character plays. It checks them against the model once, while loading.
/// Immutable: any number of <see cref="AnimatedCharacter"/> instances can share one.
/// </summary>
public sealed class CharacterAnimationSet
{
    private readonly CharacterAction[] _actions;

    /// <summary>Creates a set. Every clip must be one of <paramref name="model"/>'s, so that the culling bounds cover it.</summary>
    /// <param name="model">The mesh, skeleton and clips. Use <see cref="SkinnedModelAsset.WithClips"/> to add clips from other files.</param>
    /// <param name="locomotion">The speed blend, created with the model's skeleton.</param>
    /// <param name="airborne">A looping clip played while the character is not grounded. The locomotion continues when null.</param>
    /// <param name="actions">One-shot clips. <see cref="CharacterAnimator.PlayAction"/> takes an index into this list.</param>
    /// <param name="airborneFade">Seconds to blend into and out of <paramref name="airborne"/>.</param>
    /// <exception cref="ArgumentException">A clip or mask does not belong to the model.</exception>
    public CharacterAnimationSet(SkinnedModelAsset model, LocomotionBlend locomotion, AnimationClip? airborne = null,
        ReadOnlySpan<CharacterAction> actions = default, float airborneFade = 0.12f)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(locomotion);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(airborneFade);
        Model = model;
        if (!ReferenceEquals(locomotion.Skeleton, model.Skeleton))
            throw new ArgumentException($"The locomotion was created for another skeleton than model '{model.Mesh.Mesh.Name}'.", nameof(locomotion));
        foreach (ref readonly var clip in locomotion.Clips)
            RequireClip(clip.Clip, nameof(locomotion));
        if (airborne is not null)
            RequireClip(airborne, nameof(airborne));

        _actions = actions.ToArray();
        foreach (ref var action in _actions.AsSpan())
        {
            RequireClip(action.Clip, nameof(actions));
            RequireMask(action.Mask, nameof(actions));
            if (!(action.Clip.Duration > 0f))
                throw new ArgumentException($"Action clip '{action.Clip.Name}' has no duration.", nameof(actions));
            ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(action.FadeIn, nameof(actions));
            ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(action.FadeOut, nameof(actions));
            // A private copy keeps the set immutable.
            var markers = action.Markers.ToArray();
            foreach (ref readonly var marker in markers.AsSpan())
                ArgumentOutOfRangeException.ThrowIfNotNormalized(marker.NormalizedTime, nameof(actions));
            action = action with { Markers = markers };
            MaximumMarkers = Math.Max(MaximumMarkers, markers.Length);
        }

        Locomotion = locomotion;
        Airborne = airborne;
        AirborneFade = airborneFade;
    }

    /// <summary>Creates a set for characters that move in any direction while they face another, such as while aiming.</summary>
    /// <param name="model">The mesh, skeleton and clips.</param>
    /// <param name="directions">The clips of each direction, created with the model's skeleton.</param>
    /// <param name="airborne">A looping clip played while the character is not grounded. The locomotion continues when null.</param>
    /// <param name="actions">One-shot clips. <see cref="CharacterAnimator.PlayAction"/> takes an index into this list.</param>
    /// <param name="airborneFade">Seconds to blend into and out of <paramref name="airborne"/>.</param>
    /// <exception cref="ArgumentException">A clip or mask does not belong to the model.</exception>
    public CharacterAnimationSet(SkinnedModelAsset model, DirectionalLocomotion directions, AnimationClip? airborne = null,
        ReadOnlySpan<CharacterAction> actions = default, float airborneFade = 0.12f)
        : this(model, directions?.Forward!, airborne, actions, airborneFade)
    {
        foreach (var blend in (ReadOnlySpan<LocomotionBlend>)[directions!.Back, directions.Left, directions.Right])
            foreach (ref readonly var clip in blend.Clips)
                RequireClip(clip.Clip, nameof(directions));
        Directions = directions;
    }

    /// <summary>The mesh, skeleton and clips.</summary>
    public SkinnedModelAsset Model { get; }
    /// <summary>The speed blend. With <see cref="Directions"/>, the one that moves forward.</summary>
    public LocomotionBlend Locomotion { get; }
    /// <summary>The clips of each direction, or null when the character only moves the way it faces.</summary>
    public DirectionalLocomotion? Directions { get; }
    /// <summary>The clip played while the character is not grounded.</summary>
    public AnimationClip? Airborne { get; }
    /// <summary>Seconds to blend into and out of <see cref="Airborne"/>.</summary>
    public float AirborneFade { get; }
    /// <summary>The one-shot clips, in the order given.</summary>
    public ReadOnlySpan<CharacterAction> Actions => _actions;
    internal int MaximumMarkers { get; }

    internal void RequireClip(AnimationClip clip, string parameter)
    {
        ArgumentNullException.ThrowIfNull(clip, parameter);
        foreach (var owned in Model.Clips)
        {
            if (ReferenceEquals(owned, clip))
                return;
        }
        throw new ArgumentException(
            $"Clip '{clip.Name}' is not part of model '{Model.Mesh.Mesh.Name}'. Use GetClip, or add it with WithClips if it was made for the same skeleton.",
            parameter);
    }

    internal void RequireMask(BoneMask? mask, string parameter)
    {
        if (mask is not null && mask.JointCount != Model.Skeleton.JointCount)
            throw new ArgumentException(
                $"The mask covers {mask.JointCount} joints, but model '{Model.Mesh.Mesh.Name}' has {Model.Skeleton.JointCount}. It belongs to another skeleton.",
                parameter);
        if (mask?.SkeletonLayout is { } layout && layout != Model.Skeleton.Layout)
            throw new ArgumentException(
                $"The mask was made for joints with other names, order or parents than model '{Model.Mesh.Mesh.Name}'. It belongs to another skeleton.",
                parameter);
    }
}
