using Smoke.Extensions;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace Smoke.Core;

/// <summary>
/// Explicit integer simulation time value measured in microseconds, suitable for monotonic timelines,
/// exact event deadlines, and drift-free long-horizon advances.
/// </summary>
public readonly struct SimulationTime : IEquatable<SimulationTime>, IComparable<SimulationTime>
{
    public const long MicrosecondsPerMillisecond = 1_000L;
    public const long MicrosecondsPerSecond = 1_000_000L;
    public const long MicrosecondsPerMinute = 60L * MicrosecondsPerSecond;
    public const long MicrosecondsPerHour = 60L * MicrosecondsPerMinute;

    public static SimulationTime Zero => default;
    public static SimulationTime MinValue => new(long.MinValue);
    public static SimulationTime MaxValue => new(long.MaxValue);

    public SimulationTime(long microseconds)
    {
        Microseconds = microseconds;
    }

    /// <summary>Signed microsecond count.</summary>
    public long Microseconds { get; }

    public double TotalMilliseconds => Microseconds / (double)MicrosecondsPerMillisecond;
    public double TotalSeconds => Microseconds / (double)MicrosecondsPerSecond;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static SimulationTime FromMicroseconds(long microseconds) => new(microseconds);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static SimulationTime FromMilliseconds(long milliseconds) =>
        new(checked(milliseconds * MicrosecondsPerMillisecond));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static SimulationTime FromSeconds(long seconds) =>
        new(checked(seconds * MicrosecondsPerSecond));

    public static SimulationTime FromSeconds(double seconds)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(seconds);
        var scaled = Math.Round(seconds * MicrosecondsPerSecond, MidpointRounding.AwayFromZero);
        if (scaled < long.MinValue || scaled >= 9223372036854775808.0)
            throw new OverflowException("Simulation time in seconds exceeds Int64 microsecond range.");

        return new((long)scaled);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static SimulationTime FromMinutes(long minutes) =>
        new(checked(minutes * MicrosecondsPerMinute));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static SimulationTime FromHours(long hours) =>
        new(checked(hours * MicrosecondsPerHour));

    public static SimulationTime FromTimeSpan(TimeSpan duration) =>
        new(duration.Ticks / (TimeSpan.TicksPerMillisecond / MicrosecondsPerMillisecond));

    public TimeSpan ToTimeSpan() =>
        TimeSpan.FromTicks(checked(Microseconds * (TimeSpan.TicksPerMillisecond / MicrosecondsPerMillisecond)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static SimulationTime operator +(SimulationTime left, SimulationTime right) =>
        new(checked(left.Microseconds + right.Microseconds));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static SimulationTime operator -(SimulationTime left, SimulationTime right) =>
        new(checked(left.Microseconds - right.Microseconds));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static SimulationTime operator -(SimulationTime value) =>
        new(checked(-value.Microseconds));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator ==(SimulationTime left, SimulationTime right) => left.Microseconds == right.Microseconds;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator !=(SimulationTime left, SimulationTime right) => left.Microseconds != right.Microseconds;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator <(SimulationTime left, SimulationTime right) => left.Microseconds < right.Microseconds;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator <=(SimulationTime left, SimulationTime right) => left.Microseconds <= right.Microseconds;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator >(SimulationTime left, SimulationTime right) => left.Microseconds > right.Microseconds;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator >=(SimulationTime left, SimulationTime right) => left.Microseconds >= right.Microseconds;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int CompareTo(SimulationTime other) => Microseconds.CompareTo(other.Microseconds);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Equals(SimulationTime other) => Microseconds == other.Microseconds;

    public override bool Equals(object? obj) => obj is SimulationTime other && Equals(other);

    public override int GetHashCode() => Microseconds.GetHashCode();

    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"{Microseconds}us");
}
