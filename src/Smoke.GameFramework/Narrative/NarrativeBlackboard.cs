using System.Runtime.CompilerServices;

namespace Smoke.Narrative;

/// <summary>Stable, reflection-free 32-bit FNV-1a identifier for a narrative fact or ethical choice.</summary>
public readonly record struct NarrativeFactId(uint Value)
{
    public bool IsValid => Value != 0u;

    public static NarrativeFactId FromName(ReadOnlySpan<char> name)
    {
        if (name.IsEmpty)
            return default;

        const uint offsetBasis = 2166136261u;
        const uint prime = 16777619u;
        var hash = offsetBasis;
        for (var i = 0; i < name.Length; i++)
        {
            hash ^= name[i];
            hash *= prime;
        }
        return new NarrativeFactId(hash == 0u ? 1u : hash);
    }
}

/// <summary>Single persisted entry inside <see cref="NarrativeBlackboard"/>.</summary>
public readonly record struct NarrativeFactEntry(NarrativeFactId FactId, int Value);

[InlineArray(NarrativeBlackboard.MaxFacts)]
internal struct NarrativeFactBuffer
{
    private NarrativeFactEntry _element0;
}

/// <summary>
/// Fixed-capacity, zero-allocation narrative state store for ethical decisions, community alliances,
/// character deaths, and story milestones.
/// </summary>
public struct NarrativeBlackboard
{
    public const int MaxFacts = 128;

    private NarrativeFactBuffer _entries;
    private int _count;

    public readonly int Count => _count;

    public bool Set(NarrativeFactId factId, int value)
    {
        if (!factId.IsValid)
            return false;

        Span<NarrativeFactEntry> entries = _entries;
        for (var i = 0; i < _count; i++)
        {
            if (entries[i].FactId == factId)
            {
                entries[i] = new NarrativeFactEntry(factId, value);
                return true;
            }
        }

        if (_count >= MaxFacts)
            return false;

        entries[_count++] = new NarrativeFactEntry(factId, value);
        return true;
    }

    public readonly bool TryGet(NarrativeFactId factId, out int value)
    {
        if (factId.IsValid)
        {
            ReadOnlySpan<NarrativeFactEntry> entries = _entries;
            for (var i = 0; i < _count; i++)
            {
                if (entries[i].FactId == factId)
                {
                    value = entries[i].Value;
                    return true;
                }
            }
        }

        value = 0;
        return false;
    }

    public readonly int GetOrDefault(NarrativeFactId factId, int defaultValue = 0) =>
        TryGet(factId, out var value) ? value : defaultValue;

    public readonly bool HasFlag(NarrativeFactId factId) =>
        TryGet(factId, out var value) && value != 0;

    public bool Increment(NarrativeFactId factId, int delta = 1)
    {
        var current = GetOrDefault(factId);
        return Set(factId, checked(current + delta));
    }

    public void Clear()
    {
        Span<NarrativeFactEntry> entries = _entries;
        entries[.._count].Clear();
        _count = 0;
    }

    public readonly int CopyFacts(Span<NarrativeFactEntry> destination)
    {
        var copyCount = Math.Min(_count, destination.Length);
        ReadOnlySpan<NarrativeFactEntry> entries = _entries;
        entries[..copyCount].CopyTo(destination);
        return copyCount;
    }

    public void Restore(ReadOnlySpan<NarrativeFactEntry> savedFacts)
    {
        Clear();
        var limit = Math.Min(savedFacts.Length, MaxFacts);
        for (var i = 0; i < limit; i++)
        {
            ref readonly var entry = ref savedFacts[i];
            if (entry.FactId.IsValid)
                Set(entry.FactId, entry.Value);
        }
    }
}
