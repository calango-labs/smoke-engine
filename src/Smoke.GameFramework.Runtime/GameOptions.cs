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

/// <summary>Centralized, strongly typed configuration for a <see cref="Game"/> session.</summary>
public sealed class GameOptions
{
    public WindowOptions Window { get; } = new();

    internal static GameConfiguration CreateDefault() => new(
        new WindowConfiguration(
            WindowOptions.DefaultTitle,
            WindowOptions.DefaultWidth,
            WindowOptions.DefaultHeight,
            Resizable: true,
            VSync: true));

    internal static GameConfiguration ConfigureAndFreeze(Action<GameOptions>? configure)
    {
        if (configure is null)
            return CreateDefault();

        var options = new GameOptions();
        configure(options);
        return options.ValidateAndFreeze();
    }

    internal GameConfiguration ValidateAndFreeze() => new(Window.ValidateAndFreeze());
}

internal readonly record struct WindowConfiguration(string Title, int Width, int Height, bool Resizable, bool VSync);

internal readonly record struct GameConfiguration(WindowConfiguration Window);
