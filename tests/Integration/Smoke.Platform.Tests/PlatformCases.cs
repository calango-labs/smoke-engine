using Smoke.Platform.Sdl;
using Smoke.Platform.Windows;
using Smoke.Runtime;
using System.Numerics;

namespace Smoke.Platform.Tests;

internal static class PlatformCases
{
    private enum TestAction : byte
    {
        MoveForward,
        MoveBackward,
        MoveLeft,
        MoveRight,
        LookX,
        LookY,
        Fire,
        Sprint
    }

    public static void ValidateGamepadRadialDeadzoneAndSaturation()
    {
        GamepadDeadzone.Default.Validate();
        Require(GamepadDeadzone.Default.LeftStickDeadzone == GamepadDeadzone.DefaultStickDeadzone &&
                GamepadDeadzone.Default.RightStickDeadzone == GamepadDeadzone.DefaultStickDeadzone &&
                GamepadDeadzone.Default.TriggerThreshold == GamepadDeadzone.DefaultTriggerThreshold &&
                GamepadDeadzone.Default.OuterSaturation == GamepadDeadzone.DefaultOuterSaturation,
            "GamepadDeadzone.Default must initialize to default constants");

        // Radial deadzone rejects points inside the 0.15 radius even when both axes are non-zero.
        var inside = GamepadDeadzone.ApplyRadial(new Vector2(0.10f, 0.10f), 0.15f);
        Require(inside == Vector2.Zero, $"diagonal inside radial deadzone must be zero (got {inside})");

        var axial = GamepadDeadzone.ApplyRadial(new Vector2(0.575f, 0f), 0.15f);
        Require(MathF.Abs(axial.X - 0.5f) < 1e-5f && axial.Y == 0f,
            $"radial rescale midpoint must equal 0.5 (got {axial})");

        var unitDiagonal = GamepadDeadzone.ApplyRadial(new Vector2(0.6f, 0.8f), 0.15f);
        Require(MathF.Abs(unitDiagonal.Length() - 1f) < 1e-5f &&
                MathF.Abs(unitDiagonal.X - 0.6f) < 1e-5f &&
                MathF.Abs(unitDiagonal.Y - 0.8f) < 1e-5f,
            $"outer boundary preserves angle and reaches unit length (got {unitDiagonal})");

        var squareCorner = GamepadDeadzone.ApplyRadial(new Vector2(1f, 1f), 0.15f);
        Require(MathF.Abs(squareCorner.Length() - 1f) < 1e-5f &&
                MathF.Abs(squareCorner.X - squareCorner.Y) < 1e-5f,
            $"corner raw input clamps onto unit circle without exceeding magnitude 1 (got {squareCorner})");

        Require(GamepadDeadzone.ApplyTrigger(0.10f, 0.12f) == 0f, "trigger below threshold is zero");
        Require(MathF.Abs(GamepadDeadzone.ApplyTrigger(0.56f, 0.12f) - 0.5f) < 1e-5f, "trigger midpoint rescales linearly");
        Require(GamepadDeadzone.ApplyTrigger(1.4f, 0.12f) == 1f, "trigger clamps at 1");

        Require(GamepadDeadzone.ApplyRadial(new Vector2(float.NaN, float.PositiveInfinity), 0.15f) == Vector2.Zero,
            "non-finite stick values sanitize to zero");
        Require(GamepadDeadzone.ApplyTrigger(float.NaN, 0.12f) == 0f, "non-finite trigger sanitizes to zero");

        RequireThrows<ArgumentOutOfRangeException>(() => new GamepadDeadzone(-0.01f).Validate(), "negative deadzone throws");
        RequireThrows<ArgumentOutOfRangeException>(() => new GamepadDeadzone(0.96f).Validate(), "inner deadzone > 0.95 throws");
        RequireThrows<ArgumentOutOfRangeException>(() => new GamepadDeadzone(0.2f, 0.2f, 0.2f, 0.2f).Validate(),
            "outer saturation <= inner throws");
        RequireThrows<ArgumentOutOfRangeException>(() => new GamepadDeadzone(float.NaN).Validate(), "NaN deadzone throws");
    }

    public static void ValidateGamepadButtonsConnectionEdgesAndFocusReset()
    {
        var gamepad = new GamepadState();
        Require(!gamepad.IsConnected, "initial gamepad state is disconnected");

        gamepad.Process(InputEvent.FromGamepadConnected(true));
        Require(gamepad.IsConnected, "connect event sets IsConnected");

        gamepad.Process(InputEvent.FromGamepadButton(GamepadButton.A, true));
        Require(gamepad.IsDown(GamepadButton.A) && gamepad.WasPressed(GamepadButton.A) && !gamepad.WasReleased(GamepadButton.A),
            "button down triggers IsDown and WasPressed");

        gamepad.EndFrame();
        Require(gamepad.IsDown(GamepadButton.A) && !gamepad.WasPressed(GamepadButton.A) && !gamepad.WasReleased(GamepadButton.A),
            "EndFrame clears WasPressed while keeping IsDown");

        gamepad.Process(InputEvent.FromGamepadButton(GamepadButton.A, false));
        Require(!gamepad.IsDown(GamepadButton.A) && !gamepad.WasPressed(GamepadButton.A) && gamepad.WasReleased(GamepadButton.A),
            "button up triggers WasReleased");
        gamepad.EndFrame();

        // Same-frame tap preserves both pressed and released edges.
        gamepad.Process(InputEvent.FromGamepadButton(GamepadButton.X, true));
        gamepad.Process(InputEvent.FromGamepadButton(GamepadButton.X, false));
        Require(!gamepad.IsDown(GamepadButton.X) && gamepad.WasPressed(GamepadButton.X) && gamepad.WasReleased(GamepadButton.X),
            "same-frame press and release preserves both edges until EndFrame");
        gamepad.EndFrame();

        // Focus loss clears held inputs and sticks while keeping connection flag.
        gamepad.Process(InputEvent.FromGamepadButton(GamepadButton.Y, true));
        gamepad.Process(InputEvent.FromGamepadAxis(GamepadAxis.LeftX, 0.8f));
        gamepad.Process(new InputEvent(InputEventKind.Focus, IsDown: false));
        Require(gamepad.IsConnected && !gamepad.IsDown(GamepadButton.Y) && !gamepad.WasPressed(GamepadButton.Y) &&
                gamepad.LeftStick == Vector2.Zero,
            "focus loss clears buttons and axes without losing connection");

        // EmitDiff transitions cleanly across connect, changes, and disconnect.
        var emitted = new List<InputEvent>();
        var prev = GamepadRawSnapshot.Disconnected;
        var curr = new GamepadRawSnapshot(true, 1u << (int)GamepadButton.Start, 0f, 0.75f, 0f, 0f, 0f, 0.9f);
        GamepadState.EmitDiff(in prev, in curr, emitted.Add);
        Require(emitted.Count == 4, $"connect diff must emit connect, Start, LeftY, RightTrigger (got {emitted.Count})");
        foreach (var ev in emitted)
            gamepad.Process(in ev);
        Require(gamepad.IsDown(GamepadButton.Start) && gamepad.LeftStick.Y > 0.5f && gamepad.RightTrigger > 0.7f,
            "emitted diff populates GamepadState");

        emitted.Clear();
        GamepadState.EmitDiff(in curr, in curr, emitted.Add);
        Require(emitted.Count == 0, "identical snapshots emit zero events");

        GamepadState.EmitDiff(in curr, GamepadRawSnapshot.Disconnected, emitted.Add);
        Require(emitted.Count == 1 && emitted[0].Kind == InputEventKind.GamepadConnected && !emitted[0].IsDown,
            "disconnect emits single GamepadConnected(false)");
        gamepad.Process(emitted[0]);
        Require(!gamepad.IsConnected && !gamepad.IsDown(GamepadButton.Start) && gamepad.LeftStick == Vector2.Zero,
            "disconnect clears all state");
    }

