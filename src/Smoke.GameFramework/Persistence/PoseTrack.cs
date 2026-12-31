using System.Numerics;

namespace Smoke.Persistence;

/// <summary>
/// An immutable recording of one body's pose and caller-defined float channels, made by
/// <see cref="PoseTrackRecorder"/> or <see cref="Load"/>. Playback keeps no cursor, so any number of players may share
/// one track, also across threads.
/// </summary>
/// <remarks>
/// Positions are held and saved in millimetres, orientations as the three smallest quaternion components in 15 bits
/// each (below 0.01 degrees of error) and channels as exact floats. A loaded track plays exactly like the saved one.
/// </remarks>
public sealed partial class PoseTrack
{
    /// <summary>Largest number of channels per sample.</summary>
    public const int MaxChannels = 16;

    /// <summary>Largest number of stored samples, ten hours at ten samples per second.</summary>
    public const int MaxSamples = 360_000;

    /// <summary>Largest recordable distance from the origin along any axis, in metres.</summary>
    public const float MaxCoordinate = 1_000_000f;

    private readonly Key[] _keys;
    private readonly float[] _channels;
    private readonly float _stepSeconds;

    internal PoseTrack(float stepSeconds, int channelCount, Key[] keys, float[] channels)
    {
        _stepSeconds = stepSeconds;
        ChannelCount = channelCount;
        _keys = keys;
        _channels = channels;
    }

    /// <summary>Time of the final sample, in seconds from the first.</summary>
    public float Duration => (float)(_keys[^1].Step * (double)_stepSeconds);

    public int ChannelCount { get; }

    /// <summary>
    /// Returns the pose at <paramref name="time"/> seconds, clamped to the track. Positions follow a cubic through the
    /// neighbouring samples, orientations take the shortest arc and channels are linear, so record angles unwrapped.
    /// Across a discontinuity the earlier pose holds until the later one is due. Does not allocate.
    /// </summary>
    /// <param name="channels">
    /// Receives the first <see cref="ChannelCount"/> values; pass an empty span to read only the pose.
    /// </param>
    public (Vector3 Position, Quaternion Orientation) Sample(float time, Span<float> channels = default)
    {
        if (float.IsNaN(time))
            throw new ArgumentOutOfRangeException(nameof(time));
        if (!channels.IsEmpty && channels.Length < ChannelCount)
            throw new ArgumentException($"The track has {ChannelCount} channels.", nameof(channels));

        // Work in fixed steps, and absorb the rounding of a time that was computed from a step count.
        var at = Math.Clamp(time / (double)_stepSeconds, 0d, _keys[^1].Step);
        var nearest = Math.Round(at);
        if (Math.Abs(at - nearest) < 1e-3)
            at = nearest;

        var low = 0;
        var high = _keys.Length - 1;
        while (low < high)
        {
            var middle = (low + high + 1) >> 1;
            if (_keys[middle].Step <= at)
                low = middle;
            else
                high = middle - 1;
        }

        ref readonly var from = ref _keys[low];
        var next = low + 1;
        var t = 0f;
        if (next < _keys.Length && !_keys[next].Cut)
            t = (float)((at - from.Step) / (_keys[next].Step - from.Step));

        if (!channels.IsEmpty)
        {
            for (var i = 0; i < ChannelCount; i++)
            {
                var value = _channels[low * ChannelCount + i];
                channels[i] = t > 0f ? float.Lerp(value, _channels[next * ChannelCount + i], t) : value;
            }
        }

        if (t <= 0f)
            return (ToMetres(from.X, from.Y, from.Z), Unpack(from.Rotation));

        ref readonly var to = ref _keys[next];
        var orientation = Quaternion.Normalize(Quaternion.Slerp(Unpack(from.Rotation), Unpack(to.Rotation), t));
        return (Interpolate(low, t), orientation);
    }

