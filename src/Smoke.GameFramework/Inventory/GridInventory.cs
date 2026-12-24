using Smoke.Extensions;
using System.Runtime.CompilerServices;

namespace Smoke.Inventory;

/// <summary>Symmetric crafting combination recipe usable directly inside a 2D inventory grid.</summary>
public readonly struct ItemCombinationRecipe
{
    public ItemCombinationRecipe(ItemId inputA, ItemId inputB, ItemId outputItemId, ushort outputQuantity = 1)
    {
        InputA = inputA;
        InputB = inputB;
        OutputItemId = outputItemId;
        OutputQuantity = outputQuantity;
    }

    public ItemId InputA { get; }
    public ItemId InputB { get; }
    public ItemId OutputItemId { get; }
    public ushort OutputQuantity { get; }
}

/// <summary>Snapshot of a single item placement inside a 2D inventory grid.</summary>
public readonly struct GridItemPlacement
{
    public GridItemPlacement(
        ItemStack stack,
        float stackMassKg,
        byte x,
        byte y,
        byte width,
        byte height,
        bool rotated,
        bool isOccupied,
        bool isRotatable = false)
    {
        Stack = stack;
        StackMassKg = stackMassKg;
        X = x;
        Y = y;
        Width = width;
        Height = height;
        Rotated = rotated;
        IsOccupied = isOccupied;
        IsRotatable = isRotatable;
    }

    public ItemStack Stack { get; }
    public float StackMassKg { get; }
    public byte X { get; }
    public byte Y { get; }
    public byte Width { get; }
    public byte Height { get; }
    public bool Rotated { get; }
    public bool IsOccupied { get; }

    /// <summary>Whether the item definition allows 90 degree rotation.</summary>
    public bool IsRotatable { get; }
}

/// <summary>
/// Value-type 2D item storage with inline cells, stack limits and mass accounting.
/// Definition spans are indexed by <see cref="ItemId.Value"/>.
/// </summary>
public struct GridInventory<TDefinition> where TDefinition : struct, IGridItemDefinition
{
    public const int MaxWidth = 12;
    public const int MaxHeight = 12;
    public const int MaxCells = MaxWidth * MaxHeight;
    public const int MaxEntries = 96;

    private GridCellBuffer _cells;
    private GridEntryBuffer _entries;

    public ItemId ContainerItemId { get; private set; }
    public byte Width { get; private set; }
    public byte Height { get; private set; }
    public float TareMassKg { get; private set; }
    public float MaxCarryMassKg { get; private set; }
    public float ContentsMassKg { get; private set; }
    public byte EntryCount { get; private set; }
    public byte OccupiedCellCount { get; private set; }

    public readonly bool IsInitialized => ContainerItemId.IsValid && Width > 0 && Height > 0;
    public readonly float TotalMassKg => IsInitialized ? TareMassKg + ContentsMassKg : 0f;
    public readonly int TotalCells => Width * Height;
    public readonly int FreeCells => TotalCells - OccupiedCellCount;

    public static GridInventory<TDefinition> Empty => default;

    public static GridInventory<TDefinition> Create(
        ItemId containerItemId,
        byte width,
        byte height,
        float tareMassKg,
        float maxCarryMassKg)
    {
        if (!containerItemId.IsValid)
            throw new ArgumentOutOfRangeException(nameof(containerItemId), "Container ItemId must be valid.");
        if (width is 0 or > MaxWidth)
            throw new ArgumentOutOfRangeException(nameof(width), $"Width must be between 1 and {MaxWidth}.");
        if (height is 0 or > MaxHeight)
            throw new ArgumentOutOfRangeException(nameof(height), $"Height must be between 1 and {MaxHeight}.");
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(tareMassKg);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(maxCarryMassKg);

        var grid = new GridInventory<TDefinition>
        {
            ContainerItemId = containerItemId,
            Width = width,
            Height = height,
            TareMassKg = tareMassKg,
            MaxCarryMassKg = maxCarryMassKg
        };
        return grid;
    }

    public readonly bool CanPlaceAt(int x, int y, byte itemWidth, byte itemHeight, float additionalMassKg)
    {
        if (!IsInitialized || itemWidth == 0 || itemHeight == 0)
            return false;
        if (x < 0 || y < 0 || x + itemWidth > Width || y + itemHeight > Height)
            return false;
        if (ContentsMassKg + additionalMassKg > MaxCarryMassKg + 1e-4f)
            return false;

        ReadOnlySpan<byte> cells = _cells;
        for (var cy = y; cy < y + itemHeight; cy++)
        {
            var rowOffset = cy * Width;
            for (var cx = x; cx < x + itemWidth; cx++)
            {
                if (cells[rowOffset + cx] != 0)
                    return false;
            }
        }

        return true;
    }