    public static void ValidateKeyboardStrayRepeatAndFocusReset()
    {
        var keyboard = new KeyboardState();
        keyboard.Process(new InputEvent(InputEventKind.Key, (int)KeyCode.W, IsDown: true, IsRepeat: true));
        Require(!keyboard.IsDown(KeyCode.W) && !keyboard.WasPressed(KeyCode.W),
            "stray repeat for unpressed key must be ignored");

        keyboard.Process(new InputEvent(InputEventKind.Key, (int)KeyCode.W, IsDown: true, IsRepeat: false));
        Require(keyboard.IsDown(KeyCode.W) && keyboard.WasPressed(KeyCode.W), "initial key press sets down and pressed");
        keyboard.EndFrame();

        keyboard.Process(new InputEvent(InputEventKind.Key, (int)KeyCode.W, IsDown: true, IsRepeat: true));
        Require(keyboard.IsDown(KeyCode.W) && !keyboard.WasPressed(KeyCode.W), "held key repeat preserves down without re-triggering pressed");

        keyboard.Process(new InputEvent(InputEventKind.Focus, IsDown: false));
        Require(!keyboard.IsDown(KeyCode.W), "focus loss clears keyboard state");

        keyboard.Process(new InputEvent(InputEventKind.Key, (int)KeyCode.W, IsDown: true, IsRepeat: true));
        Require(!keyboard.IsDown(KeyCode.W), "repeat immediately after focus loss must not re-latch key");
    }

    public static void ValidateInputActionMapMultiBindingAxesAndUnitDisk()
    {
        var map = CreateDefaultTestMap();
        map.Gamepad.Deadzone = new GamepadDeadzone(0f, 0f, 0f, 1f);

        // Combine keyboard W (+1 Y) and gamepad stick (0.5, 0.5) -> must clamp onto unit disk without summing above 1.
        map.Process(new InputEvent(InputEventKind.Key, (int)KeyCode.W, IsDown: true));
        map.Process(InputEvent.FromGamepadAxis(GamepadAxis.LeftX, 0.5f));
        map.Process(InputEvent.FromGamepadAxis(GamepadAxis.LeftY, 0.5f));
        var combined = map.ReadVector2(TestAction.MoveRight, TestAction.MoveLeft, TestAction.MoveForward, TestAction.MoveBackward);
        Require(combined.Length() <= 1.0001f && combined.X > 0.4f && combined.Y > 0.8f,
            $"combined KB + analog movement must stay inside unit disk (got {combined}, len={combined.Length()})");
        map.EndFrame();

        // Release W, leave stick at (0.4, 0.3) -> partial analog magnitude (0.5) is preserved.
        map.Process(new InputEvent(InputEventKind.Key, (int)KeyCode.W, IsDown: false));
        map.Process(InputEvent.FromGamepadAxis(GamepadAxis.LeftX, 0.4f));
        map.Process(InputEvent.FromGamepadAxis(GamepadAxis.LeftY, 0.3f));
        var partial = map.ReadVector2(TestAction.MoveRight, TestAction.MoveLeft, TestAction.MoveForward, TestAction.MoveBackward);
        Require(MathF.Abs(partial.X - 0.4f) < 1e-5f && MathF.Abs(partial.Y - 0.3f) < 1e-5f,
            $"partial analog stick preserves vector magnitude < 1 (got {partial})");
        map.EndFrame();

        // Opposing keys cancel on 1D axis.
        map.Process(InputEvent.FromGamepadAxis(GamepadAxis.LeftX, 0f));
        map.Process(InputEvent.FromGamepadAxis(GamepadAxis.LeftY, 0f));
        map.Process(new InputEvent(InputEventKind.Key, (int)KeyCode.A, IsDown: true));
        map.Process(new InputEvent(InputEventKind.Key, (int)KeyCode.D, IsDown: true));
        Require(map.ReadAxis(TestAction.MoveRight, TestAction.MoveLeft) == 0f, "opposing A and D cancel to zero");
        map.Clear();

        // Inverted 1D axis binding flips sign.
        map.SetBinding(TestAction.LookY, InputBinding.FromGamepadAxis(GamepadAxis.RightY, inverted: true), 0);
        map.Process(InputEvent.FromGamepadAxis(GamepadAxis.RightY, 0.6f));
        Require(MathF.Abs(map.ReadAxis(TestAction.LookY) - (-0.6f)) < 1e-5f, "inverted axis negates value");
        map.Clear();

        // Multi-binding Fire (Space + Mouse Left + RightTrigger >= 0.35): press/release only on outer transition.
        map.Process(new InputEvent(InputEventKind.Key, (int)KeyCode.Space, IsDown: true));
        Require(map.IsDown(TestAction.Fire) && map.WasPressed(TestAction.Fire), "first binding down fires WasPressed");
        map.EndFrame();

        map.Process(new InputEvent(InputEventKind.MouseButton, (int)MouseButton.Left, IsDown: true));
        Require(map.IsDown(TestAction.Fire) && !map.WasPressed(TestAction.Fire),
            "second binding down while already active must not re-fire WasPressed");
        map.EndFrame();

        map.Process(new InputEvent(InputEventKind.Key, (int)KeyCode.Space, IsDown: false));
        Require(map.IsDown(TestAction.Fire) && !map.WasReleased(TestAction.Fire),
            "releasing first binding while second held must not fire WasReleased");
        map.EndFrame();

        map.Process(new InputEvent(InputEventKind.MouseButton, (int)MouseButton.Left, IsDown: false));
        Require(!map.IsDown(TestAction.Fire) && map.WasReleased(TestAction.Fire),
            "releasing final binding fires WasReleased");
        map.EndFrame();

        // Analog trigger crossing threshold acts as digital edge.
        map.Process(InputEvent.FromGamepadAxis(GamepadAxis.RightTrigger, 0.20f));
        Require(!map.IsDown(TestAction.Fire) && !map.WasPressed(TestAction.Fire), "trigger below binding threshold stays up");
        map.Process(InputEvent.FromGamepadAxis(GamepadAxis.RightTrigger, 0.70f));
        Require(map.IsDown(TestAction.Fire) && map.WasPressed(TestAction.Fire), "trigger crossing threshold fires WasPressed");
        map.EndFrame();
        map.Process(InputEvent.FromGamepadAxis(GamepadAxis.RightTrigger, 0.10f));
        Require(!map.IsDown(TestAction.Fire) && map.WasReleased(TestAction.Fire), "trigger dropping below threshold fires WasReleased");
    }

