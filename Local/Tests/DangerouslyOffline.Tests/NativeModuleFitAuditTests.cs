using DangerouslyOffline.Core;
using Xunit;

namespace DangerouslyOffline.Tests;

/// <summary>
/// Fitting audit 2026-12-20 (every sellable module x 50 player hulls against the 337337 client slot rows and official store loadouts): the
/// server refusals that the official game allows.
/// </summary>
public sealed class NativeModuleFitAuditTests
{
    // Official capture full-20261119-211907: a Mandalay with Int_FuelTank_Size3_Class3 in Slot05_Size3 and Slot06_Size3.
    [Theory]
    [InlineData("Slot05_Size3","Int_FuelTank_Size3_Class3",true)]
    [InlineData("Slot01_Size2","Int_FuelTank_Size3_Class3",false)]
    [InlineData("Slot08_Size8","Int_FuelTank_Size8_Class3",true)]
    [InlineData("Slot05_Size3","Int_Engine_Size3_Class5",false)]       // other core modules stay out of optional slots
    [InlineData("Slot05_Size3","Int_Hyperdrive_Size3_Class5",false)]
    public void FuelTanksEnterOptionalSlots(string slot,string module,bool fits)=>Assert.Equal(fits,NativeShipyardServices.Fits(null,slot,null,module));

    // Official Copperhead loadout FORC_FDEV_V_MEDIUMSMUGGLER01_LOADOUT_002: both in TinyHardpoint3/4.
    [Theory]
    [InlineData("TinyHardpoint3","Hpt_ScanJammer",true)]
    [InlineData("TinyHardpoint4","Hpt_ManifestScanNeutraliser",true)]
    [InlineData("SmallHardpoint1","Hpt_ScanJammer",false)]
    [InlineData("TinyHardpoint1","Hpt_PulseLaser_Fixed_Small",false)]
    [InlineData("TinyHardpoint1","Hpt_ShieldBooster_Size0_Class5",true)]
    public void UtilitiesWithoutASizeWordGoInUtilityMounts(string slot,string module,bool fits)=>Assert.Equal(fits,NativeShipyardServices.Fits(null,slot,null,module));

    // Official Type-11 Prospector loadouts LAKON_MINER_LOADOUT_002 / _004; its limpet controller compartment takes every controller kind.
    [Theory]
    [InlineData("FighterBay01",null,"Int_FighterBay_Size5_Class1",true)]
    [InlineData("FighterBay01",null,"Int_MkIILargeBuggyBay_Size4_Class3",true)]
    [InlineData("FighterBay01","Int_FighterBay_Size5_Class1","Int_BuggyBay_Size2_Class1",true)]
    [InlineData("FighterBay01",null,"Int_CargoRack_Size4_Class1",false)]
    [InlineData("LimpetController01",null,"Int_DroneControl_Prospector_Size3_Class5",true)]
    [InlineData("LimpetController01","Int_MultiDroneControl_MiningV2_Size5_Class5","Int_DroneControl_Collection_Size1_Class1",true)]
    [InlineData("LimpetController01",null,"Int_PassengerCabin_Size4_Class1",false)]
    [InlineData("Passenger02","Int_PassengerCabin_Size5_Class1","Int_PassengerCabin_Size4_Class2",true)]
    public void DedicatedCompartmentsTakeTheirKindEmptyOrNot(string slot,string? current,string module,bool fits)=>
        Assert.Equal(fits,NativeShipyardServices.Fits(null,slot,current,module));
}
