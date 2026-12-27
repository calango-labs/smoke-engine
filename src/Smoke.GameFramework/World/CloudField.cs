using Smoke.Graphics.Abstractions;
using System.Numerics;

namespace Smoke.World;

/// <summary>Builds periodic weather and density fields on the loading thread. No renderer or asset pack is required.</summary>
public static class CloudField
{
    /// <summary>Generates a repeatable field. The peak is the normalized altitude of maximum condensation.</summary>
    public static VolumetricCloudNoise Generate(int seed, float peak = 0.35f, CancellationToken cancellationToken = default)
    {
        if (!float.IsFinite(peak) || peak <= 0 || peak >= 1)
            throw new ArgumentOutOfRangeException(nameof(peak));
        cancellationToken.ThrowIfCancellationRequested();
        var random = new Random(seed);
        var weather = new byte[128 * 128];
        var jitter = new byte[64 * 64];
        random.NextBytes(jitter);
        var profile = new byte[256 * 4];
        for (int i = 0; i < 256; i++)
        {
            float h = i / 255f;
            float mass = h < peak ? Fade(h / peak) : Fade((1 - h) / (1 - peak));
            profile[4 * i] = Encode(mass);
            profile[4 * i + 1] = Encode(1 - mass * .65f);
            profile[4 * i + 2] = Encode(1 - h * h * .45f);
            profile[4 * i + 3] = Encode(1 - mass);
        }

        var climate = new Lattice(random, 5);
        var fronts = new Lattice(random, 13);
        for (int y = 0; y < 128; y++)
        for (int x = 0; x < 128; x++)
        {
            var p = new Vector3(x, y, 0) / 128;
            weather[y * 128 + x] = Encode(.5f + climate.Gradient(p) * .95f + fronts.Gradient(p) * .4f);
        }

        const int side = 32;
        var displacement = new byte[side * side * side * 4];
        CloudNoiseTexture Volume(int cells, bool buildCurl)
        {
            var field = new Lattice(random, cells);
            var data = new byte[side * side * side];
            for (int z = 0; z < side; z++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                for (int y = 0; y < side; y++)
                for (int x = 0; x < side; x++)
                {
                    int i = (z * side + y) * side + x;
                    var p = new Vector3(x, y, z) / side;
                    float cell = field.Nearest(p);
                    data[i] = Encode(.85f - .7f * cell + .48f * field.Gradient(p));
                    if (!buildCurl) continue;
                    // Curl of a scalar potential along the vertical axis.
                    var dx = Vector3.UnitX / side;
                    var dz = Vector3.UnitZ / side;
                    displacement[i * 4] = Encode(.5f + field.Gradient(p - dz) - field.Gradient(p + dz));
                    displacement[i * 4 + 1] = 128;
                    displacement[i * 4 + 2] = Encode(.5f + field.Gradient(p + dx) - field.Gradient(p - dx));
                    displacement[i * 4 + 3] = 255;
                }
            }
            return new(side, side, side, 1, data);
        }

        return new(new(128, 128, 1, 1, weather), Volume(4, false), Volume(7, true), Volume(11, false),
            new(side, side, side, 4, displacement), new(64, 64, 1, 1, jitter), new(256, 1, 1, 4, profile));
    }

    private static byte Encode(float value) => (byte)MathF.Round(255 * Math.Clamp(value, 0, 1));
    private static float Fade(float t) => t * t * t * (10 + t * (6 * t - 15));

    private sealed class Lattice
    {
        private readonly int _size;
        private readonly Vector3[] _gradients, _points;

        public Lattice(Random random, int size)
        {
            _size = size;
            _points = new Vector3[size * size * size];
            _gradients = new Vector3[_points.Length];
            for (int i = 0; i < _points.Length; i++)
            {
                _points[i] = new Vector3(random.NextSingle(), random.NextSingle(), random.NextSingle());
                var v = new Vector3(random.NextSingle(), random.NextSingle(), random.NextSingle()) - new Vector3(.5f);
                _gradients[i] = v.LengthSquared() < 1e-8f ? Vector3.UnitY : Vector3.Normalize(v);
            }
        }

        private int Wrap(int n) => (n + _size) % _size;
        private int Index(int x, int y, int z) => (Wrap(z) * _size + Wrap(y)) * _size + Wrap(x);

        public float Gradient(Vector3 p)
        {
            p *= _size;
            var start = new Vector3(MathF.Floor(p.X), MathF.Floor(p.Y), MathF.Floor(p.Z));
            var delta = p - start;
            var w = new Vector3(Fade(delta.X), Fade(delta.Y), Fade(delta.Z));
            float sum = 0;
            for (int i = 0; i < 8; i++)
            {
                int x = i & 1, y = i >> 1 & 1, z = i >> 2;
                var g = _gradients[Index((int)start.X + x, (int)start.Y + y, (int)start.Z + z)];
                float weight = (x == 0 ? 1 - w.X : w.X) * (y == 0 ? 1 - w.Y : w.Y) * (z == 0 ? 1 - w.Z : w.Z);
                sum += weight * Vector3.Dot(g, delta - new Vector3(x, y, z));
            }
            return sum;
        }

        public float Nearest(Vector3 p)
        {
            p *= _size;
            var start = new Vector3(MathF.Floor(p.X), MathF.Floor(p.Y), MathF.Floor(p.Z));
            float squared = 1;
            for (int z = -1; z <= 1; z++)
            for (int y = -1; y <= 1; y++)
            for (int x = -1; x <= 1; x++)
            {
                var offset = _points[Index((int)start.X + x, (int)start.Y + y, (int)start.Z + z)];
                squared = MathF.Min(squared, Vector3.DistanceSquared(p, start + new Vector3(x, y, z) + offset));
            }
            return MathF.Sqrt(squared);
        }
    }
}
