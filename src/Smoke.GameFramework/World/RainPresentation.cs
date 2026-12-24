using Smoke.Graphics.Abstractions;
using Smoke.Physics;
using Smoke.Extensions;
using System.Numerics;

namespace Smoke.World;

/// <summary>An additional world surface that can intercept rain, such as authored water without a physics collider.</summary>
public interface IRainImpactSurface
{
    /// <summary>Returns a hit within the normalized ray's range, with its distance in meters and its world-space normal.</summary>
    bool TryRaycast(Vector3 origin, Vector3 direction, float maxDistance, out float distance, out Vector3 normal);
}

public sealed record RainOptions(int DropCapacity = 3072, int SplashCapacity = 96, float Radius = 14f)
{
    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(DropCapacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(SplashCapacity);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(Radius);
    }
}

/// <summary>Streams a bounded volume of wind-driven rain around the camera using the scene's existing depth and collision.</summary>
public sealed class RainPresentation : IDisposable
{
    private readonly float _radius;
    private const float MaxFallDistance = 23f;

    private static readonly Vector3 RainTint = new(0.58f, 0.67f, 0.73f);
    private static readonly ViewportMeshInstance Hidden = new(Vector3.Zero, Quaternion.Identity, Vector3.One)
    { Visible = false, CastsShadow = false };
    private static readonly ParticleEmitterConfig Splash = new()
    {
        MinLifetimeSeconds = 0.10f,
        MaxLifetimeSeconds = 0.24f,
        MinSpeed = 0.32f,
        MaxSpeed = 0.95f,
        SpreadRadians = 0.97f,
        SpawnRadius = 0.012f,
        Gravity = new Vector3(0f, -6f, 0f),
        StartScale = 0.041f,
        EndScale = 0.015f,
        StartOpacity = 0.42f,
        StartColor = RainTint,
        EndColor = RainTint
    };

    private struct Drop
    {
        public Vector3 Origin;
        public Vector3 Direction;
        public Vector3 ImpactNormal;
        public float Travel;
        public float Distance;
        public float Speed;
        public float Width;
    }

    private readonly Drop[] _drops;
    private readonly ViewportMeshInstance[] _dropPoses;
    private readonly ViewportMeshInstance[] _splashPoses;
    private readonly ParticleSystem _splashes;
    private readonly Random _random = new(8931);
    private readonly IViewportRenderer _renderer;
    private readonly MeshBatchHandle _dropBatch;
    private MeshBatchHandle _splashBatch;
    private Vector3 _previousEye;
    private float _emission;
    private float _intensity;
    private int _count;
    private int _lastDropCount;
    private int _lastSplashCount;

    public RainPresentation(IViewportRenderer renderer, RainOptions? options = null)
    {
        options ??= new RainOptions();
        options.Validate();
        _radius = options.Radius;
        _drops = new Drop[options.DropCapacity];
        _dropPoses = new ViewportMeshInstance[options.DropCapacity];
        _splashPoses = new ViewportMeshInstance[options.SplashCapacity];
        _splashes = new ParticleSystem(options.SplashCapacity);
        _renderer = renderer;
        Array.Fill(_dropPoses, Hidden);
        Array.Fill(_splashPoses, Hidden);
        var sampler = new MeshSampler(TextureAddressMode.ClampToEdge, TextureAddressMode.ClampToEdge,
            TextureFilter.Linear, TextureFilter.Linear);
        var mesh = CreateMesh();
        var textures = new[] { new MeshTexture(0, sampler) };
        _dropBatch = renderer.AddMeshBatch(mesh, _dropPoses, new[] { CreateDropTexture() }, textures);
        try
        {
            _splashBatch = renderer.AddMeshBatchSharedMaterials(_dropBatch, mesh, _splashPoses);
        }
        catch
        {
            renderer.RemoveMeshBatch(_dropBatch);
            throw;
        }
    }

    public void Dispose()
    {
        if (!_splashBatch.IsValid)
            return;
        _renderer.RemoveMeshBatch(_splashBatch);
        _renderer.RemoveMeshBatch(_dropBatch);
        _splashBatch = default;
    }