    public static void ValidateInputActionMapRemappingFocusLossAndTokens()
    {
        var map = CreateDefaultTestMap();

        map.SetBinding(TestAction.Sprint, InputBinding.FromKey(KeyCode.Q), slotIndex: 0);
        map.Process(new InputEvent(InputEventKind.Key, (int)KeyCode.LeftShift, IsDown: true));
        Require(!map.IsDown(TestAction.Sprint), "replaced default slot no longer triggers action");
        map.Process(new InputEvent(InputEventKind.Key, (int)KeyCode.Q, IsDown: true));
        Require(map.IsDown(TestAction.Sprint) && map.WasPressed(TestAction.Sprint), "remapped key triggers action");

        // Focus loss clears everything cleanly.
        map.Process(new InputEvent(InputEventKind.Focus, IsDown: false));
        Require(!map.IsDown(TestAction.Sprint) && !map.WasPressed(TestAction.Sprint), "focus loss clears action map state");

        map.ClearBindings(TestAction.Sprint);
        Require(map.GetBindings(TestAction.Sprint).IsEmpty, "ClearBindings empties bindings");
        map.Process(new InputEvent(InputEventKind.Key, (int)KeyCode.Q, IsDown: true));
        Require(!map.IsDown(TestAction.Sprint), "cleared action ignores input");

        map.ResetDefaults(TestAction.Sprint);
        map.Process(new InputEvent(InputEventKind.Key, (int)KeyCode.LeftShift, IsDown: true));
        Require(map.IsDown(TestAction.Sprint), "ResetDefaults restores default bindings");

        InputBinding[] tokens =
        [
            InputBinding.None,
            InputBinding.FromKey(KeyCode.W),
            InputBinding.FromKey(KeyCode.LeftShift),
            InputBinding.FromKey(KeyCode.D5),
            InputBinding.FromMouseButton(MouseButton.Right),
            InputBinding.FromGamepadButton(GamepadButton.DPadUp),
            InputBinding.FromGamepadAxis(GamepadAxis.RightY, inverted: true),
            InputBinding.FromGamepadAxisPositive(GamepadAxis.RightTrigger, threshold: 0.35f),
            InputBinding.FromGamepadAxisNegative(GamepadAxis.LeftX, threshold: 0.25f, inverted: true)
        ];
        foreach (var original in tokens)
        {
            var token = original.ToToken();
            Require(InputBinding.TryParseToken(token, out var parsed) && parsed == original,
                $"binding token round-trip failed for '{token}'");
        }

        string[] badTokens = ["", "invalid", "key:NoSuchKey", "mouse:Thumb9", "gamepad_button:Turbo", "gamepad_axis:LeftX@1.5", "gamepad_axis:LeftX:bad"];
        foreach (var bad in badTokens)
            Require(!InputBinding.TryParseToken(bad, out _), $"invalid binding token '{bad}' must be rejected");
    }

