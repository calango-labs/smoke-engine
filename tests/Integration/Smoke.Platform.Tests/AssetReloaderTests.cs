using Smoke.Assets;
using Smoke.Characters;
using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using Smoke.Testing;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class AssetReloaderTests : IDisposable
{
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    // The temporary folder of macOS is a symbolic link.
    private readonly string _root = Directory.CreateDirectory(
        Path.Combine(AppContext.BaseDirectory, $"reload-{Guid.NewGuid():N}")).FullName;
    private readonly List<AssetReloadReport> _reports = [];

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Write(string name, string text)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, text);
        return path;
    }

    private AssetReloader Create(double retrySeconds = 0) => new(_reports.Add, Settle, TimeSpan.FromSeconds(retrySeconds));

    private static int ReadNumber(string path) => int.Parse(File.ReadAllText(path), CultureInfo.InvariantCulture);

    private static void PollUntil(AssetReloader reloader, Func<bool> condition) => Assert.True(SpinWait.SpinUntil(() =>
    {
        reloader.Poll();
        return condition();
    }, Deadline), "The reload did not finish.");

    [Fact]
    public void AChangedFileIsReadOnAWorkerAndAppliedOnThePollingThread()
    {
        var path = Write("value.txt", "1");
        using var reloader = Create();
        var changes = new List<(int, int)>();
        int loadThread = 0, applyThread = 0;
        reloader.Watch(path, 1, file =>
        {
            loadThread = Environment.CurrentManagedThreadId;
            return ReadNumber(file);
        }, reload =>
        {
            applyThread = Environment.CurrentManagedThreadId;
            reload.Warning = "Careful.";
            changes.Add((reload.Previous, reload.Current));
        });
        var thread = new Thread(() =>
        {
            File.WriteAllText(path, "2");
            PollUntil(reloader, () => changes.Contains((1, 2)));
            File.WriteAllText(path, "3");
            PollUntil(reloader, () => changes.Contains((2, 3)));
        });
        thread.Start();
        thread.Join();

        Assert.Equal(thread.ManagedThreadId, applyThread);
        Assert.NotEqual(applyThread, loadThread);
        Assert.All(_reports, report => Assert.Equal(new(path, null, "Careful."), report));
        Assert.Equal($"Reloaded '{path}'. Careful.", _reports[0].ToString());
    }

    [Fact]
    public void AnInvalidFileKeepsTheValueUntilItIsFixed()
    {
        var path = Write("value.txt", "1");
        using var reloader = Create();
        var value = 1;
        reloader.Watch(path, 1, ReadNumber, reload => value = reload.Current);
        File.WriteAllText(path, "half");
        PollUntil(reloader, () => _reports.Count > 0);
        Assert.Equal(1, value);
        Assert.False(_reports[0].Succeeded);
        Assert.IsType<FormatException>(_reports[0].Error);
        Assert.Contains(path, _reports[0].ToString(), StringComparison.Ordinal);

        File.WriteAllText(path, "5");
        PollUntil(reloader, () => value == 5);
    }

    [Fact]
    public void ALockedFileIsTriedAgain()
    {
        var path = Write("value.txt", "1");
        using var reloader = Create(retrySeconds: 60);
        int value = 1, attempts = 0;
        reloader.Watch(path, 1, file =>
        {
            // Not every system enforces locks between handles.
            if (Interlocked.Increment(ref attempts) <= 2)
                throw new IOException("The file is in use.");
            return ReadNumber(file);
        }, reload => value = reload.Current);
        File.WriteAllText(path, "2");
        PollUntil(reloader, () => value == 2);
        Assert.Equal(3, attempts);
        Assert.Null(Assert.Single(_reports).Error);
    }

    [Fact]
    public void AValueThatCannotBeAppliedIsReportedAndThePreviousOneStays()
    {
        var path = Write("value.txt", "1");
        using var reloader = Create();
        var previous = new List<int>();
        reloader.Watch(path, 1, ReadNumber, reload =>
        {
            previous.Add(reload.Previous);
            if (reload.Current == 2)
                throw new InvalidOperationException("Refused.");
        });
        File.WriteAllText(path, "2");
        PollUntil(reloader, () => _reports.Count > 0);
        Assert.Equal("Refused.", _reports[0].Error!.Message);
        File.WriteAllText(path, "3");
        PollUntil(reloader, () => _reports[^1].Succeeded);
        Assert.All(previous, static value => Assert.Equal(1, value));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AChangeDuringTheReadAppliesOnlyTheLastVersion(bool isNoticedBeforeTheReadEnds)
    {
        var path = Write("value.txt", "1");
        var token = TestContext.Current.CancellationToken;
        using var reloader = Create();
        using var reading = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var applied = new List<int>();
        reloader.Watch(path, 1, file =>
        {
            var value = ReadNumber(file);
            if (!reading.IsSet)
            {
                reading.Set();
                resume.Wait(Deadline, token);
            }
            return value;
        }, reload => applied.Add(reload.Current));

        File.WriteAllText(path, "2");
        PollUntil(reloader, () => reading.IsSet);
        File.WriteAllText(path, "300");
        if (isNoticedBeforeTheReadEnds)
        {
            var start = Stopwatch.GetTimestamp();
            PollUntil(reloader, () => Stopwatch.GetElapsedTime(start) > Settle * 6);
        }
        resume.Set();
        PollUntil(reloader, () => applied.Count > 0);
        Assert.Equal(300, applied[0]);
        Assert.DoesNotContain(2, applied);
    }

    [Fact]
    public void DisposeDuringTheReadAppliesNothing()
    {
        var path = Write("value.txt", "1");
        var token = TestContext.Current.CancellationToken;
        var reloader = Create();
        using var reading = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var loaded = new DisposableValue();
        reloader.Watch(path, new DisposableValue(), _ =>
        {
            reading.Set();
            resume.Wait(Deadline, token);
            return loaded;
        }, _ => Assert.Fail("Applied after Dispose."));
        File.WriteAllText(path, "2");
        PollUntil(reloader, () => reading.IsSet);
        reloader.Dispose();
        resume.Set();
        Assert.True(loaded.Disposed.Wait(Deadline, token));
        reloader.Poll();
        Assert.Empty(_reports);
        Assert.Throws<ObjectDisposedException>(() => reloader.Watch(path, 1, ReadNumber, static _ => { }));
    }

    private sealed class DisposableValue : IDisposable
    {
        public ManualResetEventSlim Disposed { get; } = new();
        public void Dispose() => Disposed.Set();
    }

    [Fact]
    public void AnyFileOfAGroupReloadsItsValue()
    {
        string a = Write("a.txt", "1"), b = Write("b.txt", "10");
        using var reloader = Create();
        var sum = 0;
        reloader.Watch([a, b], 11, () => ReadNumber(a) + ReadNumber(b), reload => sum = reload.Current);
        File.WriteAllText(b, "20");
        PollUntil(reloader, () => sum == 21);
        Assert.Equal(b, _reports[^1].Path);
        File.WriteAllText(a, "2");
        PollUntil(reloader, () => sum == 22);
        Assert.Equal(a, _reports[^1].Path);
    }

    [Fact]
    public void PollingWithoutChangesAllocatesNothing()
    {
        var path = Write("value.txt", "1");
        using var reloader = new AssetReloader();
        reloader.Watch(path, 1, ReadNumber, static _ => { });
        // macOS can still announce the write above during the first rounds.
        Assert.True(SpinWait.SpinUntil(() =>
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 10_000; i++)
                reloader.Poll();
            return GC.GetAllocatedBytesForCurrentThread() == before;
        }, Deadline), "Every round of polls allocated.");
    }

    private sealed class TuningGame(string path) : Game
    {
        private bool _isStepping;
        public AssetReloader Reloader { get; } = new(settleTime: Settle);
        public int Speed { get; private set; } = 1;
        public bool ChangedInsideAStep { get; private set; }

        protected override void Configure(GameHostBuilder host) => host.AddSubsystem(Reloader);
        protected override void Load() => Reloader.Watch(path, Speed, ReadNumber, reload =>
        {
            ChangedInsideAStep |= _isStepping;
            Speed = reload.Current;
        });

        protected override void Update(float deltaTime)
        {
            _isStepping = true;
            Thread.Yield();
            _isStepping = false;
        }
    }

    [Fact]
    public async Task AGameReceivesValuesBetweenStepsWithoutAWindow()
    {
        var path = Write("speed.txt", "1");
        AssetReloader reloader;
        await using (var session = await GameTestSession<TuningGame>.CreateAsync(() => new TuningGame(path),
            cancellationToken: TestContext.Current.CancellationToken))
        {
            reloader = session.Game.Reloader;
            File.WriteAllText(path, "9");
            Assert.True(SpinWait.SpinUntil(() =>
            {
                session.StepFrame(3d / 60d);
                return session.Game.Speed == 9;
            }, Deadline));
            Assert.False(session.Game.ChangedInsideAStep);
        }
        // The host releases the files.
        Assert.Throws<ObjectDisposedException>(() => reloader.Watch(path, 1, ReadNumber, static _ => { }));
    }

    [Fact]
    public async Task ACookedModelIsReplacedRepeatedlyAndReportsItsColliders()
    {
        var token = TestContext.Current.CancellationToken;
        var path = Path.Combine(_root, "crate" + StaticModelAsset.CookedExtension);
        await Cook(1f, levels: false);
        var model = StaticModelAsset.LoadCooked(path);
        var visual = model.ToVisual();
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        var entity = scene.Add(visual, new(1f, 2f, 3f));
        scene.Initialize(renderer);
        using var reloader = Create(retrySeconds: 5);
        StaticModelAsset? latest = null;
        reloader.WatchModel(path, model, visual, scene, (loaded, _) => latest = loaded);

        await Cook(2f, levels: true);
        PollUntil(reloader, () => _reports.Count == 1);
        Assert.Equal(new(path, null, null), _reports[0]);
        Assert.Equal(3, renderer.Batches.Count);
        Assert.Equal(1f, MaximumX(renderer.Batches[1].Mesh));
        Assert.Equal(new Vector3(1f, 2f, 3f), renderer.Batches[1].Instances[0].Position);

        await Cook(4f, levels: false, new StaticModelCollider(default, Vector3.One, Quaternion.Identity));
        PollUntil(reloader, () => _reports.Count == 2);
        Assert.Equal("Its colliders changed. Restart to use them.", _reports[1].Warning);
        Assert.Equal(2f, MaximumX(renderer.Batches[^1].Mesh));
        Assert.Equal([1, 2, 3], renderer.Removed.Order());
        Assert.Same(latest!.Mesh, renderer.Batches[^1].Mesh);

        // A broken file changes nothing.
        using (var broken = Create())
        {
            broken.WatchModel(path, latest, latest.ToVisual(), scene);
            File.WriteAllText(path, "not a model");
            PollUntil(broken, () => _reports.Count == 3);
            Assert.NotNull(_reports[2].Error);
            Assert.Equal(3, renderer.Removed.Count);
        }

        async Task Cook(float size, bool levels, params StaticModelCollider[] colliders)
        {
            var mesh = PrimitiveMeshBuilder.CreateSphere(16, 8);
            var scaled = new MeshData("crate", [.. mesh.Vertices.ToArray().Select(v => new MeshVertex(v.X * size, v.Y * size, v.Z * size, 1f, 1f, 1f))],
                mesh.Indices.ToArray());
            await new StaticModelAsset(scaled, [], []) { Lod1Mesh = levels ? mesh : null, Colliders = colliders }.WriteCookedAsync(path, token);
        }

        static float MaximumX(MeshData mesh) => mesh.Vertices.ToArray().Max(static v => v.X);
    }

    [Fact]
    public async Task ACookedCharacterIsReplacedInEveryCharacterThatUsesIt()
    {
        var token = TestContext.Current.CancellationToken;
        var path = Path.Combine(_root, "zombie" + SkinnedModelAsset.CookedExtension);
        await SkinnedModelAssetTests.LoadColumn().WriteCookedAsync(path, token);
        CharacterAnimationSet set = Load(), other = Load();
        var scene = new GameScene();
        var renderer = new RecordingViewportRenderer();
        AnimatedCharacter[] characters = [new(scene, set), new(scene, other), new(scene, set, Vector3.UnitX)];
        scene.Initialize(renderer);
        using var reloader = Create(retrySeconds: 5);
        reloader.WatchAnimationSet([path], set, Load, characters, replaced => set = replaced);

        for (var reload = 1; reload <= 2; reload++)
        {
            await SkinnedModelAssetTests.LoadColumn(boundsMargin: reload).WriteCookedAsync(path, token);
            PollUntil(reloader, () => _reports.Count == reload);
            Assert.Equal(new(path, null, null), _reports[^1]);
            Assert.Same(set, characters[0].AnimationSet);
            Assert.Same(other, characters[1].AnimationSet);
            Assert.Same(set, characters[2].AnimationSet);
            Assert.Equal(2, renderer.SkinnedBatches[^1].Instances.Length);
            Assert.Equal(set.Model.AnimatedBounds.Max, renderer.SkinnedBatches[^1].BoundsMax);
        }
        Assert.Equal([101, 103], renderer.Removed);

        CharacterAnimationSet Load()
        {
            var model = SkinnedModelAsset.LoadCooked(path);
            return new(model, AnimatedCharacterTests.CreateLocomotion(model));
        }
    }

    [Fact]
    public async Task CharactersFollowTheNextReloadAfterOneOfThemRefusedASet()
    {
        var token = TestContext.Current.CancellationToken;
        var path = Path.Combine(_root, "zombie" + SkinnedModelAsset.CookedExtension);
        var model = SkinnedModelAssetTests.LoadColumn();
        await model.WriteCookedAsync(path, token);
        var set = Load();
        var scene = new GameScene();
        AnimatedCharacter[] characters = [new(scene, set), new(scene, set)];
        characters[1].Attach(scene.Add(Primitives.Cube()), set.Model.GetSocket("Hand_R"), Mathematics.Transform3.Identity);
        var renderer = new RecordingViewportRenderer();
        scene.Initialize(renderer);
        using var reloader = Create();
        reloader.WatchAnimationSet([path], set, Load, characters, replaced => set = replaced);

        await new SkinnedModelAsset(model.Mesh, model.Skeleton, model.Images.Span, model.Textures.Span, model.Clips, []).WriteCookedAsync(path, token);
        PollUntil(reloader, () => _reports.Exists(static report => report.Error is not null));
        Assert.Contains("Hand_R", _reports[0].Error!.Message, StringComparison.Ordinal);
        // They share the mesh, so none changes unless all can.
        Assert.All(characters, character => Assert.Same(set, character.AnimationSet));
        Assert.Empty(renderer.Removed);

        await model.WriteCookedAsync(path, token);
        PollUntil(reloader, () => _reports[^1].Succeeded);
        Assert.All(characters, character => Assert.Same(set, character.AnimationSet));

        CharacterAnimationSet Load()
        {
            var loaded = SkinnedModelAsset.LoadCooked(path);
            return new(loaded, AnimatedCharacterTests.CreateLocomotion(loaded));
        }
    }
}
