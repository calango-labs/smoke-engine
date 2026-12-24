using Smoke.Extensions;
using Smoke.Hosting;
using Smoke.Persistence;
using Smoke.World;
using Smoke.Graphics.Abstractions;
using Smoke.Mathematics;
using Smoke.Physics;
using Smoke.Platform;
using Smoke.Runtime;
using Smoke.Runtime.Validation;
using System.Diagnostics;
using System.Numerics;

var headless = args.Contains("--headless");
var verify = args.Contains("--verify");
using var builder = new GameHostBuilder();
if (!args.Contains("--no-weather"))
    builder.AddWeather(o => o.DayLengthRealSeconds = 120);
if (!args.Contains("--no-collision"))
{
    var world = new PhysicsWorld(Vector3.Zero);
    builder.UseOwned(world).AddCollisionQueries(world);
    world.AddStaticBox(ExplorationStage.Sea.Scale, ExplorationStage.Sea.Position);
}

var run = new BeaconRunController();
using var host = builder.AddSubsystem(run).Build();
host.Initialize();
var archive = new SaveArchiveBase();
host.RegisterSaveParticipants(archive);
if (headless)
{
    run.Direction = -Vector3.UnitZ;
    for (var i = 0; i < 100; i++) host.StepFrame(1d / 60);
    if (run.Score != 1) throw new InvalidOperationException("Missed first beacon.");
    var saved = archive.SaveToBytes();
    run.Direction = -Vector3.UnitY;
    for (var i = 0; i < 60; i++) host.StepFrame(1d / 60);
    if ((run.Position.Y > 0) != host.Services.Contains<ICollisionQueries>())
        throw new InvalidOperationException("Unexpected sea collision.");
    archive.LoadFromBytes(saved);
    if (run.Score != 1 || run.Position.Y != 2) throw new InvalidOperationException("Restore failed.");
    run.Direction = -Vector3.UnitZ;
    var before = GC.GetAllocatedBytesForCurrentThread();
    for (var i = 0; i < 10000; i++)
    {
        run.Direction = run.Target - run.Position;
        host.StepFrame(1d / 60);
    }
    var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
    Console.WriteLine($"beacons={run.Score} allocated={bytes}");
    return bytes == 0 && run.Score == 3 ? 0 : 1;
}

Console.WriteLine("Collect three gold beacons. WASD move, Q/E descend/rise, F5/F9 save/load, R restart, Esc exit.");
var failed = false;
var frames = SmokeRuntime.Run("Beacon Run", 1280, 720, new ExplorationStage(host, run, archive, verify), message =>
{
    Console.Error.WriteLine(message);
    if (VulkanDiagnosticFilter.HasFailure(message)) failed = true;
}, new RuntimeOptions { VulkanValidation = verify ? true : null });
return failed || (verify && frames < 12) ? 1 : 0;

internal sealed class BeaconRunController : GameSubsystem, ISaveParticipant
{
    private ICollisionQueries? _queries;
    public Vector3 Position { get; private set; } = new(0, 2, 0);
    public Vector3 Direction;
    public int Score { get; private set; }
    public Vector3 Target => Score switch
    {
        0 => new(0, 2, -12),
        1 => new(5, 4, -24),
        _ => new(-3, 2, -36)
    };

    protected override void OnInitialize()
    {
        Services.TryGet(out _queries);
    }

    public void Reset()
    {
        Position = new(0, 2, 0);
        Score = 0;
    }

    protected override void OnFixedUpdate(in FixedStepContext step)
    {
        if (Direction == Vector3.Zero || Score == 3) return;
        var delta = Vector3.Normalize(Direction) * (8 * step.StepSecondsF);
        if (delta.Y < 0 && _queries is not null &&
            _queries.SweepSphere(Position, .5f, delta, CollisionLayer.WorldStatic, out var fraction))
            delta.Y *= fraction;
        Position = Vector3.Clamp(Position + delta, new(-30, -3, -50), new(30, 20, 10));
        if (Vector3.DistanceSquared(Position, Target) > 1.5f) return;
        Score++;
    }

