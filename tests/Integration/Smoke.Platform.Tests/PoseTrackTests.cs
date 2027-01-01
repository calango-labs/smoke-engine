using System.Numerics;
using Smoke.Persistence;
using Smoke.Physics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class PoseTrackTests(ITestOutputHelper output)
{
    private const float Dt = 1f / 60f;

    private static byte[] Save(PoseTrack track)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream))
            track.Save(writer);
        return stream.ToArray();
    }

    private static PoseTrack Load(byte[] data)
    {
        using var reader = new BinaryReader(new MemoryStream(data));
        return PoseTrack.Load(reader);
    }

    // A car going round a circle of the given radius, facing along it.
    private static (Vector3 Position, Quaternion Orientation) OnCircle(double time, double speed, double radius, Vector3 centre)
    {
        var angle = speed * time / radius;
        var position = centre + new Vector3((float)(radius * Math.Cos(angle)), 0f, (float)(radius * Math.Sin(angle)));
        return (position, Quaternion.CreateFromAxisAngle(Vector3.UnitY, (float)-angle));
    }

    private static PoseTrack Record(int steps, int stepsPerSample, Func<int, (Vector3, Quaternion)> pose, int channels = 0)
    {
        var recorder = new PoseTrackRecorder(Dt, stepsPerSample, channels, steps * Dt);
        var values = new float[channels];
        for (var i = 0; i <= steps; i++)
        {
            for (var c = 0; c < channels; c++)
                values[c] = i * (c + 1);
            var (position, orientation) = pose(i);
            Assert.True(recorder.TryAppend(position, orientation, values));
        }

        return recorder.ToTrack();
    }

    private static float Degrees(Quaternion a, Quaternion b)
    {
        var relative = Quaternion.Conjugate(Quaternion.Normalize(a)) * Quaternion.Normalize(b);
        var sine = new Vector3(relative.X, relative.Y, relative.Z).Length();
        return 2f * MathF.Atan2(sine, MathF.Abs(relative.W)) * 180f / MathF.PI;
    }

    [Fact]
    public void RoundTripKeepsPrecisionFarFromTheOrigin()
    {
        var random = new Random(7);
        var poses = new (Vector3, Quaternion)[601];
        for (var i = 0; i < poses.Length; i++)
        {
            var q = Quaternion.Normalize(new(random.NextSingle() - 0.5f, random.NextSingle() - 0.5f,
                random.NextSingle() - 0.5f, random.NextSingle() - 0.5f));
            poses[i] = (new Vector3(4000f + i * 1.3f, random.NextSingle() * 300f, -5000f - i * 0.7f), q);
        }

        var track = Record(600, 1, i => poses[i], channels: 3);
        var loaded = Load(Save(track));
        Assert.Equal(track.Duration, loaded.Duration);
        Assert.Equal(3, loaded.ChannelCount);
        var worstPosition = 0f;
        var worstAngle = 0f;
        Span<float> a = stackalloc float[3];
        Span<float> b = stackalloc float[3];
        for (var i = 0; i <= 600; i++)
        {
            var original = track.Sample(i * Dt, a);
            var copy = loaded.Sample(i * Dt, b);
            Assert.Equal(original, copy);
            Assert.True(a.SequenceEqual(b));
            Assert.Equal(i * 2f, a[1]);
            worstPosition = MathF.Max(worstPosition, Vector3.Distance(poses[i].Item1, copy.Position));
            worstAngle = MathF.Max(worstAngle, Degrees(poses[i].Item2, copy.Orientation));
        }

        output.WriteLine($"quantisation at 5 km: {worstPosition * 1000f:F3} mm, {worstAngle:F5} deg");
        Assert.True(worstPosition < 0.0015f);
        Assert.True(worstAngle < 0.01f);
    }

    [Theory]
    [InlineData(100.0, 80.0, 0f)]
    [InlineData(200.0, 80.0, 0f)]
    [InlineData(20.0, 25.0, 0f)]
    [InlineData(100.0, 80.0, 5000f)]
    public void CubicFollowsACornerFarCloserThanALineAtTenHertz(double radius, double speed, float away)
    {
        var centre = new Vector3(away, 0f, away);
        var track = Record(600, 6, i => OnCircle(i * (double)Dt, speed, radius, centre));
        var cubic = 0f;
        var linear = 0f;
        var angle = 0f;
        for (var i = 0; i < 2400; i++)
        {
            var time = i * Dt / 4f;
            var truth = OnCircle(time, speed, radius, centre);
            var pose = track.Sample(time);
            cubic = MathF.Max(cubic, Vector3.Distance(truth.Position, pose.Position));
            angle = MathF.Max(angle, Degrees(truth.Orientation, pose.Orientation));
            var from = MathF.Floor(time * 10f) / 10f;
            var line = Vector3.Lerp(track.Sample(from).Position, track.Sample(from + 0.1f).Position, (time - from) * 10f);
            linear = MathF.Max(linear, Vector3.Distance(truth.Position, line));
        }

        output.WriteLine($"radius {radius} at {speed} m/s, {away} m out: cubic {cubic * 1000f:F2} mm, " +
            $"lerp {linear * 1000f:F2} mm, {angle:F4} deg");
        Assert.True(cubic < 0.01f);
        Assert.True(linear > cubic * 8f);
        Assert.True(angle < 0.02f);
    }

    [Fact]
    public void ASuddenStopDoesNotOvershoot()
    {
        var track = Record(120, 6, i => (new Vector3(MathF.Min(i * Dt * 80f, 80f), 0f, 0f), Quaternion.Identity));
        for (var time = 0f; time <= 2f; time += 0.003f)
            Assert.InRange(track.Sample(time).Position.X, -0.001f, 80.001f);
    }

    [Fact]
    public void QuaternionSignFlipsTakeTheShortArc()
    {
        var track = Record(120, 6, i =>
        {
            var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, i * 0.05f);
            return (Vector3.Zero, i / 6 % 2 == 0 ? q : Quaternion.Negate(q));
        });
        for (var i = 0; i <= 480; i++)
        {
            var expected = Quaternion.CreateFromAxisAngle(Vector3.UnitY, i * 0.0125f);
            Assert.True(Degrees(expected, track.Sample(i * Dt / 4f).Orientation) < 0.02f);
        }
    }

    [Theory]
    [InlineData(31)] // between samples
    [InlineData(30)] // on a sample
    [InlineData(1)]
    public void ADiscontinuityHoldsThenJumps(int jump)
    {
        var recorder = new PoseTrackRecorder(Dt, 6, 1, 10f);
        for (var i = 0; i <= 60; i++)
        {
            if (i == jump)
                recorder.MarkDiscontinuity();
            var x = i < jump ? i * 1f : 1000f + i;
            Assert.True(recorder.TryAppend(new(x, 0f, 0f), Quaternion.Identity, [x]));
        }

        foreach (var track in new[] { recorder.ToTrack(), Load(Save(recorder.ToTrack())) })
        {
            var channel = new float[1];
            for (var i = 0; i <= 600; i++)
            {
                var steps = i / 10f;
                var expected = steps < jump - 1 ? steps : steps < jump ? jump - 1 : 1000f + steps;
                Assert.Equal(expected, track.Sample(steps * Dt, channel).Position.X, 0.002f);
                Assert.Equal(expected, channel[0], 0.002f);
            }
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(17)]
    [InlineData(18)]
    public void EndsExactlyOnTheLastPoseAndClampsTime(int steps)
    {
        var track = Record(Math.Max(steps, 1), 6, i => (new Vector3(i, 2f, 3f), Quaternion.Identity));
        if (steps == 0)
        {
            var single = new PoseTrackRecorder(Dt, 6, 0, 1f);
            single.TryAppend(new(0f, 2f, 3f), Quaternion.Identity);
            track = single.ToTrack();
        }

        Assert.Equal(steps * Dt, track.Duration);
        Assert.Equal(new Vector3(steps, 2f, 3f), track.Sample(track.Duration).Position);
        Assert.Equal(new Vector3(steps, 2f, 3f), track.Sample(float.PositiveInfinity).Position);
        Assert.Equal(new Vector3(0f, 2f, 3f), track.Sample(-5f).Position);
        Assert.Throws<ArgumentOutOfRangeException>(() => track.Sample(float.NaN));
    }

    [Fact]
    public void RefusesPastTheMaximumAndResetStartsOver()
    {
        var recorder = new PoseTrackRecorder(Dt, 6, 0, 1f);
        Assert.Throws<InvalidOperationException>(() => recorder.ToTrack());
        for (var i = 0; i <= 60; i++)
            Assert.True(recorder.TryAppend(new(i, 0f, 0f), Quaternion.Identity));
        Assert.False(recorder.IsFull);
        Assert.False(recorder.TryAppend(new(999f, 0f, 0f), Quaternion.Identity));
        Assert.True(recorder.IsFull);
        var full = recorder.ToTrack();
        Assert.Equal(1f, full.Duration, 1e-5f);
        Assert.Equal(60f, full.Sample(2f).Position.X);

        recorder.Reset();
        Assert.False(recorder.IsFull);
        Assert.Equal(0f, recorder.Duration);
        Assert.True(recorder.TryAppend(new(5f, 0f, 0f), Quaternion.Identity));
        Assert.Equal(5f, recorder.ToTrack().Sample(0f).Position.X);
        Assert.Equal(60f, full.Sample(2f).Position.X);
    }

    [Fact]
    public void TooManyDiscontinuitiesFillTheStorage()
    {
        var recorder = new PoseTrackRecorder(Dt, 1000, 0, 60f);
        var accepted = 0;
        while (accepted < 100)
        {
            recorder.MarkDiscontinuity();
            if (!recorder.TryAppend(new(accepted, 0f, 0f), Quaternion.Identity))
                break;
            accepted++;
        }

        Assert.True(recorder.IsFull);
        Assert.InRange(accepted, 32, 40);
        Assert.Equal(accepted - 1, recorder.ToTrack().Sample(100f).Position.X);
    }

    [Fact]
    public void RejectsBadArguments()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PoseTrackRecorder(0f, 6, 0, 60f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PoseTrackRecorder(Dt, 0, 0, 60f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PoseTrackRecorder(Dt, 6, 17, 60f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PoseTrackRecorder(Dt, 1, 0, 1e9f));
        var recorder = new PoseTrackRecorder(Dt, 6, 1, 1f);
        Assert.Throws<ArgumentException>(() => recorder.TryAppend(Vector3.Zero, Quaternion.Identity));
        Assert.Throws<ArgumentOutOfRangeException>(() => recorder.TryAppend(new(float.NaN, 0, 0), Quaternion.Identity, [0f]));
        Assert.Throws<ArgumentOutOfRangeException>(() => recorder.TryAppend(new(2e6f, 0, 0), Quaternion.Identity, [0f]));
        Assert.Throws<ArgumentOutOfRangeException>(() => recorder.TryAppend(Vector3.Zero, default, [0f]));
        Assert.Throws<ArgumentOutOfRangeException>(() => recorder.TryAppend(Vector3.Zero, Quaternion.Identity, [float.NaN]));
    }

    [Fact]
    public void SavingIsDeterministicAndCompact()
    {
        PoseTrack Lap(int channels) =>
            Record(3600, 6, i => OnCircle(i * (double)Dt, 60.0, 150.0, new(3000f, 10f, -3000f)), channels);

        foreach (var channels in new[] { 0, 3 })
        {
            var data = Save(Lap(channels));
            Assert.Equal(data, Save(Lap(channels)));
            Assert.Equal(data, Save(Load(data)));
            output.WriteLine($"one minute at 10 Hz, {channels} channels: {data.Length} bytes");
            Assert.True(data.Length < 600 * (13 + channels * 4) + 100);
        }
    }

    [Fact]
    public void RejectsTruncatedCorruptAndRandomInput()
    {
        var data = Save(Record(300, 6, i => OnCircle(i * (double)Dt, 40.0, 60.0, default), channels: 2));
        for (var length = 0; length < data.Length; length++)
            Assert.Throws<InvalidDataException>(() => Load(data[..length]));

        var random = new Random(1234);
        for (var i = 0; i < data.Length; i++)
        {
            var copy = (byte[])data.Clone();
            copy[i] ^= (byte)random.Next(1, 256);
            Assert.Throws<InvalidDataException>(() => Load(copy));
        }

        for (var i = 0; i < 2000; i++)
        {
            var junk = new byte[random.Next(0, 200)];
            random.NextBytes(junk);
            if (i % 2 == 0)
                data.AsSpan(0, Math.Min(junk.Length, 6)).CopyTo(junk);
            Assert.Throws<InvalidDataException>(() => Load(junk));
        }

        // Damaged content behind a valid checksum must still fail cleanly or load as finite values.
        for (var i = 0; i < 5000; i++)
        {
            var copy = (byte[])data.Clone();
            for (var n = random.Next(1, 4); n > 0; n--)
                copy[random.Next(copy.Length - 4)] = (byte)random.Next(256);
            var hash = 2166136261u;
            foreach (var value in copy.AsSpan(0, copy.Length - 4))
                hash = (hash ^ value) * 16777619u;
            BitConverter.TryWriteBytes(copy.AsSpan(copy.Length - 4), hash);
            try
            {
                var track = Load(copy);
                var channels = new float[PoseTrack.MaxChannels];
                var pose = track.Sample(track.Duration * 0.5f, channels);
                Assert.True(float.IsFinite(pose.Position.LengthSquared()) && float.IsFinite(pose.Orientation.LengthSquared()));
            }
            catch (InvalidDataException)
            {
            }
        }

        // The largest header the format allows, with no data behind it.
        var huge = data[..18];
        BitConverter.TryWriteBytes(huge.AsSpan(10), PoseTrack.MaxSamples);
        BitConverter.TryWriteBytes(huge.AsSpan(14), PoseTrack.MaxSamples * 20);
        var before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<InvalidDataException>(() => Load(huge));
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 200_000);
    }

    [Fact]
    public void RecordingAndSamplingDoNotAllocate()
    {
        var recorder = new PoseTrackRecorder(Dt, 6, 2, 60f);
        Span<float> channels = stackalloc float[2];
        void Fill(Span<float> values)
        {
            recorder.Reset();
            for (var i = 0; i < 3000; i++)
            {
                if (i == 100)
                    recorder.MarkDiscontinuity();
                recorder.TryAppend(new(i, 0f, 0f), Quaternion.Identity, values);
            }
        }

        Fill(channels);
        var track = recorder.ToTrack();
        track.Sample(1f, channels);
        var before = GC.GetAllocatedBytesForCurrentThread();
        Fill(channels);
        for (var i = 0; i < 3000; i++)
            track.Sample(i * 0.0171f, channels);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void PlaysBackARealVehicle()
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        world.AddStaticBox(new(2000f, 1f, 2000f), new(0f, -0.5f, 0f));
        using var vehicle = new VehicleController(world, new(0f, 1f, 0f), Quaternion.Identity);
        var recorder = new PoseTrackRecorder(Dt, 6, 2, 60f);
        var poses = new List<(Vector3 Position, Quaternion Orientation, float Speed)>();
        for (var i = 0; i < 900; i++)
        {
            var steer = i < 300 ? 0f : MathF.Sin((i - 300) * Dt * 1.5f);
            vehicle.ApplyForces(new VehicleInput(1f, steer, 0f), Dt);
            world.Step(Dt);
            var state = vehicle.RefreshState();
            poses.Add((state.Position, state.Orientation, state.ForwardSpeedMetersPerSecond));
            Assert.True(recorder.TryAppend(state.Position, state.Orientation, [steer, state.ForwardSpeedMetersPerSecond]));
        }

        var track = Load(Save(recorder.ToTrack()));
        Span<float> channels = stackalloc float[2];
        var worst = 0f;
        var angle = 0f;
        var speed = 0f;
        for (var i = 0; i < poses.Count; i++)
        {
            var pose = track.Sample(i * Dt, channels);
            worst = MathF.Max(worst, Vector3.Distance(poses[i].Position, pose.Position));
            angle = MathF.Max(angle, Degrees(poses[i].Orientation, pose.Orientation));
            speed = MathF.Max(speed, poses[i].Speed);
        }

        output.WriteLine($"vehicle up to {speed:F1} m/s: worst {worst * 1000f:F1} mm, {angle:F2} deg, {Save(track).Length} bytes");
        Assert.True(speed > 15f);
        Assert.True(worst < 0.05f);
        Assert.True(angle < 2f);
        Assert.Equal(poses[^1].Speed, channels[1]);
        Assert.True(Vector3.Distance(poses[^1].Position, track.Sample(track.Duration).Position) < 0.001f);
    }
}
