# Third-person course

Run these commands from the repository root. The tests drive the same game through `GameWindow` without opening a window.

```sh
dotnet run --project samples/ThirdPerson -c Release
dotnet test tests/Integration/Smoke.Platform.Tests -c Release --filter FullyQualifiedName~ThirdPerson
dotnet test tests/Integration/Smoke.Physics.Tests -c Release --filter FullyQualifiedName~Character
```

Walk with WASD. Back up to the wall, switch shoulders with F and turn with the arrows. Page Up and Page Down change zoom. Press R to reset. Hold W and C to enter the passage. Release C under the orange roof and keep walking. The character stands when clear. Jump with Space in the open area. Try the step on the left and the ramp on the right.

## Build the movement

[Walk.cs](Walk.cs) creates a world, one controller and the [course](Course.cs) in Load. Positions are meters, +Y points up and forward starts at -Z. Angles are radians except for MaxSlopeDegrees. The host runs fixed steps at 60 Hz. Keep held input separate from the jump edge until a step runs.

```csharp
Body.TrySetHeight(_keys.IsDown(KeyCode.C) ? _low : Body.Settings.Height);
var motion = Camera3D.ProjectGroundMovement(new(Movement.X, -Movement.Z), View.Yaw);
var before = Body.State;
var after = Body.Step(new(motion * 3, _jump), deltaTime);
_jump = false;
_world.Step(deltaTime);
```

Yaw alone keeps the input stable when looking up. The controller projects the requested 3 m/s onto walkable slopes. The step is 80% of MaxStepHeight and the ramp uses half the slope limit. Tests allow 5 mm of vertical error, one contact skin.

Read Body.Height for the physical shape. Settings.Height retains the starting height. A blocked expansion returns false with the feet, query shape and optional contact proxy unchanged. Use the same operation for a crawling robot with different clearances. Teleport requires a destination that fits the low capsule. Reset queued commands, camera reach and effects on relocation. Dispose the controller before its world.

## Place the camera

[Orbit.cs](Orbit.cs) owns yaw, pitch, FOV and desired zoom. Blend shoulder position and add shake before sweeping the entire offset from the unshifted pivot. The 15 cm sphere covers the 4 cm near plane at the default 60° vertical FOV and 16:9 aspect. A further 5 mm margin keeps the eye off the hit surface. Reduce reach immediately and damp extension once per frame. Pass a null query source for free space.

An initial overlap or negligible segment collapses reach to zero. The view keeps its forward direction and hides the avatar up close. Geometry around the pivot can still obscure the scene. CameraSightline tests target occlusion by vertical cylinders and frustums. It cannot replace the box sweep.

Game.Present submits the default camera first. Submit the resolved pose last in Draw. Keep all renderer calls on the rendering thread.

```csharp
protected override void Draw(IViewportRenderer renderer) => renderer.SetCamera(Pose);
```

VehicleChaseCamera.Frame already calculates speed-dependent FOV and look-ahead with scalar and vector math. This sample keeps FOV constant. Dead zones, multi-target framing and spline paths have no dedicated controller here. They would require tracking framing error, evaluating target bounds or sampling a path respectively. None runs in this course.

## Trigger a landing

[Impact.cs](Impact.cs) emits dust at the feet along the ground normal. Use the last airborne vertical speed below -1 m/s for intensity. Pass false for dust alone. The combined effect reserves only CameraImpulseEvent. Read all impulses in late update before the host clears its channels. Publish grows a full channel, while TryPublish returns false. The particle pool caps bursts at 32 active particles. Dust lasts 0.4 s and the impulse decays over 0.3 s. Pause freezes both.

For a longer mark, call DecalPool.Spawn and tick the pool. For a flash, register a time-limited ILocalLightSource with AddLocalLightSource and AddLocalLighting. Apply PitchKickRadians before collision resolution. Reserve HapticPulseEvent for a vibration consumer or use AddAudioCues with an IAudioCueSink and publish AudioCueEvent at the contact point.

## Diagnose a failure

CourseUsesRealInputAndOneLanding reports the frame, feet, height, actual and desired reach, impulses and live particles. Compare the first failing frame at 30, 60 and 120 Hz. If a jump disappears, check that a render-only frame did not clear it. If a burst repeats, check the airborne transition and event read phase.

A moving support can leave the feet behind. Carrying a rider needs support identity and a collision-tested relative displacement. RootMotionExtractor.SampleDelta returns animation motion only. For a scripted stride, test the destination with TryMoveAlong and handle refusal. Skip procedural displacement for that stride.