    /// <summary>Updates precipitation from a normalized intensity and a world-space wind velocity in meters per second.</summary>
    public void Update(IRaycastSource? physics, Vector3 eye, float dt, float intensity, Vector3 windVelocity,
        bool submerged = false, IRainImpactSurface? additionalSurface = null)
    {
        ObjectDisposedException.ThrowIf(!_splashBatch.IsValid, this);
        if (submerged || Vector3.DistanceSquared(eye, _previousEye) > _radius * _radius)
        {
            _count = 0;
            _emission = 0f;
            _splashes.Clear();
        }
        _previousEye = eye;
        var target = submerged ? 0f : Math.Clamp(intensity, 0f, 1f);
        dt = Math.Clamp(dt, 0f, 0.10f);
        _intensity = float.Lerp(_intensity, target, 1f - MathF.Exp(-2.5f * dt));
        if (!submerged)
            UpdateDrops(dt, eye);
        if (!submerged && _intensity > 0.005f)
        {
            _emission += RainDropsPerSecond(_intensity) * dt;
            var spawnCount = Math.Min((int)_emission, _drops.Length - _count);
            _emission %= 1f;
            var drift = new Vector3(windVelocity.X, 0f, windVelocity.Z) * 0.52f;
            for (var i = 0; i < spawnCount; i++)
                SpawnDrop(physics, eye, drift, additionalSurface);
        }
        _splashes.Update(dt);
        Submit(eye);
    }

    private static float RainDropsPerSecond(float intensity) =>
        intensity * float.Lerp(650f, 3400f, MathF.Pow(Math.Clamp(intensity / 0.75f, 0f, 1f), 1.35f));

    private void SpawnDrop(IRaycastSource? physics, Vector3 eye, Vector3 drift, IRainImpactSurface? additionalSurface)
    {
        var angle = _random.NextSingle() * MathF.Tau;
        var radius = MathF.Sqrt(_random.NextSingle()) * _radius;
        var origin = eye + new Vector3(MathF.Cos(angle) * radius, 7f + _random.NextSingle() * 5f, MathF.Sin(angle) * radius);
        var velocity = drift - Vector3.UnitY * float.Lerp(11f, 19f, _random.NextSingle());
        var speed = velocity.Length();
        var direction = velocity / speed;
        var distance = MaxFallDistance;
        var normal = Vector3.Zero;
        if (physics is not null && physics.Raycast(origin, direction, distance, CollisionLayer.WorldStatic, out var hit))
        {
            distance = hit.Distance;
            normal = hit.Normal;
        }

        if (additionalSurface is not null &&
            additionalSurface.TryRaycast(origin, direction, distance, out var surfaceDistance, out var surfaceNormal))
        {
            distance = surfaceDistance;
            normal = surfaceNormal;
        }

        _drops[_count++] = new Drop
        {
            Origin = origin,
            Direction = direction,
            ImpactNormal = normal,
            Distance = distance,
            Speed = speed,
            Width = float.Lerp(0.015f, 0.044f, _random.NextSingle())
        };
    }

    private void UpdateDrops(float dt, Vector3 eye)
    {
        var i = 0;
        while (i < _count)
        {
            ref var drop = ref _drops[i];
            drop.Travel += drop.Speed * dt;
            if (drop.Travel < drop.Distance)
            {
                i++;
                continue;
            }

            var point = drop.Origin + drop.Direction * drop.Distance;
            if (drop.ImpactNormal.Y > 0.4f && Vector3.DistanceSquared(eye, point) < 7f * 7f &&
                _random.NextSingle() < 0.36f)
            {
                var splash = Splash with { BaseDirection = drop.ImpactNormal };
                _splashes.EmitBurst(point + drop.ImpactNormal * 0.025f, in splash, 3);
            }
            drop = _drops[--_count];
        }
    }

