using System.Numerics;
using Xunit;

namespace Smoke.Physics.Tests;

public sealed class VehicleWheelDynamicsTests(ITestOutputHelper output)
{
    private const float Dt = 1f / 60f;

    private static VehicleDynamicsSettings Defaults => VehicleDynamicsSettings.Default;

    private sealed class Rig : IDisposable
    {
        public readonly PhysicsWorld World = new(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        public readonly VehicleController Car;
        public VehicleWheelDynamics Dynamics = null!;
        public float Step = Dt;

        public Rig(VehicleDynamicsSettings? dynamics = null, VehicleSettings? vehicle = null, float slopeRadians = 0f,
            float yaw = 0f, bool ground = true)
        {
            var tilt = Quaternion.CreateFromAxisAngle(Vector3.UnitX, slopeRadians);
            var up = Vector3.Transform(Vector3.UnitY, tilt);
            if (ground)
                World.AddStaticBox(new Vector3(12000f, 1f, 12000f), -0.5f * up, tilt);
            Car = new VehicleController(World, up * 1.0f, tilt * Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw), vehicle);
            Dynamics = Car.EnableWheelDynamics(dynamics ?? Defaults);
            Run(default, 1f);
        }

        public float Speed => Car.State.ForwardSpeedMetersPerSecond;

        public VehicleState Tick(in VehicleInput input, float grip = 1f)
        {
            Car.ApplyForces(input, Step, grip);
            World.Step(Step);
            return Car.RefreshState();
        }

        public void Run(VehicleInput input, float seconds, float grip = 1f)
        {
            var steps = (int)MathF.Round(seconds / Step);
            for (var i = 0; i < steps; i++)
                Tick(input, grip);
        }

        /// <summary>Seconds of <paramref name="input"/> until <paramref name="done"/>.</summary>
        public float Until(VehicleInput input, Func<Rig, bool> done, float limit = 60f, float grip = 1f)
        {
            for (var time = 0f; time < limit; time += Step)
            {
                if (done(this))
                    return time;
                Tick(input, grip);
            }
            Assert.Fail($"Condition not reached in {limit} s; speed {Speed}, gear {Dynamics.Gear}.");
            return limit;
        }

        public void Dispose()
        {
            Car.Dispose();
            World.Dispose();
        }
    }

    [Fact]
    public void AVehicleThatDoesNotOptInFollowsTheRecordedTrajectory()
    {
        // Samples recorded from the engine before wheel dynamics existed, at steps 100, 200, ... 600.
        (float X, float Z, float Speed, float Spin)[] car =
        [
            (0f, -9.359021f, 12.351142f, -0.38012284f), (0.3367151f, -37.801537f, 20.183586f, 0.3824097f),
            (21.138971f, -62.822365f, 20.80711f, 0.21942121f), (38.397034f, -72.02068f, 2.7452369f, 0.12914173f),
            (39.964474f, -70.15102f, -5.834993f, 1.2647383f), (48.391396f, -62.033012f, -7.4818816f, 1.7187823f)
        ];
        (float X, float Z, float Speed, float Spin)[] bike =
        [
            (0f, -6.62506f, 9.311457f, -2.5936027f), (0.45944518f, -30.018618f, 17.555899f, -0.6490292f),
            (16.680742f, -48.04442f, -1.8011214f, 2.8736582f), (20.00575f, -47.64744f, 0f, -2.7870054f),
            (20.940454f, -47.072372f, -1.5915648f, 0.81335676f), (23.391481f, -46.016884f, -1.5993115f, 0.40378815f)
        ];

        foreach (var (settings, samples) in new[] { (VehicleSettings.DefaultUtility, car), (VehicleSettings.DefaultMotorbike, bike) })
        {
            using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
            world.AddStaticBox(new Vector3(400f, 1f, 400f), new Vector3(0f, -0.5f, 0f));
            using var vehicle = new VehicleController(world, new Vector3(0f, 1.2f, 0f), Quaternion.Identity, settings);
            Assert.Null(vehicle.WheelDynamics);
            for (var step = 0; step < 600; step++)
            {
                var input = step < 180 ? new VehicleInput(1f, 0f) : step < 300 ? new VehicleInput(0.8f, 0.7f)
                    : step < 360 ? new VehicleInput(0.5f, -1f, 0f, true) : step < 450 ? new VehicleInput(0f, 0f, 0.6f)
                    : new VehicleInput(-1f, 0.3f);
                vehicle.ApplyForces(input, Dt);
                world.Step(Dt);
                var state = vehicle.RefreshState();
                if ((step + 1) % 100 != 0)
                    continue;
                var sample = samples[step / 100];
                Assert.Equal(sample.X, state.Position.X, 0.01f);
                Assert.Equal(sample.Z, state.Position.Z, 0.01f);
                Assert.Equal(sample.Speed, state.ForwardSpeedMetersPerSecond, 0.01f);
                Assert.Equal(sample.Spin, state.Wheels[1].SpinAngleRadians, 0.02f);
            }
        }
    }

