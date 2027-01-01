using System.Runtime.InteropServices;

namespace Smoke.Networking;

/// <summary>
/// Simulates the players of a <see cref="NetworkServer"/> from the inputs their clients send. Each tick, update the
/// server, call <see cref="Step"/>, apply the game's own changes with <see cref="SetState"/>, then call
/// <see cref="Send"/>. Prediction is not thread safe.
/// </summary>
/// <remarks>
/// <para>
/// A step consumes one input per player, in order. An input that has not arrived is substituted, and ignored when it
/// arrives later. A player whose inputs stopped is frozen after
/// <see cref="PredictionOptions.MaxSubstitutedTicks"/> steps. A client that keeps producing inputs faster than this
/// server steps is disconnected with <see cref="NetworkDisconnectReason.ProtocolError"/>, so call <see cref="Step"/>
/// once per <see cref="PredictionOptions.TickInterval"/> of real time.
/// </para>
/// <para>
/// The state reaches only the owning client. To show a player to others, replicate it with a
/// <see cref="ReplicationServer"/> from <see cref="TryGetState"/>.
/// </para>
/// </remarks>
public sealed class PredictionServer<TInput, TState> : IPredictionSink
    where TInput : unmanaged
    where TState : unmanaged
{
    private const int Window = PredictionWire.ServerWindow;

    private struct Player
    {
        public TState State;
        public TInput LastInput;
        public int ConnectionId;
        public uint Processed; // The last input consumed.
        public uint Newest;    // The newest input received.
        public int Starved;    // Steps substituted since an input was waiting.
        public int Allowance;  // Inputs the client may still produce.
        public bool Active;
        public bool Running;
        public bool Speeding;
    }

    private struct Slot
    {
        public TInput Input;
        public uint Sequence;
    }

    private readonly NetworkServer _server;
    private readonly IPredictionSimulation<TInput, TState> _simulation;
    private readonly PredictionOptions _options;
    private readonly Player[] _players;
    private readonly Slot[] _inputs;
    private readonly byte[] _datagram;
    private readonly int _inputSize;
    private readonly uint _signature;
    private readonly int _maxAllowance;
    private uint _sends;

    public PredictionServer(NetworkServer server, IPredictionSimulation<TInput, TState> simulation,
        PredictionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(simulation);
        _options = options ?? new PredictionOptions();
        _signature = _options.Signature<TInput, TState>(out _inputSize, out var stateSize);
        _server = server;
        _simulation = simulation;
        _players = new Player[server.Slots];
        _inputs = new Slot[server.Slots * Window];
        _datagram = new byte[PredictionWire.StateHeaderSize + stateSize];
        // A silent link may deliver everything produced during a whole timeout at once.
        _maxAllowance = (int)(server.Timeout.Ticks / _options.TickInterval.Ticks) + Window;
        server.Attach(this);
    }

    uint IPredictionSink.Signature => _signature;

    /// <summary>
    /// Starts simulating a connected client from a state. Call it for each player, for example on
    /// <see cref="NetworkEventType.Connected"/>. Returns false when the client is not connected.
    /// </summary>
    public bool Add(int connectionId, in TState state)
    {
        for (var slot = 0; slot < _players.Length; slot++)
        {
            if (_server.ConnectionAt(slot)?.Id != connectionId)
                continue;
            ref var player = ref _players[slot];
            if (!player.Active || player.ConnectionId != connectionId)
            {
                _inputs.AsSpan(slot * Window, Window).Clear();
                player = new Player { Active = true, ConnectionId = connectionId, Allowance = _maxAllowance };
            }
            player.State = state;
            return true;
        }
        return false;
    }

    /// <summary>Stops simulating a player. Disconnecting does this too.</summary>
    public bool Remove(int connectionId)
    {
        var slot = IndexOf(connectionId);
        if (slot < 0)
            return false;
        _players[slot] = default;
        return true;
    }

    public bool TryGetState(int connectionId, out TState state)
    {
        var slot = IndexOf(connectionId);
        state = slot < 0 ? default : _players[slot].State;
        return slot >= 0;
    }

    /// <summary>
    /// Replaces the state of a player, for example to respawn it or push it back. Its client corrects itself.
    /// </summary>
    public bool SetState(int connectionId, in TState state)
    {
        var slot = IndexOf(connectionId);
        if (slot < 0)
            return false;
        _players[slot].State = state;
        return true;
    }

    /// <summary>The sequence of the last input consumed for a player, or 0.</summary>
    public uint GetLastProcessedInput(int connectionId)
    {
        var slot = IndexOf(connectionId);
        return slot < 0 ? 0 : _players[slot].Processed;
    }

    /// <summary>Advances every player by one tick.</summary>
    public void Step()
    {
        for (var slot = 0; slot < _players.Length; slot++)
        {
            ref var player = ref _players[slot];
            if (!player.Active)
                continue;
            if (_server.ConnectionAt(slot)?.Id != player.ConnectionId)
            {
                player = default;
                continue;
            }
            if (player.Speeding)
            {
                player = default;
                _server.Reject(slot);
                continue;
            }
            player.Allowance = Math.Min(player.Allowance + 1, _maxAllowance);
            Step(slot, ref player);
        }
    }

    private void Step(int slot, ref Player player)
    {
        var waiting = (int)(player.Newest - player.Processed);
        if (!player.Running)
        {
            if (waiting <= _options.JitterBufferTicks)
                return;
            player.Running = true;
            player.Starved = 0;
        }
        if (waiting > _options.MaxBufferedInputs)
            player.Processed = player.Newest - (uint)(_options.JitterBufferTicks + 1);

        var next = player.Processed + 1;
        ref readonly var buffered = ref _inputs[slot * Window + (int)(next % Window)];
        TInput input;
        if (buffered.Sequence == next)
        {
            input = buffered.Input;
            player.LastInput = input;
            player.Starved = 0;
        }
        else
        {
            if (waiting > 0)
            {
                player.Starved = 0; // A later input is here, so this one was lost.
            }
            else if (++player.Starved > _options.MaxSubstitutedTicks)
            {
                player.Running = false;
                return;
            }
            input = _simulation.Substitute(player.LastInput);
        }
        player.Processed = next;
        _simulation.Step(ref player.State, input);
    }

    /// <summary>Sends each player its state and the sequence of the input that state includes.</summary>
    public void Send()
    {
        _sends++;
        for (var slot = 0; slot < _players.Length; slot++)
        {
            ref readonly var player = ref _players[slot];
            if (!player.Active || _server.ConnectionAt(slot) is not { } connection || connection.Id != player.ConnectionId)
                continue;
            Wire.WriteU32(_datagram, 0, _sends);
            Wire.WriteU32(_datagram, 4, player.Processed);
            var waiting = player.Newest == 0
                ? PredictionWire.NoFeedback
                : (sbyte)Math.Clamp((int)(player.Newest - player.Processed), -sbyte.MaxValue, sbyte.MaxValue);
            _datagram[8] = (byte)waiting;
            MemoryMarshal.Write(_datagram.AsSpan(PredictionWire.StateHeaderSize), in player.State);
            connection.SendDatagram(Wire.PredictionState, _datagram);
        }
    }

    void IPredictionSink.ReceiveDatagram(int connectionId, byte type, ReadOnlySpan<byte> payload)
    {
        if (type != Wire.Input || payload.Length < PredictionWire.InputHeaderSize)
            return;
        var newest = Wire.ReadU32(payload, 0);
        int count = payload[4];
        if (count is 0 or > PredictionWire.MaxInputsPerDatagram ||
            payload.Length != PredictionWire.InputHeaderSize + count * _inputSize)
            return;
        var slot = IndexOf(connectionId);
        if (slot < 0)
            return;
        ref var player = ref _players[slot];

        var advance = (int)(newest - player.Newest);
        if (advance > 0)
        {
            // The first input sets the starting point. Numbers the server already passed cost nothing.
            if (player.Newest != 0)
            {
                var from = (int)(player.Processed - player.Newest) > 0 ? player.Processed : player.Newest;
                var cost = Math.Max(0, (int)(newest - from));
                if (cost > player.Allowance)
                {
                    player.Speeding = true; // Disconnected by the next step, outside the receive loop.
                    return;
                }
                player.Allowance -= cost;
            }
            player.Newest = newest;
        }

        for (var i = 0; i < count; i++)
        {
            var sequence = newest - (uint)(count - 1 - i);
            var ahead = (int)(sequence - player.Processed);
            if (ahead is <= 0 or > Window)
                continue;
            ref var buffered = ref _inputs[slot * Window + (int)(sequence % Window)];
            if (buffered.Sequence == sequence)
                continue;
            buffered.Sequence = sequence;
            buffered.Input = MemoryMarshal.Read<TInput>(payload[(PredictionWire.InputHeaderSize + i * _inputSize)..]);
        }
    }

    void IPredictionSink.Reset() => Array.Clear(_players);

    private int IndexOf(int connectionId)
    {
        for (var i = 0; i < _players.Length; i++)
            if (_players[i].Active && _players[i].ConnectionId == connectionId &&
                _server.ConnectionAt(i)?.Id == connectionId)
                return i;
        return -1;
    }
}
