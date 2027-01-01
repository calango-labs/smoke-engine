using System.Numerics;
using System.Runtime.CompilerServices;

namespace Smoke.Networking;

/// <summary>Where to draw a predicted entity.</summary>
public readonly record struct PredictedPose(Vector3 Position, Quaternion Orientation);

/// <summary>
/// The movement rules of a predicted player, shared by <see cref="PredictionServer{TInput, TState}"/> and
/// <see cref="PredictionClient{TInput, TState}"/>.
/// </summary>
/// <typeparam name="TInput">One tick of player commands, copied as raw memory between machines.</typeparam>
/// <typeparam name="TState">Everything <see cref="Step"/> reads and writes, copied as raw memory.</typeparam>
/// <remarks>
/// <see cref="Step"/> should depend only on its arguments and on data equal on both sides, such as the level. A client
/// repeats it to replay inputs, so it must not have side effects such as playing sounds. Differences between machines
/// are corrected, not fatal. The server passes inputs exactly as received: a modified client can send any bit pattern,
/// so validate every value, for example clamp a movement axis and reject values that are not finite.
/// </remarks>
public interface IPredictionSimulation<TInput, TState>
    where TInput : unmanaged
    where TState : unmanaged
{
    /// <summary>Advances the state by one <see cref="PredictionOptions.TickInterval"/>.</summary>
    void Step(ref TState state, in TInput input);

    /// <summary>
    /// True when a predicted state is close enough to the server's to keep. A false result makes the client adopt the
    /// server state and replay the inputs the server has not processed.
    /// </summary>
    bool Matches(in TState predicted, in TState authoritative);

    /// <summary>The pose a client draws for a state.</summary>
    PredictedPose GetPose(in TState state);

    /// <summary>
    /// What the server uses for an input that did not arrive in time, given the latest one it used. The default repeats
    /// it. Override to drop one-shot commands such as a jump or a shot.
    /// </summary>
    TInput Substitute(in TInput last) => last;
}

/// <summary>Settings of a <see cref="PredictionServer{TInput, TState}"/> and its clients.</summary>
/// <remarks>
/// <see cref="TickInterval"/> and <see cref="JitterBufferTicks"/>, and the sizes of the input and state types, must be
/// equal on both sides. A server denies a client that differs with
/// <see cref="NetworkDisconnectReason.ConfigurationMismatch"/>.
/// </remarks>
public sealed class PredictionOptions
{
    /// <summary>The duration of one simulation step and of one input.</summary>
    public TimeSpan TickInterval { get; init; } = TimeSpan.FromTicks(TimeSpan.TicksPerSecond / 30);

    /// <summary>
    /// The spare inputs the server keeps waiting, from 0 to 16. Each hides one tick of jitter and adds one tick of
    /// delay before other players see an action.
    /// </summary>
    public int JitterBufferTicks { get; init; } = 2;

    /// <summary>
    /// The most inputs waiting on the server. A larger backlog, left by a network stall, is skipped down to the jitter
    /// buffer.
    /// </summary>
    public int MaxBufferedInputs { get; init; } = 12;

    /// <summary>
    /// The unacknowledged inputs repeated in each datagram, from 1 to 32. One is lost only when every datagram that
    /// carried it is lost.
    /// </summary>
    public int InputRedundancy { get; init; } = 8;

    /// <summary>
    /// The ticks a server keeps moving a player whose inputs stopped before it freezes that player until they resume.
    /// </summary>
    public int MaxSubstitutedTicks { get; init; } = 6;

    /// <summary>The time in which half of a visible correction fades out.</summary>
    public TimeSpan SmoothingHalfLife { get; init; } = TimeSpan.FromMilliseconds(60);

    /// <summary>A correction farther than this, in world units, is shown at once.</summary>
    public float SnapDistance { get; init; } = 2;

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(TickInterval, TimeSpan.FromMilliseconds(1));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(TickInterval, TimeSpan.FromSeconds(1));
        ArgumentOutOfRangeException.ThrowIfNegative(JitterBufferTicks);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(JitterBufferTicks, 16);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(MaxBufferedInputs, JitterBufferTicks);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxBufferedInputs, PredictionWire.ServerWindow / 2);
        ArgumentOutOfRangeException.ThrowIfLessThan(InputRedundancy, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(InputRedundancy, PredictionWire.MaxInputsPerDatagram);
        ArgumentOutOfRangeException.ThrowIfNegative(MaxSubstitutedTicks);
        ArgumentOutOfRangeException.ThrowIfLessThan(SmoothingHalfLife, TimeSpan.Zero);
        if (!(SnapDistance >= 0))
            throw new ArgumentOutOfRangeException(nameof(SnapDistance));
    }

    internal uint Signature<TInput, TState>(out int inputSize, out int stateSize)
        where TInput : unmanaged
        where TState : unmanaged
    {
        Validate();
        inputSize = Unsafe.SizeOf<TInput>();
        stateSize = Unsafe.SizeOf<TState>();
        if (inputSize * InputRedundancy > Connection.MaxDatagramPayload - PredictionWire.InputHeaderSize)
            throw new InvalidOperationException("The input type and InputRedundancy do not fit one datagram.");
        if (stateSize > Connection.MaxDatagramPayload - PredictionWire.StateHeaderSize)
            throw new InvalidOperationException("The state type does not fit one datagram.");
        return Wire.Signature(TickInterval.Ticks, JitterBufferTicks, inputSize, stateSize);
    }
}

/// <summary>
/// Layouts of prediction datagrams. An input datagram is the newest sequence (u32), a count (u8) and that many inputs,
/// oldest first. A state datagram is a send number (u32), the last processed sequence (u32), the inputs waiting after
/// it (i8) and the state.
/// </summary>
internal static class PredictionWire
{
    public const int InputHeaderSize = 5;
    public const int StateHeaderSize = 9;
    public const int MaxInputsPerDatagram = 32;
    public const int ServerWindow = 64;
    public const sbyte NoFeedback = sbyte.MinValue;
}

/// <summary>What a connection hands to prediction. The transport knows nothing else about it.</summary>
internal interface IPredictionSink
{
    /// <summary>Identifies settings both sides must share. Never zero.</summary>
    uint Signature { get; }

    void ReceiveDatagram(int connectionId, byte type, ReadOnlySpan<byte> payload);

    void Reset();
}
