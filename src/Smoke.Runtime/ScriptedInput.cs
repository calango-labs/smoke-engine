using Smoke.Platform;
using System.Collections.Concurrent;
using System.Globalization;

namespace Smoke.Runtime;

/// <summary>Options for a runtime session.</summary>
public sealed record RuntimeOptions
{
    /// <summary>Shows the platform window. Automated readback probes can keep the presentation surface hidden.</summary>
    public bool ShowWindow { get; init; } = true;

    /// <summary>Allows the user to resize the window and maximize it.</summary>
    public bool Resizable { get; init; } = true;

    /// <summary>
    /// Opt-in command source for automated validation. When set, a background thread reads one command per line
    /// and the window thread applies the commands before pumping native events. See <see cref="ScriptedInput"/>.
    /// </summary>
    public TextReader? ScriptedInput { get; init; }

    /// <summary>
    /// Requests (true) or declines (false) the Vulkan validation layer. Null defers to the
    /// <c>SMOKE_VULKAN_VALIDATION</c> environment variable, then to on in Debug builds and off in Release builds.
    /// </summary>
    public bool? VulkanValidation { get; init; }

    /// <summary>Requests graphics memory-budget diagnostics before the loading screen is rendered.</summary>
    public bool GraphicsMemoryBudget { get; init; }

    /// <summary>
    /// Optional override for the Vulkan pipeline cache directory, or <c>"off"</c>/<c>"0"</c>/<c>"none"</c> to disable
    /// persistence. Null defers to <c>SMOKE_PIPELINE_CACHE_DIR</c> and then <c>LocalApplicationData</c>.
    /// </summary>
    public string? PipelineCacheDirectory { get; init; }
}

/// <summary>A command from the scripted input channel.</summary>
internal abstract record ScriptedCommand
{
    public sealed record Input(InputEvent Event) : ScriptedCommand;
    public sealed record Resize(int Width, int Height) : ScriptedCommand;
    public sealed record Close : ScriptedCommand;
}

/// <summary>
/// Reads validation commands so the same checks drive the runtime on every platform without OS-specific
/// message injection. Commands are <c>key &lt;key&gt; down|up|repeat</c>,
/// <c>gamepad connect|disconnect</c>, <c>gamepad button &lt;name&gt; down|up</c>,
/// <c>gamepad axis &lt;name&gt; &lt;value&gt;</c>, <c>resize &lt;width&gt; &lt;height&gt;</c> in window points,
/// and <c>close</c>. A key is a letter or digit, <c>esc</c>, or a hexadecimal virtual-key code such as <c>0x1B</c>.
/// Malformed commands end the session with an error.
/// </summary>
internal sealed class ScriptedInput
{
    private readonly ConcurrentQueue<string> _lines = new();

    public ScriptedInput(TextReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var thread = new Thread(() =>
        {
            try
            {
                while (reader.ReadLine() is { } line)
                    _lines.Enqueue(line);
            }
            catch (Exception exception) when (exception is ObjectDisposedException or IOException)
            {
                // The host closed the reader or input pipe during shutdown.
            }
        })
        {
            IsBackground = true,
            Name = "Smoke scripted input"
        };
        thread.Start();
    }

    public bool TryDequeue(out ScriptedCommand? command)
    {
        command = null;
        while (_lines.TryDequeue(out var line))
        {
            var words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (words.Length == 0)
                continue;
            command = Parse(words) ?? throw new InvalidDataException($"Invalid scripted input command '{line}'.");
            return true;
        }
        return false;
    }

    internal static ScriptedCommand? Parse(ReadOnlySpan<string> words) => words switch
    {
        ["key", var key, "down"] when TryParseKey(key, out var code) => new ScriptedCommand.Input(Key(code, true)),
        ["key", var key, "up"] when TryParseKey(key, out var code) => new ScriptedCommand.Input(Key(code, false)),
        ["key", var key, "repeat"] when TryParseKey(key, out var code) => new ScriptedCommand.Input(Key(code, true, isRepeat: true)),
        ["gamepad", "connect"] => new ScriptedCommand.Input(InputEvent.FromGamepadConnected(true)),
        ["gamepad", "disconnect"] => new ScriptedCommand.Input(InputEvent.FromGamepadConnected(false)),
        ["gamepad", "button", var buttonName, "down"] when InputBinding.TryParseGamepadButton(buttonName, out var button) =>
            new ScriptedCommand.Input(InputEvent.FromGamepadButton(button, true)),
        ["gamepad", "button", var buttonName, "up"] when InputBinding.TryParseGamepadButton(buttonName, out var button) =>
            new ScriptedCommand.Input(InputEvent.FromGamepadButton(button, false)),
        ["gamepad", "axis", var axisName, var valueText] when InputBinding.TryParseGamepadAxis(axisName, out var axis) &&
            TryParseAxisValue(axis, valueText, out var axisValue) =>
            new ScriptedCommand.Input(InputEvent.FromGamepadAxis(axis, axisValue)),
        ["resize", var width, var height] when TryParseSize(width, out var w) && TryParseSize(height, out var h) =>
            new ScriptedCommand.Resize(w, h),
        ["close"] => new ScriptedCommand.Close(),
        _ => null
    };

    internal static bool TryParseKey(string key, out int code)
    {
        code = 0;
        if (key.Length == 1 && char.IsAsciiLetterOrDigit(key[0]))
            code = char.ToUpperInvariant(key[0]);
        else if (key.Equals("esc", StringComparison.OrdinalIgnoreCase))
            code = 0x1B;
        else if (key.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(key.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value) &&
            value is > 0 and <= 0xFF)
            code = value;
        return code != 0;
    }

    private static bool TryParseSize(string text, out int value) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value is >= 64 and <= 16_384;

    private static bool TryParseAxisValue(GamepadAxis axis, string text, out float value)
    {
        if (!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) || !float.IsFinite(value))
            return false;
        return axis is GamepadAxis.LeftTrigger or GamepadAxis.RightTrigger
            ? value is >= 0f and <= 1f
            : value is >= -1f and <= 1f;
    }

    private static InputEvent Key(int code, bool isDown, bool isRepeat = false) =>
        new(InputEventKind.Key, code, IsDown: isDown, IsRepeat: isRepeat);
}
