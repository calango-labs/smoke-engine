using Smoke.Extensions;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Smoke.Physics;

/// <summary>A capsule that cloth cannot enter, such as a limb or the torso of a character. Equal ends make a sphere.</summary>
public readonly record struct ClothCapsule(Vector3 PointA, Vector3 PointB, float Radius);

/// <summary>How a <see cref="ClothSimulation"/> behaves.</summary>
public sealed record ClothSettings
{
    /// <summary>Kilograms per square meter. Lighter cloth follows the wind more.</summary>
    public float Density { get; init; } = 0.3f;

    /// <summary>How easily the cloth folds, from 0, which resists like thick leather, to 1, which folds freely like silk.</summary>
    public float Softness { get; init; } = 0.7f;

    /// <summary>The share of its speed that the cloth loses each second, from 0 to 1, besides the resistance of the air.</summary>
    public float Damping { get; init; } = 0.3f;

    /// <summary>How strongly the air pushes the cloth. Zero ignores the wind and the resistance of still air.</summary>
    public float AirDrag { get; init; } = 1f;

    /// <summary>The distance in meters kept from the capsules, so that the cloth between two particles does not cut into them.</summary>
    public float Thickness { get; init; } = 0.02f;

    /// <summary>The share of the sliding speed lost when touching a capsule, from 0 to 1.</summary>
    public float Friction { get; init; } = 0.3f;

    /// <summary>The acceleration of gravity in meters per second squared.</summary>
    public Vector3 Gravity { get; init; } = new(0f, -9.81f, 0f);

    /// <summary>The parts each step is divided into. More parts make the cloth stretch less and cost proportionally more.</summary>
    public int Substeps { get; init; } = 8;

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(Density);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(Softness);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(Damping);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(AirDrag);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(Thickness);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(Friction);
        ArgumentOutOfRangeException.ThrowIfNotFinite(Gravity);
        ArgumentOutOfRangeException.ThrowIfLessThan(Substeps, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Substeps, 64);
    }
}

/// <summary>A rectangular piece of cloth, such as a cape, a flag or a curtain, moved by gravity, wind and the particles that the game pins.</summary>
/// <remarks>
/// It needs no <see cref="PhysicsWorld"/> and does not push bodies. Use <see cref="DeformableGrid"/> for a fixed canvas or rope that
/// touches the bodies of a world. The cloth does not collide with itself, so very light
/// cloth that is shaken violently can stay twisted until <see cref="Restart"/>. Steps do not allocate, and the same calls give the
/// same result.
/// </remarks>
public sealed class ClothSimulation
{
    private const float AirDensity = 1.2f;

    private readonly record struct Link(int A, int B, float Length, float Compliance);

    private readonly ClothSettings _settings;
    private readonly Vector3[] _positions;
    private readonly Vector3[] _previous;
    private readonly Vector3[] _velocities;
    private readonly Vector3[] _air;
    private readonly Vector3[] _pinStarts;
    private readonly Vector3[] _pinTargets;
    private readonly float[] _inverseMasses;
    private readonly float[] _masses;
    private readonly Link[] _links;

    /// <summary>Creates a flat piece of cloth at rest, with no particle pinned.</summary>
    /// <param name="columns">The particles along the width, at least 2.</param>
    /// <param name="rows">The particles along the length, at least 2.</param>
    /// <param name="origin">The world-space position of the particle in column 0 and row 0.</param>
    /// <param name="width">The edge from the first to the last column.</param>
    /// <param name="length">The edge from the first to the last row.</param>
    /// <param name="settings">The behavior. Default settings when omitted.</param>
    public ClothSimulation(int columns, int rows, Vector3 origin, Vector3 width, Vector3 length, ClothSettings? settings = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(columns, 2);
        ArgumentOutOfRangeException.ThrowIfLessThan(rows, 2);
        ArgumentOutOfRangeException.ThrowIfNotFinite(origin);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonZero(width);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonZero(length);
        var area = Vector3.Cross(width, length).Length();
        if (area < 1e-3f * width.Length() * length.Length())
            throw new ArgumentException("The length must not be parallel to the width.", nameof(length));
        _settings = settings ?? new ClothSettings();
        _settings.Validate();

        Columns = columns;
        Rows = rows;
        Width = width.Length();
        Length = length.Length();
        var count = checked(columns * rows);
        _positions = new Vector3[count];
        _previous = new Vector3[count];
        _velocities = new Vector3[count];
        _air = new Vector3[count];
        _pinStarts = new Vector3[count];
        _pinTargets = new Vector3[count];
        _inverseMasses = new float[count];
        _masses = new float[count];
        Place(origin, width, length);

        // Each cell gives a quarter of its mass to each of its corners.
        var quarter = _settings.Density * area / ((columns - 1) * (rows - 1)) * 0.25f;
        for (var row = 0; row < rows; row++)
        {
            for (var column = 0; column < columns; column++)
            {
                var cells = (column is 0 || column == columns - 1 ? 1 : 2) * (row is 0 || row == rows - 1 ? 1 : 2);
                var index = row * columns + column;
                _masses[index] = quarter * cells;
                _inverseMasses[index] = 1f / _masses[index];
            }
        }
        _links = CreateLinks();
    }

