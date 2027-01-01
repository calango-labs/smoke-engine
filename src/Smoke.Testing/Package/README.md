# Smoke Testing

Run a game built with [Smoke](https://www.nuget.org/packages/Calango.Smoke) in tests, without a window or a GPU. Reference this package from the test project only. It requires `Calango.Smoke` of the same version.

```csharp
using Smoke.Testing;

await using var session = await GameTestSession<Flight>.CreateAsync(() => new Flight());
session.SetMovement(-Vector3.UnitZ);
session.AdvanceBy(1);
session.Expect("player Z", game => game.PlayerPosition.Z, z => Assert.InRange(z, -8.001f, -7.999f));
```

The session loads the game, simulates input and advances fixed steps. It never calls `Draw`. Recordings can be replayed to find the first step that differs.

The package also contains `Smoke.Inspection`. Pass a game's `Scene` to `SceneInspector.Capture` to check or save its entities, physics and navigation as data.
