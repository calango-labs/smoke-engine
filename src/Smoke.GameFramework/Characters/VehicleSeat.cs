namespace Smoke.Characters;

/// <summary>Tracks seat occupancy independently of the vehicle and its entry rules.</summary>
public struct VehicleSeat<TOccupant> where TOccupant : struct
{
    public bool IsOccupied { get; private set; }
    public TOccupant LastOccupant { get; private set; }

    public void Seat(TOccupant occupant)
    {
        IsOccupied = true;
        LastOccupant = occupant;
    }

    public void Vacate() => IsOccupied = false;

    public void Restore(bool occupied, TOccupant lastOccupant)
    {
        IsOccupied = occupied;
        LastOccupant = lastOccupant;
    }
}
