using Smoke.Extensions;
using Smoke.Graphics.Abstractions;
using Smoke.Physics;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Smoke.World;

/// <summary>
/// Waves and foam that bodies leave on the water: a height field solved with the wave equation in a window that follows a point,
/// usually the player. Moving bodies push water up ahead of them and pull it down behind, so wakes spread, cross and fade on
/// their own. Waves die out at the edge of the window. Presentation only: it does not move bodies.
/// </summary>
/// <remarks>Fixed step, no allocation after construction. A field at rest costs nothing to step.</remarks>
public sealed class WaterRippleField
{
    private const int N = WaterRippleLayout.Resolution;
    private const float Cell = WaterRippleLayout.CellSize;
    private const float MaximumStepSeconds = 1f / 30f;
    /// <summary>Speed of the waves in m/s. A body faster than this leaves a V-shaped wake.</summary>
    public const float WaveSpeed = 1.5f;
    private const float WaveDamping = 0.75f;
    private const float FoamLifetimeSeconds = 3f;
    private const float MaximumHeight = 0.35f;
    private const int EdgeCells = 14;
    private const float RestHeight = 4e-4f;
    private const float RestFoam = 6e-3f;

    private readonly float[] _height = new float[N * N];
    private readonly float[] _velocity = new float[N * N];
    private readonly float[] _foam = new float[N * N];
    private readonly float[] _scratch = new float[N * N];
    private readonly float[] _edge = new float[N];
    private int _originX;
    private int _originZ;

    public WaterRippleField()
    {
        for (var i = 0; i < N; i++)
        {
            var t = Math.Clamp(Math.Min(i, N - 1 - i) / (float)EdgeCells, 0f, 1f);
            _edge[i] = t * t * (3f - 2f * t);
        }
    }

    /// <summary>False when the water is at rest, so there is nothing to step or draw.</summary>
    public bool IsActive { get; private set; }

    /// <summary>World XZ of the low corner of the window.</summary>
    public Vector2 Origin => new(_originX * Cell, _originZ * Cell);

    public void Clear()
    {
        Array.Clear(_height);
        Array.Clear(_velocity);
        Array.Clear(_foam);
        IsActive = false;
    }

