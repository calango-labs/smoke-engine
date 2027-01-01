# Pause menu

`game.cs` is a small working 3D game built with the Smoke engine: a cube that follows the movement input, a guard that patrols on its own and a play timer. Pressing R starts over. Add a pause menu to it. It is a single-file program with no project file and already references the `Calango.Smoke` package. Run it with `dotnet run game.cs`.

The menu has three buttons: Resume, Restart and Quit.

- Escape opens the menu and pauses the game. Escape again closes it and resumes. Holding the key down does not toggle it repeatedly, and Escape never closes the window.
- While the menu is open, nothing in the game advances: not the player, not the guard and not the play time. R does nothing. Resuming continues from where the game stopped, without a jump.
- Resume closes the menu. Restart starts the game over and closes the menu. Quit closes the window.
- The buttons work with the mouse: a click counts when the left button is pressed and released on the same button. Clicking where a button would be does nothing while the menu is closed.
- The buttons work with the keyboard: Up and Down move the focus and wrap around at both ends, and Enter activates the focused button.
- Resume has the focus every time the menu opens.
- The menu is drawn in the game window while it is open, with the text of each button inside that button, and is not drawn while it is closed. All buttons are centered horizontally and fit inside the window, at any window size from 800x600 up, including after a resize, and do not overlap.

Keep these public members of `PatrolGame` and make the menu ones real:

```csharp
public GameScene World { get; }
public Vector3 PlayerPosition { get; }
public Vector3 GuardPosition { get; }
public float PlayTime { get; }            // seconds of unpaused play since the last start
public bool Paused { get; }               // true while the menu is open
public UIButton ResumeButton { get; }     // UIButton is in the Smoke.UI namespace
public UIButton RestartButton { get; }
public UIButton QuitButton { get; }
```

Most tests run headless, where nothing is ever drawn. Another test runs the game with a stand-in for the graphics device and checks the UI that it submits for drawing. The buttons' `Bounds` (in window pixels, the same coordinates as mouse input), `IsFocused` and `IsEnabled` must be up to date without drawing, within one frame of the menu opening and of a window resize.