    [Fact]
    public void ReportsTheDefaultCarsPerformance()
    {
        using var rig = new Rig();
        var toHundred = rig.Until(new VehicleInput(1f, 0f), r => r.Speed >= 100f / 3.6f);
        rig.Run(new VehicleInput(1f, 0f), 50f);
        var top = rig.Speed;
        var topGear = rig.Dynamics.Gear;
        rig.Until(new VehicleInput(0f, 0f, 1f), r => r.Speed <= 100f / 3.6f);
        var from = rig.Car.State.Position;
        var stopTime = rig.Until(new VehicleInput(0f, 0f, 1f), r => r.Speed < 0.1f);
        var distance = Vector3.Distance(from, rig.Car.State.Position);
        output.WriteLine($"0-100 {toHundred:F2} s, top {top:F1} m/s in gear {topGear}, 100-0 {distance:F1} m in {stopTime:F2} s");

        Assert.InRange(toHundred, 4f, 12f);
        Assert.InRange(top, 45f, 70f);
        Assert.InRange(distance, 30f, 70f);
    }

    [Fact]
    public void FullThrottleSpinsTheDrivenWheelsOnLowGripAndTractionControlLimitsIt()
    {
        using var loose = new Rig();
        using var controlled = new Rig(Defaults with { TractionControlSlipLimit = 0.1f });
        var worst = 0f;
        var worstControlled = 0f;
        for (var i = 0; i < 90; i++)
        {
            loose.Tick(new VehicleInput(1f, 0f), grip: 0.25f);
            controlled.Tick(new VehicleInput(1f, 0f), grip: 0.25f);
            worst = MathF.Max(worst, loose.Dynamics.Wheel(VehicleController.RearLeft).SlipRatio);
            worstControlled = MathF.Max(worstControlled, controlled.Dynamics.Wheel(VehicleController.RearLeft).SlipRatio);
        }

        output.WriteLine($"slip {worst:F2} vs {worstControlled:F2}, speed {loose.Speed:F1} vs {controlled.Speed:F1}");
        Assert.True(worst > 0.5f, $"expected wheelspin, slip {worst}");
        Assert.True(worstControlled < 0.15f, $"traction control slip {worstControlled}");
        Assert.True(controlled.Speed > loose.Speed);
    }

    [Fact]
    public void WheelsLockUnderFullBrakingAndAbsStopsShorter()
    {
        var (distance, locked) = Brake(0f);
        var (absDistance, absLocked) = Brake(0.1f);
        output.WriteLine($"locked {distance:F1} m (slip {locked:F2}), ABS {absDistance:F1} m (slip {absLocked:F2})");

        Assert.True(locked < -0.95f, $"front slip {locked}");
        Assert.True(absLocked > -0.2f, $"ABS slip {absLocked}");
        Assert.True(absDistance < distance - 1f, $"ABS {absDistance} vs locked {distance}");

        static (float Distance, float Slip) Brake(float abs)
        {
            using var rig = new Rig(Defaults with { AbsSlipLimit = abs });
            rig.Until(new VehicleInput(1f, 0f), r => r.Speed >= 30f);
            var from = rig.Car.State.Position;
            var slip = 0f;
            rig.Until(new VehicleInput(0f, 0f, 1f), r =>
            {
                if (r.Speed > 5f)
                    slip = MathF.Min(slip, r.Dynamics.Wheel(VehicleController.FrontLeft).SlipRatio);
                return r.Speed < 0.1f;
            });
            return (Vector3.Distance(from, rig.Car.State.Position), slip);
        }
    }