    /// <summary>Centres the window on a point. Waves keep their place in the world; those that leave the window are lost.</summary>
    public void Follow(Vector2 center)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(center.X);
        ArgumentOutOfRangeException.ThrowIfNotFinite(center.Y);
        var x = (int)MathF.Floor(center.X / Cell) - N / 2;
        var z = (int)MathF.Floor(center.Y / Cell) - N / 2;
        var dx = x - _originX;
        var dz = z - _originZ;
        // Moving every array for each 12 cm walked is wasted work; the edge fade leaves room to lag behind.
        if (Math.Abs(dx) < 8 && Math.Abs(dz) < 8)
            return;
        _originX = x;
        _originZ = z;
        if (!IsActive)
            return;
        if (Math.Abs(dx) >= N || Math.Abs(dz) >= N)
        {
            Clear();
            return;
        }
        Shift(_height, dx, dz);
        Shift(_velocity, dx, dz);
        Shift(_foam, dx, dz);
    }

    /// <summary>A body of the given radius moving through the surface for one step. Ahead of it the water rises, behind it falls.</summary>
    /// <param name="strength">Share of the body that meets the surface, 0 to 1.</param>
    public void Stir(Vector2 position, Vector2 velocity, float radius, float strength, float deltaSeconds)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(radius);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(deltaSeconds);
        var speed = velocity.Length();
        if (!float.IsFinite(speed) || speed < 0.05f || strength <= 0f)
            return;
        var direction = velocity / speed;
        var push = MathF.Min(speed, 7f) * Math.Min(strength, 1f) * 2.6f * deltaSeconds;
        var froth = Math.Clamp((speed - 0.5f) * 0.55f, 0f, 3f) * Math.Min(strength, 1f) * deltaSeconds * 1.8f;
        Paint(position, radius, direction, push, 0f, froth);
    }

    /// <summary>A vehicle wading or floating: each wheel station pushes its corner of the body, so foam trails from both sides.</summary>
    /// <param name="level">Height of the still water.</param>
    /// <param name="wheelRadius">Wheel radius, which sets how deep a wheel must be to push with its full strength.</param>
    public void StirVehicle(in VehicleState pose, int wheelCount, float level, float wheelRadius, float deltaSeconds)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(wheelRadius);
        for (var i = 0; i < wheelCount; i++)
        {
            var hub = pose.Wheels[i].HubWorldPosition;
            var depth = level - (hub.Y - wheelRadius);
            // Once the hubs are well below the surface the roof is under too, and nothing breaks the surface.
            if (depth <= 0f || depth > wheelRadius + 1.6f)
                continue;
            var velocity = pose.LinearVelocity + Vector3.Cross(pose.AngularVelocity, hub - pose.Position);
            Stir(new Vector2(hub.X, hub.Z), new Vector2(velocity.X, velocity.Z), 0.55f, 0.55f * depth / wheelRadius, deltaSeconds);
        }
    }

    /// <summary>Something hits the surface at the given speed: a hollow with a raised rim, and foam.</summary>
    public void Splash(Vector2 position, float radius, float speed)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(radius);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(speed);
        var strength = MathF.Min(speed, 8f);
        Paint(position, radius, Vector2.Zero, 0f, strength * 0.22f, Math.Clamp(strength * 0.16f, 0f, 0.9f));
    }

    public void Step(float deltaSeconds)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(deltaSeconds);
        if (!IsActive || deltaSeconds == 0f)
            return;
        var dt = MathF.Min(deltaSeconds, MaximumStepSeconds);
        var stiffness = WaveSpeed * WaveSpeed / (Cell * Cell) * dt;
        var damping = MathF.Exp(-WaveDamping * dt);
        var peak = Vector<float>.Zero;
        for (var z = 1; z < N - 1; z++)
        {
            var row = z * N;
            var h = _height.AsSpan(row, N);
            var up = _height.AsSpan(row - N, N);
            var down = _height.AsSpan(row + N, N);
            var v = _velocity.AsSpan(row, N);
            var rowDamping = damping * _edge[z];
            var x = 1;
            for (; x <= N - 1 - Vector<float>.Count; x += Vector<float>.Count)
            {
                var laplacian = new Vector<float>(h[(x - 1)..]) + new Vector<float>(h[(x + 1)..])
                    + new Vector<float>(up[x..]) + new Vector<float>(down[x..]) - 4f * new Vector<float>(h[x..]);
                ((new Vector<float>(v[x..]) + laplacian * stiffness) * new Vector<float>(_edge.AsSpan(x)) * rowDamping).CopyTo(v[x..]);
            }
            for (; x < N - 1; x++)
                v[x] = (v[x] + (h[x - 1] + h[x + 1] + up[x] + down[x] - 4f * h[x]) * stiffness) * _edge[x] * rowDamping;
        }

        // Heights ease back to level, which also removes any offset the pushes leave.
        var ease = new Vector<float>(MathF.Exp(-0.35f * dt));
        var step = new Vector<float>(dt);
        var limit = new Vector<float>(MaximumHeight);
        var heights = MemoryMarshal.Cast<float, Vector<float>>(_height.AsSpan());
        var velocities = MemoryMarshal.Cast<float, Vector<float>>(_velocity.AsSpan());
        for (var i = 0; i < heights.Length; i++)
        {
            heights[i] = Vector.Min(Vector.Max(heights[i] * ease + velocities[i] * step, -limit), limit);
            peak = Vector.Max(peak, Vector.Abs(heights[i]));
        }

        var foamPeak = StepFoam(dt);
        var highest = 0f;
        for (var i = 0; i < Vector<float>.Count; i++)
            highest = MathF.Max(highest, peak[i]);
        if (highest < RestHeight && foamPeak < RestFoam)
            Clear();
    }

    /// <summary>Height of the ripples in metres at a world position, 0 outside the window.</summary>
    public float HeightAt(Vector2 position) => Sample(_height, position);

    /// <summary>Foam cover from 0 to 1 at a world position, 0 outside the window.</summary>
    public float FoamAt(Vector2 position) => Sample(_foam, position);

    /// <summary>Writes the window in the layout the renderer reads, see <see cref="WaterRippleLayout"/>.</summary>
    public void Pack(Span<uint> cells)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(cells.Length, WaterRippleLayout.CellCount);
        for (var i = 0; i < cells.Length; i++)
            cells[i] = WaterRippleLayout.Pack(_height[i], _foam[i]);
    }

    private float StepFoam(float dt)
    {
        // Foam thins out and creeps into its neighbours, so trails widen and soften as they age.
        var keep = new Vector<float>(MathF.Exp(-dt / FoamLifetimeSeconds));
        var spread = new Vector<float>(MathF.Min(2.6f * dt, 0.2f));
        var peak = Vector<float>.Zero;
        for (var z = 1; z < N - 1; z++)
        {
            var row = z * N;
            for (var x = 1; x < N - 1; x += Vector<float>.Count)
            {
                var start = row + Math.Min(x, N - 1 - Vector<float>.Count);
                var f = new Vector<float>(_foam, start);
                var around = new Vector<float>(_foam, start - 1) + new Vector<float>(_foam, start + 1)
                    + new Vector<float>(_foam, start - N) + new Vector<float>(_foam, start + N);
                var next = (f + (around * 0.25f - f) * spread) * keep;
                next.CopyTo(_scratch, start);
                peak = Vector.Max(peak, next);
            }
        }
        _scratch.AsSpan(N, N * (N - 2)).CopyTo(_foam.AsSpan(N));
        var highest = 0f;
        for (var i = 0; i < Vector<float>.Count; i++)
            highest = MathF.Max(highest, peak[i]);
        return highest;
    }

    private void Paint(Vector2 position, float radius, Vector2 direction, float push, float impact, float froth)
    {
        if (!float.IsFinite(position.X) || !float.IsFinite(position.Y))
            return;
        // Below two cells a brush would alias into the grid.
        radius = MathF.Max(radius, 2f * Cell);
        var local = position / Cell - new Vector2(_originX, _originZ);
        var reach = radius / Cell;
        var minX = Math.Max((int)MathF.Ceiling(local.X - reach), 1);
        var maxX = Math.Min((int)MathF.Floor(local.X + reach), N - 2);
        var minZ = Math.Max((int)MathF.Ceiling(local.Y - reach), 1);
        var maxZ = Math.Min((int)MathF.Floor(local.Y + reach), N - 2);
        if (minX > maxX || minZ > maxZ)
            return;
        for (var z = minZ; z <= maxZ; z++)
        {
            for (var x = minX; x <= maxX; x++)
            {
                var offset = (new Vector2(x, z) - local) / reach;
                var r2 = offset.LengthSquared();
                if (r2 >= 1f)
                    continue;
                var falloff = (1f - r2) * (1f - r2);
                var i = z * N + x;
                // Both shapes add no water overall: ahead against behind, and hollow against rim (1 - 4 r² over this falloff).
                _velocity[i] += push * 7f * Vector2.Dot(offset, direction) * falloff - impact * (1f - 4f * r2) * falloff * 4f;
                _foam[i] = MathF.Min(_foam[i] + froth * falloff, 1f);
            }
        }
        IsActive = true;
    }

    private float Sample(float[] cells, Vector2 position)
    {
        var x = position.X / Cell - _originX;
        var z = position.Y / Cell - _originZ;
        if (!(x >= 0f && z >= 0f && x < N - 1 && z < N - 1))
            return 0f;
        var cellX = (int)x;
        var cellZ = (int)z;
        var i = cellZ * N + cellX;
        return float.Lerp(float.Lerp(cells[i], cells[i + 1], x - cellX), float.Lerp(cells[i + N], cells[i + N + 1], x - cellX), z - cellZ);
    }

    private static void Shift(float[] cells, int dx, int dz)
    {
        var step = dz >= 0 ? 1 : -1;
        for (int n = 0, z = dz >= 0 ? 0 : N - 1; n < N; n++, z += step)
        {
            var target = cells.AsSpan(z * N, N);
            var source = z + dz;
            if ((uint)source >= N)
            {
                target.Clear();
                continue;
            }
            var from = cells.AsSpan(source * N, N);
            if (dx >= 0)
            {
                from[dx..].CopyTo(target);
                target[(N - dx)..].Clear();
            }
            else
            {
                from[..(N + dx)].CopyTo(target[-dx..]);
                target[..-dx].Clear();
            }
        }
    }
}