    public string SectionId => "exploration.beacons";
    public uint SchemaVersion => 1;
    public void WriteState(BinaryWriter writer)
    {
        writer.Write(Score);
        writer.Write(Position.X);
        writer.Write(Position.Y);
        writer.Write(Position.Z);
    }

    public void ReadState(BinaryReader reader, uint schemaVersion)
    {
        var score = reader.ReadInt32();
        var position = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
        if (schemaVersion != 1 || (uint)score > 3 || !position.IsAllFinite)
            throw new InvalidDataException();
        Score = score;
        Position = position;
    }
}

internal sealed class ExplorationStage(GameHost host, BeaconRunController run, SaveArchiveBase archive, bool verify)
    : IRuntimeApplication<IViewportRenderer>
{
    public static readonly ViewportMeshInstance Sea = Box(new(0, -.25f, 0), new(180, .5f, 180), new(.025f, .13f, .23f));
    private int _displayedScore = -1;

    private static ViewportMeshInstance Box(Vector3 position, Vector3 size, Vector3 color) =>
        new(position, Quaternion.Identity, size) { Tint = color };

    private static List<ViewportMeshInstance> CreateCourse()
    {
        // First six slots move with the ship, then the active beacon and its surface marker.
        List<ViewportMeshInstance> course = [Sea];
        for (int i = 0; i < 8; i++) course.Add(Sea);
        Vector3 foam = new(.13f, .45f, .54f);
        for (int z = -56; z <= 14; z += 2)
        {
            for (int side = -1; side <= 1; side += 2)
            {
                course.Add(Box(new(side * 9, .02f, z), new(.14f, .05f, 1), foam));
                if (z % 6 != 0) continue;
                course.Add(Box(new(side * 10, .5f, z), new(.5f, 1, .5f), new(.1f, .2f, .34f)));
                course.Add(Box(new(side * 10, 1, z), new(.52f, .2f, .52f), new(1, .3f, .11f)));
            }
        }
        var random = new Random(53);
        for (int i = 0; i < 180; i++)
        {
            float x = random.Next(-40, 41), z = random.Next(-80, 20);
            course.Add(Box(new(x, .01f, z), new(.4f + random.NextSingle() * 2, .02f, .08f), foam));
            if (Math.Abs(x) < 15 || i % 2 != 0) continue;
            float height = random.Next(2, 12);
            course.Add(Box(new(x, height / 2, z), new(5, height, 5), new(.09f, .21f, .3f)));
            course.Add(Box(new(x, height, z), new(5, .35f, 5), new(.18f, .56f, .48f)));
        }
        return course;
    }

    private void UpdateShip(IViewportRenderer renderer)
    {
        Vector3 hull = new(.06f, .76f, .95f), jet = new(1, .32f, .08f);
        renderer.SetMeshInstance(1, Box(run.Position, new(.66f, .38f, 2), hull));
        renderer.SetMeshInstance(2, Box(run.Position + new Vector3(0, .24f, -.1f), new(.44f, .24f, .72f), new(.04f, .12f, .26f)));
        renderer.SetMeshInstance(3, Box(run.Position + new Vector3(0, 0, .28f), new(2.8f, .12f, .52f), hull));
        for (int i = 0; i < 2; i++)
            renderer.SetMeshInstance(4 + i, Box(run.Position + new Vector3(i == 0 ? -1 : 1, 0, .58f), new(.25f, .22f, .48f), jet));
        renderer.SetMeshInstance(6, Box(new(run.Position.X, .06f, run.Position.Z), new(1.8f, .02f, .8f), new(.01f, .04f, .09f)));
        var target = run.Score == 3 ? new Vector3(0, -10, 0) : run.Target;
        renderer.SetMeshInstance(7, Box(target, new(.85f, 1.8f, .85f), new(1, .65f, .05f)));
        renderer.SetMeshInstance(8, Box(new(target.X, run.Score == 3 ? -10 : .06f, target.Z), new(1.6f, .04f, 1.6f), new(1, .5f, .05f)));
    }

    private readonly ViewportOverlayRectangle[] _progress = new ViewportOverlayRectangle[3];
    private readonly string _path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Smoke.BeaconRun", "beacons.smka");
    private long _last;
    private int _frames;
    private IWeatherState? _weather;

    public void Initialize(IViewportRenderer renderer)
    {
        host.Services.TryGet(out _weather);
        renderer.FrameReadbackEnabled = verify;
        renderer.ShadowsEnabled = false;
        renderer.Atmosphere = new ViewportAtmosphere(
            new(.47f, .78f, .95f), new(.09f, .36f, .78f), 14, 85,
            new(.5f, .64f, .85f), new(.28f, .28f, .37f), toneMappingEnabled: true);
        renderer.SetMesh(CourseMesh.CreateBox());
        renderer.SetMeshInstances(CreateCourse().ToArray(), new Vector3(-100), new Vector3(100));
        UpdateShip(renderer);
        _last = Stopwatch.GetTimestamp();
    }

    public bool ProcessInput(IViewportRenderer renderer, in InputEvent input)
    {
        if (input.Kind != InputEventKind.Key || !input.IsDown || input.IsRepeat) return true;
        switch (input.Key)
        {
            case KeyCode.Escape: return false;
            case KeyCode.R: run.Reset(); break;
            case KeyCode.F5:
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                archive.SaveAtomicAsync(_path).GetAwaiter().GetResult();
                break;
            case KeyCode.F9 when File.Exists(_path):
                archive.LoadFromBytes(File.ReadAllBytes(_path));
                break;
        }
        return true;
    }

    public void UpdateInput(KeyboardState keyboard, GamepadState gamepad) =>
        run.Direction = verify ? -Vector3.UnitZ : new Vector3(keyboard.Axis(KeyCode.D, KeyCode.A),
            keyboard.Axis(KeyCode.E, KeyCode.Q), keyboard.Axis(KeyCode.S, KeyCode.W));

    public void Update(IViewportRenderer renderer, bool drawable)
    {
        var now = Stopwatch.GetTimestamp();
        host.StepFrame(Stopwatch.GetElapsedTime(_last, now).TotalSeconds, !drawable);
        _last = now;
        if (!drawable) return;
        if (_weather is not null)
            renderer.Light = new DirectionalLight(SolarLighting.SunDirection(_weather.TimeOfDayHours, 0, 0), Vector3.One);
        UpdateShip(renderer);
        renderer.SetCamera(new Camera3D(run.Position + new Vector3(0, 4, 7),
            run.Position - Vector3.UnitZ * 4, Vector3.UnitY, 1, .1f, 500));
        for (var i = 0; i < 3; i++)
            _progress[i] = new(new Vector4(24 + i * 54, 24, 48, 9),
                i < run.Score ? new(1, .72f, .15f, 1) : new(.11f, .16f, .22f, 1));
        renderer.SetOverlayRectangles(_progress);
        if (verify && _frames == 11) renderer.RequestFrameReadback();
    }

    public bool OnPresented(IApplicationWindow window, IViewportRenderer renderer, RuntimeFrameTiming timing)
    {
        if (_displayedScore != run.Score)
        {
            _displayedScore = run.Score;
            window.SetTitle(run.Score == 3
                ? "Beacon Run   |   Course complete!   3/3   |   R to fly again"
                : $"Beacon Run   |   Gold beacons {run.Score}/3   |   WASD move   Q/E down/up   R restart   Esc exit");
        }
        if (!verify || ++_frames < 12) return true;
        Directory.CreateDirectory("work");
        renderer.SaveScreenshot("work/beacon-run.png");
        return false;
    }
}