    public static void ValidateZeroAllocationHotPath()
    {
        var map = CreateDefaultTestMap();
        var prev = GamepadRawSnapshot.Disconnected;
        var currA = new GamepadRawSnapshot(true, 1u << (int)GamepadButton.LeftShoulder, 0.5f, 0.7f, -0.3f, 0.2f, 0f, 0.8f);
        var currB = new GamepadRawSnapshot(true, 0u, -0.4f, 0.2f, 0.5f, -0.6f, 0.3f, 0.1f);
        var keyDownW = new InputEvent(InputEventKind.Key, (int)KeyCode.W, IsDown: true);
        var keyUpW = new InputEvent(InputEventKind.Key, (int)KeyCode.W, IsDown: false);
        Action<InputEvent> dispatch = ev => map.Process(in ev);

        RunFrames(); // Warm up the same batch and call sites that we measure.
        var before = GC.GetAllocatedBytesForCurrentThread();
        RunFrames();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Require(allocated == 0, $"input hot path must allocate 0 bytes across 1,000 frames (allocated {allocated} bytes)");

        void RunFrames()
        {
            for (var i = 0; i < 1000; i++)
                StepFrame(i);
        }

        void StepFrame(int index)
        {
            var next = (index & 1) == 0 ? currA : currB;
            GamepadState.EmitDiff(in prev, in next, dispatch);
            prev = next;
            map.Process((index & 1) == 0 ? keyDownW : keyUpW);
            _ = map.IsDown(TestAction.Fire);
            _ = map.WasPressed(TestAction.Fire);
            _ = map.WasReleased(TestAction.Sprint);
            _ = map.ReadVector2(TestAction.MoveRight, TestAction.MoveLeft, TestAction.MoveForward, TestAction.MoveBackward);
            _ = map.ReadVector2(TestAction.LookX, TestAction.LookY);
            map.EndFrame();
        }
    }

    public static void ValidateScriptedInputGamepadParsing()
    {
        var connect = ScriptedInput.Parse(["gamepad", "connect"]) as ScriptedCommand.Input;
        Require(connect is { Event: { Kind: InputEventKind.GamepadConnected, IsDown: true } }, "gamepad connect parsed");

        var disconnect = ScriptedInput.Parse(["gamepad", "disconnect"]) as ScriptedCommand.Input;
        Require(disconnect is { Event: { Kind: InputEventKind.GamepadConnected, IsDown: false } }, "gamepad disconnect parsed");

        var btnDown = ScriptedInput.Parse(["gamepad", "button", "dpad_up", "down"]) as ScriptedCommand.Input;
        Require(btnDown is { Event: { Kind: InputEventKind.GamepadButton, GamepadButton: GamepadButton.DPadUp, IsDown: true } },
            "gamepad button dpad_up down parsed");

        var btnUp = ScriptedInput.Parse(["gamepad", "button", "lb", "up"]) as ScriptedCommand.Input;
        Require(btnUp is { Event: { Kind: InputEventKind.GamepadButton, GamepadButton: GamepadButton.LeftShoulder, IsDown: false } },
            "gamepad button lb up parsed");

        var stick = ScriptedInput.Parse(["gamepad", "axis", "left_y", "-0.75"]) as ScriptedCommand.Input;
        Require(stick is { Event: { Kind: InputEventKind.GamepadAxis, GamepadAxis: GamepadAxis.LeftY } } &&
                MathF.Abs(stick.Event.AxisValue - (-0.75f)) < 1e-5f,
            "gamepad axis left_y parsed");

        var trigger = ScriptedInput.Parse(["gamepad", "axis", "rt", "0.9"]) as ScriptedCommand.Input;
        Require(trigger is { Event: { Kind: InputEventKind.GamepadAxis, GamepadAxis: GamepadAxis.RightTrigger } } &&
                MathF.Abs(trigger.Event.AxisValue - 0.9f) < 1e-5f,
            "gamepad axis rt parsed");

        Require(ScriptedInput.Parse(["gamepad", "axis", "left_x", "1.2"]) is null, "stick > 1 rejected");
        Require(ScriptedInput.Parse(["gamepad", "axis", "right_trigger", "-0.1"]) is null, "trigger < 0 rejected");
        Require(ScriptedInput.Parse(["gamepad", "axis", "left_y", "NaN"]) is null, "NaN axis rejected");
        Require(ScriptedInput.Parse(["gamepad", "button", "unknown", "down"]) is null, "unknown button rejected");
        Require(ScriptedInput.Parse(["gamepad", "invalid"]) is null, "unknown gamepad command rejected");
    }

    public static void ValidateControlPreferencesStoreRoundTripAndRecovery()
    {
        var directory = Directory.CreateTempSubdirectory("smoke-controls-prefs-");
        var path = Path.Combine(directory.FullName, "controls.json");
        try
        {
            var store = new ControlPreferencesStore(path, ControlPreferences.Default);
            Require(store.Load() == ControlPreferences.Default, "missing file loads defaults");

            var updated = ControlPreferences.Default
                .WithCameraSensitivity(1.75f)
                .WithInvertY(true)
                .WithDeadzones(0.22f, 0.25f)
                .WithBindingOverride("Fire", 0, InputBinding.FromKey(KeyCode.K));
            store.SaveAsync(updated).GetAwaiter().GetResult();

            var reloaded = store.Load();
            Require(reloaded == updated, "saved control preferences round-trip cleanly");

            var map = CreateDefaultTestMap();
            reloaded.ApplyTo(map, static name => name switch
            {
                "Fire" => TestAction.Fire,
                _ => null
            });
            Require(MathF.Abs(map.Gamepad.Deadzone.LeftStickDeadzone - 0.22f) < 1e-5f &&
                    MathF.Abs(map.Gamepad.Deadzone.TriggerThreshold - 0.25f) < 1e-5f &&
                    map.GetBindings(TestAction.Fire)[0] == InputBinding.FromKey(KeyCode.K),
                "ApplyTo applies deadzones and binding overrides");

            string[] invalidInputs =
            [
                "{",
                """{"version":1,"cameraSensitivity":0.1,"invertY":false,"stickDeadzone":0.15,"triggerThreshold":0.12,"bindingOverrides":[]}""",
                """{"version":1,"cameraSensitivity":1.0,"invertY":false,"stickDeadzone":0.60,"triggerThreshold":0.12,"bindingOverrides":[]}""",
                """{"version":1,"cameraSensitivity":1.0,"invertY":false,"stickDeadzone":0.15,"triggerThreshold":0.95,"bindingOverrides":[]}""",
                """{"version":1,"cameraSensitivity":1.0,"invertY":false,"stickDeadzone":0.15,"triggerThreshold":0.12,"bindingOverrides":[{"action":"Fire","slot":0,"binding":"bad_token"}]}""",
                """{"version":1,"cameraSensitivity":1.0,"invertY":false,"stickDeadzone":0.15,"triggerThreshold":0.12,"bindingOverrides":[{"action":"Fire","slot":0,"binding":"key:K"},{"action":"fire","slot":0,"binding":"key:L"}]}""",
                """{"version":2,"cameraSensitivity":1.0,"invertY":false,"stickDeadzone":0.15,"triggerThreshold":0.12,"bindingOverrides":[]}"""
            ];
            foreach (var invalid in invalidInputs)
            {
                File.WriteAllText(path, invalid);
                Require(store.Load() == ControlPreferences.Default, $"invalid controls file must return defaults: {invalid}");
                Require(File.ReadAllText(path) == invalid, "loading invalid controls file must not overwrite it");
            }
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
            directory.Delete();
        }
    }

