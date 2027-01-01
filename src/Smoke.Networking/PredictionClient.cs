using System.Numerics;
using System.Runtime.InteropServices;

namespace Smoke.Networking;

/// <summary>
/// Predicts the local player of a <see cref="NetworkClient"/> so that it responds without waiting for the server.
/// Create it before the client connects. Each frame, update the client, call <see cref="Advance"/>, call
/// <see cref="Predict"/> as many times as it returned, then draw <see cref="TryGetPose"/>. Prediction is not thread
/// safe.
/// </summary>
/// <remarks>
/// The client applies each input at once and remembers it. When the server's state differs from what was predicted
/// after the same input, the client adopts it and replays the later inputs. The visible jump fades out over
/// <see cref="PredictionOptions.SmoothingHalfLife"/>. <see cref="Advance"/> runs the input clock slightly fast or slow
/// to keep the server's jitter buffer filled.
/// </remarks>
public sealed class PredictionClient<TInput, TState> : IPredictionSink
    where TInput : unmanaged
    where TState : unmanaged
{
    private const int History = 128;
    private const int MaxTicksPerAdvance = 8;
    private const float MaxRateChange = 0.05f;
    private const float RateGain = 0.01f;

    private struct Entry
    {
        public TInput Input;
        public TState State; // After the input.
        public uint Sequence;
    }

    private readonly NetworkClient _client;
    private readonly IPredictionSimulation<TInput, TState> _simulation;
    private readonly PredictionOptions _options;
    private readonly Entry[] _history = new Entry[History];
    private readonly byte[] _datagram;
    private readonly int _inputSize;
    private readonly int _stateSize;
    private readonly uint _signature;
    private TState _predicted;
    private TState _previous;
    private TState _authoritative;
    private uint _sequence;
    private uint _acknowledged;
    private uint _received;
    private long _accumulator;
    private float _waiting;
    private Vector3 _offset;
    private Quaternion _turn = Quaternion.Identity;

    public PredictionClient(NetworkClient client, IPredictionSimulation<TInput, TState> simulation,
        PredictionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(simulation);
        if (client.State != NetworkClientState.Disconnected)
            throw new InvalidOperationException("Create the prediction client before connecting.");
        _options = options ?? new PredictionOptions();
        _signature = _options.Signature<TInput, TState>(out _inputSize, out _stateSize);
        _client = client;
        _simulation = simulation;
        _datagram = new byte[PredictionWire.InputHeaderSize + _options.InputRedundancy * _inputSize];
        _waiting = _options.JitterBufferTicks;
        client.Attach(this);
    }

    uint IPredictionSink.Signature => _signature;

    /// <summary>True once the server has sent the first state of this player.</summary>
    public bool IsActive { get; private set; }

    /// <summary>The predicted state after the latest input.</summary>
    public TState State => _predicted;

    /// <summary>The sequence of the latest input.</summary>
    public uint Sequence => _sequence;

    /// <summary>The times a server state replaced the predicted one.</summary>
    public int Corrections { get; private set; }

    /// <summary>
    /// Moves the input clock and fades corrections. Returns the number of inputs due, at most 8, or 0 while inactive.
    /// </summary>
    public int Advance(TimeSpan elapsed)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(elapsed, TimeSpan.Zero);
        if (!IsActive)
            return 0;
        var halfLife = _options.SmoothingHalfLife.Ticks;
        var keep = halfLife == 0 ? 0 : MathF.Pow(0.5f, (float)elapsed.Ticks / halfLife);
        _offset *= keep;
        _turn = Quaternion.Normalize(Quaternion.Slerp(Quaternion.Identity, _turn, keep));

        var rate = 1 + Math.Clamp((_options.JitterBufferTicks - _waiting) * RateGain, -MaxRateChange, MaxRateChange);
        _accumulator += (long)(elapsed.Ticks * (double)rate);
        var interval = _options.TickInterval.Ticks;
        var due = _accumulator / interval;
        _accumulator %= interval; // Time beyond the limit is dropped.
        return (int)Math.Min(due, MaxTicksPerAdvance);
    }

    /// <summary>Applies one tick of input at once and sends it to the server. Does nothing while inactive.</summary>
    public void Predict(in TInput input)
    {
        if (!IsActive)
            return;
        _previous = _predicted;
        _simulation.Step(ref _predicted, input);
        _sequence++;
        _history[_sequence % History] = new Entry { Sequence = _sequence, Input = input, State = _predicted };

        var count = (int)Math.Min(Math.Min(_sequence - _acknowledged, (uint)_options.InputRedundancy), _sequence);
        var length = PredictionWire.InputHeaderSize;
        var sent = 0;
        for (var i = count - 1; i >= 0; i--)
        {
            var sequence = _sequence - (uint)i;
            ref readonly var entry = ref _history[sequence % History];
            if (entry.Sequence != sequence)
                continue; // Older than a jump to the server's count.
            MemoryMarshal.Write(_datagram.AsSpan(length), in entry.Input);
            length += _inputSize;
            sent++;
        }
        Wire.WriteU32(_datagram, 0, _sequence);
        _datagram[4] = (byte)sent;
        _client.Connection?.SendDatagram(Wire.Input, _datagram.AsSpan(0, length));
    }

    /// <summary>The pose to draw now: between the last two predicted ticks, with any correction still fading.</summary>
    public bool TryGetPose(out Vector3 position, out Quaternion orientation)
    {
        if (!IsActive)
        {
            position = default;
            orientation = Quaternion.Identity;
            return false;
        }
        var pose = Blend();
        position = pose.Position + _offset;
        orientation = Quaternion.Normalize(_turn * pose.Orientation);
        return true;
    }

    private PredictedPose Blend()
    {
        var from = _simulation.GetPose(_previous);
        var to = _simulation.GetPose(_predicted);
        var alpha = (float)_accumulator / _options.TickInterval.Ticks;
        return new(Vector3.Lerp(from.Position, to.Position, alpha),
            Quaternion.Slerp(from.Orientation, to.Orientation, alpha));
    }

    void IPredictionSink.ReceiveDatagram(int connectionId, byte type, ReadOnlySpan<byte> payload)
    {
        if (type != Wire.PredictionState || payload.Length != PredictionWire.StateHeaderSize + _stateSize)
            return;
        var send = Wire.ReadU32(payload, 0);
        if (IsActive && (int)(send - _received) <= 0)
            return; // Older than one already used.
        var processed = Wire.ReadU32(payload, 4);
        var waiting = (sbyte)payload[8];
        var state = MemoryMarshal.Read<TState>(payload[PredictionWire.StateHeaderSize..]);
        _received = send;
        if (waiting != PredictionWire.NoFeedback)
            _waiting += (waiting - _waiting) * 0.1f;
        Reconcile(processed, state);
    }

    private void Reconcile(uint processed, in TState state)
    {
        if (!IsActive)
        {
            IsActive = true;
            _predicted = _previous = _authoritative = state;
            _sequence = _acknowledged = processed;
            return;
        }
        if ((int)(processed - _acknowledged) < 0)
            return;

        ref readonly var entry = ref _history[processed % History];
        var expected = processed == _acknowledged ? _authoritative
            : entry.Sequence == processed ? entry.State
            : default;
        var known = processed == _acknowledged || entry.Sequence == processed;
        _acknowledged = processed;
        _authoritative = state;
        if (known && _simulation.Matches(expected, state))
            return;

        Corrections++;
        var before = Blend();
        _predicted = _previous = state;
        if ((int)(processed - _sequence) >= 0)
        {
            _sequence = processed; // The server passed this client, which stalled. Continue from its count.
        }
        else
        {
            var first = _sequence - processed > History ? _sequence - History + 1 : processed + 1;
            for (var sequence = first; (int)(_sequence - sequence) >= 0; sequence++)
            {
                ref var replay = ref _history[sequence % History];
                if (replay.Sequence != sequence)
                    continue;
                _previous = _predicted;
                _simulation.Step(ref _predicted, replay.Input);
                replay.State = _predicted;
            }
        }

        var after = Blend();
        _offset += before.Position - after.Position;
        _turn = Quaternion.Normalize(_turn * before.Orientation * Quaternion.Inverse(after.Orientation));
        if (!(_offset.LengthSquared() <= _options.SnapDistance * _options.SnapDistance))
        {
            _offset = default;
            _turn = Quaternion.Identity;
        }
    }

    void IPredictionSink.Reset()
    {
        Array.Clear(_history);
        IsActive = false;
        _predicted = _previous = _authoritative = default;
        _sequence = _acknowledged = _received = 0;
        _accumulator = 0;
        _waiting = _options.JitterBufferTicks;
        _offset = default;
        _turn = Quaternion.Identity;
        Corrections = 0;
    }
}
