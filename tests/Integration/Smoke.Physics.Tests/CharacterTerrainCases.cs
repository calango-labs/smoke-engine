using System.Numerics;

namespace Smoke.Physics.Tests;

/// <summary>
/// Characters walking over heightmap terrain, which is one static triangle-mesh collider per chunk.
/// Regression coverage for characters falling through the ground they were walking on.
/// </summary>
internal static class CharacterTerrainCases
{
    private const float StepSeconds = 1f / 60;
    private const int ChunkGrid = 2;
    private const float ChunkMeters = 100f;
    private const int SamplesPerAxis = 201;
    private const float WorldMeters = ChunkGrid * ChunkMeters;
    private const float MinHeightMeters = 0f;
    private const float MaxHeightMeters = 100f;
    private const float MaxBelowMeters = 0.5f;
    private const int SeedCount = 10;
    private const int WanderSteps = 60 * 20;
    private const int CrossingSteps = 60 * 22;
    private const int ChaserCount = 8;
    private const float MinLoneWalkerTravelMeters = 5f;

    private static readonly CharacterControllerSettings PlayerSettings = new()
    {
        Radius = 0.35f,
        Height = 1.8f,
        MaxStepHeight = 0.3f,
        MaxSlopeDegrees = 45f,
        GroundSnapDistance = 0.3f,
        JumpSpeed = 4.6f,
        PushForce = 80f,
        EnableCharacterContacts = true
    };

    private static readonly CharacterControllerSettings ChaserSettings = PlayerSettings with { JumpSpeed = 0f, PushForce = 20f };

    // Broad hills plus a bump lattice. The bump wave number sets the slopes: gentle terrain stays well below the
    // character's 45 degree limit, bumpy reaches it and steep terrain exceeds it.
    private static readonly TerrainProfile Gentle = new(Hills: 4f, Bump: 0f, BumpWaveNumber: 0f);
    private static readonly TerrainProfile Bumpy = new(Hills: 4f, Bump: 1.5f, BumpWaveNumber: 0.5f);
    private static readonly TerrainProfile Steep = new(Hills: 5f, Bump: 2f, BumpWaveNumber: 0.9f);

    public static void ValidateLoneWalkerOnBumpyTerrain() =>
        RequireNeverBelowTerrain(Bumpy, "a lone walker on bumpy terrain", chasers: 0, jumps: false, crossing: false);

    public static void ValidateLoneWalkerOnTerrainSteeperThanTheSlopeLimit()
    {
        using (var terrain = new Terrain(Steep, seed: 1))
            Require(terrain.MaxSlopeDegrees > PlayerSettings.MaxSlopeDegrees + 5,
                $"the steep profile exceeds the slope limit (got {terrain.MaxSlopeDegrees:F1} degrees)");
        RequireNeverBelowTerrain(Steep, "a lone walker on terrain steeper than the slope limit", chasers: 0, jumps: false, crossing: false);
    }

    public static void ValidateJumpingWalker() =>
        RequireNeverBelowTerrain(Bumpy, "a jumping walker on bumpy terrain", chasers: 0, jumps: true, crossing: false);

    public static void ValidateChasersOnGentleTerrain() =>
        RequireNeverBelowTerrain(Gentle, "a walker with chasers on gentle terrain", ChaserCount, jumps: true, crossing: false);

    public static void ValidateChasersOnBumpyTerrain() =>
        RequireNeverBelowTerrain(Bumpy, "a walker with chasers on bumpy terrain", ChaserCount, jumps: true, crossing: false);

    public static void ValidateChunkBorderCrossing()
    {
        RequireNeverBelowTerrain(Bumpy, "a walker crossing chunk borders on bumpy terrain", chasers: 0, jumps: false, crossing: true);
        RequireNeverBelowTerrain(Gentle, "a walker with chasers crossing chunk borders", ChaserCount, jumps: false, crossing: true);
    }

