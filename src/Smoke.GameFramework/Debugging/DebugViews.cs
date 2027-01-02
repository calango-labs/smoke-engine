using Smoke.Extensions;
using Smoke.Graphics.Abstractions;
using Smoke.Mathematics;
using Smoke.Navigation;
using Smoke.Perception;
using Smoke.Physics;
using System.Numerics;

namespace Smoke.Debugging;

/// <summary>What <see cref="DebugViews"/> draws. Combine any.</summary>
[Flags]
public enum DebugLayers
{
    None = 0,
    /// <summary>Collision shapes: fixed in orange, moving in green, characters in cyan, triggers in purple, meshes in blue.</summary>
    Colliders = 1 << 0,
    /// <summary>Points where rigid bodies touch, with the direction of the push, in red. Seen through walls.</summary>
    Contacts = 1 << 1,
    /// <summary>Walkable polygons in teal, with their outer borders in white.</summary>
    NavigationMesh = 1 << 2,
    /// <summary>Planned paths in yellow. Seen through walls.</summary>
    Paths = 1 << 3,
    /// <summary>The flat outline of what each observer can see, in pink.</summary>
    SightCones = 1 << 4,
    /// <summary>The distance at which each listener hears, in light blue.</summary>
    HearingRanges = 1 << 5,
    /// <summary>Recent sounds, sights and smells, fading over <see cref="DebugViews.StimulusSeconds"/>.</summary>
    Stimuli = 1 << 6,
    /// <summary>Texts at places in the world. <see cref="DebugViews.DrawLabels"/> draws them on the HUD, also in front of walls.</summary>
    Labels = 1 << 7,
    All = (1 << 8) - 1
}

/// <summary>Draws the state of physics, navigation and perception as lines over the game, one switch per layer.</summary>
/// <remarks>
/// Create it only in games that want it. In each drawn frame call <see cref="Begin"/>, then the Add methods, then <see cref="Submit"/>.
/// The Add methods do nothing while their layer is off, and no buffer exists until the first layer is switched on.
/// It reads the game without changing it: contacts come from the solver, not from the events that the game drains.
/// </remarks>
/// <param name="maxLines">Lines hidden by what is in front of them that fit in one frame.</param>
/// <param name="maxOverlayLines">Lines seen through walls that fit in one frame.</param>
public sealed class DebugViews(int maxLines = 32768, int maxOverlayLines = 4096) : IColliderGeometryVisitor, IContactVisitor, INavMeshPolygonVisitor
{
    private const int MaxStimuli = 64;
    private static readonly UIColorRgba StaticColor = new(255, 171, 31);
    private static readonly UIColorRgba BodyColor = new(72, 255, 77);
    private static readonly UIColorRgba CharacterColor = new(26, 217, 255);
    private static readonly UIColorRgba TerrainColor = new(115, 140, 255);
    private static readonly UIColorRgba TriggerColor = new(224, 64, 255);
    private static readonly UIColorRgba ContactColor = new(255, 48, 48);
    private static readonly UIColorRgba MeshColor = new(0, 170, 150);
    private static readonly UIColorRgba BorderColor = new(235, 245, 245);
    private static readonly UIColorRgba PathColor = new(255, 232, 32);
    private static readonly UIColorRgba SightColor = new(255, 110, 180);
    private static readonly UIColorRgba HearingColor = new(140, 200, 255);

    private const int MaxLabels = 128;
    private const int MaxLabelCharacters = 4096;

    private record struct Sight(Vector3 Eye, Vector2 Facing, SightCone Cone, UIColorRgba Color, float Distance);

    private record struct Label(Vector3 Position, int Start, int Length, UIColorRgba Color);

    private record struct Stimulus(Vector3 Origin, float Radius, SensoryChannel Channel, float Age);

    private DebugDrawList? _lines;
    private Stimulus[]? _stimuli;
    private int _stimulusCount;
    private Sight[]? _sights;
    private int _sightCount;
    private Label[]? _labels;
    private char[]? _labelText;
    private int _labelCount;
    private int _labelLength;
    private bool _isSubmitted;
    private Vector3 _eye;

    /// <summary>The layers to draw. None by default.</summary>
    public DebugLayers Layers { get; set; }

