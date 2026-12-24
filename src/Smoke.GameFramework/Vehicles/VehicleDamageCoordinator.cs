using Smoke.Physics;

namespace Smoke.Vehicles;

public readonly record struct VehicleImpactEvent(VehicleContact Contact, VehicleImpactOutcome Outcome);

/// <summary>Owns a vehicle's fixed-step damage state and exposes the latest step's impacts to the host.</summary>
public sealed class VehicleDamageCoordinator(PhysicsWorld world, VehicleController chassis, float capacity, float fuel, float engine,
    ushort installedParts = ushort.MaxValue)
{
    private readonly VehicleContact[] _contactScratch = new VehicleContact[24];
    private readonly VehicleImpactEvent[] _events = new VehicleImpactEvent[24];
    private readonly RecentCharacter[] _recentCharacters = new RecentCharacter[24];
    private readonly uint[] _lastZoneHitStep = new uint[6];
    private readonly bool[] _zoneEverHit = new bool[6];
    private int _eventCount;
    private int _recentCursor;
    private uint _step;

    public VehicleDamageState State = VehicleDamageState.Create(capacity, fuel, engine, chassis.ActiveWheelCount);
    public ReadOnlySpan<VehicleImpactEvent> Impacts => _events.AsSpan(0, _eventCount);

    public void CollectImpacts()
    {
        Array.Clear(_events, 0, _eventCount);
        _eventCount = 0;
        _step++;
        for (var i = 0; i < _recentCharacters.Length; i++)
        {
            if (unchecked(_step - _recentCharacters[i].Step) >= 18u)
                _recentCharacters[i] = default;
        }
        var count = chassis.DrainContacts(_contactScratch);
        for (var index = 0; index < count; index++)
        {
            ref readonly var contact = ref _contactScratch[index];
            if (contact.Character is { } character && !RegisterCharacter(character))
                continue;
            var zone = VehicleDamageSimulator.ResolveZone(contact.LocalPoint, contact.LocalOutwardNormal,
                chassis.Settings.ChassisSize * 0.5f);
            var zoneIndex = (int)zone;
            // Suppress tiny repeated solver-bounce contacts on the same zone within 10 fixed steps.
            if (contact.Character is null && contact.ClosingSpeed < 2.2f &&
                _zoneEverHit[zoneIndex] && unchecked(_step - _lastZoneHitStep[zoneIndex]) < 10u)
                continue;
            _lastZoneHitStep[zoneIndex] = _step;
            _zoneEverHit[zoneIndex] = true;
            var outcome = VehicleDamageSimulator.Impact(ref State, in contact, chassis, installedParts);
            if (outcome.ChassisReactionImpulse > 0f)
            {
                var impulse = contact.WorldOutwardNormal * outcome.ChassisReactionImpulse;
                world.ApplyLinearImpulse(chassis.ChassisBodyId, -impulse);
                if (contact.OtherBody != default)
                    world.ApplyLinearImpulse(contact.OtherBody, impulse);
            }
            _events[_eventCount++] = new(contact, outcome);
        }
        Array.Clear(_contactScratch, 0, count);
    }

    public void Reset(float fuel, float engine)
    {
        State = VehicleDamageState.Create(State.Subsystems.FuelCapacityLiters, fuel, engine, chassis.ActiveWheelCount);
        Array.Clear(_events);
        Array.Clear(_recentCharacters);
        Array.Clear(_lastZoneHitStep);
        Array.Clear(_zoneEverHit);
        _eventCount = _recentCursor = 0;
        _step = 0;
        while (chassis.DrainContacts(_contactScratch) > 0)
            Array.Clear(_contactScratch);
    }

    private bool RegisterCharacter(CharacterController character)
    {
        foreach (ref readonly var recent in _recentCharacters.AsSpan())
        {
            if (ReferenceEquals(recent.Character, character))
                return false;
        }
        _recentCharacters[_recentCursor] = new(character, _step);
        _recentCursor = (_recentCursor + 1) % _recentCharacters.Length;
        return true;
    }

    private readonly record struct RecentCharacter(CharacterController? Character, uint Step);
}