    public static void ValidateNativeBackendNormalizationAndLifecycle()
    {
        // Windows XInput bitmask & stick normalization (+Y up).
        var xinput = WindowsXInputGamepad.NormalizeXInput(
            buttons: 0x1000 | 0x0010 | 0x0100 | 0x0001, // A + Start + LB + DPadUp
            leftTrigger: 255,
            rightTrigger: 0,
            thumbLX: short.MinValue,
            thumbLY: short.MaxValue,
            thumbRX: short.MaxValue,
            thumbRY: short.MinValue);
        Require(xinput.IsConnected &&
                xinput.IsButtonDown(GamepadButton.A) &&
                xinput.IsButtonDown(GamepadButton.Start) &&
                xinput.IsButtonDown(GamepadButton.LeftShoulder) &&
                xinput.IsButtonDown(GamepadButton.DPadUp) &&
                !xinput.IsButtonDown(GamepadButton.B) &&
                xinput.LeftTrigger == 1f && xinput.RightTrigger == 0f &&
                xinput.LeftX == -1f && xinput.LeftY == 1f && xinput.RightX == 1f && xinput.RightY == -1f,
            "XInput normalization maps buttons, triggers, and Y-up axes");

        // SDL3 button mapping & Y-axis inversion (-32768 up -> +1.0f, +32767 down -> -1.0f).
        uint sdlButtons = (1u << 0) | (1u << 6) | (1u << 9) | (1u << 11); // SOUTH(A), START, LEFT_SHOULDER, DPAD_UP
        var sdl = SdlGamepad.NormalizeSdl(
            sdlButtons,
            leftX: short.MinValue,
            leftY: short.MinValue,  // SDL up is negative
            rightX: short.MaxValue,
            rightY: short.MaxValue, // SDL down is positive
            leftTrigger: short.MaxValue,
            rightTrigger: 0);
        Require(sdl.IsConnected &&
                sdl.IsButtonDown(GamepadButton.A) &&
                sdl.IsButtonDown(GamepadButton.Start) &&
                sdl.IsButtonDown(GamepadButton.LeftShoulder) &&
                sdl.IsButtonDown(GamepadButton.DPadUp) &&
                !sdl.IsButtonDown(GamepadButton.B) &&
                sdl.LeftTrigger == 1f && sdl.RightTrigger == 0f &&
                sdl.LeftX == -1f && sdl.LeftY == 1f && sdl.RightX == 1f && sdl.RightY == -1f,
            "SDL3 normalization matches XInput portable Y-up snapshot");

        Require(!WindowsXInputGamepad.HasActiveXInput(0, 10, 0, 5000, -4000, 3000, -2000),
            "HasActiveXInput must ignore idle deadzone noise");
        Require(WindowsXInputGamepad.HasActiveXInput(0x1000, 0, 0, 0, 0, 0, 0) &&
                WindowsXInputGamepad.HasActiveXInput(0, 80, 0, 0, 0, 0, 0) &&
                WindowsXInputGamepad.HasActiveXInput(0, 0, 0, short.MinValue, 0, 0, 0),
            "HasActiveXInput must detect buttons, triggers, and full stick deflections safely including short.MinValue");

        if (OperatingSystem.IsWindows())
        {
            using var backend = new WindowsXInputGamepad();
            for (var i = 0; i < 10; i++)
                _ = backend.Poll();

            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 100; i++)
                _ = backend.Poll();
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Require(allocated == 0, $"XInput polling must allocate 0 bytes (allocated {allocated} bytes)");

            backend.SetVibration(0.25f, 0.5f);
            backend.SetVibration(0f, 0f);
            backend.Dispose();
            backend.Dispose();
            Require(!backend.Poll().IsConnected, "disposed XInput backend reports disconnected");
        }
    }

    public static void ValidateActiveDeviceDetectionDisplayLabelsAndCapture()
    {
        var map = CreateDefaultTestMap();
        Require(map.ActiveDevice == InputDeviceKind.KeyboardMouse, "initial ActiveDevice must be KeyboardMouse");

        map.Process(InputEvent.FromGamepadConnected(true));
        Require(map.ActiveDevice == InputDeviceKind.KeyboardMouse, "gamepad connect alone stays KeyboardMouse");

        map.Process(InputEvent.FromGamepadAxis(GamepadAxis.LeftX, 0.08f));
        Require(map.ActiveDevice == InputDeviceKind.KeyboardMouse, "axis inside deadzone stays KeyboardMouse");

        map.Process(InputEvent.FromGamepadAxis(GamepadAxis.LeftX, 0.65f));
        Require(map.ActiveDevice == InputDeviceKind.Gamepad, "axis outside deadzone switches to Gamepad");

        map.Process(new InputEvent(InputEventKind.Key, (int)KeyCode.W, IsDown: true, IsRepeat: true));
        Require(map.ActiveDevice == InputDeviceKind.Gamepad, "stray key repeat stays Gamepad");

        map.Process(new InputEvent(InputEventKind.MousePosition, X: 100f, Y: 100f));
        map.Process(new InputEvent(InputEventKind.MousePosition, X: 102f, Y: 101f));
        Require(map.ActiveDevice == InputDeviceKind.Gamepad, "sub-threshold pointer jitter stays Gamepad");

        map.Process(new InputEvent(InputEventKind.MousePosition, X: 106f, Y: 101f));
        Require(map.ActiveDevice == InputDeviceKind.KeyboardMouse, "significant pointer movement switches to KeyboardMouse");

        map.Process(InputEvent.FromGamepadButton(GamepadButton.A, true));
        Require(map.ActiveDevice == InputDeviceKind.Gamepad, "gamepad button press switches to Gamepad");

        map.Process(new InputEvent(InputEventKind.Key, (int)KeyCode.E, IsDown: true, IsRepeat: false));
        Require(map.ActiveDevice == InputDeviceKind.KeyboardMouse, "key press switches to KeyboardMouse");

        map.Process(InputEvent.FromGamepadButton(GamepadButton.B, true));
        Require(map.ActiveDevice == InputDeviceKind.Gamepad, "gamepad button switches back to Gamepad");

        map.Process(new InputEvent(InputEventKind.MouseButton, (int)MouseButton.Left, IsDown: true));
        Require(map.ActiveDevice == InputDeviceKind.KeyboardMouse, "mouse click switches to KeyboardMouse");

        map.Process(InputEvent.FromGamepadButton(GamepadButton.X, true));
        Require(map.ActiveDevice == InputDeviceKind.Gamepad, "gamepad button switches to Gamepad before disconnect");
        map.Process(InputEvent.FromGamepadConnected(false));
        Require(map.ActiveDevice == InputDeviceKind.KeyboardMouse, "gamepad disconnect falls back to KeyboardMouse");

        // GetPrimaryBinding prefers matching device and falls back cleanly.
        Require(map.GetPrimaryBinding(TestAction.Fire, InputDeviceKind.KeyboardMouse) == InputBinding.FromKey(KeyCode.Space),
            "KB primary Fire binding must be Space");
        Require(map.GetPrimaryBinding(TestAction.Fire, InputDeviceKind.Gamepad) ==
                InputBinding.FromGamepadAxisPositive(GamepadAxis.RightTrigger, 0.35f),
            "Gamepad primary Fire binding must be RightTrigger");

        map.SetBindings(TestAction.Sprint, [InputBinding.FromKey(KeyCode.Z)]);
        Require(map.GetPrimaryBinding(TestAction.Sprint, InputDeviceKind.Gamepad) == InputBinding.FromKey(KeyCode.Z),
            "missing preferred device binding must fall back to first binding");
        map.ClearBindings(TestAction.Sprint);
        Require(map.GetPrimaryBinding(TestAction.Sprint, InputDeviceKind.KeyboardMouse) == InputBinding.None,
            "unbound action must return InputBinding.None");

        // Display labels.
        (InputBinding Binding, string Expected)[] labels =
        [
            (InputBinding.None, "NONE"),
            (InputBinding.FromKey(KeyCode.W), "W"),
            (InputBinding.FromKey(KeyCode.Space), "SPACE"),
            (InputBinding.FromKey(KeyCode.LeftShift), "SHIFT"),
            (InputBinding.FromKey(KeyCode.F5), "F5"),
            (InputBinding.FromKey(KeyCode.NumPadAdd), "NUM +"),
            (InputBinding.FromMouseButton(MouseButton.Left), "LMB"),
            (InputBinding.FromMouseButton(MouseButton.Right), "RMB"),
            (InputBinding.FromGamepadButton(GamepadButton.X), "X"),
            (InputBinding.FromGamepadButton(GamepadButton.LeftShoulder), "LB"),
            (InputBinding.FromGamepadButton(GamepadButton.DPadUp), "DPAD UP"),
            (InputBinding.FromGamepadAxisPositive(GamepadAxis.RightTrigger), "RT"),
            (InputBinding.FromGamepadAxis(GamepadAxis.RightY), "R-STICK"),
            (InputBinding.FromGamepadAxisPositive(GamepadAxis.RightY), "R-STICK UP"),
            (InputBinding.FromGamepadAxisNegative(GamepadAxis.LeftX), "L-STICK LEFT")
        ];
        foreach (var (binding, expected) in labels)
        {
            var actual = binding.FormatDisplayLabel();
            Require(actual == expected, $"FormatDisplayLabel mismatch for {binding}: expected '{expected}', got '{actual}'");
        }

        // FormatDisplayLabel allocates 0 bytes for standard inputs after warmup.
        for (var i = 0; i < 16; i++)
            _ = labels[i % labels.Length].Binding.FormatDisplayLabel();
        var beforeLabels = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
            _ = labels[i % labels.Length].Binding.FormatDisplayLabel();
        var labelAllocated = GC.GetAllocatedBytesForCurrentThread() - beforeLabels;
        Require(labelAllocated == 0, $"FormatDisplayLabel must allocate 0 bytes (allocated {labelAllocated} bytes)");

        // TryCaptureFromEvent capture and filtering rules.
        Require(InputBinding.TryCaptureFromEvent(new InputEvent(InputEventKind.Key, (int)KeyCode.H, IsDown: true), out var capKey) &&
                capKey == InputBinding.FromKey(KeyCode.H), "captures real key down");
        Require(!InputBinding.TryCaptureFromEvent(new InputEvent(InputEventKind.Key, (int)KeyCode.Escape, IsDown: true), out _),
            "ignores Escape during capture");
        Require(!InputBinding.TryCaptureFromEvent(new InputEvent(InputEventKind.Key, (int)KeyCode.H, IsDown: true, IsRepeat: true), out _),
            "ignores key repeat during capture");
        Require(!InputBinding.TryCaptureFromEvent(new InputEvent(InputEventKind.Key, (int)KeyCode.H, IsDown: false), out _),
            "ignores key release during capture");
        Require(InputBinding.TryCaptureFromEvent(new InputEvent(InputEventKind.MouseButton, (int)MouseButton.Right, IsDown: true), out var capMouse) &&
                capMouse == InputBinding.FromMouseButton(MouseButton.Right), "captures mouse button down");
        Require(!InputBinding.TryCaptureFromEvent(new InputEvent(InputEventKind.MouseButton, (int)MouseButton.Right, IsDown: false), out _),
            "ignores mouse button up");
        Require(InputBinding.TryCaptureFromEvent(InputEvent.FromGamepadButton(GamepadButton.Y, true), out var capBtn) &&
                capBtn == InputBinding.FromGamepadButton(GamepadButton.Y), "captures gamepad button down");
        Require(!InputBinding.TryCaptureFromEvent(InputEvent.FromGamepadButton(GamepadButton.Y, false), out _),
            "ignores gamepad button up");
        Require(!InputBinding.TryCaptureFromEvent(InputEvent.FromGamepadAxis(GamepadAxis.RightTrigger, 0.40f), out _),
            "ignores trigger below capture threshold");
        Require(InputBinding.TryCaptureFromEvent(InputEvent.FromGamepadAxis(GamepadAxis.RightTrigger, 0.75f), out var capRt) &&
                capRt == InputBinding.FromGamepadAxisPositive(GamepadAxis.RightTrigger), "captures trigger above threshold");
        Require(InputBinding.TryCaptureFromEvent(InputEvent.FromGamepadAxis(GamepadAxis.LeftY, -0.80f), out var capStickNeg) &&
                capStickNeg == InputBinding.FromGamepadAxisNegative(GamepadAxis.LeftY), "captures negative stick axis");
        Require(InputBinding.TryCaptureFromEvent(InputEvent.FromGamepadAxis(GamepadAxis.LeftY, 0.80f), out var capStickPos) &&
                capStickPos == InputBinding.FromGamepadAxisPositive(GamepadAxis.LeftY), "captures positive stick axis");
        Require(!InputBinding.TryCaptureFromEvent(new InputEvent(InputEventKind.MousePosition, X: 300f, Y: 200f), out _),
            "ignores pointer movement during capture");
        Require(!InputBinding.TryCaptureFromEvent(new InputEvent(InputEventKind.Focus, IsDown: true), out _),
            "ignores focus event during capture");
        Require(!InputBinding.TryCaptureFromEvent(InputEvent.FromGamepadConnected(true), out _),
            "ignores gamepad connect event during capture");
    }

    public static void ValidateRuntimeOverlayCanvasAndZeroAllocationHudRebuild()
    {
        var fallback = RuntimeMenuFont.GetGlyph('?');
        foreach (var ch in "%[]()|")
        {
            Require(RuntimeMenuFont.HasGlyph(ch), $"RuntimeMenuFont must support '{ch}'");
            var glyph = RuntimeMenuFont.GetGlyph(ch);
            Require(glyph.Length == RuntimeMenuFont.GlyphHeight && !glyph.SequenceEqual(fallback),
                $"RuntimeMenuFont glyph for '{ch}' must be distinct from fallback '?'");
        }

        var measured = RuntimeOverlayCanvas.MeasureText("ABCD", 2f);
        Require(measured == new Vector2(46f, 14f), $"unexpected MeasureText result {measured}");
        Require(RuntimeOverlayCanvas.MeasureText(ReadOnlySpan<char>.Empty, 2f) == Vector2.Zero,
            "empty text measures to zero");

        var canvas = new RuntimeOverlayCanvas(initialCapacity: 512, scratchCapacity: 128);
        canvas.Begin(1280, 800);
        canvas.AddText("AB", 100f, 50f, 2f, Vector4.One, RuntimeTextAlign.Left);
        var leftCount = canvas.Count;
        var leftMinX = float.MaxValue;
        for (var i = 0; i < leftCount; i++)
            leftMinX = MathF.Min(leftMinX, canvas.Rectangles[i].Bounds.X);
        Require(MathF.Abs(leftMinX - 100f) < 1e-4f, $"left aligned text must start at 100 (got {leftMinX})");

        canvas.AddText("AB", 100f, 80f, 2f, Vector4.One, RuntimeTextAlign.Center);
        var centerMinX = float.MaxValue;
        var centerMaxX = float.MinValue;
        for (var i = leftCount; i < canvas.Count; i++)
        {
            var b = canvas.Rectangles[i].Bounds;
            centerMinX = MathF.Min(centerMinX, b.X);
            centerMaxX = MathF.Max(centerMaxX, b.X + b.Z);
        }
        var centerMid = (centerMinX + centerMaxX) * 0.5f;
        Require(MathF.Abs(centerMid - 100f) <= 1.1f, $"center aligned text midpoint expected ~100 (got {centerMid})");

        var beforeRight = canvas.Count;
        canvas.AddText("AB", 100f, 110f, 2f, Vector4.One, RuntimeTextAlign.Right);
        var rightMaxX = float.MinValue;
        for (var i = beforeRight; i < canvas.Count; i++)
        {
            var b = canvas.Rectangles[i].Bounds;
            rightMaxX = MathF.Max(rightMaxX, b.X + b.Z);
        }
        Require(MathF.Abs(rightMaxX - 100f) < 1e-4f, $"right aligned text must end at 100 (got {rightMaxX})");

        // Panel, progress bar clamping, and crosshair primitives.
        canvas.Begin(1280, 800);
        canvas.AddPanel(10f, 10f, 200f, 80f, new Vector4(0.1f, 0.1f, 0.1f, 0.8f), Vector4.One, 2f, Vector4.One, 1f);
        var afterPanel = canvas.Count;
        Require(afterPanel >= 6, $"panel with border and accent expected >= 6 rectangles (got {afterPanel})");

        canvas.AddProgressBar(20f, 20f, 100f, 10f, 0.5f, new Vector4(0.2f, 0.2f, 0.2f, 1f), Vector4.One);
        Require(canvas.Count == afterPanel + 2, "progress bar without border/highlight emits bg + fill");
        Require(MathF.Abs(canvas.Rectangles[afterPanel + 1].Bounds.Z - 50f) < 1e-4f,
            "0.5 progress bar fill width must equal half width");

        var beforeClamp = canvas.Count;
        canvas.AddProgressBar(20f, 40f, 100f, 10f, -0.5f, new Vector4(0.2f, 0.2f, 0.2f, 1f), Vector4.One);
        Require(canvas.Count == beforeClamp + 1, "negative progress bar emits background only");
        canvas.AddProgressBar(20f, 60f, 100f, 10f, float.NaN, new Vector4(0.2f, 0.2f, 0.2f, 1f), Vector4.One);
        Require(canvas.Count == beforeClamp + 2, "NaN progress bar clamps to 0");
        canvas.AddProgressBar(20f, 80f, 100f, 10f, 1.8f, new Vector4(0.2f, 0.2f, 0.2f, 1f), Vector4.One);
        Require(MathF.Abs(canvas.Rectangles[^1].Bounds.Z - 100f) < 1e-4f, "fraction > 1 clamps to full width");

        var beforeCrosshair = canvas.Count;
        canvas.AddCrosshair(640f, 400f, 6f, 4f, 2f, Vector4.One, new Vector4(0f, 0f, 0f, 0.5f), centerDotSize: 2f);
        Require(canvas.Count == beforeCrosshair + 10, "crosshair with outline and center dot emits 10 rectangles");

        // Dirty / signature tracking.
        Require(canvas.NeedsRebuild(1280, 800, 42UL), "new canvas needs rebuild before MarkSubmitted");
        canvas.MarkSubmitted(42UL);
        Require(!canvas.NeedsRebuild(1280, 800, 42UL), "matching size & signature does not need rebuild");
        Require(canvas.NeedsRebuild(1280, 800, 43UL), "changed signature triggers rebuild");
        Require(canvas.NeedsRebuild(960, 640, 42UL), "changed size triggers rebuild");
        canvas.Invalidate();
        Require(canvas.NeedsRebuild(1280, 800, 42UL), "Invalidate triggers rebuild");

        // Strict 0-byte allocation HUD frame rebuild check after warmup.
        var kbPrompt = InputBinding.FromKey(KeyCode.E);
        var gpPrompt = InputBinding.FromGamepadButton(GamepadButton.X);
        for (var i = 0; i < 50; i++)
            BuildHudFrame(i);

        var beforeAlloc = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
            BuildHudFrame(i);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - beforeAlloc;
        Require(allocated == 0, $"HUD frame rebuild must allocate 0 bytes across 1,000 frames (allocated {allocated} bytes)");

        void BuildHudFrame(int index)
        {
            var binding = (index & 1) == 0 ? kbPrompt : gpPrompt;
            canvas.Begin(1280, 800);
            canvas.AddPanel(20f, 20f, 340f, 60f, new Vector4(0.02f, 0.03f, 0.04f, 0.8f), new Vector4(0.24f, 0.72f, 0.54f, 1f), 2f);
            canvas.ClearScratch();
            canvas.AppendScratch("REGION ");
            canvas.AppendScratch((index % 64) + 1);
            canvas.AppendScratch("/64 | ");
            canvas.AppendScratch(binding.DeviceKind == InputDeviceKind.Gamepad ? "GAMEPAD" : "KB+MOUSE");
            canvas.AddTextWithShadow(canvas.ScratchText, 34f, 32f, 2f, Vector4.One, new Vector4(0f, 0f, 0f, 0.8f));

            canvas.AddProgressBar(20f, 700f, 240f, 12f, ((index % 100) + 1) * 0.01f,
                new Vector4(0.05f, 0.05f, 0.05f, 0.9f), new Vector4(0.2f, 0.7f, 0.4f, 1f),
                new Vector4(1f, 1f, 1f, 0.2f), new Vector4(0.2f, 0.2f, 0.2f, 1f), 1f);
            canvas.AddCrosshair(640f, 400f, 6f, 4f, 2f, Vector4.One, new Vector4(0f, 0f, 0f, 0.6f), 2f);

            canvas.ClearScratch();
            canvas.AppendScratch('[');
            canvas.AppendScratch(binding.FormatDisplayLabel());
            canvas.AppendScratch("] COLLECT (");
            canvas.AppendScratch(100);
            canvas.AppendScratch("%)");
            var size = RuntimeOverlayCanvas.MeasureText(canvas.ScratchText, 2f);
            canvas.AddPanel(640f - size.X * 0.5f - 10f, 560f, size.X + 20f, size.Y + 12f,
                new Vector4(0.02f, 0.03f, 0.04f, 0.85f), new Vector4(0.24f, 0.72f, 0.54f, 1f), 2f, accentOnLeft: true);
            canvas.AddTextWithShadow(canvas.ScratchText, 640f, 566f, 2f, Vector4.One, new Vector4(0f, 0f, 0f, 0.8f), RuntimeTextAlign.Center);
            canvas.MarkSubmitted((ulong)index);
        }
    }

    private static InputActionMap<TestAction> CreateDefaultTestMap()
    {
        var map = new InputActionMap<TestAction>();
        map.BindDefaults(TestAction.MoveForward, InputBinding.FromKey(KeyCode.W), InputBinding.FromGamepadAxisPositive(GamepadAxis.LeftY, 0.2f));
        map.BindDefaults(TestAction.MoveBackward, InputBinding.FromKey(KeyCode.S), InputBinding.FromGamepadAxisNegative(GamepadAxis.LeftY, 0.2f));
        map.BindDefaults(TestAction.MoveLeft, InputBinding.FromKey(KeyCode.A), InputBinding.FromGamepadAxisNegative(GamepadAxis.LeftX, 0.2f));
        map.BindDefaults(TestAction.MoveRight, InputBinding.FromKey(KeyCode.D), InputBinding.FromGamepadAxisPositive(GamepadAxis.LeftX, 0.2f));
        map.BindDefaults(TestAction.LookX, InputBinding.FromGamepadAxis(GamepadAxis.RightX));
        map.BindDefaults(TestAction.LookY, InputBinding.FromGamepadAxis(GamepadAxis.RightY));
        map.BindDefaults(TestAction.Fire, InputBinding.FromKey(KeyCode.Space), InputBinding.FromMouseButton(MouseButton.Left),
            InputBinding.FromGamepadAxisPositive(GamepadAxis.RightTrigger, 0.35f));
        map.BindDefaults(TestAction.Sprint, InputBinding.FromKey(KeyCode.LeftShift), InputBinding.FromGamepadButton(GamepadButton.LeftShoulder));
        return map;
    }

    private static void RequireThrows<TException>(Action action, string message) where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            return;
        }
        throw new InvalidOperationException($"{message} (expected {typeof(TException).Name})");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