    public bool TryPlaceAt(
        in TDefinition definition,
        ushort quantity,
        float condition,
        byte x,
        byte y,
        bool rotated,
        out byte placementIndex)
    {
        placementIndex = 0;
        if (!IsInitialized || !definition.CanStoreInGrid || quantity == 0 || quantity > definition.MaxStack)
            return false;
        if (rotated && !definition.IsRotatable)
            return false;

        var (itemW, itemH) = definition.GetFootprint(rotated);
        var stackMass = definition.CalculateStackMassKg(quantity);
        if (!CanPlaceAt(x, y, itemW, itemH, stackMass))
            return false;

        var freeSlot = FindFreeEntrySlot();
        if (freeSlot < 0)
            return false;

        placementIndex = (byte)freeSlot;
        var cellMarker = (byte)(freeSlot + 1);
        for (var cy = y; cy < y + itemH; cy++)
        {
            var rowOffset = cy * Width;
            for (var cx = x; cx < x + itemW; cx++)
                _cells[rowOffset + cx] = cellMarker;
        }

        _entries[freeSlot] = new GridItemPlacement(
            new ItemStack(definition.Id, quantity, condition),
            stackMass,
            x,
            y,
            itemW,
            itemH,
            rotated,
            isOccupied: true,
            isRotatable: definition.IsRotatable);

        ContentsMassKg += stackMass;
        EntryCount++;
        OccupiedCellCount += (byte)(itemW * itemH);
        return true;
    }

