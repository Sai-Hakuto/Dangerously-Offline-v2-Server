namespace DangerouslyOffline.Core;

// Private offline module namespace. These IDs are persistent save identifiers, never inferred Frontier IDs.
// Bind only exact captured SKU / symbol pairs. Slot and module type come from the hull's 4.5 itemList.
internal static class NativeLocalCosmetics
{
    internal sealed record Part(uint Id,string Hull,string Slot,string Sku,string Name,int Type)
    {
        internal string Category=>Slot=="PaintJob"?"paintjob":"shipkit";
    }

    internal static readonly IReadOnlyDictionary<uint,Part> Parts=Build().ToDictionary(p=>p.Id);
    private static IEnumerable<Part> Build()
    {
        const string copper="MediumSmuggler01",sku="FORC_FDEV_V_MEDIUMSMUGGLER01_";
        static Part Paint(int n,string style)=>new((uint)(1_800_720_000+n),copper,"PaintJob",sku+(1000+n),"PaintJob_"+copper+"_"+style,63);
        for(int i=0;i<6;i++)yield return Paint(i,"01_0"+(i+1));
        foreach(var n in new[]{7,8,9,16})yield return Paint(n,"02_"+(n-5).ToString("00",System.Globalization.CultureInfo.InvariantCulture));
        yield return Paint(25,"BlackFriday_01");
        string[] colours=["Blue","Green","Orange","Purple","Red","Yellow"];
        for(int i=0;i<colours.Length;i++)yield return Paint(35+i,"Vibrant_"+colours[i]);
        for(int i=1;i<=5;i++)
        {
            yield return Paint(18+i,"03_0"+(i+1));
            yield return new((uint)(1_800_720_100+i),copper,"Hologram",sku+"ANIM_KIT_"+(1000+i),copper+"_HologramA_0"+(i+1),51);
        }
        for(int i=0;i<6;i++)yield return new((uint)(1_800_720_200+i),copper,"ShipKitInternal",
            sku+"KIT_"+(1000+i),copper+"_Internal"+(i+1),51);
        for(int i=0;i<2;i++)
        {
            yield return new((uint)(1_800_720_208+i),copper,"ShipKitInternal",sku+"KIT_"+(1008+i),copper+"_InternalFestive"+(i+1),51);
            yield return new((uint)(1_800_717_208+i),"AnacondaMkII","ShipKitInternal","FORC_FDEV_V_ANACONDA_MKII_KIT_"+(1008+i),"AnacondaMkII_InternalFestive"+(i+1),50);
        }
    }
    internal static bool Matches(NativeStore2Pack.Snapshot pack,Part part)=>
        pack.Cosmetics.TryGetValue(part.Name,out var grants)&&grants.Contains(part.Sku,StringComparer.Ordinal);

    internal static void EnableCompleteInteriors(NativeStore2Pack.Snapshot pack)
    {
        foreach(var (sku,offer) in pack.Products.ToArray())
        {
            if(!NativeInteriorSales.Withdrawn(sku)||offer.Included.Length!=2)continue;
            var expected=sku switch
            {
                "FORC_FDEV_V_MEV_MEDIUMSMUGGLER01_PACK_008"=>1_800_720_200u,
                "FORC_FDEV_V_MEV_MEDIUMSMUGGLER01_PACK_009"=>1_800_720_202u,
                "FORC_FDEV_V_MEV_MEDIUMSMUGGLER01_PACK_010"=>1_800_720_204u,
                "FORC_FDEV_V_MEV_MEDIUMSMUGGLER01_PACK_011"=>1_800_720_208u,
                "FORC_FDEV_V_MEV_ANACONDA_MKII_PACK_011"=>1_800_717_208u,
                _=>0u
            };
            if(expected==0||!Present(Parts[expected])||!Present(Parts[expected+1]))continue;
            pack.LocalOffers.Add(sku);
            bool Present(Part part)=>offer.Included.Contains(part.Sku,StringComparer.Ordinal)&&Matches(pack,part);
        }
    }
}
