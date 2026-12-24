using Smoke.Core;
using Smoke.Platform;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Smoke.Runtime;

/// <summary>A persisted custom binding override targeting a named action and binding slot.</summary>
public readonly record struct ControlBindingOverride(string Action, int Slot, string Binding)
{
    public const int MaxSlotCount = 8;

    public bool IsValid =>
        !string.IsNullOrWhiteSpace(Action) &&
        Slot is >= 0 and < MaxSlotCount &&
        !string.IsNullOrWhiteSpace(Binding) &&
        InputBinding.TryParseToken(Binding, out _);
}

/// <summary>Camera sensitivity, Y-axis inversion, gamepad deadzones, and custom action remappings.</summary>
public sealed class ControlPreferences : IEquatable<ControlPreferences>
{
    public const float MinCameraSensitivity = 0.25f;
    public const float MaxCameraSensitivity = 3.0f;
    public const float MaxStickDeadzone = 0.50f;
    public const float MaxTriggerThreshold = 0.80f;

    public ControlPreferences(
        float cameraSensitivity = 1.0f,
        bool invertY = false,
        float stickDeadzone = GamepadDeadzone.DefaultStickDeadzone,
        float triggerThreshold = GamepadDeadzone.DefaultTriggerThreshold,
        IReadOnlyList<ControlBindingOverride>? bindingOverrides = null)
    {
        CameraSensitivity = cameraSensitivity;
        InvertY = invertY;
        StickDeadzone = stickDeadzone;
        TriggerThreshold = triggerThreshold;
        BindingOverrides = bindingOverrides is null || bindingOverrides.Count == 0
            ? []
            : [.. bindingOverrides];
    }

    public static ControlPreferences Default { get; } = new();

    public float CameraSensitivity { get; }
    public bool InvertY { get; }
    public float StickDeadzone { get; }
    public float TriggerThreshold { get; }
    public IReadOnlyList<ControlBindingOverride> BindingOverrides { get; }

    public bool IsValid
    {
        get
        {
            if (!float.IsFinite(CameraSensitivity) || CameraSensitivity < MinCameraSensitivity || CameraSensitivity > MaxCameraSensitivity)
                return false;
            if (!float.IsFinite(StickDeadzone) || StickDeadzone < 0f || StickDeadzone > MaxStickDeadzone)
                return false;
            if (!float.IsFinite(TriggerThreshold) || TriggerThreshold < 0f || TriggerThreshold > MaxTriggerThreshold)
                return false;
            if (BindingOverrides.Count == 0)
                return true;

            for (var i = 0; i < BindingOverrides.Count; i++)
            {
                var item = BindingOverrides[i];
                if (!item.IsValid)
                    return false;
                for (var j = i + 1; j < BindingOverrides.Count; j++)
                {
                    var other = BindingOverrides[j];
                    if (item.Slot == other.Slot && string.Equals(item.Action, other.Action, StringComparison.OrdinalIgnoreCase))
                        return false;
                }
            }
            return true;
        }
    }

    public GamepadDeadzone ToDeadzone() =>
        new(StickDeadzone, StickDeadzone, TriggerThreshold, GamepadDeadzone.DefaultOuterSaturation);

    public ControlPreferences WithCameraSensitivity(float sensitivity) =>
        new(sensitivity, InvertY, StickDeadzone, TriggerThreshold, BindingOverrides);

    public ControlPreferences WithInvertY(bool invertY) =>
        new(CameraSensitivity, invertY, StickDeadzone, TriggerThreshold, BindingOverrides);

    public ControlPreferences WithDeadzones(float stickDeadzone, float triggerThreshold) =>
        new(CameraSensitivity, InvertY, stickDeadzone, triggerThreshold, BindingOverrides);

    public ControlPreferences WithBindingOverride(string action, int slot, InputBinding binding)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(action);
        if (slot is < 0 or >= ControlBindingOverride.MaxSlotCount)
            throw new ArgumentOutOfRangeException(nameof(slot), $"Slot must be between 0 and {ControlBindingOverride.MaxSlotCount - 1}.");