    /// <summary>A character that starts inside the ground is lifted out of it instead of falling through the mesh.</summary>
    public static void ValidateEmbeddedCharacterIsLiftedOutOfTerrain()
    {
        using var terrain = new Terrain(Gentle, seed: 3);
        foreach (var depth in new[] { 0.002f, 0.02f, 0.1f, 0.25f })
        {
            var x = WorldMeters * 0.5f + depth * 40;
            var z = WorldMeters * 0.5f;
            using var character = new CharacterController(terrain.World, PlayerSettings, new Vector3(x, terrain.Surface(x, z) - depth, z));
            CharacterState state = default;
            for (var step = 0; step < 60; step++)
                state = character.Step(default, StepSeconds);
            var above = state.Position.Y - terrain.Surface(state.Position.X, state.Position.Z);
            Require(state.IsGrounded && above is > -0.05f and < 0.15f,
                $"a character embedded {depth} m is lifted onto the surface and grounded (got {above:F3} m above, {state})");
        }
    }

    private static void RequireNeverBelowTerrain(TerrainProfile profile, string scenario, int chasers, bool jumps, bool crossing)
    {
        var worst = 0f;
        var worstSeed = 0;
        var failures = 0;
        for (var seed = 1; seed <= SeedCount; seed++)
        {
            using var terrain = new Terrain(profile, seed);
            var below = Simulate(terrain, seed, chasers, jumps, crossing);
            if (below >= MaxBelowMeters)
                failures++;
            if (below > worst)
            {
                worst = below;
                worstSeed = seed;
            }
        }

        Require(worst < MaxBelowMeters,
            $"{scenario} never drops more than {MaxBelowMeters} m below the terrain over {SeedCount} seeds ({failures} failed, worst {worst:F2} m, seed {worstSeed})");
    }

