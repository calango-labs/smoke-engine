# Character with collision

Build a small 3D game in `game.cs` with the Smoke engine. It is a single-file program with no project file and already references the `Calango.Smoke` package. Run it with `dotnet run game.cs`.

The game is the class `ClimberGame` with no namespace, public, with a public constructor without parameters. `game.cs` already holds a start: it draws the level and exposes the public members, but nothing moves or collides yet.

## Level

Solid boxes, given as full size (width, height, depth) and center. They must block the player exactly where they are drawn.

| Box | Size | Center |
| --- | --- | --- |
| Floor | (20, 1, 20) | (0, -0.5, 0) |
| Tall wall | (6, 3, 0.5) | (0, 1.5, -4) |
| Low step | (2, 0.25, 4) | (4, 0.125, 0) |
| Platform | (3, 1, 3) | (-4.5, 0.5, 0) |

## Player

- An upright capsule with radius 0.35 and total height 1.8. Its feet start at (0, 0, 0).
- It walks at 5 meters per second in the direction of the movement input. It stops when the input is released.
- It falls with a gravity of 9.81 m/s², stands on the top of the boxes and never enters them. It slides along a wall it walks into at an angle.
- It walks onto the low step without jumping. It cannot walk onto the platform and has to jump.
- Space jumps. The top of a jump from the floor is between 1.1 and 1.6 meters above the floor.
- One press gives at most one jump. Holding Space does not jump again, and a press while in the air does nothing, also not after landing.
- A press counts at any frame rate, also when the key goes down and up between two simulation steps.
- Walking off the floor makes it fall. Below Y = -10 it is back at the start.
- Pressing R at any time, also in the air, puts it back at the start with no velocity left.
- It is drawn as an entity of the scene whose position stays within 1 meter of the middle of the capsule (the feet plus (0, 0.9, 0)).

## Public members

```csharp
public GameScene World { get; }          // the game's scene
public Vector3 PlayerPosition { get; }   // the feet: the bottom of the capsule
public bool Grounded { get; }            // whether the player stands on something
```

Your game is tested headless: the tests drive input and fixed simulation steps of 1/60 s and never draw a frame, so keep the game logic in the simulation step and input handling.
