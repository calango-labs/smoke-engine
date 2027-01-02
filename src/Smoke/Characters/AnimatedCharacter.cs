using Smoke.Animation;
using Smoke.Assets;
using Smoke.Extensions;
using Smoke.Hosting;
using Smoke.Mathematics;
using Smoke.Physics;
using System.Numerics;

namespace Smoke.Characters;

/// <summary>One animated, skinned character in a <see cref="GameScene"/>. Create it during Load or while the game runs.</summary>
/// <remarks>
/// <para>
/// To take it out, pass <see cref="Entity"/> and the attached entities to <see cref="GameScene.Remove"/>, and stop updating the character.
/// Creating a character allocates. A game with many short-lived ones can hide and <see cref="Restart"/> them instead.
/// </para>
/// <para>
/// Call <see cref="Advance"/> once per fixed step and then <see cref="Commit"/>. Advance moves the clocks and writes the animated pose to
/// <see cref="LocalPose"/> and <see cref="ModelTransforms"/>. Between the two calls, IK, aiming or a ragdoll can change <see cref="LocalPose"/>
/// and hit tests can read the pose. Commit makes the result visible: until then the entity keeps the whole previous pose and place.
/// </para>
/// <para>
/// Every order is safe. Without a Commit the character stays drawn as last committed. After two Advances, one Commit shows the second pose,
/// and changes made to the first pose are lost. A second Commit repeats the first, including any later change to <see cref="LocalPose"/>.
/// </para>
/// <para>
/// The character's place comes from Advance and <see cref="Restart"/>, so Commit replaces a position or orientation set on <see cref="Entity"/>.
/// <see cref="Entity.Scale"/> and <see cref="Entity.Visible"/> stay under the game's control. The model faces +Z, as glTF defines.
/// Use the character from the scene's owning thread. Its updates do not allocate.
/// </para>
/// </remarks>
public sealed partial class AnimatedCharacter
{
    private readonly record struct Attachment(Entity Entity, AssetSocketBinding Socket, Transform3 Grip);

    private readonly GameScene _scene;
    private CharacterAnimationSet _set;
    private LocomotionWorkspace _workspace;
    private readonly JointTransform[] _localPose;
    private readonly JointTransform[] _scratch;
    private readonly Matrix4x4[] _modelTransforms;
    private int[] _events;
    private Attachment[] _attachments = [];
    private LocomotionBlendState _locomotion;
    private Vector3 _position;
    private Quaternion _orientation = Quaternion.Identity;
    private int _eventCount;
    private float _airborneTime;
    private float _airborneWeight;
    private DirectionalLocomotionState _directions;
    private CharacterLayer[] _layers = [];

    /// <summary>Adds the character to a scene, standing in the first locomotion clip.</summary>
    /// <param name="scene">The scene that draws it. Characters that share a set are drawn as instances.</param>
    /// <param name="set">The model and clips.</param>
    /// <param name="position">The world-space position of the model origin, normally the feet.</param>
    /// <param name="color">A tint with components from 0 to 1. White when omitted.</param>
    /// <param name="animator">Plays the actions. Give each character its own. An animator without parameters is created when omitted.</param>
    public AnimatedCharacter(GameScene scene, CharacterAnimationSet set, Vector3 position = default, Vector3? color = null,
        CharacterAnimator? animator = null)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(set);
        var model = set.Model;
        var bounds = model.AnimatedBounds;
        Entity = scene.AddSkinned(new SkinnedVisual(model.Mesh, bounds.Min, bounds.Max, model.Images, model.Textures), position, color);
        Animator = animator ?? new CharacterAnimator(0, 0, 0);
        _scene = scene;
        _set = set;
        _position = position;
        _workspace = set.Locomotion.CreateWorkspace();
        _localPose = new JointTransform[model.Skeleton.JointCount];
        _scratch = new JointTransform[model.Skeleton.JointCount];
        _modelTransforms = new Matrix4x4[model.Skeleton.JointCount];
        _events = new int[set.MaximumMarkers];

