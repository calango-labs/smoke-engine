using Smoke.Inventory;
using Smoke.Simulation;
using System.Globalization;
using System.Numerics;

// Static composition probe: uses ModularEquipmentAssembly + EquipmentUpgradeTracker WITHOUT referencing
// stages, residency, encounters, or cinematics.
const int attrPower = 1;
var catalog = new EquipmentCatalog(
    [new("core", 1, "socket_core", Matrix4x4.CreateTranslation(0, 1, 0))],
    [new("core-mk1", category: 1, [new(attrPower, AttributeModifierOperation.Additive, 15.0)])]);

var assembly = new ModularEquipmentAssembly(catalog, [new AttributeDefinition(attrPower, 100.0)]);
var graph = new UpgradeGraph([
    new("overclock", maxLevel: 2, levelCosts: [50, 75], perLevelModifiers: [new(attrPower, AttributeModifierOperation.AdditivePercent, 0.25)])
]);
var upgrades = new EquipmentUpgradeTracker(graph);

var stash = new EquipmentStash(capacity: 2);
stash.TryAdd("core-mk1");
if (!assembly.TryCommitInstall(assembly.PreviewInstall("core", "core-mk1"), stash))
    throw new InvalidOperationException("Failed to install core-mk1.");

int balance = 100;
if (!upgrades.TryCommitUpgrade(upgrades.PreviewUpgrade("overclock", balance, assembly), ref balance, assembly))
    throw new InvalidOperationException("Failed to commit upgrade.");

double power = assembly.EvaluateAttribute(attrPower); // (100 + 15) * 1.25 = 143.75
if (Math.Abs(power - 143.75) > 1e-6 || balance != 50)
    throw new InvalidOperationException($"Unexpected power={power}, balance={balance}");

Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
    $"{{ \"probe\": \"Bench.EquipmentOnly\", \"power\": {power:F2}, \"balance\": {balance} }}"));