    public bool TryAutoInsert(
        in TDefinition definition,
        ushort quantity,
        float condition,
        out byte placementIndex)
    {
        placementIndex = 0;
        if (!IsInitialized || !definition.CanStoreInGrid || quantity == 0 || quantity > definition.MaxStack)
            return false;

        var additionalMass = definition.CalculateStackMassKg(quantity);
        if (ContentsMassKg + additionalMass > MaxCarryMassKg + 1e-4f)
            return false;

        if (definition.IsStackable)
        {
            for (var i = 0; i < MaxEntries; i++)
            {
                var existing = _entries[i];
                if (!existing.IsOccupied || existing.Stack.ItemId != definition.Id)
                    continue;

                var combinedQty = existing.Stack.Quantity + quantity;
                if (combinedQty > definition.MaxStack)
                    continue;

                var newQty = (ushort)combinedQty;
                var updatedStack = new ItemStack(
                    definition.Id,
                    newQty,
                    MathF.Min(existing.Stack.Condition, condition));

                _entries[i] = new GridItemPlacement(
                    updatedStack,
                    definition.CalculateStackMassKg(newQty),
                    existing.X,
                    existing.Y,
                    existing.Width,
                    existing.Height,
                    existing.Rotated,
                    isOccupied: true,
                    isRotatable: existing.IsRotatable);

                ContentsMassKg += additionalMass;
                placementIndex = (byte)i;
                return true;
            }
        }

        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                if (TryPlaceAt(in definition, quantity, condition, (byte)x, (byte)y, rotated: false, out placementIndex))
                    return true;

                if (definition.IsRotatable && definition.GridWidth != definition.GridHeight &&
                    TryPlaceAt(in definition, quantity, condition, (byte)x, (byte)y, rotated: true, out placementIndex))
                    return true;
            }
        }

        return false;
    }

    /// <summary>Moves a complete placement to another grid when its capacity permits.</summary>
    public bool TryTransferTo(
        byte sourceIndex, ref GridInventory<TDefinition> destination, in TDefinition definition, out byte targetIndex)
    {
        targetIndex = 0;
        if (Unsafe.AreSame(ref this, ref destination) || !TryGetPlacement(sourceIndex, out var placement) ||
            placement.Stack.ItemId != definition.Id)
            return false;

        if (!destination.TryAutoInsert(in definition, placement.Stack.Quantity, placement.Stack.Condition, out targetIndex))
            return false;

        TryRemove(sourceIndex, out _);
        return true;
    }

    public bool TryRemove(byte placementIndex, out GridItemPlacement removed)
    {
        if (placementIndex >= MaxEntries)
        {
            removed = default;
            return false;
        }

        var entry = _entries[placementIndex];
        if (!entry.IsOccupied)
        {
            removed = default;
            return false;
        }

        for (var cy = entry.Y; cy < entry.Y + entry.Height; cy++)
        {
            var rowOffset = cy * Width;
            for (var cx = entry.X; cx < entry.X + entry.Width; cx++)
                _cells[rowOffset + cx] = 0;
        }

        _entries[placementIndex] = default;
        ContentsMassKg = MathF.Max(0f, ContentsMassKg - entry.StackMassKg);
        EntryCount--;
        OccupiedCellCount -= (byte)(entry.Width * entry.Height);
        removed = entry;
        return true;
    }

    public readonly bool TryGetAtCell(int x, int y, out byte placementIndex, out GridItemPlacement placement)
    {
        if (IsInitialized && (uint)x < Width && (uint)y < Height)
        {
            ReadOnlySpan<byte> cells = _cells;
            var marker = cells[y * Width + x];
            if (marker != 0)
            {
                placementIndex = (byte)(marker - 1);
                ReadOnlySpan<GridItemPlacement> entries = _entries;
                placement = entries[placementIndex];
                return placement.IsOccupied;
            }
        }

        placementIndex = 0;
        placement = default;
        return false;
    }

    public readonly bool TryGetPlacement(byte placementIndex, out GridItemPlacement placement)
    {
        if (IsInitialized && placementIndex < MaxEntries)
        {
            ReadOnlySpan<GridItemPlacement> entries = _entries;
            placement = entries[placementIndex];
            return placement.IsOccupied;
        }

        placement = default;
        return false;
    }

    public readonly int CountItem(ItemId itemId)
    {
        if (!IsInitialized || !itemId.IsValid)
            return 0;

        ReadOnlySpan<GridItemPlacement> entries = _entries;
        var total = 0;
        for (var i = 0; i < MaxEntries; i++)
        {
            if (entries[i].IsOccupied && entries[i].Stack.ItemId == itemId)
                total += entries[i].Stack.Quantity;
        }
        return total;
    }

    public int ConsumeItem(ItemId itemId, int maxQuantity, in TDefinition definition)
    {
        if (!IsInitialized || !itemId.IsValid || maxQuantity <= 0 || definition.Id != itemId)
            return 0;

        var remaining = maxQuantity;
        var consumed = 0;
        for (var i = 0; i < MaxEntries && remaining > 0; i++)
        {
            var entry = _entries[i];
            if (!entry.IsOccupied || entry.Stack.ItemId != itemId)
                continue;

            var take = Math.Min(remaining, entry.Stack.Quantity);
            var newQty = (ushort)(entry.Stack.Quantity - take);
            if (newQty == 0)
            {
                TryRemove((byte)i, out _);
            }
            else
            {
                var newMass = definition.CalculateStackMassKg(newQty);
                var massConsumed = MathF.Max(0f, entry.StackMassKg - newMass);
                _entries[i] = new GridItemPlacement(
                    new ItemStack(itemId, newQty, entry.Stack.Condition),
                    newMass,
                    entry.X,
                    entry.Y,
                    entry.Width,
                    entry.Height,
                    entry.Rotated,
                    isOccupied: true,
                    isRotatable: entry.IsRotatable);
                ContentsMassKg = MathF.Max(0f, ContentsMassKg - massConsumed);
            }

            consumed += take;
            remaining -= take;
        }

        return consumed;
    }

    public readonly bool TryFindFirstItem(ItemId itemId, out byte placementIndex, out GridItemPlacement placement)
    {
        if (IsInitialized && itemId.IsValid)
        {
            ReadOnlySpan<GridItemPlacement> entries = _entries;
            for (var i = 0; i < MaxEntries; i++)
            {
                if (entries[i].IsOccupied && entries[i].Stack.ItemId == itemId)
                {
                    placementIndex = (byte)i;
                    placement = entries[i];
                    return true;
                }
            }
        }

        placementIndex = 0;
        placement = default;
        return false;
    }

    public bool TryUpdateCondition(byte placementIndex, float newCondition)
    {
        if (!IsInitialized || placementIndex >= MaxEntries || !float.IsFinite(newCondition))
            return false;

        var entry = _entries[placementIndex];
        if (!entry.IsOccupied)
            return false;

        var clamped = Math.Clamp(newCondition, 0f, 1f);
        _entries[placementIndex] = new GridItemPlacement(
            new ItemStack(entry.Stack.ItemId, entry.Stack.Quantity, clamped),
            entry.StackMassKg,
            entry.X,
            entry.Y,
            entry.Width,
            entry.Height,
            entry.Rotated,
            isOccupied: true,
            isRotatable: entry.IsRotatable);
        return true;
    }

    /// <summary>
    /// Rotates an existing placement by 90 degrees in place if its item is rotatable and the rotated footprint
    /// fits without overlap.
    /// </summary>
    public bool TryRotatePlacement(byte placementIndex)
    {
        if (!IsInitialized || placementIndex >= MaxEntries)
            return false;

        var entry = _entries[placementIndex];
        if (!entry.IsOccupied || !entry.IsRotatable)
            return false;

        var newW = entry.Height;
        var newH = entry.Width;
        if (entry.X + newW > Width || entry.Y + newH > Height)
            return false;

        var cellMarker = (byte)(placementIndex + 1);
        for (var cy = entry.Y; cy < entry.Y + newH; cy++)
        {
            var rowOffset = cy * Width;
            for (var cx = entry.X; cx < entry.X + newW; cx++)
            {
                var occupant = _cells[rowOffset + cx];
                if (occupant != 0 && occupant != cellMarker)
                    return false;
            }
        }

        for (var cy = entry.Y; cy < entry.Y + entry.Height; cy++)
        {
            var rowOffset = cy * Width;
            for (var cx = entry.X; cx < entry.X + entry.Width; cx++)
                _cells[rowOffset + cx] = 0;
        }

        for (var cy = entry.Y; cy < entry.Y + newH; cy++)
        {
            var rowOffset = cy * Width;
            for (var cx = entry.X; cx < entry.X + newW; cx++)
                _cells[rowOffset + cx] = cellMarker;
        }

        _entries[placementIndex] = new GridItemPlacement(
            entry.Stack,
            entry.StackMassKg,
            entry.X,
            entry.Y,
            newW,
            newH,
            !entry.Rotated,
            isOccupied: true,
            isRotatable: true);
        return true;
    }

    public bool TryMovePlacement(byte placementIndex, byte targetX, byte targetY)
    {
        if (!IsInitialized || placementIndex >= MaxEntries)
            return false;
        var entry = _entries[placementIndex];
        return entry.IsOccupied && TryMovePlacement(placementIndex, targetX, targetY, entry.Rotated);
    }

    /// <summary>Checks whether an existing placement fits at (<paramref name="targetX"/>, <paramref name="targetY"/>) with the requested rotation.</summary>
    public readonly bool CanPlaceExistingAt(byte placementIndex, int targetX, int targetY, bool rotated)
    {
        if (!IsInitialized || placementIndex >= MaxEntries)
            return false;

        var entry = _entries[placementIndex];
        if (!entry.IsOccupied)
            return false;

        var wantRotated = entry.IsRotatable && rotated;
        var w = wantRotated == entry.Rotated ? entry.Width : entry.Height;
        var h = wantRotated == entry.Rotated ? entry.Height : entry.Width;
        if (targetX < 0 || targetY < 0 || targetX + w > Width || targetY + h > Height)
            return false;

        var cellMarker = (byte)(placementIndex + 1);
        for (var cy = targetY; cy < targetY + h; cy++)
        {
            var rowOffset = cy * Width;
            for (var cx = targetX; cx < targetX + w; cx++)
            {
                var occupant = _cells[rowOffset + cx];
                if (occupant != 0 && occupant != cellMarker)
                    return false;
            }
        }
        return true;
    }

    /// <summary>Atomically moves and optionally rotates an existing placement to a new grid position.</summary>
    public bool TryMovePlacement(byte placementIndex, byte targetX, byte targetY, bool rotated)
    {
        if (!IsInitialized || placementIndex >= MaxEntries)
            return false;

        var entry = _entries[placementIndex];
        if (!entry.IsOccupied)
            return false;

        var wantRotated = entry.IsRotatable && rotated;
        var newW = wantRotated == entry.Rotated ? entry.Width : entry.Height;
        var newH = wantRotated == entry.Rotated ? entry.Height : entry.Width;

        if (targetX + newW > Width || targetY + newH > Height)
            return false;

        if (entry.X == targetX && entry.Y == targetY && wantRotated == entry.Rotated)
            return true;

        var cellMarker = (byte)(placementIndex + 1);
        for (var cy = targetY; cy < targetY + newH; cy++)
        {
            var rowOffset = cy * Width;
            for (var cx = targetX; cx < targetX + newW; cx++)
            {
                var occupant = _cells[rowOffset + cx];
                if (occupant != 0 && occupant != cellMarker)
                    return false;
            }
        }

        for (var cy = entry.Y; cy < entry.Y + entry.Height; cy++)
        {
            var rowOffset = cy * Width;
            for (var cx = entry.X; cx < entry.X + entry.Width; cx++)
                _cells[rowOffset + cx] = 0;
        }

        for (var cy = targetY; cy < targetY + newH; cy++)
        {
            var rowOffset = cy * Width;
            for (var cx = targetX; cx < targetX + newW; cx++)
                _cells[rowOffset + cx] = cellMarker;
        }

        _entries[placementIndex] = new GridItemPlacement(
            entry.Stack,
            entry.StackMassKg,
            targetX,
            targetY,
            newW,
            newH,
            wantRotated,
            isOccupied: true,
            isRotatable: entry.IsRotatable);
        return true;
    }

    /// <summary>
    /// Deterministic auto-organizer: merges partial stacks, groups items by category
    /// and footprint area (largest first), and repacks cleanly from top-left without heap allocations.
    /// Leaves the grid untouched if repacking fails for any reason.
    /// </summary>
    public bool TryAutoSort(ReadOnlySpan<TDefinition> definitions)
    {
        if (!IsInitialized || EntryCount == 0)
            return false;

        Span<ItemStack> items = stackalloc ItemStack[MaxEntries];
        var count = 0;
        for (var i = 0; i < MaxEntries; i++)
        {
            var entry = _entries[i];
            if (!entry.IsOccupied)
                continue;
            if (!TryGetDefinition(definitions, entry.Stack.ItemId, out var def))
                return false;

            // Merge stackable items of the same id up to MaxStack before packing.
            var remaining = entry.Stack.Quantity;
            if (def.IsStackable && def.MaxStack > 1)
            {
                for (var j = 0; j < count && remaining > 0; j++)
                {
                    if (items[j].ItemId != entry.Stack.ItemId || items[j].Quantity >= def.MaxStack)
                        continue;
                    var room = (ushort)(def.MaxStack - items[j].Quantity);
                    var add = Math.Min(room, remaining);
                    var blendedCond = (items[j].Condition * items[j].Quantity + entry.Stack.Condition * add) /
                                      (items[j].Quantity + add);
                    items[j] = new ItemStack(items[j].ItemId, (ushort)(items[j].Quantity + add), blendedCond);
                    remaining -= add;
                }
            }

            if (remaining > 0)
                items[count++] = new ItemStack(entry.Stack.ItemId, remaining, entry.Stack.Condition);
        }

        if (count == 0)
            return false;

        // First pass: group by category priority, then largest footprint area first.
        if (TryPackSorted(items[..count], definitions, byCategoryFirst: true, out var packed) ||
            TryPackSorted(items[..count], definitions, byCategoryFirst: false, out packed))
        {
            this = packed;
            return true;
        }

        return false;
    }

    private readonly bool TryPackSorted(
        Span<ItemStack> items,
        ReadOnlySpan<TDefinition> definitions,
        bool byCategoryFirst,
        out GridInventory<TDefinition> result)
    {
        // Insertion sort in-place (count <= 64, zero allocation).
        for (var i = 1; i < items.Length; i++)
        {
            var key = items[i];
            var keyScore = SortKey(key.ItemId, definitions, byCategoryFirst);
            var j = i - 1;
            while (j >= 0 && SortKey(items[j].ItemId, definitions, byCategoryFirst) > keyScore)
            {
                items[j + 1] = items[j];
                j--;
            }
            items[j + 1] = key;
        }

        result = Create(ContainerItemId, Width, Height, TareMassKg, MaxCarryMassKg);
        for (var i = 0; i < items.Length; i++)
        {
            if (!TryGetDefinition(definitions, items[i].ItemId, out var def) ||
                !result.TryAutoInsert(in def, items[i].Quantity, items[i].Condition, out _))
            {
                result = default;
                return false;
            }
        }
        return true;
    }

    private static int SortKey(ItemId id, ReadOnlySpan<TDefinition> definitions, bool byCategoryFirst)
    {
        if (!TryGetDefinition(definitions, id, out var def))
            return int.MaxValue;

        var catRank = Math.Clamp(def.SortRank, 0, 15);
        var areaDesc = Math.Clamp(64 - def.CellArea, 0, 63);
        var maxSideDesc = Math.Clamp(16 - Math.Max(def.GridWidth, def.GridHeight), 0, 15);
        return byCategoryFirst
            ? (catRank << 18) | (areaDesc << 12) | (maxSideDesc << 8) | (id.Value & 0xFF)
            : (areaDesc << 18) | (maxSideDesc << 12) | (catRank << 8) | (id.Value & 0xFF);
    }

    /// <summary>Returns true when <paramref name="itemId"/> can stack into <paramref name="targetIndex"/> without exceeding <see cref="IGridItemDefinition.MaxStack"/>.</summary>
    public readonly bool CanMergeInto(byte targetIndex, ItemId itemId, ReadOnlySpan<TDefinition> definitions)
    {
        if (!IsInitialized || targetIndex >= MaxEntries || !itemId.IsValid)
            return false;
        var target = _entries[targetIndex];
        if (!target.IsOccupied || target.Stack.ItemId != itemId)
            return false;
        return TryGetDefinition(definitions, itemId, out var def) && def.IsStackable && target.Stack.Quantity < def.MaxStack;
    }

    /// <summary>Merges as many units as fit (up to <see cref="IGridItemDefinition.MaxStack"/>) from <paramref name="sourceIndex"/> into <paramref name="targetIndex"/>.</summary>
    public bool TryMergeStacks(byte sourceIndex, byte targetIndex, ReadOnlySpan<TDefinition> definitions)
    {
        if (!IsInitialized || sourceIndex >= MaxEntries || targetIndex >= MaxEntries || sourceIndex == targetIndex)
            return false;

        var src = _entries[sourceIndex];
        var dst = _entries[targetIndex];
        if (!src.IsOccupied || !dst.IsOccupied || src.Stack.ItemId != dst.Stack.ItemId)
            return false;
        if (!TryGetDefinition(definitions, src.Stack.ItemId, out var def) || !def.IsStackable || dst.Stack.Quantity >= def.MaxStack)
            return false;

        var room = (ushort)(def.MaxStack - dst.Stack.Quantity);
        var transfer = Math.Min(src.Stack.Quantity, room);
        if (transfer == 0)
            return false;

        var newDstQty = (ushort)(dst.Stack.Quantity + transfer);
        var blendedCond = (dst.Stack.Condition * dst.Stack.Quantity + src.Stack.Condition * transfer) / newDstQty;
        var newDstMass = def.CalculateStackMassKg(newDstQty);
        var dstDeltaMass = newDstMass - dst.StackMassKg;

        _entries[targetIndex] = new GridItemPlacement(
            new ItemStack(dst.Stack.ItemId, newDstQty, blendedCond),
            newDstMass, dst.X, dst.Y, dst.Width, dst.Height, dst.Rotated, isOccupied: true, isRotatable: dst.IsRotatable);

        var newSrcQty = (ushort)(src.Stack.Quantity - transfer);
        if (newSrcQty == 0)
        {
            ContentsMassKg = MathF.Max(0f, ContentsMassKg + dstDeltaMass);
            TryRemove(sourceIndex, out _);
        }
        else
        {
            var newSrcMass = def.CalculateStackMassKg(newSrcQty);
            var srcDeltaMass = newSrcMass - src.StackMassKg;
            _entries[sourceIndex] = new GridItemPlacement(
                new ItemStack(src.Stack.ItemId, newSrcQty, src.Stack.Condition),
                newSrcMass, src.X, src.Y, src.Width, src.Height, src.Rotated, isOccupied: true, isRotatable: src.IsRotatable);
            ContentsMassKg = MathF.Max(0f, ContentsMassKg + dstDeltaMass + srcDeltaMass);
        }

        return true;
    }

    /// <summary>Tops up an existing stackable placement with incoming units, returning any overflow in <paramref name="remainder"/>.</summary>
    public bool TryTopUpPlacement(
        byte targetIndex,
        in TDefinition def,
        ushort incomingQuantity,
        float incomingCondition,
        out ushort remainder)
    {
        remainder = incomingQuantity;
        if (!IsInitialized || targetIndex >= MaxEntries || !def.IsStackable || incomingQuantity == 0)
            return false;

        var dst = _entries[targetIndex];
        if (!dst.IsOccupied || dst.Stack.ItemId != def.Id || dst.Stack.Quantity >= def.MaxStack)
            return false;

        var room = (ushort)(def.MaxStack - dst.Stack.Quantity);
        var transfer = Math.Min(incomingQuantity, room);
        var addedMass = def.CalculateStackMassKg(transfer);
        if (ContentsMassKg + addedMass > MaxCarryMassKg + 1e-4f)
            return false;

        var newQty = (ushort)(dst.Stack.Quantity + transfer);
        var blendedCond = (dst.Stack.Condition * dst.Stack.Quantity + incomingCondition * transfer) / newQty;
        var newMass = def.CalculateStackMassKg(newQty);
        _entries[targetIndex] = new GridItemPlacement(
            new ItemStack(dst.Stack.ItemId, newQty, blendedCond),
            newMass, dst.X, dst.Y, dst.Width, dst.Height, dst.Rotated, isOccupied: true, isRotatable: dst.IsRotatable);
        ContentsMassKg = MathF.Max(0f, ContentsMassKg + (newMass - dst.StackMassKg));
        remainder = (ushort)(incomingQuantity - transfer);
        return true;
    }

    /// <summary>Splits a stack of 2+ items in half (e.g. 10 -> 5 + 5), placing the split half into the first free grid cell.</summary>
    public bool TrySplitPlacement(byte placementIndex, ReadOnlySpan<TDefinition> definitions, out byte newPlacementIndex)
    {
        newPlacementIndex = 0;
        if (!IsInitialized || placementIndex >= MaxEntries)
            return false;

        var entry = _entries[placementIndex];
        if (!entry.IsOccupied || entry.Stack.Quantity < 2)
            return false;
        if (!TryGetDefinition(definitions, entry.Stack.ItemId, out var def))
            return false;

        var splitQty = (ushort)(entry.Stack.Quantity / 2);
        var keepQty = (ushort)(entry.Stack.Quantity - splitQty);

        // Find a free cell (do not merge back into the same stack).
        var placed = false;
        for (var rot = 0; rot < 2 && !placed; rot++)
        {
            var rotated = rot == 1;
            if (rotated && (!def.IsRotatable || def.GridWidth == def.GridHeight))
                continue;
            var (fw, fh) = def.GetFootprint(rotated);
            for (var y = 0; y <= Height - fh && !placed; y++)
            {
                for (var x = 0; x <= Width - fw && !placed; x++)
                {
                    // Splitting preserves total mass (additionalMassKg = 0).
                    if (!CanPlaceAt(x, y, fw, fh, 0f))
                        continue;

                    // Temporarily adjust mass down to keepQty so TryPlaceAt sees exact mass headroom.
                    var keepMass = def.CalculateStackMassKg(keepQty);
                    var splitMass = def.CalculateStackMassKg(splitQty);
                    var oldMass = entry.StackMassKg;
                    ContentsMassKg = MathF.Max(0f, ContentsMassKg - (oldMass - keepMass));
                    _entries[placementIndex] = new GridItemPlacement(
                        new ItemStack(entry.Stack.ItemId, keepQty, entry.Stack.Condition),
                        keepMass, entry.X, entry.Y, entry.Width, entry.Height, entry.Rotated,
                        isOccupied: true, isRotatable: entry.IsRotatable);

                    if (TryPlaceAt(in def, splitQty, entry.Stack.Condition, (byte)x, (byte)y, rotated, out newPlacementIndex))
                    {
                        placed = true;
                    }
                    else
                    {
                        // Rollback if placement failed unexpectedly.
                        _entries[placementIndex] = entry;
                        ContentsMassKg = MathF.Max(0f, ContentsMassKg + (oldMass - keepMass));
                    }
                }
            }
        }

        return placed;
    }

    public bool TryCombinePlacements(
        byte placementIndexA,
        byte placementIndexB,
        ReadOnlySpan<ItemCombinationRecipe> recipes,
        ReadOnlySpan<TDefinition> definitions,
        out byte resultPlacementIndex)
    {
        resultPlacementIndex = 0;
        if (!IsInitialized || placementIndexA == placementIndexB ||
            placementIndexA >= MaxEntries || placementIndexB >= MaxEntries)
        {
            return false;
        }

        var a = _entries[placementIndexA];
        var b = _entries[placementIndexB];
        if (!a.IsOccupied || !b.IsOccupied)
            return false;

        if (a.Stack.ItemId == b.Stack.ItemId &&
            TryGetDefinition(definitions, a.Stack.ItemId, out var sameDef) &&
            sameDef.IsStackable)
        {
            if (a.Stack.Quantity >= sameDef.MaxStack)
                return false;

            var transfer = Math.Min((ushort)(sameDef.MaxStack - a.Stack.Quantity), b.Stack.Quantity);
            var newQtyA = (ushort)(a.Stack.Quantity + transfer);
            var newQtyB = (ushort)(b.Stack.Quantity - transfer);
            var newMassA = sameDef.CalculateStackMassKg(newQtyA);
            var minCond = MathF.Min(a.Stack.Condition, b.Stack.Condition);

            _entries[placementIndexA] = new GridItemPlacement(
                new ItemStack(a.Stack.ItemId, newQtyA, minCond),
                newMassA,
                a.X,
                a.Y,
                a.Width,
                a.Height,
                a.Rotated,
                isOccupied: true,
                isRotatable: a.IsRotatable);
            ContentsMassKg += newMassA - a.StackMassKg;

            if (newQtyB == 0)
            {
                TryRemove(placementIndexB, out _);
            }
            else
            {
                var newMassB = sameDef.CalculateStackMassKg(newQtyB);
                ContentsMassKg = MathF.Max(0f, ContentsMassKg - (b.StackMassKg - newMassB));
                _entries[placementIndexB] = new GridItemPlacement(
                    new ItemStack(b.Stack.ItemId, newQtyB, minCond),
                    newMassB,
                    b.X,
                    b.Y,
                    b.Width,
                    b.Height,
                    b.Rotated,
                    isOccupied: true,
                    isRotatable: b.IsRotatable);
            }

            resultPlacementIndex = placementIndexA;
            return true;
        }

        for (var r = 0; r < recipes.Length; r++)
        {
            var recipe = recipes[r];
            var matches = (recipe.InputA == a.Stack.ItemId && recipe.InputB == b.Stack.ItemId) ||
                          (recipe.InputA == b.Stack.ItemId && recipe.InputB == a.Stack.ItemId);
            if (!matches)
                continue;

            if (!TryGetDefinition(definitions, recipe.OutputItemId, out var outDef) ||
                !TryGetDefinition(definitions, a.Stack.ItemId, out var defA) ||
                !TryGetDefinition(definitions, b.Stack.ItemId, out var defB))
            {
                continue;
            }

            var copy = this;
            copy.ConsumeSingleFromSlot(placementIndexA, in defA);
            copy.ConsumeSingleFromSlot(placementIndexB, in defB);
            if (!copy.TryAutoInsert(in outDef, recipe.OutputQuantity, 1f, out resultPlacementIndex))
                continue;

            this = copy;
            return true;
        }

        return false;
    }

    private void ConsumeSingleFromSlot(byte placementIndex, in TDefinition definition)
    {
        var entry = _entries[placementIndex];
        if (!entry.IsOccupied)
            return;

        if (entry.Stack.Quantity <= 1)
        {
            TryRemove(placementIndex, out _);
            return;
        }

        var newQty = (ushort)(entry.Stack.Quantity - 1);
        var newMass = definition.CalculateStackMassKg(newQty);
        ContentsMassKg = MathF.Max(0f, ContentsMassKg - (entry.StackMassKg - newMass));
        _entries[placementIndex] = new GridItemPlacement(
            new ItemStack(entry.Stack.ItemId, newQty, entry.Stack.Condition),
            newMass,
            entry.X,
            entry.Y,
            entry.Width,
            entry.Height,
            entry.Rotated,
            isOccupied: true,
            isRotatable: entry.IsRotatable);
    }

    public readonly int CopyOccupiedPlacements(Span<GridItemPlacement> destination)
    {
        ReadOnlySpan<GridItemPlacement> entries = _entries;
        var written = 0;
        for (var i = 0; i < MaxEntries && written < destination.Length; i++)
        {
            if (entries[i].IsOccupied)
                destination[written++] = entries[i];
        }
        return written;
    }

    public static GridInventory<TDefinition> Restore(
        ItemId containerItemId,
        byte width,
        byte height,
        float tareMassKg,
        float maxCarryMassKg,
        ReadOnlySpan<GridItemPlacement> placements)
    {
        if (!containerItemId.IsValid || width == 0 || height == 0)
            return Empty;

        var grid = Create(containerItemId, width, height, tareMassKg, maxCarryMassKg);
        var slotCount = Math.Min(placements.Length, MaxEntries);
        var nextSlot = 0;

        for (var i = 0; i < slotCount && nextSlot < MaxEntries; i++)
        {
            var p = placements[i];
            if (!p.IsOccupied || p.Stack.IsEmpty || p.Width == 0 || p.Height == 0)
                continue;
            if (p.X + p.Width > grid.Width || p.Y + p.Height > grid.Height)
                continue;

            var marker = (byte)(nextSlot + 1);
            var overlaps = false;
            for (var cy = p.Y; cy < p.Y + p.Height && !overlaps; cy++)
            {
                var rowOffset = cy * grid.Width;
                for (var cx = p.X; cx < p.X + p.Width; cx++)
                {
                    if (grid._cells[rowOffset + cx] != 0)
                    {
                        overlaps = true;
                        break;
                    }
                }
            }
            if (overlaps)
                continue;

            for (var cy = p.Y; cy < p.Y + p.Height; cy++)
            {
                var rowOffset = cy * grid.Width;
                for (var cx = p.X; cx < p.X + p.Width; cx++)
                    grid._cells[rowOffset + cx] = marker;
            }

            grid._entries[nextSlot] = p;
            grid.ContentsMassKg += p.StackMassKg;
            grid.EntryCount++;
            grid.OccupiedCellCount += (byte)(p.Width * p.Height);
            nextSlot++;
        }

        return grid;
    }

    private static bool TryGetDefinition(ReadOnlySpan<TDefinition> definitions, ItemId id, out TDefinition definition)
    {
        if (id.IsValid && id.Value < definitions.Length)
        {
            definition = definitions[id.Value];
            if (definition.Id == id)
                return true;
        }

        definition = default;
        return false;
    }

    private readonly int FindFreeEntrySlot()
    {
        ReadOnlySpan<GridItemPlacement> entries = _entries;
        for (var i = 0; i < MaxEntries; i++)
        {
            if (!entries[i].IsOccupied)
                return i;
        }
        return -1;
    }

    [InlineArray(MaxCells)]
    private struct GridCellBuffer
    {
        private byte _cell;
    }

    [InlineArray(MaxEntries)]
    private struct GridEntryBuffer
    {
        private GridItemPlacement _entry;
    }
}