    [Fact]
    public void HandbrakeLocksOnlyTheRearAxle()
    {
        using var rig = new Rig();
        rig.Until(new VehicleInput(1f, 0f), r => r.Speed >= 20f);
        rig.Run(new VehicleInput(0f, 0f, Handbrake: true), 0.5f);

        Assert.Equal(0f, rig.Dynamics.Wheel(VehicleController.RearLeft).AngularVelocity);
        Assert.Equal(0f, rig.Dynamics.Wheel(VehicleController.RearRight).AngularVelocity);
        Assert.True(rig.Dynamics.Wheel(VehicleController.FrontLeft).AngularVelocity > 30f);
    }

    [Fact]
    public void RearWheelDrivePowerOversteersWhereFrontWheelDriveDoesNot()
    {
        var rear = Corner(0f);
        var front = Corner(1f);
        output.WriteLine($"rear-drive body slip {rear:F2} rad, front-drive {front:F2} rad");
        Assert.True(rear > front + 0.1f, $"rear {rear}, front {front}");

        static float Corner(float frontShare)
        {
            using var rig = new Rig(Defaults with { FrontDriveShare = frontShare, DifferentialLock = 0.3f });
            rig.Until(new VehicleInput(0.6f, 0f), r => r.Speed >= 12f);
            var worst = 0f;
            for (var i = 0; i < 90; i++)
            {
                var state = rig.Tick(new VehicleInput(1f, 0.8f), grip: 0.6f);
                var sideways = MathF.Abs(Vector3.Dot(state.LinearVelocity, state.Right));
                worst = MathF.Max(worst, MathF.Atan2(sideways, MathF.Abs(state.ForwardSpeedMetersPerSecond)));
            }
            return worst;
        }
    }

    [Fact]
    public void LoadMovesForwardUnderBrakingAndOutwardInCorners()
    {
        using var rig = new Rig();
        float Load(int wheel) => rig.Dynamics.Wheel(wheel).NormalLoadNewtons;
        float Front() => Load(VehicleController.FrontLeft) + Load(VehicleController.FrontRight);
        float Rear() => Load(VehicleController.RearLeft) + Load(VehicleController.RearRight);

        rig.Until(new VehicleInput(1f, 0f), r => r.Speed >= 25f);
        rig.Run(new VehicleInput(0f, 0f), 1f);
        var coasting = Front() / (Front() + Rear());
        rig.Run(new VehicleInput(0f, 0f, 1f), 0.6f);
        var braking = Front() / (Front() + Rear());
        Assert.True(braking > coasting + 0.03f, $"front share {coasting} coasting, {braking} braking");

        rig.Run(new VehicleInput(0.5f, 0.6f), 2f);
        var left = Load(VehicleController.FrontLeft) + Load(VehicleController.RearLeft);
        var right = Load(VehicleController.FrontRight) + Load(VehicleController.RearRight);
        Assert.True(left > right * 1.1f, $"turning right: left {left}, right {right}");
    }

    [Fact]
    public void DragLimitsTopSpeedAndSlipstreamRaisesIt()
    {
        float Top(float drag, float scale)
        {
            using var rig = new Rig(Defaults with { DragNewtonsPerSpeedSquared = drag });
            rig.Dynamics.AerodynamicDragScale = scale;
            rig.Run(new VehicleInput(1f, 0f), 50f);
            return rig.Speed;
        }

        var normal = Top(2f, 1f);
        var draggy = Top(4f, 1f);
        var slipstream = Top(2f, 0.6f);
        output.WriteLine($"top {normal:F1}, more drag {draggy:F1}, slipstream {slipstream:F1}");
        Assert.True(draggy < normal - 5f);
        Assert.True(slipstream > normal + 3f);
    }

