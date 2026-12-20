namespace DangerouslyOffline.Core;

/// <summary>Choose once when creating an offer. Every later view resolves its stored id, including after a restart.</summary>
internal static class NativeDeliveryData
{
    // One data record per delivery. Keep the pool separate from item/component rewards, which use different containers.
    internal static readonly IReadOnlyList<NativeOnFootRewards.Reward> Ordinary=Array.AsReadOnly(new[]
    {
        "MaintenanceLogs","RecyclingLogs","ProductionReports","ProductionSchedule",
        "MineralSurvey","MiningAnalytics","StellarActivityLogs","SpectralAnalysisData",
        "TopographicalSurveys","ChemicalInventory","ChemicalExperimentData","DigitalDesigns",
        "ClassicEntertainment","CatMedia","MultimediaEntertainment","OperationalManual"
    }.Select(symbol=>NativeOnFootRewards.Items[symbol]).ToArray());
    internal static uint Pick(Func<uint,uint> draw)=>Ordinary[(int)draw((uint)Ordinary.Count)].Id;
    private static readonly NativeOnFootRewards.Reward Legacy=new(NativeNpcContactFamily.ItemSymbol,NativeNpcContactFamily.ItemId,NativeNpcContactFamily.ItemValue,false);

    internal static NativeOnFootRewards.Reward For(NativeMissionOffer offer)=>
        offer.DeliveryDataId==0?Legacy:Ordinary.FirstOrDefault(item=>item.Id==offer.DeliveryDataId)
            ??throw new InvalidDataException("Unknown delivery data id in the mission offer.");

    internal static (string List,uint Id,int Quantity,long Value) Row(NativeMission mission)
    {
        var data=For(mission.Offer);
        return ("datas",data.Id,1,data.Unit);
    }

    internal static string Backpack(NativeMission mission)
    {
        var data=For(mission.Offer);
        return $"<backpack>\n\t<items />\n\t<components />\n\t<consumables />\n\t<datas>\n\t\t<item>\n\t\t\t<id>{data.Id}</id>\n\t\t\t<missionId>{mission.MissionId}</missionId>\n"
            +$"\t\t\t<quantity>1</quantity>\n\t\t\t<value>{data.Unit}</value>\n\t\t</item>\n\t</datas>\n</backpack>\n";
    }
}