    // Cubic Hermite between keys i and i + 1, computed relative to key i so distance from the origin costs no precision.
    private Vector3 Interpolate(int i, float t)
    {
        var from = _keys[i];
        var to = _keys[i + 1];
        float span = to.Step - from.Step;
        var end = Offset(from, to);
        var secant = end / span;

        var hasStart = i > 0 && !from.Cut;
        var hasEnd = i + 2 < _keys.Length && !_keys[i + 2].Cut;
        var startTangent = secant;
        var endTangent = secant;
        if (hasStart)
        {
            float before = from.Step - _keys[i - 1].Step;
            startTangent = Tangent(Offset(_keys[i - 1], from) / before, before, secant, span);
        }

        if (hasEnd)
        {
            float after = _keys[i + 2].Step - to.Step;
            endTangent = Tangent(secant, span, Offset(to, _keys[i + 2]) / after, after);
        }

        // An open end continues the curvature of the other one.
        if (hasStart && !hasEnd)
            endTangent = Limit(2f * secant - startTangent, 2f * secant.Length());
        else if (hasEnd && !hasStart)
            startTangent = Limit(2f * secant - endTangent, 2f * secant.Length());

        var t2 = t * t;
        var t3 = t2 * t;
        return ToMetres(from.X, from.Y, from.Z)
            + (t3 - 2f * t2 + t) * span * startTangent
            + (3f * t2 - 2f * t3) * end
            + (t3 - t2) * span * endTangent;
    }

    // Three-point derivative, limited so a sudden stop, such as a crash, does not overshoot into the obstacle.
    private static Vector3 Tangent(Vector3 before, float beforeSpan, Vector3 after, float afterSpan) => Limit(
        (before * afterSpan + after * beforeSpan) / (beforeSpan + afterSpan),
        2f * MathF.Min(before.Length(), after.Length()));

    private static Vector3 Limit(Vector3 value, float maxLength)
    {
        var length = value.Length();
        return length > maxLength ? value * (maxLength / length) : value;
    }

    private static Vector3 Offset(in Key from, in Key to) => ToMetres(to.X - from.X, to.Y - from.Y, to.Z - from.Z);

    private static Vector3 ToMetres(int x, int y, int z) =>
        new((float)(x * 0.001), (float)(y * 0.001), (float)(z * 0.001));

    // Smallest-three quantisation: the index of the largest component, then the others over +-1/sqrt(2).
    private const int ComponentZero = 16383;
    private const float ComponentScale = ComponentZero * 1.41421356f;

    internal static ulong Pack(Quaternion value)
    {
        value = Quaternion.Normalize(value);
        Span<float> parts = [value.X, value.Y, value.Z, value.W];
        var largest = 0;
        for (var i = 1; i < 4; i++)
        {
            if (MathF.Abs(parts[i]) > MathF.Abs(parts[largest]))
                largest = i;
        }

        var sign = parts[largest] < 0f ? -1f : 1f;
        var packed = (ulong)largest;
        var shift = 2;
        for (var i = 0; i < 4; i++)
        {
            if (i == largest)
                continue;
            var component = Math.Clamp((int)MathF.Round(parts[i] * sign * ComponentScale), -ComponentZero, ComponentZero);
            packed |= (ulong)(component + ComponentZero) << shift;
            shift += 15;
        }

        return packed;
    }

    private static Quaternion Unpack(ulong packed)
    {
        var largest = (int)(packed & 3);
        Span<float> parts = stackalloc float[4];
        var shift = 2;
        var sum = 0f;
        for (var i = 0; i < 4; i++)
        {
            if (i == largest)
                continue;
            var component = ((int)((packed >> shift) & 0x7FFF) - ComponentZero) / ComponentScale;
            parts[i] = component;
            sum += component * component;
            shift += 15;
        }

        parts[largest] = MathF.Sqrt(MathF.Max(0f, 1f - sum));
        return Quaternion.Normalize(new Quaternion(parts[0], parts[1], parts[2], parts[3]));
    }

    /// <summary>One stored sample: its fixed step, position in millimetres and packed orientation.</summary>
    internal readonly record struct Key(int Step, int X, int Y, int Z, ulong Rotation, bool Cut);
}