    /// <summary>Distance from the eye within which everything but meshes is drawn.</summary>
    public float MaxDistance { get; set; } = 40f;

    /// <summary>Distance from the eye within which the triangles of collision meshes, such as terrain, are drawn.</summary>
    public float MeshDistance { get; set; } = 12f;

    /// <summary>How long a stimulus stays visible.</summary>
    public float StimulusSeconds { get; set; } = 3f;

    /// <summary>How many sight cones are drawn, those of the nearest observers. The lines of a crowd cross too much to read.</summary>
    public int MaxSightCones
    {
        get;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            field = value;
        }
    } = 16;

    /// <summary>A color that is easy to tell from those of the neighbouring numbers, to mark what belongs to one observer.</summary>
    public static UIColorRgba ColorOf(int observer)
    {
        // Steps of the golden ratio never repeat a hue and keep consecutive ones far apart.
        var hue = (observer * 0.618034f % 1f + 1f) % 1f * 6f;
        return new(Channel(5f), Channel(3f), Channel(1f));

        byte Channel(float offset)
        {
            var k = (offset + hue) % 6f;
            return (byte)(255f * (1f - 0.75f * Math.Clamp(MathF.Min(k, 4f - k), 0f, 1f)));
        }
    }

    /// <summary>Lines of the last frame that did not fit. Above zero the picture is incomplete: reduce the distances or the layers, or raise the capacity.</summary>
    public int DroppedLines => _lines?.DroppedLineCount ?? 0;

    /// <summary>Starts a frame.</summary>
    /// <param name="eye">The position of the camera.</param>
    /// <param name="deltaSeconds">Time since the last frame, which ages the stimuli.</param>
    /// <returns>False when every layer is off, so that the caller can skip the rest.</returns>
    public bool Begin(Vector3 eye, float deltaSeconds)
    {
        _eye = eye;
        _sightCount = _labelCount = _labelLength = 0;
        if (!Has(DebugLayers.Stimuli))
            _stimulusCount = 0;
        if (Layers == DebugLayers.None)
            return false;
        _lines ??= new DebugDrawList(maxLines, maxOverlayLines);
        _lines.Clear();
        for (var i = _stimulusCount - 1; i >= 0; i--)
        {
            _stimuli![i].Age += deltaSeconds;
            if (_stimuli[i].Age >= StimulusSeconds)
                _stimuli[i] = _stimuli[--_stimulusCount];
        }
        return true;
    }

    /// <summary>Adds the collision shapes around the eye.</summary>
    public void AddColliders(PhysicsWorld world)
    {
        if (Has(DebugLayers.Colliders))
            world.VisitColliderGeometry(this, _eye, MaxDistance, MeshDistance);
    }

    /// <summary>Adds the contacts around the eye. The game still receives its own contact events.</summary>
    public void AddContacts(PhysicsWorld world)
    {
        if (Has(DebugLayers.Contacts))
            world.VisitContacts(this, _eye, MaxDistance);
    }

    /// <summary>Adds the walkable polygons around the eye.</summary>
    public void AddNavigationMesh(NavMeshWorld world)
    {
        if (Has(DebugLayers.NavigationMesh))
            world.VisitPolygons(_eye - new Vector3(MaxDistance), _eye + new Vector3(MaxDistance), this);
    }

    /// <summary>Adds a planned path, such as the points written by <see cref="NavMeshQuery.PlanPath"/>.</summary>
    public void AddPath(ReadOnlySpan<Vector3> points)
    {
        if (!Has(DebugLayers.Paths))
            return;
        var lift = Vector3.UnitY * 0.1f;
        for (var i = 0; i < points.Length; i++)
        {
            if (!IsNear(points[i], 0f) && (i + 1 >= points.Length || !IsNear(points[i + 1], 0f)))
                continue;
            _lines!.AddLine(points[i], points[i] + lift * 5f, PathColor, depthTested: false);
            if (i + 1 < points.Length && Vector3.DistanceSquared(points[i], points[i + 1]) > 1e-6f)
                _lines.AddArrow(points[i] + lift, points[i + 1] + lift, PathColor, depthTested: false);
        }
    }

    /// <summary>Adds the field of view of one observer. Only the <see cref="MaxSightCones"/> nearest are drawn.</summary>
    /// <param name="eye">Where the observer looks from.</param>
    /// <param name="facing">Direction in X and Z. Zero sees all around, as in <see cref="SightCone.Contains(Vector3, Vector2)"/>.</param>
    /// <param name="cone">The cone the observer tests with.</param>
    /// <param name="color">Pink by default. <see cref="ColorOf"/> gives each observer its own.</param>
    public void AddSightCone(Vector3 eye, Vector2 facing, in SightCone cone, UIColorRgba? color = null)
    {
        if (!Has(DebugLayers.SightCones) || MaxSightCones == 0 || !IsNear(eye, cone.Range))
            return;
        if (_sights is null || _sights.Length < MaxSightCones)
            Array.Resize(ref _sights, MaxSightCones);
        var distance = Vector3.DistanceSquared(eye, _eye);
        var slot = Math.Min(_sightCount, MaxSightCones);
        if (slot == MaxSightCones)
        {
            slot = 0;
            for (var i = 1; i < MaxSightCones; i++)
                if (_sights[i].Distance > _sights[slot].Distance)
                    slot = i;
            if (_sights[slot].Distance <= distance)
                return;
        }
        else
            _sightCount++;
        _sights[slot] = new(eye, facing, cone, color ?? SightColor, distance);
    }

    private void DrawSightCone(in Sight sight)
    {
        var (eye, facing, cone, color, _) = sight;
        var half = facing == Vector2.Zero ? MathF.PI : MathF.Acos(Math.Clamp(cone.HalfAngleCosine, -1f, 1f));
        var middle = MathF.Atan2(facing.Y, facing.X);
        var segments = Math.Max(4, (int)(half * 12f));
        var previous = Around(eye, cone.Range, middle - half);
        if (half < MathF.PI - 1e-3f)
            _lines!.AddLine(eye, previous, color);
        for (var i = 1; i <= segments; i++)
        {
            var next = Around(eye, cone.Range, middle - half + 2f * half * i / segments);
            _lines!.AddLine(previous, next, color);
            previous = next;
        }
        if (half < MathF.PI - 1e-3f)
            _lines!.AddLine(previous, eye, color);
    }

    /// <summary>Adds the range of one listener.</summary>
    /// <param name="ear">Where the listener hears from.</param>
    /// <param name="range">The range the listener tests with.</param>
    /// <param name="color">Light blue by default. <see cref="ColorOf"/> gives each observer its own.</param>
    public void AddHearingRange(Vector3 ear, in HearingRange range, UIColorRgba? color = null)
    {
        if (Has(DebugLayers.HearingRanges) && IsNear(ear, range.Radius))
            AddRing(ear, range.Radius, color ?? HearingColor);
    }

    /// <summary>Adds a text at a place in the world, such as the state of a character. What does not fit in 128 texts or 4096 characters is left out.</summary>
    public void AddLabel(Vector3 position, ReadOnlySpan<char> text, UIColorRgba? color = null)
    {
        if (!Has(DebugLayers.Labels) || text.IsEmpty || !IsNear(position, 0f))
            return;
        _labels ??= new Label[MaxLabels];
        _labelText ??= new char[MaxLabelCharacters];
        if (_labelCount == MaxLabels || _labelLength + text.Length > MaxLabelCharacters)
            return;
        text.CopyTo(_labelText.AsSpan(_labelLength));
        _labels[_labelCount++] = new(position, _labelLength, text.Length, color ?? BorderColor);
        _labelLength += text.Length;
    }

    /// <summary>Draws the texts of this frame, centred above their places. Call it where the game draws its HUD, for example from a widget.</summary>
    /// <param name="hud">The list that the HUD is drawn with.</param>
    /// <param name="fonts">The fonts of the HUD.</param>
    /// <param name="camera">The camera that draws the world.</param>
    /// <param name="width">Width of the HUD in its own units.</param>
    /// <param name="height">Height of the HUD in its own units.</param>
    /// <param name="fontSize">Size of the text in the units of the HUD.</param>
    public void DrawLabels(UIDrawList hud, MsdfFontAtlasSet fonts, in Camera3D camera, float width, float height, float fontSize = 16f)
    {
        if (!Has(DebugLayers.Labels) || _labelCount == 0 || width <= 0f || height <= 0f)
            return;
        var toClip = camera.CreateVulkanViewProjection(width / height);
        var metrics = fonts.GetMetrics(FontRole.AnalogTabularNumber);
        for (var i = 0; i < _labelCount; i++)
        {
            ref readonly var label = ref _labels![i];
            var clip = Vector4.Transform(new Vector4(label.Position, 1f), toClip);
            if (clip.W <= camera.NearPlane || MathF.Abs(clip.X) > clip.W || MathF.Abs(clip.Y) > clip.W)
                continue;
            var text = _labelText.AsSpan(label.Start, label.Length);
            var place = new Vector2((clip.X / clip.W + 1f) * 0.5f * width, (clip.Y / clip.W + 1f) * 0.5f * height);
            var textWidth = 0f;
            foreach (var character in text)
                textWidth += metrics.GetGlyph(character).AdvanceEm * fontSize;
            hud.AddText(FontRole.AnalogTabularNumber, text, place - new Vector2(textWidth * 0.5f, fontSize), fontSize, label.Color, metrics);
        }
    }

    /// <summary>Remembers a stimulus for <see cref="StimulusSeconds"/>. Call it once when the game emits one, also between frames.</summary>
    public void AddStimulus(in SensoryStimulusEvent stimulus) => AddStimulus(stimulus.Origin, stimulus.RadiusMeters, stimulus.Channel);

    /// <summary>Remembers a stimulus that is not a <see cref="SensoryStimulusEvent"/>, such as a <see cref="PropagatedStimulus"/>.</summary>
    public void AddStimulus(Vector3 origin, float radius, SensoryChannel channel = SensoryChannel.Hearing)
    {
        if (!Has(DebugLayers.Stimuli))
            return;
        _stimuli ??= new Stimulus[MaxStimuli];
        var slot = _stimulusCount;
        if (slot == MaxStimuli)
        {
            slot = 0;
            for (var i = 1; i < MaxStimuli; i++)
                if (_stimuli[i].Age > _stimuli[slot].Age)
                    slot = i;
        }
        else
            _stimulusCount++;
        _stimuli[slot] = new(origin, radius, channel, 0f);
    }

    /// <summary>Gives the lines to the renderer, or takes them away when every layer is off.</summary>
    public void Submit(IViewportRenderer renderer)
    {
        if (Layers == DebugLayers.None)
        {
            if (_isSubmitted)
                renderer.SetDebugDrawList(null);
            _isSubmitted = false;
            return;
        }
        for (var i = 0; i < _sightCount; i++)
            DrawSightCone(in _sights![i]);
        // A second Submit in the same frame must not draw them twice.
        _sightCount = 0;
        for (var i = 0; i < _stimulusCount; i++)
        {
            ref readonly var stimulus = ref _stimuli![i];
            if (!IsNear(stimulus.Origin, stimulus.Radius))
                continue;
            var fade = 1f - 0.8f * stimulus.Age / StimulusSeconds;
            var color = stimulus.Channel switch
            {
                SensoryChannel.Vision => Dim(255, 255, 255, fade),
                SensoryChannel.Olfaction => Dim(150, 220, 60, fade),
                _ => Dim(255, 130, 40, fade)
            };
            _lines!.AddWireSphere(stimulus.Origin, 0.2f, color, 8);
            AddRing(stimulus.Origin, stimulus.Radius, color);
        }
        renderer.SetDebugDrawList(_lines);
        _isSubmitted = true;
    }

    void IColliderGeometryVisitor.Box(Vector3 center, Quaternion orientation, Vector3 halfSize, bool isStatic, bool isTrigger)
    {
        var x = Vector3.Transform(Vector3.UnitX, orientation) * halfSize.X;
        var y = Vector3.Transform(Vector3.UnitY, orientation) * halfSize.Y;
        var z = Vector3.Transform(Vector3.UnitZ, orientation) * halfSize.Z;
        var color = isTrigger ? TriggerColor : isStatic ? StaticColor : BodyColor;
        for (var i = 0; i < 4; i++)
        {
            var (first, second) = ((i & 1) == 0 ? -1f : 1f, (i & 2) == 0 ? -1f : 1f);
            AddClipped(center + first * y + second * z, x, color);
            AddClipped(center + first * x + second * z, y, color);
            AddClipped(center + first * x + second * y, z, color);
        }
    }

    void IColliderGeometryVisitor.Capsule(Vector3 center, Quaternion orientation, float radius, float halfLength, bool isCharacter)
    {
        var half = Vector3.Transform(Vector3.UnitY, orientation) * halfLength;
        _lines!.AddCapsule(center - half, center + half, radius, isCharacter ? CharacterColor : BodyColor);
    }

    void IColliderGeometryVisitor.Sphere(Vector3 center, float radius) => _lines!.AddWireSphere(center, radius, BodyColor, 16);

    void IColliderGeometryVisitor.TerrainTriangle(Vector3 a, Vector3 b, Vector3 c)
    {
        _lines!.AddLine(a, b, TerrainColor);
        _lines.AddLine(b, c, TerrainColor);
        _lines.AddLine(c, a, TerrainColor);
    }

    void IContactVisitor.Contact(Vector3 point, Vector3 normal, float depth)
    {
        _lines!.AddLine(point - Vector3.UnitX * 0.06f, point + Vector3.UnitX * 0.06f, ContactColor, depthTested: false);
        _lines.AddLine(point - Vector3.UnitZ * 0.06f, point + Vector3.UnitZ * 0.06f, ContactColor, depthTested: false);
        _lines.AddLine(point, point + normal * 0.4f, ContactColor, depthTested: false);
    }

    void INavMeshPolygonVisitor.Polygon(ReadOnlySpan<Vector3> vertices, NavMeshArea area, uint borders)
    {
        // The mesh lies on the ground, so lift it to keep it visible.
        var lift = Vector3.UnitY * 0.04f;
        for (var i = 0; i < vertices.Length; i++)
        {
            var from = vertices[i];
            var to = vertices[(i + 1) % vertices.Length];
            var isBorder = (borders & (1u << i)) != 0;
            // Two polygons share every inner edge in opposite directions. Draw it once.
            if (isBorder || from.X < to.X || (from.X == to.X && from.Z < to.Z))
                _lines!.AddLine(from + lift, to + lift, isBorder ? BorderColor : MeshColor);
        }
    }

    private bool Has(DebugLayers layer) => (Layers & layer) != 0;

    private bool IsNear(Vector3 point, float radius) => Vector3.Distance(point, _eye) <= MaxDistance + radius;

    /// <summary>Draws the part of an edge that lies near the eye, because a floor or a street wall can be very long.</summary>
    private void AddClipped(Vector3 middle, Vector3 half, UIColorRgba color)
    {
        var length = half.Length();
        if (length < 1e-5f)
            return;
        var direction = half / length;
        var nearest = Vector3.Dot(_eye - middle, direction);
        var reach = MaxDistance * MaxDistance - Vector3.DistanceSquared(middle + direction * nearest, _eye);
        if (reach <= 0f)
            return;
        reach = MathF.Sqrt(reach);
        var from = MathF.Max(-length, nearest - reach);
        var to = MathF.Min(length, nearest + reach);
        if (from < to)
            _lines!.AddLine(middle + direction * from, middle + direction * to, color);
    }

    private void AddRing(Vector3 center, float radius, UIColorRgba color)
    {
        const int segments = 48;
        var previous = Around(center, radius, 0f);
        for (var i = 1; i <= segments; i++)
        {
            var next = Around(center, radius, MathF.Tau * i / segments);
            _lines!.AddLine(previous, next, color);
            previous = next;
        }
    }

    private static Vector3 Around(Vector3 center, float radius, float angle)
    {
        var (sin, cos) = MathF.SinCos(angle);
        return center + new Vector3(cos * radius, 0f, sin * radius);
    }

    private static UIColorRgba Dim(byte red, byte green, byte blue, float fade) =>
        new((byte)(red * fade), (byte)(green * fade), (byte)(blue * fade));
}
