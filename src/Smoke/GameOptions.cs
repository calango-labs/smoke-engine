using Smoke.Graphics.Abstractions;

namespace Smoke;

/// <summary>Configuration options for the application window, validated before native resources are created.</summary>
public sealed class WindowOptions
{
    public const string DefaultTitle = "Smoke";
    public const int DefaultWidth = 1280;
    public const int DefaultHeight = 720;
    public const int MinDimension = 1;
    public const int MaxDimension = 16_384;

    public string Title { get; set; } = DefaultTitle;
    public int Width { get; set; } = DefaultWidth;
    public int Height { get; set; } = DefaultHeight;
    public bool Resizable { get; set; } = true;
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
    public GraphicsQualityLevel DefaultPreset { get; set; } = GraphicsQualityLevel.High;
    public GraphicsQualitySettings? InitialSettings { get; set; }
    public bool AutoDetectPreset { get; set; }
    public GraphicsQualityProfile Profile { get; } = new();

    public void SetPreset(GraphicsQualityLevel level, GraphicsQualitySettings settings) =>
        Profile.SetPreset(level, settings);

    public void Lock(
        GraphicsQualityGroup group,
        GraphicsQualityLevel minimum = GraphicsQualityLevel.Low,
        GraphicsQualityLevel maximum = GraphicsQualityLevel.Ultra) =>
        Profile.Lock(group, minimum, maximum);

    public void Lock(GraphicsQualityGroup group, GraphicsQualityLevel exactLevel) =>
        Profile.Lock(group, exactLevel);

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
    public WindowOptions Window { get; } = new();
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
