# Minimal game

Build a small 3D game in `game.cs` with the Smoke engine. It is a single-file program with no project file and already references the `Calango.Smoke` package. Run it with `dotnet run game.cs`.

- `game.cs` starts the game in a window.
- The game is a class named `CollectorGame` with no namespace. It is public and has a public constructor without parameters.
- The player is a cube that starts at (0, 0, 0). It moves in the direction of the movement input at 6 meters per second.
- Three spheres wait at (5, 0, 0), (5, 0, -5) and (-5, 0, 0). A sphere is collected when its center is less than 1 meter from the player's center. It is no longer drawn after that.
- After the third sphere is collected the game is won and the player stops moving.
- Pressing R at any time starts over: the player returns to the start, all spheres come back and the win is cleared.
- The camera follows the player.

Expose the state through these public members of `CollectorGame`:

```csharp
public GameScene World { get; }          // the game's scene
public Vector3 PlayerPosition { get; }
public int Collected { get; }
public bool Won { get; }
```
