using Smoke.Camera;
using Smoke.Hosting;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class GameWindowTests
{
    private sealed class Flight : Game
    {
        public Entity Ship;
        public int Steps;
        public GameScene World => Scene;
        public FollowCameraController View => Camera;

        protected override void Load()
        {
            Ship = Scene.Add(Primitives.Cube());
            Camera.Follow(Ship);
        }

        protected override void Update(float deltaTime)
        {
            Steps++;
            Ship.Position += Movement * (60 * deltaTime);
        }

        protected override void Restart() => Ship.Position = Vector3.Zero;
    }

    [Fact]
    public void FixedStepsClampDiagonalSpeedAndMoveTheCamera()
    {
        var game = new Flight();
        using var window = new GameWindow(game);
        var before = game.View.GetCamera();
        var copy = game.Ship;
        window.Step(1d / 30, new Vector3(1, 0, -1));
        Assert.Equal(2, game.Steps);
        Assert.Equal(2f, copy.Position.Length(), 5);
        Assert.Equal(copy.Position, game.View.GetCamera().Target);
        Assert.True(Vector3.Distance(before.Eye + copy.Position, game.View.GetCamera().Eye) < 1e-5f);
        window.Restart();
        Assert.Equal(Vector3.Zero, copy.Position);
        Assert.Throws<InvalidOperationException>(() => game.World.Add(Primitives.Cube()));
    }

    [Fact]
    public void EntitiesAreLocalToTheirScene()
    {
        var scene = new GameScene();
        var box = scene.Add(Primitives.Cube(), color: Vector3.Zero);
        var copy = box;
        copy.Visible = false;
        Assert.False(box.Visible);
        Assert.Throws<ArgumentException>(() => new GameScene().Attach(box, Primitives.Cube()));
        Assert.Throws<ArgumentOutOfRangeException>(() => box.Position = new(float.NaN));
    }
}