    private void Submit(Vector3 eye)
    {
        for (var i = 0; i < _count; i++)
        {
            ref readonly var drop = ref _drops[i];
            var exposure = float.Lerp(0.020f, 0.038f, _intensity);
            var length = float.Clamp(drop.Travel, 0.002f, drop.Speed * exposure);
            var center = drop.Origin + drop.Direction * (drop.Travel - length * 0.5f);
            var towardEye = eye - center;
            var up = -drop.Direction;
            var right = Vector3.Cross(up, towardEye);
            var rightLength = right.Length();
            var distance = towardEye.Length();
            var opacity = float.Clamp((distance - 0.35f) * 1.5f, 0f, 1f)
                * float.Clamp((_radius + 1f - distance) / 4f, 0f, 1f) * (0.43f + 0.38f * _intensity);
            if (rightLength <= 1e-4f || opacity <= 0.005f)
            {
                _dropPoses[i] = Hidden;
                continue;
            }
            right /= rightLength;
            var forward = Vector3.Cross(right, up);
            var basis = new Matrix4x4(
                right.X, right.Y, right.Z, 0f,
                up.X, up.Y, up.Z, 0f,
                forward.X, forward.Y, forward.Z, 0f,
                0f, 0f, 0f, 1f);
            _dropPoses[i] = new ViewportMeshInstance(center, Quaternion.CreateFromRotationMatrix(basis),
                new Vector3(drop.Width, length, 1f))
            { Opacity = opacity, CastsShadow = false };
        }
        for (var i = _count; i < _lastDropCount; i++)
            _dropPoses[i] = Hidden;
        for (var i = 0; i < Math.Max(_count, _lastDropCount); i++)
            _renderer.SetMeshBatchInstance(_dropBatch, i, _dropPoses[i]);
        _lastDropCount = _count;

        if (_splashes.ActiveCount == 0 && _lastSplashCount == 0)
            return;
        var count = _splashes.BuildInstances(eye, _splashPoses);
        for (var i = 0; i < Math.Max(count, _lastSplashCount); i++)
            _renderer.SetMeshBatchInstance(_splashBatch, i, _splashPoses[i]);
        _lastSplashCount = count;
    }

    private static MeshData CreateMesh()
    {
        const string name = "Rain";
        MeshVertex[] vertices =
        [
            new(-0.5f, -0.5f, 0f, 1f, 1f, 1f, 0f, 0f, 1f, 0f, 1f),
            new( 0.5f, -0.5f, 0f, 1f, 1f, 1f, 0f, 0f, 1f, 1f, 1f),
            new( 0.5f,  0.5f, 0f, 1f, 1f, 1f, 0f, 0f, 1f, 1f, 0f),
            new(-0.5f,  0.5f, 0f, 1f, 1f, 1f, 0f, 0f, 1f, 0f, 0f)
        ];
        var material = new MeshMaterial(name, RainTint.X, RainTint.Y, RainTint.Z, 1f, 0f, 0.8f)
        {
            BaseColorTextureIndex = 0,
            AlphaMode = MaterialAlphaMode.Blend,
            ShaderPreset = MaterialShaderPreset.RainScattering,
            DoubleSided = true,
            EmissiveRed = 0.07f,
            EmissiveGreen = 0.09f,
            EmissiveBlue = 0.11f
        };
        return MeshData.CreateFromOwnedArrays(name, vertices, [0, 1, 2, 0, 2, 3], [new MeshPrimitive(0, 6, 0)], [material]);
    }

    private static RgbaTextureImage CreateDropTexture()
    {
        const int size = 32;
        var pixels = new byte[size * size * 4];
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
            {
                var u = 2f * x / (size - 1) - 1f;
                var v = (float)y / (size - 1);
                var width = 0.28f + v * 0.72f;
                var edge = MathF.Max(0f, 1f - MathF.Abs(u) / width);
                var tip = MathF.Min(v * 1.45f, (1f - v) * 10f);
                var i = (y * size + x) * 4;
                pixels[i] = pixels[i + 1] = pixels[i + 2] = 255;
                pixels[i + 3] = (byte)(255f * Math.Clamp(edge * tip, 0f, 1f));
            }
        return new RgbaTextureImage(size, size, pixels);
    }
}