    [Fact]
    public void DownforceRaisesCorneringSpeed()
    {
        float Lateral(float downforce)
        {
            using var rig = new Rig(Defaults with { DownforceNewtonsPerSpeedSquared = downforce, DragNewtonsPerSpeedSquared = 0.2f });
            rig.Until(new VehicleInput(1f, 0f), r => r.Speed >= 40f);
            var total = 0f;
            for (var i = 0; i < 120; i++)
            {
                var state = rig.Tick(new VehicleInput(rig.Speed < 40f ? 1f : 0.2f, 1f));
                if (i >= 60)
                    total += MathF.Abs(state.AngularVelocity.Y * state.LinearVelocity.Length());
            }
            return total / 60f;
        }

        var none = Lateral(0f);
        var winged = Lateral(4f);
        output.WriteLine($"lateral acceleration {none:F1} vs {winged:F1} m/s2");
        Assert.True(winged > none * 1.1f, $"{none} vs {winged}");
    }

    [Fact]
    public void GearboxShiftsUpAndDownWithoutHuntingAndReverses()
    {
        using var rig = new Rig();
        var changes = new List<int> { rig.Dynamics.Gear };
        void Watch(VehicleInput input, float seconds)
        {
            for (var i = 0; i < seconds * 60f; i++)
            {
                rig.Tick(input);
                if (rig.Dynamics.Gear != changes[^1])
                    changes.Add(rig.Dynamics.Gear);
                Assert.InRange(rig.Dynamics.EngineRpm, Defaults.IdleRpm, Defaults.RedlineRpm);
            }
        }

        Watch(new VehicleInput(1f, 0f), 20f);
        Assert.Equal([1, 2, 3, 4, 5], changes);
        Watch(new VehicleInput(0f, 0f, 0.5f), 10f);
        Assert.Equal([1, 2, 3, 4, 5, 4, 3, 2, 1], changes);
        Watch(new VehicleInput(-1f, 0f), 4f);
        Assert.Equal(-1, rig.Dynamics.Gear);
        Assert.InRange(rig.Speed, -Defaults.RedlineRpm, -3f);
        Assert.True(rig.Speed >= -VehicleSettings.DefaultUtility.MaxReverseSpeedMetersPerSecond - 0.5f);

        // Throttle against the direction of travel brakes first, then drives.
        Watch(new VehicleInput(1f, 0f), 4f);
        Assert.True(rig.Speed > 3f);
    }

    [Fact]
    public void ManualShiftingWaitsForTheCallerAndRefusesToOverRev()
    {
        using var rig = new Rig(Defaults with { ManualShifting = true });
        rig.Run(new VehicleInput(1f, 0f), 6f);
        Assert.Equal(1, rig.Dynamics.Gear);
        var limited = rig.Speed;
        Assert.InRange(limited, 14f, 19f);

        Assert.True(rig.Dynamics.ShiftUp());
        Assert.True(rig.Dynamics.IsShifting);
        rig.Run(new VehicleInput(1f, 0f), 5f);
        Assert.Equal(2, rig.Dynamics.Gear);
        Assert.True(rig.Speed > limited + 5f);
        Assert.False(rig.Dynamics.ShiftDown());
    }

    [Theory]
    [InlineData(0f, false)]
    [InlineData(0f, true)]
    [InlineData(MathF.PI, false)]
    [InlineData(MathF.PI, true)]
    [InlineData(MathF.PI / 2f, false)]
    public void AStoppedVehicleHoldsStillOnASlope(float yaw, bool parked)
    {
        using var rig = new Rig(slopeRadians: 0.26f, yaw: yaw);
        var input = parked ? new VehicleInput(0f, 0f, 0.4f, true) : default;
        rig.Run(input, 2f);
        var from = rig.Car.State.Position;
        rig.Run(input, 8f);
        Assert.True(Vector3.Distance(from, rig.Car.State.Position) < 0.02f, $"crept {Vector3.Distance(from, rig.Car.State.Position)} m");
    }

    [Fact]
    public void AVehiclePullsAwayUphillFromRest()
    {
        using var rig = new Rig(slopeRadians: 0.2f);
        rig.Run(new VehicleInput(1f, 0f), 3f);
        Assert.True(rig.Speed > 5f, $"speed {rig.Speed}");
    }

