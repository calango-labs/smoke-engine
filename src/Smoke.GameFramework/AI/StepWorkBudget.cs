namespace Smoke.AI;

/// <summary>Deterministic work admission. Unserved slots get first choice next step in circular order.</summary>
public sealed class StepWorkBudget
{
    private readonly bool[] _waiting;
    private readonly bool[] _reserved;
    private int _cursor;
    private int _available;
    public int Used { get; private set; }
    public int Deferred { get; private set; }

    public StepWorkBudget(int slots)
    {
        _waiting = new bool[slots];
        _reserved = new bool[slots];
        _available = slots;
    }

    public void Begin(int limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        _available = limit;
        Used = 0;
        Array.Clear(_reserved);
        if (Deferred == 0)
            return;

        for (var n = 0; n < _waiting.Length && _available > 0; n++)
        {
            var slot = _cursor;
            _cursor = (_cursor + 1) % _waiting.Length;
            if (!_waiting[slot])
                continue;
            _reserved[slot] = true;
            _available--;
        }
        Array.Clear(_waiting);
        Deferred = 0;
    }

    public bool TryTake(int slot)
    {
        if (_reserved[slot])
            _reserved[slot] = false;
        else if (_available > 0)
            _available--;
        else
        {
            if (!_waiting[slot])
                Deferred++;
            _waiting[slot] = true;
            return false;
        }
        Used++;
        return true;
    }

    public void Cancel(int slot)
    {
        if (_waiting[slot])
            Deferred--;
        _waiting[slot] = false;
        if (_reserved[slot])
            _available++;
        _reserved[slot] = false;
    }
}
