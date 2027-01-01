# Bug report: things go through the wall

`game.cs` is a small 3D game made with the Smoke engine. It is a single-file program with no project file and already references the `Calango.Smoke` package. Run it with `dotnet run game.cs`. It runs, but players report two bugs:

1. "When I shoot with the fast shot, the shell ends up behind the wall. The slow and medium shots are fine."
2. "I can drive the cart straight through the wall."

Fix both. Nothing should end up on the other side of the wall by going through it, from either side. Everything else has to keep working as it does now.

## How the game plays

- There is one wall, 0.1 m thick, with size (8, 3, 0.1) and center (0, 1.5, -9).
- The cannon starts at (0, 1.5, 0) and fires toward -Z. Left and Right move it 2 m sideways, between X = -6 and X = 6. At X = -6 and X = 6 it shoots past the ends of the wall.
- Space fires a shell, a cube with sides of 0.3 m, from the cannon. Keys 1, 2 and 3 choose the shot: slow (8 m/s), medium (15 m/s) and fast (120 m/s). The game starts with the slow shot. A shell stops where it hits the wall and disappears 2 seconds after it was fired.
- The cart is a box of size (1, 0.5, 1) that starts at (0, 0.25, -5). It moves in the direction of the movement input at 6 m/s, stops when the input is released, and is stopped by the wall. It can drive around the ends of the wall.
- R puts the cart and the cannon back, removes the shells and selects the slow shot.

Keep the wall, the sizes, the shot speeds, the cart speed and the controls as they are.

## Public members

The class is `CannonGame`, with no namespace and a public constructor without parameters. Keep these members:

```csharp
public GameScene World { get; }            // the game's scene
public Vector3 CannonPosition { get; }
public Vector3 CartPosition { get; }       // center of the cart
public Vector3 ShellPosition { get; }      // center of the shell fired last
```

Your game is tested headless: the tests drive input and fixed simulation steps of 1/60 s and never draw a frame.
