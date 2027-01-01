namespace Smoke.Networking;

/// <summary>Settings of a <see cref="ReplicationServer"/> and its <see cref="ReplicationClient"/>s.</summary>
/// <remarks>
/// <see cref="MaxEntities"/>, <see cref="MaxDataSize"/>, <see cref="TickInterval"/> and <see cref="PositionPrecision"/>
/// must be equal on both sides. A server denies a client that differs with
/// <see cref="NetworkDisconnectReason.ConfigurationMismatch"/>.
/// </remarks>
public sealed class ReplicationOptions
{
    /// <summary>The most entities that exist at once, from 1 to 8192.</summary>
    public int MaxEntities { get; init; } = 1024;

    /// <summary>The most game-defined bytes per entity, from 0 to 255.</summary>
    public int MaxDataSize { get; init; } = 32;

    /// <summary>The time between calls to <see cref="ReplicationServer.Send"/>.</summary>
    public TimeSpan TickInterval { get; init; } = TimeSpan.FromTicks(TimeSpan.TicksPerSecond / 30);

    /// <summary>The step positions are rounded to. A coordinate reaches 8 388 607 steps from the origin.</summary>
    public float PositionPrecision { get; init; } = 1f / 512;

    /// <summary>
    /// The most replication bytes a server sends to one client in a tick, including datagram headers but not resends
    /// of reliable data, from 1200 to 65536. Entities that do not fit wait, and the ones that have waited longest go
    /// first.
    /// </summary>
    public int BytesPerTick { get; init; } = 4 * Wire.MaxDatagramSize;

    /// <summary>
    /// How far behind the server a client shows entities. It must cover the tick interval, the jitter of the link and
    /// the loss to be hidden.
    /// </summary>
    public TimeSpan InterpolationDelay { get; init; } = TimeSpan.FromMilliseconds(100);

    internal uint Signature =>
        Wire.Signature(MaxEntities, MaxDataSize, TickInterval.Ticks, BitConverter.SingleToInt32Bits(PositionPrecision));

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxEntities, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxEntities, 8192);
        ArgumentOutOfRangeException.ThrowIfNegative(MaxDataSize);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxDataSize, byte.MaxValue);
        ArgumentOutOfRangeException.ThrowIfLessThan(TickInterval, TimeSpan.FromMilliseconds(1));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(TickInterval, TimeSpan.FromSeconds(1));
        if (!(PositionPrecision > 0) || !float.IsFinite(PositionPrecision))
            throw new ArgumentOutOfRangeException(nameof(PositionPrecision));
        ArgumentOutOfRangeException.ThrowIfLessThan(BytesPerTick, Wire.MaxDatagramSize);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(BytesPerTick, 64 * 1024);
        ArgumentOutOfRangeException.ThrowIfLessThan(InterpolationDelay, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(InterpolationDelay, TimeSpan.FromSeconds(1));
    }
}