    [Fact]
    public void AirborneWheelsSpinFreely()
    {
        using var rig = new Rig(ground: false);
        rig.Run(new VehicleInput(1f, 0f), 0.5f);
        var wheel = rig.Dynamics.Wheel(VehicleController.RearLeft);
        Assert.True(wheel.AngularVelocity > 20f);
        Assert.Equal(0f, wheel.NormalLoadNewtons);

        rig.Run(default, 0.5f);
        // Only engine braking slows them, down to the wheel speed of an idling engine.
        Assert.True(rig.Dynamics.Wheel(VehicleController.RearLeft).AngularVelocity > 5f);
        Assert.True(MathF.Abs(rig.Speed) < 0.1f);

        var spin = rig.Car.State.Wheels[VehicleController.RearLeft].SpinAngleRadians;
        rig.Tick(default);
        Assert.NotEqual(spin, rig.Car.State.Wheels[VehicleController.RearLeft].SpinAngleRadians);
    }

    [Theory]
    [InlineData(30)]
    [InlineData(60)]
    [InlineData(120)]
    public void StaysStableAcrossStepRatesWithLightWheels(int rate)
    {
        using var rig = new Rig(Defaults with { WheelInertia = 0.3f });
        rig.Step = 1f / rate;
        rig.Run(new VehicleInput(1f, 0f), 6f);
        var launched = rig.Speed;
        rig.Run(new VehicleInput(0.5f, 0.5f), 3f);
        rig.Run(new VehicleInput(0f, 0f, 1f), 5f);
        rig.Run(new VehicleInput(0f, 0f, 1f), 1f);

        output.WriteLine($"{rate} Hz: {launched:F1} m/s after 6 s");
        Assert.InRange(launched, 22f, 34f);
        Assert.True(MathF.Abs(rig.Speed) < 0.02f, $"speed {rig.Speed}");
        Assert.True(float.IsFinite(rig.Car.State.Position.Length()));
        for (var i = 0; i < 4; i++)
            Assert.True(float.IsFinite(rig.Dynamics.Wheel(i).SlipRatio) && float.IsFinite(rig.Dynamics.Wheel(i).AngularVelocity));
    }

    [Fact]
    public void CreepingPaceHasNoWheelJitter()
    {
        using var rig = new Rig();
        rig.Run(new VehicleInput(0.05f, 0f), 3f);
        var previous = rig.Dynamics.Wheel(VehicleController.RearLeft).AngularVelocity;
        for (var i = 0; i < 60; i++)
        {
            rig.Tick(new VehicleInput(0.05f, 0f));
            var omega = rig.Dynamics.Wheel(VehicleController.RearLeft).AngularVelocity;
            Assert.InRange(omega - previous, -0.3f, 0.3f);
            previous = omega;
        }
    }

    [Fact]
    public void GripFollowsTheTaggedSurfaceUnderTheWheels()
    {
        const uint Ice = 7;
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        void Quad(float minZ, float maxZ, uint tag) => world.AddStaticMesh(
            [new(-10f, 0f, maxZ), new(10f, 0f, maxZ), new(10f, 0f, minZ), new(-10f, 0f, minZ)],
            [0, 1, 2, 0, 2, 3], Vector3.Zero, Quaternion.Identity, surfaceTag: tag);
        Quad(-40f, 10f, 1);
        Quad(-200f, -40f, Ice);
        using var car = new VehicleController(world, new Vector3(0f, 1f, 0f), Quaternion.Identity);
        var dynamics = car.EnableWheelDynamics(Defaults);
        Span<VehicleWheelCondition> conditions = stackalloc VehicleWheelCondition[4];
        var onRoad = 0f;
        var onIce = 0f;
        for (var i = 0; i < 360; i++)
        {
            var wheels = car.State.Wheels;
            for (var w = 0; w < 4; w++)
                conditions[w] = VehicleWheelCondition.Healthy with { GripScale = wheels[w].SurfaceTag == Ice ? 0.15f : 1f };
            car.ApplyForces(new VehicleInput(1f, 0f), Dt, wheelConditions: conditions);
            world.Step(Dt);
            car.RefreshState();
            var slip = dynamics.Wheel(VehicleController.RearLeft).SlipRatio;
            if (car.State.Position.Z < -45f)
                onIce = MathF.Max(onIce, slip);
            else if (i > 60 && car.State.Position.Z > -35f)
                onRoad = MathF.Max(onRoad, slip);
        }

        Assert.True(onIce > onRoad + 0.3f, $"road slip {onRoad}, ice slip {onIce}");
    }

