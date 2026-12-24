using System.Numerics;

namespace Smoke.Physics;

public enum VehicleContactResistance : byte
{
    RigidHeavy,
    PassThroughLight,
    DestructibleMedium,
    Vehicle,
    Character
}

/// <summary>Closing contact sampled before the solver. Local coordinates use the chassis pose at contact.</summary>
public readonly record struct VehicleContact(
    Vector3 LocalPoint, Vector3 LocalOutwardNormal, Vector3 WorldPoint, Vector3 WorldOutwardNormal,
    float ClosingSpeed, float EstimatedImpulse, float OtherMassKg, VehicleContactResistance Resistance,
    PhysicsBodyId OtherBody, PhysicsStaticId OtherStatic, CharacterController? Character);

internal sealed class VehicleContactBuffer
{
    public const int Capacity = 24;

    private struct WorkerSlot
    {
        public (uint Key, VehicleContact Contact)[] Entries;
        public int Count;
    }

    private readonly WorkerSlot[] _workers;
    private readonly (uint Key, VehicleContact Contact)[] _merged = new (uint, VehicleContact)[Capacity];
    private int _mergedCount;

    public VehicleContactBuffer(int workerCount = 1)
    {
        var count = Math.Max(1, workerCount);
        _workers = new WorkerSlot[count];
        for (var i = 0; i < count; i++)
            _workers[i].Entries = new (uint, VehicleContact)[Capacity];
    }

    public void Reset()
    {
        for (var w = 0; w < _workers.Length; w++)
        {
            if (_workers[w].Count > 0)
            {
                Array.Clear(_workers[w].Entries, 0, _workers[w].Count);
                _workers[w].Count = 0;
            }
        }
        if (_mergedCount > 0)
        {
            Array.Clear(_merged, 0, _mergedCount);
            _mergedCount = 0;
        }
    }

    // Lock-free per-worker recording inside Bepu's parallel narrow phase. When full, evicts the lowest-impulse entry.
    public void Record(int workerIndex, uint key, in VehicleContact contact)
    {
        var idx = (uint)workerIndex < (uint)_workers.Length ? workerIndex : 0;
        ref var worker = ref _workers[idx];
        RecordInto(worker.Entries, ref worker.Count, key, in contact);
    }

    public int Drain(Span<VehicleContact> destination)
    {
        for (var w = 0; w < _workers.Length; w++)
        {
            ref var worker = ref _workers[w];
            for (var i = 0; i < worker.Count; i++)
            {
                ref readonly var entry = ref worker.Entries[i];
                RecordInto(_merged, ref _mergedCount, entry.Key, in entry.Contact);
            }
            if (worker.Count > 0)
            {
                Array.Clear(worker.Entries, 0, worker.Count);
                worker.Count = 0;
            }
        }

        var count = Math.Min(_mergedCount, destination.Length);
        for (var i = 0; i < count; i++)
            destination[i] = _merged[i].Contact;
        Array.Copy(_merged, count, _merged, 0, _mergedCount - count);
        Array.Clear(_merged, _mergedCount - count, count);
        _mergedCount -= count;
        return count;
    }

    private static void RecordInto((uint Key, VehicleContact Contact)[] entries, ref int count, uint key, in VehicleContact contact)
    {
        for (var i = 0; i < count; i++)
        {
            if (entries[i].Key == key)
            {
                if (contact.EstimatedImpulse > entries[i].Contact.EstimatedImpulse)
                    entries[i].Contact = contact;
                return;
            }
        }

        if (count < entries.Length)
        {
            entries[count++] = (key, contact);
            return;
        }

        var minIndex = 0;
        var minImpulse = entries[0].Contact.EstimatedImpulse;
        for (var i = 1; i < entries.Length; i++)
        {
            if (entries[i].Contact.EstimatedImpulse < minImpulse)
            {
                minImpulse = entries[i].Contact.EstimatedImpulse;
                minIndex = i;
            }
        }

        if (contact.EstimatedImpulse > minImpulse)
            entries[minIndex] = (key, contact);
    }
}