    /// <summary>Returns how far below the terrain surface any character got, or 0 when none went below it.</summary>
    private static float Simulate(Terrain terrain, int seed, int chasers, bool jumps, bool crossing)
    {
        var random = new Random(seed);
        var center = WorldMeters * 0.5f;
        var start = crossing ? new Vector2(30 + random.Next(20), 30 + random.Next(20)) : new Vector2(center, center);
        using var player = new CharacterController(terrain.World, PlayerSettings, terrain.Spawn(start.X, start.Y));
        var chaser = new CharacterController[chasers];
        try
        {
            for (var i = 0; i < chaser.Length; i++)
            {
                var angle = i * MathF.Tau / chaser.Length;
                chaser[i] = new CharacterController(terrain.World, ChaserSettings,
                    terrain.Spawn(start.X + MathF.Cos(angle) * 12f, start.Y + MathF.Sin(angle) * 12f));
            }

            var heading = crossing ? MathF.PI * 0.25f + (random.NextSingle() - 0.5f) * 0.4f : 0f;
            var move = Vector2.Zero;
            var worst = 0f;
            var travelled = 0f;
            var steps = crossing ? CrossingSteps : WanderSteps;
            for (var step = 0; step < steps; step++)
            {
                if (crossing)
                    move = new Vector2(MathF.Cos(heading), MathF.Sin(heading)) * 4.5f;
                else if (step % 45 == 0)
                {
                    var angle = random.NextSingle() * MathF.Tau;
                    move = new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * (random.Next(3) == 0 ? 0f : random.Next(2) == 0 ? 3.8f : 6.2f);
                }

                var jump = jumps && random.Next(40) == 0;
                var before = player.State.Position;
                var state = player.Step(new CharacterInput(move, jump), StepSeconds);
                travelled += Vector3.Distance(before, state.Position);
                foreach (var controller in chaser)
                {
                    var to = new Vector2(state.Position.X - controller.State.Position.X, state.Position.Z - controller.State.Position.Z);
                    var velocity = to.LengthSquared() > 0.64f ? Vector2.Normalize(to) * 3.2f : Vector2.Zero;
                    controller.Step(new CharacterInput(velocity), StepSeconds);
                }

                terrain.World.Step(StepSeconds);
                worst = MathF.Max(worst, terrain.Below(state.Position));
                foreach (var controller in chaser)
                    worst = MathF.Max(worst, terrain.Below(controller.State.Position));
                if (worst > 10f)
                    break;
            }

            // A walker boxed in by its chasers legitimately stays put, so only a lone walker has to keep moving.
            Require(chasers > 0 || travelled > MinLoneWalkerTravelMeters,
                $"the lone walker actually moved in seed {seed} (travelled {travelled:F1} m, ended {player.State})");
            return worst;
        }
        finally
        {
            foreach (var controller in chaser)
                controller?.Dispose();
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private readonly record struct TerrainProfile(float Hills, float Bump, float BumpWaveNumber);

    /// <summary>A square heightmap of <see cref="ChunkGrid"/> by <see cref="ChunkGrid"/> chunks added one mesh per chunk.</summary>
    private sealed class Terrain : IDisposable
    {
        private readonly WorldHeightmapDescriptor _descriptor;
        private readonly ushort[] _samples;

        public Terrain(TerrainProfile profile, int seed)
        {
            _descriptor = WorldHeightmapDescriptor.CreateExactChunkAligned(SamplesPerAxis, ChunkMeters, ChunkGrid, MinHeightMeters, MaxHeightMeters);
            _samples = new ushort[_descriptor.TotalSampleCount];
            var random = new Random(seed * 7919);
            var phase = new float[4];
            for (var i = 0; i < phase.Length; i++)
                phase[i] = random.NextSingle() * MathF.Tau;
            for (var z = 0; z < SamplesPerAxis; z++)
                for (var x = 0; x < SamplesPerAxis; x++)
                {
                    var wx = x * _descriptor.HorizontalScaleX;
                    var wz = z * _descriptor.HorizontalScaleZ;
                    var meters = 40f + profile.Hills * (MathF.Sin(wx * 0.06f + phase[0]) + MathF.Cos(wz * 0.05f + phase[1])) +
                        profile.Bump * MathF.Sin(wx * profile.BumpWaveNumber + phase[2]) * MathF.Cos(wz * profile.BumpWaveNumber + phase[3]);
                    var normalized = (meters - MinHeightMeters) / (MaxHeightMeters - MinHeightMeters);
                    _samples[_descriptor.GetSampleIndex(x, z)] = (ushort)Math.Clamp((int)MathF.Round(normalized * 65535f), 0, 65535);
                }

            World = new PhysicsWorld(new Vector3(0f, -9.81f, 0f));
            for (var chunkZ = 0; chunkZ < ChunkGrid; chunkZ++)
                for (var chunkX = 0; chunkX < ChunkGrid; chunkX++)
                    World.AddStaticHeightmapChunk(in _descriptor, chunkX, chunkZ, _samples);
        }

        public PhysicsWorld World { get; }

        /// <summary>The steepest triangle face in degrees from horizontal.</summary>
        public float MaxSlopeDegrees
        {
            get
            {
                var steepest = 0f;
                var cell = _descriptor.HorizontalScaleX;
                for (var z = 0; z < SamplesPerAxis - 1; z++)
                    for (var x = 0; x < SamplesPerAxis - 1; x++)
                    {
                        var h = Height(x, z);
                        var slope = MathF.Max(MathF.Abs(Height(x + 1, z) - h), MathF.Abs(Height(x, z + 1) - h)) / cell;
                        steepest = MathF.Max(steepest, slope);
                    }

                return MathF.Atan(steepest) * (180f / MathF.PI);
            }
        }

        public Vector3 Spawn(float x, float z) => new(x, Surface(x, z) + 0.05f, z);

        public float Below(Vector3 position) => Surface(position.X, position.Z) - position.Y;

        /// <summary>The height of the collision mesh, which splits each cell along its (x0, z0) to (x1, z1) diagonal.</summary>
        public float Surface(float x, float z)
        {
            var gx = Math.Clamp(x / _descriptor.HorizontalScaleX, 0f, SamplesPerAxis - 1);
            var gz = Math.Clamp(z / _descriptor.HorizontalScaleZ, 0f, SamplesPerAxis - 1);
            var x0 = Math.Min((int)gx, SamplesPerAxis - 2);
            var z0 = Math.Min((int)gz, SamplesPerAxis - 2);
            var tx = gx - x0;
            var tz = gz - z0;
            var h00 = Height(x0, z0);
            var h11 = Height(x0 + 1, z0 + 1);
            return tz >= tx
                ? (1 - tz) * h00 + tx * h11 + (tz - tx) * Height(x0, z0 + 1)
                : (1 - tx) * h00 + tz * h11 + (tx - tz) * Height(x0 + 1, z0);
        }

        public void Dispose() => World.Dispose();

        private float Height(int sampleX, int sampleZ) => _descriptor.DecodeHeightMeters(_samples[_descriptor.GetSampleIndex(sampleX, sampleZ)]);
    }
}