    [Fact]
    public void IdenticalRunsMatchExactly()
    {
        static (Vector3, Vector3, VehicleWheelTelemetry, float) Drive()
        {
            using var rig = new Rig();
            rig.Run(new VehicleInput(1f, 0f), 3f);
            rig.Run(new VehicleInput(1f, 0.7f), 2f, grip: 0.5f);
            rig.Run(new VehicleInput(0f, -1f, 0.5f), 2f);
            return (rig.Car.State.Position, rig.Car.State.LinearVelocity, rig.Dynamics.Wheel(3), rig.Dynamics.EngineRpm);
        }

        Assert.Equal(Drive(), Drive());
    }

    [Fact]
    public void SteppingAllocatesNothing()
    {
        using var rig = new Rig(Defaults with { AbsSlipLimit = 0.1f, TractionControlSlipLimit = 0.1f });
        void Drive()
        {
            rig.Car.SetPose(new Vector3(0f, 1f, 0f), Quaternion.Identity);
            rig.Run(new VehicleInput(1f, 0.2f), 3f);
            rig.Run(new VehicleInput(0f, 0f, 1f), 2f);
            _ = rig.Dynamics.Wheel(0);
        }

        Drive();
        Drive();
        var before = GC.GetAllocatedBytesForCurrentThread();
        Drive();
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void MotorbikeAcceleratesBrakesAndStaysUpright()
    {
        using var rig = new Rig(
            Defaults with
            {
                TorqueCurve = [new(2000f, 40f), new(8000f, 55f)], RedlineRpm = 9000f, UpshiftRpm = 7800f,
                DownshiftRpm = 3500f, LaunchRpm = 4000f, WheelInertia = 0.6f, DownforceNewtonsPerSpeedSquared = 0f,
                DragNewtonsPerSpeedSquared = 0.3f, FrontDriveShare = 0f
            },
            VehicleSettings.DefaultMotorbike);
        rig.Run(new VehicleInput(1f, 0f), 4f);
        Assert.True(rig.Speed > 12f, $"speed {rig.Speed}");
        rig.Run(new VehicleInput(0.4f, 0.5f), 2f);
        rig.Run(new VehicleInput(0f, 0f, 1f), 5f);
        Assert.False(rig.Car.IsFlipped);
        Assert.True(MathF.Abs(rig.Speed) < 0.05f, $"speed {rig.Speed}");
    }

    [Fact]
    public void EnablingValidatesSettingsAndHappensOnce()
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        using var car = new VehicleController(world, new Vector3(0f, 1f, 0f), Quaternion.Identity);
        Assert.Throws<ArgumentOutOfRangeException>(() => car.EnableWheelDynamics(default));
        Assert.Equal("DownshiftRpm", Assert.Throws<ArgumentOutOfRangeException>(
            () => car.EnableWheelDynamics(Defaults with { DownshiftRpm = 4000f })).ParamName);
        Assert.Equal("TorqueCurve", Assert.Throws<ArgumentOutOfRangeException>(
            () => car.EnableWheelDynamics(Defaults with { TorqueCurve = [] })).ParamName);
        Assert.Null(car.WheelDynamics);

        var dynamics = car.EnableWheelDynamics(Defaults);
        Assert.Same(dynamics, car.WheelDynamics);
        Assert.Throws<InvalidOperationException>(() => car.EnableWheelDynamics(Defaults));
    }

    [Fact]
    public void SteeringSettingsDefaultToTheOriginalResponse()
    {
        static float Steer(VehicleSettings settings)
        {
            using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
            using var car = new VehicleController(world, new Vector3(0f, 1f, 0f), Quaternion.Identity, settings);
            car.ApplyForces(new VehicleInput(0f, 1f), Dt);
            return car.SmoothedSteer;
        }

        var original = Steer(VehicleSettings.DefaultUtility);
        Assert.Equal(original, Steer(VehicleSettings.DefaultUtility with { SteeringSmoothTimeSeconds = 0.12f }));
        Assert.Equal(1f, Steer(VehicleSettings.DefaultUtility with { SteeringSmoothTimeSeconds = 0f }));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => (VehicleSettings.DefaultUtility with { MinSpeedSteerFactor = 0f }).Validate());
    }
}
