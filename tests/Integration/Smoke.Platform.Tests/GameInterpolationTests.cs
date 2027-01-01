using Smoke.Hosting;
using Smoke.Mathematics;
using Smoke.Platform.Tests.VisualTesting;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class GameInterpolationTests
{
    // Binary fractions keep the clock and the blends exact.
    private const double StepSeconds = 0.125;
    private static readonly SkinnedColumnFixture Column = SkinnedColumnFixture.Create();

    private sealed class MovingGame : Game
    {
        public Entity Mover;
        public Entity FrameMover;
        public Entity Skinned;
        public Action<MovingGame>? OnStep { get; set; }
        public Action<MovingGame>? OnFrame { get; set; }
        public Camera3D View = new(new(0, 0, 10), Vector3.Zero, Vector3.UnitY, 1f, 0.1f, 100f);
        public int Steps { get; private set; }
        public float Alpha => InterpolationAlpha;
        public Span<Matrix4x4> Palette => Scene.EditPalette(Skinned);

        protected override void Configure(GameHostBuilder host) => host.UseFixedStep(StepSeconds, 5, 1).AddSubsystem(new FrameWork(this));

        protected override void Load()
        {
            Mover = Scene.Add(Primitives.Cube());
            FrameMover = Scene.Add(Primitives.Sphere());
            Skinned = Scene.AddSkinned(new(Column.Mesh, Column.AnimatedMin, Column.AnimatedMax));
        }

        protected override void Update(float deltaTime)
        {
            Steps++;
            OnStep?.Invoke(this);
        }

        protected override void Restart() => Mover.Position = new(50, 0, 0);
        public void Cut() => CutView();
        public override Camera3D GetViewCamera() => View;

        private sealed class FrameWork(MovingGame game) : GameSubsystem
        {
            protected override void OnUpdate(in FrameStepContext frame) => game.OnFrame?.Invoke(game);
        }
    }

    private sealed class Fixture : IDisposable
    {
        public MovingGame Game { get; } = new();
        public RecordingViewportRenderer Renderer { get; } = new();
        public GameWindow Window { get; }

        public Fixture()
        {
            Window = new GameWindow(Game);
            Window.Initialize(Renderer);
            Frame(0);
        }

        public void Frame(double steps, bool? pause = null)
        {
            Renderer.Updates.Clear();
            Renderer.SkinnedUpdates.Clear();
            Window.Present(Renderer, Window.StepFrame(steps * StepSeconds, pause));
        }

        /// <summary>The instance last sent for the batch, or null when the frame sent none.</summary>
        public Smoke.Graphics.Abstractions.ViewportMeshInstance? Drawn(int batch)
        {
            for (int i = Renderer.Updates.Count - 1; i >= 0; i--)
            {
                if (Renderer.Updates[i].Handle == Renderer.Batches[batch].Handle)
                    return Renderer.Updates[i].Instance;
            }
            return null;
        }

        public void Dispose() => Window.Dispose();
    }

    [Fact]
    public void AMovingEntityIsDrawnBetweenItsLastTwoSteps()
    {
        using var run = new Fixture();
        run.Game.OnStep = static game => game.Mover.Position += Vector3.UnitX;

        run.Frame(1);
        Assert.Equal(0f, run.Drawn(0)!.Value.Position.X);
        run.Frame(0.25);
        Assert.Equal(0.25f, run.Drawn(0)!.Value.Position.X);
        run.Frame(0.5);
        Assert.Equal(0.75f, run.Drawn(0)!.Value.Position.X);
        Assert.Equal(0.75f, run.Game.Alpha);
        // Three steps end at 4, and a quarter of the way there is 3.25.
        run.Frame(2.5);
        Assert.Equal(3.25f, run.Drawn(0)!.Value.Position.X);
        Assert.Equal(4f, run.Game.Mover.Position.X);

        // The entity stops. The next step draws its final pose, and then nothing is sent any more.
        run.Game.OnStep = null;
        run.Frame(1);
        Assert.Equal(4f, run.Drawn(0)!.Value.Position.X);
        run.Frame(0.25);
        run.Frame(1);
        Assert.Empty(run.Renderer.Updates);
    }

    [Fact]
    public void OrientationAndScaleBlendFromTheirFirstUse()
    {
        using var run = new Fixture();
        run.Game.OnStep = static game =>
        {
            game.Mover.Orientation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 1f);
            game.Mover.Scale = new(3f);
        };

        run.Frame(1.5);

        var drawn = run.Drawn(0)!.Value;
        var expected = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.5f);
        Assert.Equal(1f, MathF.Abs(Quaternion.Dot(expected, drawn.Orientation)), 1e-5f);
        Assert.Equal(new Vector3(2f), drawn.Scale);
    }

    [Fact]
    public void TeleportsRestartsAndFrameUpdatesAreDrawnAtOnce()
    {
        using var run = new Fixture();
        run.Game.OnStep = static game =>
        {
            game.Mover.Position += new Vector3(10, 0, 0);
            game.Mover.ResetMotion();
        };
        run.Game.OnFrame = static game => game.FrameMover.Position += Vector3.UnitY;
        run.Frame(1.5);
        Assert.Equal(10f, run.Drawn(0)!.Value.Position.X);
        Assert.Equal(run.Game.FrameMover.Position.Y, run.Drawn(1)!.Value.Position.Y);

        run.Game.OnStep = static game => game.Mover.Position += Vector3.UnitX;
        run.Frame(1);
        run.Window.Restart();
        run.Frame(0.25);
        Assert.Equal(50f, run.Drawn(0)!.Value.Position.X);
    }

    [Fact]
    public void AnEntityThatAppearsIsNotDrawnFromItsOldPlace()
    {
        using var run = new Fixture();
        run.Game.Mover.Visible = false;
        run.Frame(0);
        run.Game.OnStep = static game =>
        {
            game.Mover.Position = new(20, 0, 0);
            game.Mover.Visible = true;
        };

        run.Frame(1.5);

        Assert.Equal((true, 20f), (run.Drawn(0)!.Value.Visible, run.Drawn(0)!.Value.Position.X));
    }

    [Fact]
    public void APauseDrawsTheCurrentStateAndResumesWithoutGoingBack()
    {
        using var run = new Fixture();
        run.Game.OnStep = static game =>
        {
            game.Mover.Position += Vector3.UnitX;
            game.Palette[0] = Matrix4x4.CreateTranslation(game.Mover.Position);
            game.View = game.View with { Eye = game.View.Eye + Vector3.UnitX };
        };
        run.Frame(1.5);
        run.Frame(0.25, pause: true);
        Assert.Equal(1f, run.Drawn(0)!.Value.Position.X);
        Assert.Equal(1f, run.Renderer.SkinnedBatches[0].Palettes[0].M41);
        Assert.Equal(1f, run.Renderer.SubmittedCamera.Eye.X);
        Assert.Equal(1f, run.Game.Alpha);

        run.Frame(0.25);
        Assert.Empty(run.Renderer.Updates);
        Assert.Equal(1f, run.Renderer.SkinnedBatches[0].Palettes[0].M41);
        Assert.Equal(1f, run.Renderer.SubmittedCamera.Eye.X);
    }

    [Fact]
    public void SkinnedPosesBlendWithTheirEntities()
    {
        using var run = new Fixture();
        run.Game.OnStep = static game => game.Palette[0] = Matrix4x4.CreateTranslation(game.Steps, 0, 0);
        run.Frame(1);
        run.Frame(1.5);
        var batch = run.Renderer.SkinnedBatches[0];
        Assert.Equal(1.5f, batch.Palettes[0].M41);

        run.Game.OnStep = null;
        run.Frame(1);
        Assert.Equal(2f, batch.Palettes[0].M41);
        int submissions = batch.PaletteSubmissions;
        run.Frame(1);
        Assert.Equal(submissions, batch.PaletteSubmissions);
    }

    [Fact]
    public void TheCameraBlendsStepsButShowsInputAndCutsAtOnce()
    {
        using var run = new Fixture();
        run.Game.OnStep = static game => game.View = game.View with
        {
            Eye = game.View.Eye + Vector3.UnitX,
            Target = game.View.Target + Vector3.UnitX
        };
        run.Frame(1.5);
        Assert.Equal(0.5f, run.Renderer.SubmittedCamera.Eye.X);
        Assert.Equal(0.5f, run.Renderer.SubmittedCamera.Target.X);

        // Mouse look between steps is not delayed.
        run.Game.View = run.Game.View with { Target = run.Game.View.Target + new Vector3(0, 2, 0) };
        run.Frame(0.25);
        Assert.Equal(new Vector3(0.75f, 2, 0), run.Renderer.SubmittedCamera.Target);

        run.Game.OnStep = static game =>
        {
            game.View = game.View with { Eye = new(100, 0, 0) };
            game.Cut();
        };
        run.Frame(0.5);
        Assert.Equal(100f, run.Renderer.SubmittedCamera.Eye.X);
    }

    [Fact]
    public void BlendedFramesAllocateZeroBytes()
    {
        using var run = new Fixture();
        run.Game.OnStep = static game =>
        {
            game.Mover.Position += Vector3.UnitX;
            game.Mover.Orientation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, game.Steps * 0.01f);
            game.Palette[0] = Matrix4x4.CreateTranslation(game.Steps, 0, 0);
            game.View = game.View with { Eye = game.Mover.Position };
        };
        for (int i = 0; i < 64; i++)
            run.Frame(0.25);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 2000; i++)
            run.Frame(0.25);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void AHeadlessSceneKeepsNoHistory()
    {
        var game = new MovingGame { OnStep = static game => game.Mover.Position += Vector3.UnitX };
        using var window = new GameWindow(game);
        for (int i = 0; i < 8; i++)
            window.StepFrame(StepSeconds);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
            window.StepFrame(StepSeconds);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(108f, game.Mover.Position.X);
    }
}
