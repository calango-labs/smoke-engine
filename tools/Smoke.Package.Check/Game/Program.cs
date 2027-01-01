using System.Numerics;
using Smoke;
using Smoke.Graphics.Abstractions;
using Smoke.Hosting;

await Game.RunAsync<Flight>();

sealed class Flight : Game
{
    private Entity _player;
    private float _elapsed;

    internal Vector3 PlayerPosition => _player.Position;
    internal GameScene World => Scene;

    protected override void Load()
    {
        _player = Scene.Add(Primitives.Cube(), color: new(0, .85f, 1));
        Camera.Follow(_player);
#if USE_PHYSICS
        using var world = new Smoke.Physics.PhysicsWorld(new Vector3(0, -9.81f, 0), workerThreadCount: 1);
        world.AddDynamicBox(Vector3.One, Vector3.UnitY, Quaternion.Identity, 10);
        world.Step(1f / 60);
#endif
    }

#if USE_EFFECTS
    protected override void ConfigureRenderer(IViewportRenderer renderer)
    {
        renderer.SetGrassField(null);
        renderer.SetGrassInteractors([]);
        renderer.SetGpuParticleSystem(null);
        renderer.EmitGpuParticleBurst(default);
        renderer.StepGpuParticles(0);
        if (renderer is IVolumetricCloudRenderer clouds)
        {
            clouds.SetVolumetricCloudNoise(null!);
            clouds.SetVolumetricCloudLights([]);
            clouds.SetVolumetricCloudEffectors([]);
        }
    }
#endif

    protected override void Update(float deltaTime)
    {
        _player.Position += Movement * (8 * deltaTime);
        // Close so that the package check can confirm a clean run.
        if ((_elapsed += deltaTime) > 2)
            Window.Close();
    }
}
