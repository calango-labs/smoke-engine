using Smoke.Hosting;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class GameOptionsTests
{
    private sealed class MinimalGame : Game
    {
        public int LoadCount { get; private set; }
        public string ObservedTitle => Window.Title;
        public int ObservedWidth => Window.Width;
        public int ObservedHeight => Window.Height;
        public bool ObservedResizable => Window.IsResizable;

        protected override void Load() => LoadCount++;
        protected override void Update(float deltaTime) { }
    }

    [Fact]
    public void DefaultsMatchExpectedValues()
    {
        var options = new GameOptions();
        Assert.Equal("Smoke", options.Window.Title);
        Assert.Equal(1280, options.Window.Width);
        Assert.Equal(720, options.Window.Height);
        Assert.True(options.Window.Resizable);
        Assert.True(options.Window.VSync);

        using var window = new GameWindow(new MinimalGame());
        Assert.Equal("Smoke", window.Window.Title);
        Assert.Equal(1280, window.Window.Width);
        Assert.Equal(720, window.Window.Height);
        Assert.True(window.Window.IsResizable);
    }

    [Fact]
    public void CustomConfigurationIsAppliedBeforeLoad()
    {
        var options = new GameOptions();
        options.Window.Title = "Custom";
        options.Window.Width = 1600;
        options.Window.Height = 900;
        options.Window.Resizable = false;
        options.Window.VSync = false;

        var game = new MinimalGame();
        using var window = new GameWindow(game, options);

        Assert.Equal(1, game.LoadCount);
        Assert.Equal("Custom", game.ObservedTitle);
        Assert.Equal(1600, game.ObservedWidth);
        Assert.Equal(900, game.ObservedHeight);
        Assert.False(game.ObservedResizable);
    }

    [Theory]
    [InlineData(0, 720)]
    [InlineData(-1, 720)]
    [InlineData(1280, 0)]
    [InlineData(1280, -100)]
    [InlineData(16_385, 720)]
    [InlineData(1280, 16_385)]
    public void InvalidDimensionsThrowBeforeLoad(int width, int height)
    {
        var options = new GameOptions();
        options.Window.Width = width;
        options.Window.Height = height;

        var game = new MinimalGame();
        Assert.Throws<ArgumentOutOfRangeException>(() => new GameWindow(game, options));
        Assert.Equal(0, game.LoadCount);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void InvalidTitleThrowsBeforeLoad(string? title)
    {
        var options = new GameOptions();
        options.Window.Title = title!;

        var game = new MinimalGame();
        Assert.ThrowsAny<ArgumentException>(() => new GameWindow(game, options));
        Assert.Equal(0, game.LoadCount);
    }

    [Fact]
    public async Task MutatingOptionsAfterInitializationDoesNotAffectRunningWindow()
    {
        var options = new GameOptions();
        options.Window.Title = "First";
        options.Window.Width = 1024;
        options.Window.Height = 576;

        var ct = TestContext.Current.CancellationToken;
        await using var first = await GameWindow.CreateAsync(new MinimalGame(), options, ct);

        options.Window.Title = "Second";
        options.Window.Width = 1920;
        options.Window.Height = 1080;
        options.Window.Resizable = false;

        await using var second = await GameWindow.CreateAsync(new MinimalGame(), options, ct);

        Assert.Equal("First", first.Window.Title);
        Assert.Equal(1024, first.Window.Width);
        Assert.Equal(576, first.Window.Height);
        Assert.True(first.Window.IsResizable);

        Assert.Equal("Second", second.Window.Title);
        Assert.Equal(1920, second.Window.Width);
        Assert.Equal(1080, second.Window.Height);
        Assert.False(second.Window.IsResizable);
    }

    [Fact]
    public async Task RunAsyncValidatesOptionsBeforeConstructingGame()
    {
        int constructed = 0;
        TrackingGame.OnConstructed = () => constructed++;
        try
        {
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Game.RunAsync<TrackingGame>(options =>
            {
                options.Window.Width = 0;
            }, TestContext.Current.CancellationToken));
            await Assert.ThrowsAsync<ArgumentException>(() => Game.RunAsync<TrackingGame>(options =>
            {
                options.Window.Title = " ";
            }, TestContext.Current.CancellationToken));
            Assert.Equal(0, constructed);
        }
        finally
        {
            TrackingGame.OnConstructed = null;
        }
    }

    [Fact]
    public async Task RunAsyncCreatesTheGameOnceOnTheCallingThread()
    {
        var ct = TestContext.Current.CancellationToken;
        var thread = Environment.CurrentManagedThreadId;
        var created = new List<int>();
        Game Create()
        {
            created.Add(Environment.CurrentManagedThreadId);
            throw new NotSupportedException("no window in this test");
        }

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Game.RunAsync(Create, static options => options.Window.Width = 0, ct));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Game.RunAsync(Create, cancellationToken: new CancellationToken(true)));
        Assert.Empty(created);

        await Assert.ThrowsAsync<NotSupportedException>(() => Game.RunAsync(Create, cancellationToken: ct));
        Assert.Equal([thread], created);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Game.RunAsync(static () => null!, cancellationToken: ct));
        await Assert.ThrowsAsync<ArgumentNullException>(() => Game.RunAsync((Func<Game>)null!, cancellationToken: ct));
    }

    private sealed class TrackingGame : Game
    {
        public static Action? OnConstructed;
        public TrackingGame() => OnConstructed?.Invoke();
        protected override void Update(float deltaTime) { }
    }
}
