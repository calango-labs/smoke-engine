# Bug report: the Start button cannot be pressed

Players of the level select screen in `game.cs` report:

- "In a small window, such as 800x600 or 640x480, nobody can press Start."
- "After I resize the window, my clicks land on the wrong button."
- "I tried using only the keyboard, and I can't get to Start."

It all works with the mouse in a 1280x720 window. Find and fix the problems. `game.cs` is a single-file program built with the Smoke engine, with no project file, and already references the `Calango.Smoke` package. Run it with `dotnet run game.cs`.

These rules must still hold:

- There are 10 levels, and all of them are visible at once, together with the Start button.
- Every button is inside the window, at least 32 pixels high and 120 pixels wide, and no two buttons overlap. This holds for any window size from 640x480 up, whether the game starts at that size or is resized to it.
- A click counts when the left button is pressed and released on the same button.
- Up and Down move the focus one button at a time and wrap around. Pressing Down repeatedly reaches every enabled button. Enter activates the focused button.
- Choosing a level does not start the game. Start is disabled until a level is chosen, and starts the chosen level.
- R returns to the level select screen with no level chosen.

Keep these public members of `LevelSelectGame`:

```csharp
public GameScene World { get; }
public int SelectedLevel { get; }                   // index in LevelButtons, or -1 when none is chosen
public bool Started { get; }
public IReadOnlyList<UIButton> LevelButtons { get; }
public UIButton StartButton { get; }
```

The game is also tested headless, where nothing is ever drawn. The buttons' `Bounds` (in window pixels, the same coordinates as mouse input), `IsFocused` and `IsEnabled` must be up to date without drawing, within one frame of loading and of a window resize.