        var updated = new List<ControlBindingOverride>(BindingOverrides.Count + 1);
        for (var i = 0; i < BindingOverrides.Count; i++)
        {
            var existing = BindingOverrides[i];
            if (!(existing.Slot == slot && string.Equals(existing.Action, action, StringComparison.OrdinalIgnoreCase)))
                updated.Add(existing);
        }
        updated.Add(new ControlBindingOverride(action, slot, binding.ToToken()));
        return new ControlPreferences(CameraSensitivity, InvertY, StickDeadzone, TriggerThreshold, updated);
    }

    public ControlPreferences WithoutBindingOverrides() =>
        BindingOverrides.Count == 0 ? this : new(CameraSensitivity, InvertY, StickDeadzone, TriggerThreshold, []);

    /// <summary>Applies deadzone settings and any persisted binding overrides onto <paramref name="map"/>.</summary>
    public void ApplyTo<TAction>(InputActionMap<TAction> map, Func<string, TAction?> parseAction)
        where TAction : struct, Enum
    {
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(parseAction);

        map.Gamepad.Deadzone = ToDeadzone();
        map.ResetDefaults();

        for (var i = 0; i < BindingOverrides.Count; i++)
        {
            var entry = BindingOverrides[i];
            if (parseAction(entry.Action) is { } action &&
                InputBinding.TryParseToken(entry.Binding, out var binding) &&
                entry.Slot >= 0 && entry.Slot <= map.GetBindings(action).Length)
            {
                map.SetBinding(action, binding, entry.Slot);
            }
        }
    }

    public bool Equals(ControlPreferences? other)
    {
        if (ReferenceEquals(this, other))
            return true;
        if (other is null)
            return false;
        if (!CameraSensitivity.Equals(other.CameraSensitivity) ||
            InvertY != other.InvertY ||
            !StickDeadzone.Equals(other.StickDeadzone) ||
            !TriggerThreshold.Equals(other.TriggerThreshold) ||
            BindingOverrides.Count != other.BindingOverrides.Count)
            return false;

        for (var i = 0; i < BindingOverrides.Count; i++)
        {
            if (BindingOverrides[i] != other.BindingOverrides[i])
                return false;
        }
        return true;
    }

    public override bool Equals(object? obj) => Equals(obj as ControlPreferences);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(CameraSensitivity);
        hash.Add(InvertY);
        hash.Add(StickDeadzone);
        hash.Add(TriggerThreshold);
        hash.Add(BindingOverrides.Count);
        for (var i = 0; i < BindingOverrides.Count; i++)
            hash.Add(BindingOverrides[i]);
        return hash.ToHashCode();
    }

    public static bool operator ==(ControlPreferences? left, ControlPreferences? right) => Equals(left, right);
    public static bool operator !=(ControlPreferences? left, ControlPreferences? right) => !Equals(left, right);
}

/// <summary>Loads and atomically saves versioned control preferences at an application-selected path.</summary>
public sealed class ControlPreferencesStore
{
    private const int CurrentVersion = 1;
    private readonly string _path;
    private readonly ControlPreferences _defaults;

    public ControlPreferencesStore(string path, ControlPreferences defaults)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(defaults);
        Validate(defaults, nameof(defaults));
        _path = Path.GetFullPath(path);
        _defaults = defaults;
    }

    /// <summary>Returns the application's defaults for absent, malformed, or unsupported files.</summary>
    public ControlPreferences Load()
    {
        try
        {
            using var file = File.Open(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var document = JsonSerializer.Deserialize(file, ControlPreferencesJsonContext.Default.ControlPreferencesDocument);
            if (document is { Version: CurrentVersion })
            {
                ControlBindingOverride[] overrides;
                if (document.BindingOverrides is { Length: > 0 } rawOverrides)
                {
                    overrides = new ControlBindingOverride[rawOverrides.Length];
                    for (var i = 0; i < rawOverrides.Length; i++)
                    {
                        var item = rawOverrides[i];
                        if (item is null)
                            return _defaults;
                        overrides[i] = new ControlBindingOverride(item.Action, item.Slot, item.Binding);
                    }
                }
                else
                {
                    overrides = [];
                }

                var preferences = new ControlPreferences(
                    document.CameraSensitivity,
                    document.InvertY,
                    document.StickDeadzone,
                    document.TriggerThreshold,
                    overrides);
                if (preferences.IsValid)
                    return preferences;
            }
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            return _defaults;
        }
        return _defaults;
    }

    public Task SaveAsync(ControlPreferences preferences, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        Validate(preferences, nameof(preferences));

        var overrides = new ControlBindingOverrideDocument[preferences.BindingOverrides.Count];
        for (var i = 0; i < overrides.Length; i++)
        {
            var entry = preferences.BindingOverrides[i];
            overrides[i] = new ControlBindingOverrideDocument(entry.Action, entry.Slot, entry.Binding);
        }

        var document = new ControlPreferencesDocument(
            CurrentVersion,
            preferences.CameraSensitivity,
            preferences.InvertY,
            preferences.StickDeadzone,
            preferences.TriggerThreshold,
            overrides);
        return AtomicFile.ReplaceAsync(_path, (file, token) =>
            JsonSerializer.SerializeAsync(file, document, ControlPreferencesJsonContext.Default.ControlPreferencesDocument, token),
            ".controls-", cancellationToken);
    }

    private static void Validate(ControlPreferences preferences, string argumentName)
    {
        if (!preferences.IsValid)
            throw new ArgumentOutOfRangeException(argumentName, "Control preferences contain invalid sensitivity, deadzone, or binding override values.");
    }
}

internal sealed record ControlBindingOverrideDocument(string Action, int Slot, string Binding);

internal sealed record ControlPreferencesDocument(
    int Version,
    float CameraSensitivity,
    bool InvertY,
    float StickDeadzone,
    float TriggerThreshold,
    ControlBindingOverrideDocument[]? BindingOverrides = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, RespectRequiredConstructorParameters = true,
    WriteIndented = true)]
[JsonSerializable(typeof(ControlPreferencesDocument))]
[JsonSerializable(typeof(ControlBindingOverrideDocument))]
[JsonSerializable(typeof(ControlBindingOverrideDocument[]))]
internal sealed partial class ControlPreferencesJsonContext : JsonSerializerContext;
