using Smoke.Extensions;
using System.Runtime.CompilerServices;

namespace Smoke.Narrative;

/// <summary>Situational vocalization candidate evaluated by <see cref="BarkSelector"/>.</summary>
public readonly record struct BarkCandidate(
    uint BarkId,
    uint CategoryCode,
    byte Priority,
    float CooldownSeconds,
    NarrativeCondition Condition = default);

internal struct BarkCooldownEntry
{
    public uint SpeakerId;
    public uint CategoryCode;
    public float RemainingSeconds;
}

[InlineArray(BarkSelector.MaxCooldownEntries)]
internal struct BarkCooldownBuffer
{
    private BarkCooldownEntry _element0;
}

/// <summary>
/// Allocation-free situational bark selector enforcing per-speaker/category cooldowns and blackboard preconditions.
/// </summary>
public struct BarkSelector
{
    public const int MaxCooldownEntries = 32;

    private BarkCooldownBuffer _cooldowns;
    private int _cooldownCount;

    public void StepCooldowns(float deltaSeconds)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(deltaSeconds);
        if (deltaSeconds <= 0f || _cooldownCount == 0)
            return;

        Span<BarkCooldownEntry> entries = _cooldowns;
        for (var i = _cooldownCount - 1; i >= 0; i--)
        {
            entries[i].RemainingSeconds -= deltaSeconds;
            if (entries[i].RemainingSeconds <= 0f)
            {
                var last = _cooldownCount - 1;
                if (i != last)
                    entries[i] = entries[last];
                entries[last] = default;
                _cooldownCount--;
            }
        }
    }

    public readonly bool IsOnCooldown(uint speakerId, uint categoryCode)
    {
        ReadOnlySpan<BarkCooldownEntry> entries = _cooldowns;
        for (var i = 0; i < _cooldownCount; i++)
        {
            if (entries[i].SpeakerId == speakerId && entries[i].CategoryCode == categoryCode &&
                entries[i].RemainingSeconds > 0f)
            {
                return true;
            }
        }
        return false;
    }

    public bool TrySelect(
        uint speakerId,
        ReadOnlySpan<BarkCandidate> candidates,
        in NarrativeBlackboard blackboard,
        out uint selectedBarkId)
    {
        var bestIndex = -1;
        byte bestPriority = 0;
        for (var i = 0; i < candidates.Length; i++)
        {
            ref readonly var candidate = ref candidates[i];
            if (!candidate.Condition.IsSatisfied(in blackboard))
                continue;
            if (IsOnCooldown(speakerId, candidate.CategoryCode))
                continue;
            if (bestIndex < 0 || candidate.Priority > bestPriority)
            {
                bestIndex = i;
                bestPriority = candidate.Priority;
            }
        }

        if (bestIndex < 0)
        {
            selectedBarkId = 0u;
            return false;
        }

        ref readonly var chosen = ref candidates[bestIndex];
        selectedBarkId = chosen.BarkId;
        if (chosen.CooldownSeconds > 0f)
            RecordCooldown(speakerId, chosen.CategoryCode, chosen.CooldownSeconds);
        return true;
    }

    public void Reset()
    {
        Span<BarkCooldownEntry> entries = _cooldowns;
        entries[.._cooldownCount].Clear();
        _cooldownCount = 0;
    }

    private void RecordCooldown(uint speakerId, uint categoryCode, float seconds)
    {
        Span<BarkCooldownEntry> entries = _cooldowns;
        for (var i = 0; i < _cooldownCount; i++)
        {
            if (entries[i].SpeakerId == speakerId && entries[i].CategoryCode == categoryCode)
            {
                entries[i].RemainingSeconds = seconds;
                return;
            }
        }

        if (_cooldownCount < MaxCooldownEntries)
        {
            entries[_cooldownCount++] = new BarkCooldownEntry
            {
                SpeakerId = speakerId,
                CategoryCode = categoryCode,
                RemainingSeconds = seconds
            };
        }
    }
}
