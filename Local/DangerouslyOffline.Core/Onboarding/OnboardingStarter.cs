using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>A validated onboarding choice: gender M/F and allow-listed start and ship ids of the server pack.</summary>
public sealed record OnboardingChoice(string Gender, string StartId, string ShipId)
{
    public const string Male = "M", Female = "F";
    internal (OnboardingStart Start, OnboardingShip Ship, string Gender) Resolve(OnboardingPack pack)
    {
        if (Gender is not (Male or Female)) throw new InvalidDataException("Gender must be M or F.");
        if (pack.IsLocalTestPilot && Gender != Female) throw new InvalidDataException("The local test pilot requires gender F.");
        var start = pack.Start(StartId) ?? throw new InvalidDataException("That starting place is not offered by this server.");
        var ship = pack.Ship(ShipId) ?? throw new InvalidDataException("That starter ship is not offered by this server.");
        return (start, ship, Gender);
    }
}

/// <summary>
/// Builds a blank starter commander save: a fresh profile (no rank progress, no reputation, no statistics, no debt or loan), the chosen
/// gender, the pack's starting credits, every material at zero and one stock starter hull, docked or in space at the chosen start.
/// Nothing is copied from another account. SideWinder uses the pinned starter factory; any other hull is the server price list's stock
/// build (NativeShipyardServices.Build, as a ship purchase), placed where the factory Sidewinder was and given at value 0 like a stock
/// store loadout (LOCAL POLICY, no sale or rebuy value invented). The save carries no private SystemMetadata, so the starsystem catalogue
/// serves the start system from the server's pinned/pack documents (an authored metadata record would replace them with an empty system).
/// </summary>
internal static class OnboardingStarter
{
    internal const uint VesselId = 1;
    internal const string Ident = NativeStarterShipDefinition.DefaultIdent;
    internal const string SideWinder = "SideWinder";

    internal static NativeCommanderSave Build(uint nativeUserId, string commanderName, OnboardingStart start, OnboardingShip ship, string gender,
        OnboardingPack pack, NativeReferencePrices? prices)
    {
        if (nativeUserId == 0) throw new InvalidDataException("The account has no native identity.");
        var build = NativeClientBuild.FromHash(pack.IsLocalTestPilot ? NativeClientBuild.V2Patch2Hash : NativeClientBuild.CurrentHash);
        var system = start.SystemAddress;
        var profile = new NativeFullSavegameProfile
        {
            Name = commanderName, LoanCeiling = 0, Debt = 0, StartupState = 0, Gender = gender,
            ProvingGround = new(0, 0, 0, 0), BattleRating = 0, Avatar = "", AvatarXml = "",
            VehicleDistanceTravelled = 0, AtrLevel = 0, Notoriety = 0, MarkedWanted = false,
            CurrentSystem = system, CurrentSystemKey = NativeSystemKeys.Text(system),
            // OnlineGameHost may later adopt another recognized build when the client connects.
            GameVersion = new("Elite Dangerous: Odyssey", build.Semver, build.Version, 0),
            EmptyCollections = new()
            {
                Rank = new(), Constants = new(), Pinned = new(), CurrentCrew = new(), Suits = new(), WeaponRack = new(),
                SystemHyperspacePermits = new(), RegionHyperspacePermits = new(), LandingPermits = new(), LegacyFines = new(),
                LegalStates = new(), TaxiBookings = new(), Microresources = new() { Inventory = new(), Discovered = new() },
                ShipLocker = new(), OnboardingObjectives = new() { Objectives = new(), ExtraData = new() }
            }
        };
        var save = NativeSidewinderSaveFactory.Create(nativeUserId, VesselId, pack.StartingCredits, profile, start.Location)
            with { Materials = BundledData.NativeMaterials, ShipLabels = new Dictionary<uint, NativeShipLabel> { [VesselId] = new(ship.DisplayName, Ident) } };
        if (pack.IsLocalTestPilot) save = save with { LocalTestStarter = true, Catalogue = save.Catalogue with { PinnedVersion = build.Build } };
        if (start.Market is { } market)
            save = save with { Snapshot = save.Snapshot with { Vessels = save.Snapshot.Vessels.Select(vessel => vessel with { MarketLocation = market, LastMarketLocation = market }).ToArray() } };
        if (string.Equals(ship.ShipType, SideWinder, StringComparison.Ordinal)) return save;
        if (prices is null) throw new InvalidDataException("The server price list is not loaded, so only the Sidewinder can be built.");
        var offer = prices.Ship(ship.ShipType) ?? throw new InvalidDataException("The server price list does not list that hull.");
        var factory = save.Snapshot.Vessels.Single();
        if (NativeShipyardServices.Build(save, offer, prices, VesselId, factory, out var stock, out var catalogue) is { } reason)
            throw new InvalidDataException("That hull cannot be built from the server price list: " + reason);
        static NativeSlotSnapshot Zero(NativeSlotSnapshot slot) => slot.Module is { } module ? slot with { Module = module with { Value = 0, Excess = 0 } } : slot;
        stock = stock with { Modules = stock.Modules.Select(Zero).ToArray(), FixedModules = stock.FixedModules.Select(Zero).ToArray(), Value = new(0, 0, 0), Excess = 0 };
        return save with { Catalogue = catalogue, Snapshot = save.Snapshot with { Vessels = [stock] } };
    }

    /// <summary>The save with its launch bays reconciled, validated exactly as a committed native save (throws InvalidDataException).</summary>
    internal static (NativeCommanderSave Save, CommanderState Inventory) Validate(NativeCommanderSave save, AccountState account)
    {
        try
        {
            save = NativeLaunchbay.Reconcile(save);
            var inventory = save.CreateInventory(account, checked(account.Commander.Revision + 1));
            save.ValidateCurrent(new() { NativeUserId = account.NativeUserId, NativeSave = save, Commander = inventory });
            return (save, inventory);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or OverflowException or NativeDataException)
        { throw new InvalidDataException("The starter commander failed native save validation: " + error.Message, error); }
    }

    /// <summary>
    /// Whether each pack ship can be built with the current server data, probed on a synthetic account at every start of the pack (a ship
    /// that fails at any start is unavailable). The registration path builds the real save the same way, so an
    /// unavailable ship is refused there too.
    /// </summary>
    internal static IReadOnlyList<(OnboardingShip Ship, string? Unavailable)> Availability(OnboardingPack pack, NativeReferencePrices? prices)
        => pack.Ships.Select(ship =>
        {
            foreach (var start in pack.Starts)
            {
                try
                {
                    var probe = new AccountState { NativeUserId = 1, DisplayName = "Onboarding probe" };
                    _ = Validate(Build(probe.NativeUserId, probe.DisplayName, start, ship, pack.ProbeGender, pack, prices), probe);
                }
                catch (InvalidDataException error) { return (ship, error.Message); }
            }
            return (ship, (string?)null);
        }).ToArray();

    /// <summary>Fails closed when a pack start cannot produce a valid Sidewinder save (checked when a pack is loaded by the server).</summary>
    internal static void RequireStartsBuildable(OnboardingPack pack)
    {
        var sidewinder = new OnboardingShip("probe", "Sidewinder", SideWinder, "probe");
        foreach (var start in pack.Starts)
        {
            var probe = new AccountState { NativeUserId = 1, DisplayName = "Onboarding probe" };
            try { _ = Validate(Build(probe.NativeUserId, probe.DisplayName, start, sidewinder, pack.ProbeGender, pack, null), probe); }
            catch (InvalidDataException error) { throw new InvalidDataException("Onboarding start " + start.Id + " does not build a valid save: " + error.Message, error); }
        }
    }
}