        // A frame can be drawn before the first step.
        Evaluate(default);
        Commit();
    }

    /// <summary>The entity that draws the body. Entities attached to a socket have their own visibility.</summary>
    public Entity Entity { get; }
    /// <summary>The model and clips in use. <see cref="ReplaceAnimationSet"/> changes them.</summary>
    public CharacterAnimationSet AnimationSet => _set;
    /// <summary>Plays the actions of the set by index, and holds the game's animation parameters.</summary>
    public CharacterAnimator Animator { get; }

    /// <summary>
    /// The local transform of each joint, in skeleton order. <see cref="Commit"/> draws what it holds.
    /// The span stays usable for the character's lifetime, but the next <see cref="Advance"/> or <see cref="Restart"/> overwrites its content.
    /// </summary>
    public Span<JointTransform> LocalPose => _localPose;

    /// <summary>
    /// The model-space matrix of each joint, computed from <see cref="LocalPose"/> by <see cref="Advance"/> and again by <see cref="Commit"/>.
    /// It is writable because solvers such as <see cref="TwoBoneIK"/> keep it up to date with the local pose. A change made only here is lost on Commit.
    /// It has the same lifetime as <see cref="LocalPose"/>.
    /// </summary>
    public Span<Matrix4x4> ModelTransforms => _modelTransforms;

    /// <summary>
    /// Transforms model space to world space for the place given to the last <see cref="Advance"/> or <see cref="Restart"/>.
    /// It matches <see cref="ModelTransforms"/>, also before <see cref="Commit"/>.
    /// </summary>
    public Matrix4x4 World => WorldTransform.ToMatrix();

    /// <summary>
    /// The markers that the last <see cref="Advance"/> reached, each reported once. The next Advance or <see cref="Restart"/> replaces them,
    /// so read them after every step.
    /// </summary>
    public ReadOnlySpan<int> Events => _events.AsSpan(0, _eventCount);

    private Transform3 WorldTransform => new(_position, _orientation, Entity.Scale);

    /// <summary>
    /// Makes a rigid entity, such as a weapon, follow a socket. Every <see cref="Commit"/> then sets the entity's
    /// position, orientation and scale, so it is drawn in the same frame as the body. Removing the entity from the scene detaches it.
    /// </summary>
    /// <remarks>
    /// The entity keeps its own culling bounds and visibility: hide it together with the body. Animated joint scale does not reach it,
    /// but <see cref="Entity.Scale"/> of the character does. It must stay uniform: <see cref="Commit"/> refuses any other scale.
    /// </remarks>
    /// <param name="entity">Another entity of the same scene.</param>
    /// <param name="socket">A joint or node of the model, from <see cref="SkinnedModelAsset.GetSocket"/>.</param>
    /// <param name="grip">The entity's place relative to the socket, in model units. <see cref="Transform3.Identity"/> puts its origin on the socket.</param>
    /// <exception cref="InvalidOperationException">The character's scale is not uniform.</exception>
    /// <exception cref="ArgumentException">The entity or socket cannot be used, or the entity is already attached to this character.</exception>
    public void Attach(Entity entity, in AssetSocketBinding socket, in Transform3 grip)
    {
        DropRemovedAttachments();
        if (!_scene.Contains(entity) || entity == Entity)
            throw new ArgumentException("Expected another entity in the character's scene.", nameof(entity));
        foreach (ref readonly var attached in _attachments.AsSpan())
        {
            if (attached.Entity == entity)
                throw new ArgumentException("The entity is already attached to this character.", nameof(entity));
        }
        if (!socket.IsPresent)
            throw new ArgumentException($"Socket '{socket.Name}' was not found in its model.", nameof(socket));
        if (Math.Max(socket.JointIndex, socket.ParentJointIndex) >= _modelTransforms.Length)
            throw new ArgumentException($"Socket '{socket.Name}' belongs to another skeleton.", nameof(socket));
        ArgumentOutOfRangeException.ThrowIfNotFinite(grip.Position);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(grip.Scale);
        ArgumentOutOfRangeException.ThrowIfNotFinite(grip.Orientation);
        if (grip.Orientation.LengthSquared() < 1e-6f)
            throw new ArgumentException("The grip needs a non-zero orientation.", nameof(grip));

        RequireUniformScale();
        _attachments = [.. _attachments, new Attachment(entity, socket, grip with { Orientation = Quaternion.Normalize(grip.Orientation) })];
        PlaceAttachments();
    }

    /// <summary>
    /// Adds a layer above the ones added before it, to show clips at the same time as the locomotion and the action.
    /// Create layers while loading. Only characters with layers pay for them.
    /// </summary>
    /// <param name="mask">The joints it moves. The whole body when null.</param>
    /// <param name="fade">Seconds of every transition of the layer.</param>
    /// <param name="overAction">Draws it over the action of the <see cref="Animator"/>, such as a hit during an attack, instead of under it, such as an aim pose.</param>
    /// <param name="isAdditive">Adds the movement since the first frame of the clip to the pose below, instead of replacing that pose.</param>
    /// <exception cref="ArgumentException">The mask does not belong to the model.</exception>
    public CharacterLayer AddLayer(BoneMask? mask = null, float fade = 0.12f, bool overAction = false, bool isAdditive = false)
    {
        _set.RequireMask(mask, nameof(mask));
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(fade);
        var layer = new CharacterLayer(_set, mask, fade, overAction, isAdditive);
        _layers = [.. _layers, layer];
        return layer;
    }

    /// <summary>Advances the animation by one step and evaluates the pose. Nothing visible changes until <see cref="Commit"/>.</summary>
    /// <param name="deltaTime">The step in seconds. Zero evaluates the pose again without moving the clocks.</param>
    /// <param name="state">The place, speed and ground contact, normally from <see cref="CharacterController.Step"/>.</param>
    /// <param name="facing">The world direction to face. Only its horizontal part counts. A vertical or zero direction keeps the current one.</param>
    /// <exception cref="InvalidOperationException">The animator plays an action that the set does not have.</exception>
    public void Advance(float deltaTime, in CharacterState state, Vector3 facing)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(deltaTime);
        ArgumentOutOfRangeException.ThrowIfNotFinite(state.Position);
        ArgumentOutOfRangeException.ThrowIfNotFinite(state.Velocity);
        ArgumentOutOfRangeException.ThrowIfNotFinite(facing);
        var action = Animator.ActionClip;
        if (action >= _set.Actions.Length)
            throw new InvalidOperationException($"The animator plays action {action}, but the set has {_set.Actions.Length}.");

        _position = state.Position;
        Face(facing);

        // Strides are in model units.
        if (_set.Directions is { } directions)
        {
            var velocity = Vector3.Transform(state.Velocity, Quaternion.Conjugate(_orientation)) / Entity.Scale;
            directions.Advance(ref _directions, new(velocity.X, velocity.Z), deltaTime);
        }
        else
        {
            var speed = new Vector2(state.Velocity.X, state.Velocity.Z).Length() / Entity.Scale.Z;
            _set.Locomotion.Advance(ref _locomotion, speed, deltaTime);
        }

        if (_set.Airborne is { } airborne)
        {
            _airborneTime = _airborneWeight > 0f ? airborne.WrapTime(_airborneTime + deltaTime) : 0f;
            var change = _set.AirborneFade > 0f ? deltaTime / _set.AirborneFade : 1f;
            _airborneWeight = Math.Clamp(_airborneWeight + (state.IsGrounded ? -change : change), 0f, 1f);
        }
        foreach (var layer in _layers)
            layer.Advance(deltaTime);

        _eventCount = 0;
        var sample = default(CharacterLayerSample);
        if (action >= 0)
        {
            ref readonly var playing = ref _set.Actions[action];
            var markers = Animator.ActionPlayback.IsContinued ? _continuedAction!.Markers : playing.Markers.Span;
            _eventCount = Animator.AdvanceAction(deltaTime, playing.Clip.Duration, playing.FadeIn, playing.FadeOut,
                markers, _events.AsSpan(), out sample);
        }
        Evaluate(in sample);
    }

    /// <summary>
    /// Draws the current <see cref="LocalPose"/> at the current place from the next frame on, and moves the attached entities with it.
    /// </summary>
    /// <exception cref="InvalidOperationException">An entity is attached and the character's scale is not uniform.</exception>
    public void Commit()
    {
        DropRemovedAttachments();
        if (_attachments.Length > 0)
            RequireUniformScale();
        var skeleton = _set.Model.Skeleton;
        SkeletonPose.EvaluatePalette(skeleton, _localPose, _modelTransforms, _scene.EditPalette(Entity));
        var entity = Entity;
        entity.Position = _position;
        entity.Orientation = _orientation;
        PlaceAttachments();
    }

    /// <summary>
    /// Moves the character to a new place in its initial pose, for a respawn or teleport, and commits it.
    /// Cancels the action and the layers, clears <see cref="Events"/>, and restarts the motion history of the body and attached entities,
    /// so the jump causes no motion blur. The animator's parameters and triggers are kept.
    /// </summary>
    /// <param name="position">The world-space position.</param>
    /// <param name="facing">The world direction to face, as in <see cref="Advance"/>.</param>
    public void Restart(Vector3 position, Vector3 facing)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(position);
        ArgumentOutOfRangeException.ThrowIfNotFinite(facing);
        _position = position;
        Face(facing);
        _locomotion = default;
        _directions = default;
        _airborneTime = _airborneWeight = 0f;
        foreach (var layer in _layers)
            layer.Clear();
        Animator.CancelAction();
        _eventCount = 0;
        Evaluate(default);
        Commit();
        Entity.ResetMotion();
        foreach (ref readonly var attachment in _attachments.AsSpan())
            attachment.Entity.ResetMotion();
    }

    /// <summary>Moves the place without changing where the pose is drawn.</summary>
    internal void MoveUnderPose(Vector3 position)
    {
        var before = World;
        _position = position;
        if (!Matrix4x4.Invert(World, out var toModel))
            throw new InvalidOperationException("The character needs a scale that is not zero.");
        var change = before * toModel;
        foreach (ref var joint in _modelTransforms.AsSpan())
            joint *= change;
    }

    // Position, orientation and scale cannot express the shear that another scale gives to a turned entity.
    private void RequireUniformScale()
    {
        var scale = Entity.Scale;
        if (MathF.Max(MathF.Abs(scale.X - scale.Y), MathF.Abs(scale.X - scale.Z)) > 1e-4f * MathF.Abs(scale.X))
            throw new InvalidOperationException($"A character with attached entities needs a uniform scale, but it has {scale}.");
    }

    private void DropRemovedAttachments()
    {
        foreach (ref readonly var attachment in _attachments.AsSpan())
        {
            if (attachment.Entity.IsValid)
                continue;
            _attachments = Array.FindAll(_attachments, static attached => attached.Entity.IsValid);
            return;
        }
    }

    private void PlaceAttachments()
    {
        var world = WorldTransform;
        foreach (ref readonly var attachment in _attachments.AsSpan())
        {
            var matrix = attachment.Socket.EvaluateModelMatrix(_modelTransforms);
            var socket = new Transform3(matrix.Translation, PoseEdit.ModelRotation(in matrix), Vector3.One);
            var place = attachment.Grip.CombineWithParent(in socket).CombineWithParent(in world);
            var entity = attachment.Entity;
            entity.Position = place.Position;
            entity.Orientation = place.Orientation;
            entity.Scale = place.Scale;
        }
    }

    private void Face(Vector3 facing)
    {
        if (facing.X * facing.X + facing.Z * facing.Z > 1e-8f)
            _orientation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.Atan2(facing.X, facing.Z));
    }

    private void Evaluate(in CharacterLayerSample action)
    {
        var skeleton = _set.Model.Skeleton;
        if (_set.Directions is { } directions)
            directions.EvaluateLocalPose(in _directions, _localPose, _workspace);
        else
            _set.Locomotion.EvaluateLocalPose(in _locomotion, _localPose, _workspace);
        if (_set.Airborne is { } airborne)
            PoseBlend.SampleLayer(airborne, _airborneTime, _airborneWeight, null, skeleton.RestPose, _localPose, _scratch);
        ApplyLayers(overAction: false);
        if (action.Weight > 0f)
        {
            ref readonly var playing = ref _set.Actions[action.Clip];
            PoseBlend.SampleLayer(playing.Clip, action.Time, action.Weight, playing.Mask, skeleton.RestPose, _localPose, _scratch);
        }
        ApplyLayers(overAction: true);
        SkeletonPose.ComputeModelTransforms(skeleton, _localPose, _modelTransforms);
    }

    private void ApplyLayers(bool overAction)
    {
        foreach (var layer in _layers)
        {
            if (layer.IsOverAction == overAction)
                layer.Apply(_localPose);
        }
    }
}
