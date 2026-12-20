using System.Globalization;

namespace DangerouslyOffline.Core;

// One module of the starter fit: the slot it goes into, its symbol and the catalogue identity of its kind.
public sealed record NativeStarterModuleBinding(
    string Slot, string Symbol, uint CatalogueId);

// The physical numbers the first ship starts with.
public sealed record NativeStarterPhysicalSeed(
    float FuelCapacity, float FuelLevel, float ReserveLevel, uint OxygenMilliseconds);

// A starter ship as a proposal: not yet a save, and not proven against the game.
public sealed record NativeStarterShipCandidate(
    ShipState Inventory, IReadOnlyList<NativeStarterModuleBinding> Modules, NativeStarterPhysicalSeed Physical, IReadOnlyList<string> UnresolvedFixedModules)
{
    public bool NativeAcceptanceVerified
        => false;
}

// The private starter gift of a new commander: fifteen modules for the first Sidewinder.
public static class NativeStarterShipDefinition
{
    internal const string DefaultIdent = "DO-01";
    private const string Hull = "SideWinder", OpenFixedModule = "CargoHatch/ModularCargoBayDoor";
    private const int MostNameLength = 200;

    // Slot, symbol, catalogue identity of the module kind (identities as published by EDCD/FDevIDs, see
    // THIRD-PARTY-NOTICES.md). These name kinds of modules, never one module of one ship.
    private static readonly (string Slot, string Symbol, uint Id)[] Fit =
    [
        ("SmallHardpoint1", "Hpt_PulseLaser_Gimbal_Small", 128049385),
        ("SmallHardpoint2", "Hpt_PulseLaser_Gimbal_Small", 128049385),
        ("Armour", "SideWinder_Armour_Grade1", 128049250),
        ("PowerPlant", "Int_Powerplant_Size2_Class1", 128064033),
        ("MainEngines", "Int_Engine_Size2_Class1", 128064068),
        ("FrameShiftDrive", "Int_Hyperdrive_Size2_Class1", 128064103),
        ("LifeSupport", "Int_LifeSupport_Size1_Class1", 128064138),
        ("PowerDistributor", "Int_PowerDistributor_Size1_Class1", 128064178),
        ("Radar", "Int_Sensors_Size1_Class1", 128064218),
        ("FuelTank", "Int_FuelTank_Size1_Class3", 128064346),
        ("Slot01_Size2", "Int_ShieldGenerator_Size2_Class1", 128064263),
        ("Slot02_Size2", "Int_CargoRack_Size2_Class1", 128064339),
        ("Slot05_Size1", "Int_SuperCruiseAssist", 128932273),
        ("Slot06_Size1", "Int_DockingComputer_Advanced", 128935155),
        ("PlanetaryApproachSuite", "Int_PlanetApproachSuite_Advanced", 128975719)
    ];

    public static NativeStarterShipCandidate Sidewinder(ulong privateVesselId, string suppliedName)
    {
        if (privateVesselId is 0 or >= uint.MaxValue) throw new ArgumentOutOfRangeException(nameof(privateVesselId));
        if (string.IsNullOrWhiteSpace(suppliedName) || suppliedName.Length > MostNameLength || suppliedName.Any(char.IsControl))
            throw new ArgumentException("The ship name must be 1 to 200 characters of plain text.", nameof(suppliedName));

        var bindings = new NativeStarterModuleBinding[Fit.Length];
        var ship = new ShipState
        {
            Id = privateVesselId.ToString(CultureInfo.InvariantCulture), ShipType = Hull, Name = suppliedName, Ident = DefaultIdent, Active = true
        };
        for (var position = 0; position < Fit.Length; position++)
        {
            var (slot, symbol, id) = Fit[position];
            bindings[position] = new NativeStarterModuleBinding(slot, symbol, id);
            // A gift has no price: the value stays 0.
            ship.Modules.Add(new ModuleState { Slot = slot, ItemId = symbol, Enabled = true, Priority = 0, Health = 1d, Value = 0 });
        }
        return new NativeStarterShipCandidate(ship, Array.AsReadOnly(bindings), new NativeStarterPhysicalSeed(2f, 2f, 0.3f, 300_000),
            Array.AsReadOnly(new[] { OpenFixedModule }));
    }
}
