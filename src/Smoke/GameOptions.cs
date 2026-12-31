using Smoke.Graphics.Abstractions;

namespace Smoke;

/// <summary>Configuration options for the application window, validated before native resources are created.</summary>
public sealed class WindowOptions
{
    /// <summary>The default value of <see cref="Title"/>.</summary>
    public const string DefaultTitle = "Smoke";
    /// <summary>The default value of <see cref="Width"/>.</summary>
    public const int DefaultWidth = 1280;
    /// <summary>The default value of <see cref="Height"/>.</summary>
    public const int DefaultHeight = 720;
    /// <summary>The smallest accepted width or height.</summary>
    public const int MinDimension = 1;
    /// <summary>The largest accepted width or height.</summary>
    public const int MaxDimension = 16_384;

    /// <summary>The initial window title. Cannot be empty.</summary>
    public string Title { get; set; } = DefaultTitle;
    /// <summary>The initial width in logical window units, from <see cref="MinDimension"/> to <see cref="MaxDimension"/>.</summary>
    public int Width { get; set; } = DefaultWidth;
    /// <summary>The initial height in logical window units, from <see cref="MinDimension"/> to <see cref="MaxDimension"/>.</summary>
    public int Height { get; set; } = DefaultHeight;
    /// <summary>Whether the user can resize the window.</summary>
    public bool Resizable { get; set; } = true;
    /// <summary>Whether presentation waits for the display refresh.</summary>
    public bool VSync { get; set; } = true;

    internal WindowConfiguration ValidateAndFreeze()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Title);
        if (Width is < MinDimension or > MaxDimension)
            throw new ArgumentOutOfRangeException(nameof(Width), Width,
                $"Window width must be between {MinDimension} and {MaxDimension}.");
        if (Height is < MinDimension or > MaxDimension)
            throw new ArgumentOutOfRangeException(nameof(Height), Height,
                $"Window height must be between {MinDimension} and {MaxDimension}.");

        return new WindowConfiguration(Title, Width, Height, Resizable, VSync);
    }
}

/// <summary>Graphics quality preset, locks, and custom group mappers applied before <see cref="Game.ConfigureRenderer"/>.</summary>
public sealed class GraphicsOptions
{
    /// <summary>The initial quality preset. Ignored when <see cref="InitialSettings"/> is set or <see cref="AutoDetectPreset"/> finds a device.</summary>
    public GraphicsQualityLevel DefaultPreset { get; set; } = GraphicsQualityLevel.High;
    /// <summary>Explicit initial settings, such as saved user choices. Takes precedence over both presets. Locks still apply.</summary>
    public GraphicsQualitySettings? InitialSettings { get; set; }
    /// <summary>Whether to choose the initial preset from the capabilities of the graphics device.</summary>
    public bool AutoDetectPreset { get; set; }
    /// <summary>The presets, locks and mappers edited by the methods below. The game receives a copy when it starts.</summary>
    public GraphicsQualityProfile Profile { get; } = new();

    /// <summary>Replaces the settings that <paramref name="level"/> stands for.</summary>
    public void SetPreset(GraphicsQualityLevel level, GraphicsQualitySettings settings) =>
        Profile.SetPreset(level, settings);

    /// <summary>Limits a quality group to an inclusive range. Requests outside the range are clamped.</summary>
    public void Lock(
        GraphicsQualityGroup group,
        GraphicsQualityLevel minimum = GraphicsQualityLevel.Low,
        GraphicsQualityLevel maximum = GraphicsQualityLevel.Ultra) =>
        Profile.Lock(group, minimum, maximum);

    /// <summary>Fixes a quality group at one level, whatever preset is requested.</summary>
    public void Lock(GraphicsQualityGroup group, GraphicsQualityLevel exactLevel) =>
        Profile.Lock(group, exactLevel);

    /// <summary>Replaces how the engine translates the level of a quality group into renderer settings.</summary>
    /// <param name="group">The group to replace.</param>
    /// <param name="mapper">Runs on the renderer thread each time quality is applied, in place of the built-in mapping for the group.</param>
    public void Map(GraphicsQualityGroup group, Action<GraphicsQualityLevel, IRenderSettings> mapper) =>
        Profile.Map(group, mapper);

    internal GraphicsConfiguration ValidateAndFreeze()
    {
        if (!Enum.IsDefined(DefaultPreset))
            throw new ArgumentOutOfRangeException(nameof(DefaultPreset), DefaultPreset, "Invalid graphics quality level.");
        if (InitialSettings is { } explicitSettings)
            explicitSettings.Validate();

        return new GraphicsConfiguration(DefaultPreset, InitialSettings, AutoDetectPreset, Profile.Clone());
    }
}

/// <summary>Centralized, strongly typed configuration for a <see cref="Game"/> session.</summary>
public sealed class GameOptions
{
    /// <summary>Initial window title, size and presentation.</summary>
    public WindowOptions Window { get; } = new();
    /// <summary>Initial graphics quality and its limits.</summary>
    public GraphicsOptions Graphics { get; } = new();

    internal static GameConfiguration CreateDefault() => new(
        new WindowConfiguration(
            WindowOptions.DefaultTitle,
            WindowOptions.DefaultWidth,
            WindowOptions.DefaultHeight,
            Resizable: true,
            VSync: true),
        GraphicsConfiguration.CreateDefault());

    internal static GameConfiguration ConfigureAndFreeze(Action<GameOptions>? configure)
    {
        if (configure is null)
            return CreateDefault();

        var options = new GameOptions();
        configure(options);
        return options.ValidateAndFreeze();
    }

    internal GameConfiguration ValidateAndFreeze() => new(
        Window.ValidateAndFreeze(),
        Graphics.ValidateAndFreeze());
}

internal readonly record struct WindowConfiguration(string Title, int Width, int Height, bool Resizable, bool VSync);

internal readonly record struct GraphicsConfiguration(
    GraphicsQualityLevel DefaultPreset,
    GraphicsQualitySettings? InitialSettings,
    bool AutoDetectPreset,
    GraphicsQualityProfile Profile)
{
    public static GraphicsConfiguration CreateDefault() => new(
        GraphicsQualityLevel.High,
        InitialSettings: null,
        AutoDetectPreset: false,
        new GraphicsQualityProfile());
}

internal readonly record struct GameConfiguration(WindowConfiguration Window, GraphicsConfiguration Graphics);