    public int Columns { get; }
    public int Rows { get; }
    /// <summary>The distance from the first to the last column at rest, in meters.</summary>
    public float Width { get; }
    /// <summary>The distance from the first to the last row at rest, in meters.</summary>
    public float Length { get; }

    /// <summary>The world-space position of each particle, row by row.</summary>
    public ReadOnlySpan<Vector3> Positions => _positions;

    /// <summary>
    /// Holds a particle at a place, which it reaches at the end of the next <see cref="Step"/>. Call it again before every step to carry
    /// the cloth, for example with the shoulders of a character.
    /// </summary>
    public void Pin(int column, int row, Vector3 position)
    {
        var index = IndexOf(column, row);
        ArgumentOutOfRangeException.ThrowIfNotFinite(position);
        _pinTargets[index] = position;
        _inverseMasses[index] = 0f;
    }

    /// <summary>Lets a pinned particle move freely from the next step on.</summary>
    public void Unpin(int column, int row)
    {
        var index = IndexOf(column, row);
        _inverseMasses[index] = 1f / _masses[index];
    }

    /// <summary>Puts the cloth flat and at rest in a new place, for a respawn or teleport. Pinned particles stay pinned there.</summary>
    /// <param name="origin">The world-space position of the particle in column 0 and row 0.</param>
    /// <param name="widthDirection">The direction from the first to the last column.</param>
    /// <param name="lengthDirection">The direction from the first to the last row.</param>
    public void Restart(Vector3 origin, Vector3 widthDirection, Vector3 lengthDirection)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(origin);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonZero(widthDirection);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonZero(lengthDirection);
        Place(origin, Vector3.Normalize(widthDirection) * Width, Vector3.Normalize(lengthDirection) * Length);
    }

    /// <summary>Advances the cloth by one step.</summary>
    /// <param name="deltaTime">The step in seconds. Zero changes nothing.</param>
    /// <param name="wind">The velocity of the air in meters per second.</param>
    /// <param name="capsules">The shapes to stay out of, where they are at the end of the step.</param>
    public void Step(float deltaTime, Vector3 wind = default, ReadOnlySpan<ClothCapsule> capsules = default)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(deltaTime);
        ArgumentOutOfRangeException.ThrowIfNotFinite(wind);
        foreach (ref readonly var capsule in capsules)
        {
            ArgumentOutOfRangeException.ThrowIfNotFinite(capsule.PointA, nameof(capsules));
            ArgumentOutOfRangeException.ThrowIfNotFinite(capsule.PointB, nameof(capsules));
            ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(capsule.Radius, nameof(capsules));
        }
        if (deltaTime == 0f)
            return;

        PushByAir(deltaTime, wind);
        for (var i = 0; i < _positions.Length; i++)
        {
            if (_inverseMasses[i] == 0f)
                _pinStarts[i] = _positions[i];
        }

        var substeps = _settings.Substeps;
        var h = deltaTime / substeps;
        var gravity = _settings.Gravity;
        var keep = MathF.Pow(1f - _settings.Damping, h);
        for (var substep = 1; substep <= substeps; substep++)
        {
            for (var i = 0; i < _positions.Length; i++)
            {
                _previous[i] = _positions[i];
                if (_inverseMasses[i] == 0f)
                {
                    _positions[i] = Vector3.Lerp(_pinStarts[i], _pinTargets[i], substep / (float)substeps);
                    continue;
                }
                _velocities[i] = (_velocities[i] + (gravity + _air[i]) * h) * keep;
                _positions[i] += _velocities[i] * h;
            }
            SolveLinks(h);
            foreach (ref readonly var capsule in capsules)
                PushOut(in capsule);
            for (var i = 0; i < _positions.Length; i++)
                _velocities[i] = (_positions[i] - _previous[i]) / h;
        }
    }

    private int IndexOf(int column, int row)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(column);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(column, Columns);
        ArgumentOutOfRangeException.ThrowIfNegative(row);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(row, Rows);
        return row * Columns + column;
    }

    private void Place(Vector3 origin, Vector3 width, Vector3 length)
    {
        for (var row = 0; row < Rows; row++)
        {
            for (var column = 0; column < Columns; column++)
            {
                _positions[row * Columns + column] = origin + width * (column / (Columns - 1f)) + length * (row / (Rows - 1f));
            }
        }
        _positions.CopyTo(_previous, 0);
        _positions.CopyTo(_pinTargets, 0);
        Array.Clear(_velocities);
    }

    private Link[] CreateLinks()
    {
        // Compliance is the inverse of stiffness, in meters per newton. Threads barely stretch, the weave shears a little and folds easily.
        const float shear = 1e-4f;
        var bend = 1e-3f * MathF.Pow(1e4f, _settings.Softness);
        var links = new List<Link>(_positions.Length * 6);
        void Add(int a, int b, float compliance) => links.Add(new Link(a, b, Vector3.Distance(_positions[a], _positions[b]), compliance));
        for (var row = 0; row < Rows; row++)
        {
            for (var column = 0; column < Columns; column++)
            {
                var i = row * Columns + column;
                if (column + 2 < Columns)
                    Add(i, i + 2, bend);
                if (row + 2 < Rows)
                    Add(i, i + 2 * Columns, bend);
                if (column + 1 < Columns && row + 1 < Rows)
                {
                    Add(i, i + Columns + 1, shear);
                    Add(i + 1, i + Columns, shear);
                }
                if (column + 1 < Columns)
                    Add(i, i + 1, 0f);
                if (row + 1 < Rows)
                    Add(i, i + Columns, 0f);
            }
        }
        return [.. links];
    }

    // Extended position-based dynamics: with small substeps, one pass per substep is enough and the stiffness does not depend on their number.
    private void SolveLinks(float h)
    {
        ref var positions = ref MemoryMarshal.GetArrayDataReference(_positions);
        ref var inverseMasses = ref MemoryMarshal.GetArrayDataReference(_inverseMasses);
        var scale = 1f / (h * h);
        foreach (ref readonly var link in _links.AsSpan())
        {
            ref var a = ref Unsafe.Add(ref positions, link.A);
            ref var b = ref Unsafe.Add(ref positions, link.B);
            var inverseA = Unsafe.Add(ref inverseMasses, link.A);
            var inverseB = Unsafe.Add(ref inverseMasses, link.B);
            var delta = b - a;
            var distance = delta.Length();
            if (inverseA + inverseB == 0f || distance < 1e-9f)
                continue;
            var correction = delta * ((distance - link.Length) / (distance * (inverseA + inverseB + link.Compliance * scale)));
            a += correction * inverseA;
            b -= correction * inverseB;
        }
    }

    /// <summary>Finds the acceleration that the air gives to each particle, from the pressure on the cells around it.</summary>
    private void PushByAir(float deltaTime, Vector3 wind)
    {
        Array.Clear(_air);
        if (_settings.AirDrag == 0f)
            return;
        for (var row = 0; row + 1 < Rows; row++)
        {
            for (var column = 0; column + 1 < Columns; column++)
            {
                var a = row * Columns + column;
                var c = a + Columns;
                var doubleArea = Vector3.Cross(_positions[c + 1] - _positions[a], _positions[c] - _positions[a + 1]);
                var size = doubleArea.Length();
                if (size < 1e-9f)
                    continue;
                var normal = doubleArea / size;
                var speed = Vector3.Dot(wind - (_velocities[a] + _velocities[a + 1] + _velocities[c] + _velocities[c + 1]) * 0.25f, normal);
                var force = normal * (0.5f * AirDensity * _settings.AirDrag * size * 0.5f * speed * MathF.Abs(speed) * 0.25f);
                _air[a] += force;
                _air[a + 1] += force;
                _air[c] += force;
                _air[c + 1] += force;
            }
        }
        for (var i = 0; i < _air.Length; i++)
        {
            var acceleration = _air[i] / _masses[i];
            // Air can bring the cloth to its own speed within one step, but not beyond it.
            var limit = (wind - _velocities[i]).Length() / deltaTime;
            var size = acceleration.Length();
            _air[i] = size > limit ? acceleration * (limit / size) : acceleration;
        }
    }

    private void PushOut(in ClothCapsule capsule)
    {
        var axis = capsule.PointB - capsule.PointA;
        var inverseLength = axis.LengthSquared() > 1e-12f ? 1f / axis.LengthSquared() : 0f;
        var radius = capsule.Radius + _settings.Thickness;
        for (var i = 0; i < _positions.Length; i++)
        {
            if (_inverseMasses[i] == 0f)
                continue;
            var along = Math.Clamp(Vector3.Dot(_positions[i] - capsule.PointA, axis) * inverseLength, 0f, 1f);
            var nearest = capsule.PointA + axis * along;
            var offset = _positions[i] - nearest;
            var distance = offset.Length();
            if (distance >= radius)
                continue;
            var normal = distance > 1e-6f ? offset / distance : Vector3.UnitY;
            var surface = nearest + normal * radius;
            var slide = surface - _previous[i];
            slide -= normal * Vector3.Dot(slide, normal);
            _positions[i] = surface - slide * _settings.Friction;
        }
    }
}
