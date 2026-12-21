using System.Globalization;

namespace DangerouslyOffline.Core;

/// <summary>Commander-only observations. Never copy a global reporter, prices or discovery awards.</summary>
internal static class NativePersonalCodex
{
    internal const string Summary="/2.0/elite/codex/discovery/summary",Region="/2.0/elite/codex/discovery/region";
    private static readonly Lazy<int[][]> Map=new(LoadMap);
    private static int[][] LoadMap()
    {
        using var stream=typeof(NativePersonalCodex).Assembly.GetManifestResourceStream("DangerouslyOffline.Core.codex-regions.tsv")
            ??throw new InvalidDataException("Missing Codex region intervals.");
        using var reader=new StreamReader(stream);
        var rows=new List<int[]>();
        while(reader.ReadLine() is {} line)
            rows.Add(line.Split('\t').Select(n=>int.Parse(n,CultureInfo.InvariantCulture)).ToArray());
        return rows.Count==2048?rows.ToArray():throw new InvalidDataException("Invalid Codex map height.");
    }

    // Numeric region runs from klightspeed/EliteDangerousRegionMap. See testing_tools/codex/build_regions.py.
    internal static int Locate(double x,double z)
    {
        double col=Math.Floor((x+49985)*83/4096),row=Math.Floor((z+24105)*83/4096);
        if(!(col>=0&&col<2048&&row>=0&&row<2048))return 0;
        foreach(int run in Map.Value[(int)row])if((run>>6)>col)return run&63;
        return 0;
    }

    private static IEnumerable<NativeBodyPhysics> Observations(NativeScannedSystem sys)
    {
        var own=sys.Bodies.ToHashSet();
        own.UnionWith(sys.Mapped.Where(b=>b.IsMapping||b.IsDetailedScan).Select(b=>b.BodyAddress));
        return sys.Physics.Where(b=>b.Kind!=NativeBodyKind.Other && own.Contains(b.BodyAddress));
    }

    // Offline convention for the legacy counters. Never downgrade an imported higher total.
    internal static void AddStatistics(NativeExplorationLedger log,NativeStatisticsLedger stats,Dictionary<string,double> values)
    {
        int scanned=0,detailed=0,efficient=0;
        foreach(var sys in log.Systems)
        {
            var planets=Observations(sys).Where(b=>b.Kind==NativeBodyKind.Planet).Select(b=>b.BodyAddress).ToHashSet();
            scanned+=planets.Count;
            foreach(var b in sys.Mapped.Where(b=>planets.Contains(b.BodyAddress)))
            {
                if(b.IsDetailedScan||b.IsMapping)detailed++;
                if(b.IsMapping&&b.Efficient)efficient++;
            }
        }
        void Set(string key,int count)=>values[key]=Math.Max(stats.Get(key),count);
        Set("Exploration/Planets_Scanned_To_Level_2",scanned);
        Set("Exploration/Planets_Scanned_To_Level_3",detailed);
        Set("Exploration/Efficient_Scans",efficient);
    }

    private sealed record Kind(int Id,string Name,string Type);
    private sealed record Sight(int Region,long Time,ulong SystemAddr,string SystemName);
    // Category 1 tuples verified in 4.5 discovery/region replies. Unknown subtypes stay unknown.
    private static Kind? Classify(NativeBodyPhysics b)
    {
        if(b.Kind==NativeBodyKind.Star)
        {
            var symbol=b.Class;
            if(symbol=="N")return new(1102300,"Neutron_Stars","Stars");
            if(symbol=="H")return new(1102400,"Black_Holes","Stars");
            int giant=symbol switch{"K_OrangeGiant" or "M_RedGiant"=>1,
                "M_RedSuperGiant" or "A_BlueWhiteSuperGiant" or "B_BlueWhiteSuperGiant" or "F_WhiteSuperGiant" or "G_WhiteSuperGiant"=>2,_=>0};
            if(giant>0)symbol=symbol[..1];
            int code=symbol switch{"O"=>1,"B"=>2,"A"=>3,"F"=>4,"G"=>5,"K"=>6,"M"=>7,"L"=>8,"T"=>9,"TTS"=>10,"AeBe"=>11,"Y"=>12,_=>0};
            if(code!=0)return new(1100001+code*100+giant,symbol+"_Type"+(giant==1?"Giant":giant==2?"SuperGiant":""),"Stars");
            int dwarf=symbol switch{"D"=>1,"DA"=>2,"DAB"=>3,"DAV"=>5,"DAZ"=>6,"DB"=>7,"DBV"=>8,"DBZ"=>9,"DC"=>13,"DCV"=>14,"DQ"=>12,_=>0};
            return dwarf==0?null:new(1102200+dwarf,symbol+"_Type","Stars");
        }
        if(b.Kind!=NativeBodyKind.Planet)return null;
        bool trf=b.Terraformable;
        const string ter="Terrestrials",gas="Gas_Giants";
        switch(b.Class)
        {
            case "Earthlike body":return new(1300100,"Earth_Likes",ter);
            case "Ammonia world":return trf?new(1300201,"TRF_Ammonia_Worlds",ter):new(1300202,"Standard_Ammonia_Worlds",ter);
            case "Water world":return trf?new(1300302,"TRF_Water_Worlds",ter):new(1300301,"Standard_Water_Worlds",ter);
            case "Water giant":return new(1200101,"Standard_Water_Giant",gas);
            case "Gas giant with water based life":return new(1200301,"Standard_Giant_With_Water_Life",gas);
            case "Gas giant with ammonia based life":return new(1200401,"Standard_Giant_With_Ammonia_Life",gas);
            case "Helium rich gas giant":return new(1201001,"Standard_Helium_Rich",gas);
            case "Helium gas giant":return new(1201101,"Standard_Helium",gas);
        }
        string[] grades=["I","II","III","IV","V"];
        for(int i=0;i<grades.Length;i++)
            if(b.Class=="Sudarsky class "+grades[i]+" gas giant")return new(1200501+i*100,"Standard_Sudarsky_Class_"+grades[i],gas);
        if(b.HasAtmosphere is not bool air)return null;
        var (index,name)=b.Class switch{"Metal rich body"=>(4,"Metal_Rich"),"High metal content body"=>(5,"High_Metal_Content"),
            "Rocky body"=>(6,"Rocky"),"Rocky ice body"=>(7,"Rocky_Ice"),"Icy body"=>(8,"Ice"),_=>(0,"")};
        if(index==0||trf&&(index>=7||index==4&&!air))return null;
        return new(1300001+index*100+(air?1000:0)+(trf?1:0),(trf?"TRF_":"Standard_")+(air?"Ter_"+name:name+"_No_Atmos"),ter);
    }

    internal static NativeDataReply? Read(NativeExplorationLedger log,string path,IReadOnlyDictionary<string,string> query,
        Func<ulong,(string? Name,(double X,double Y,double Z)? Coords)> resolve)
    {
        int selected=0;
        if(path!=Summary&&(path!=Region||!int.TryParse(query.GetValueOrDefault("regionId"),NumberStyles.None,CultureInfo.InvariantCulture,out selected)
            ||selected is <1 or >42))return null;
        var regions=new Dictionary<int,Dictionary<Kind,Sight>>();
        foreach(var sys in log.Systems.Where(s=>s.ScannedUnix>0).OrderBy(s=>s.ScannedUnix))
        {
            var classes=Observations(sys).Select(Classify).OfType<Kind>().Distinct().ToArray();
            if(classes.Length==0)continue;
            var (name,coords)=resolve(sys.SystemAddress);
            if(coords is not {} xyz||string.IsNullOrWhiteSpace(name))continue;
            int region=Locate(xyz.X,xyz.Z);
            if(region==0||selected!=0&&region!=selected)continue;
            var when=DateTimeOffset.FromUnixTimeSeconds(sys.ScannedUnix);
            if(when.Year>9999-1286)continue;
            var sight=new Sight(region,when.AddYears(1286).ToUnixTimeSeconds(),sys.SystemAddress,name);
            if(!regions.TryGetValue(region,out var found))regions.Add(region,found=[]);
            foreach(var kind in classes)found.TryAdd(kind,sight);
        }
        if(regions.Count==0)return null;
        static string Title(int id)=>"$Codex_RegionName_"+id.ToString(CultureInfo.InvariantCulture)+";";
        if(selected==0)return NativeDataReply.Json(new{regions=Enumerable.Range(1,42).Select(id=>
        {
            int discovered=regions.GetValueOrDefault(id)?.Count??0;
            return new{id,name=Title(id),rumoured=0,reported=0,discovered,available=discovered,
                categories=new[]{"StellarBodies","Biology","Civilisations"}.Select((name,i)=>new{id=i+1,name,rumoured=0,reported=0,
                    discovered=i==0?discovered:0,available=i==0?discovered:0})};
        })});
        var entries=regions[selected];
        return NativeDataReply.Json(new{id=selected,name=Title(selected),rumoured=0,reported=0,discovered=entries.Count,available=entries.Count,
            discoveries=entries.OrderBy(x=>x.Key.Id).Select(x=>new{id=x.Key.Id,name=x.Key.Name,category=1,type=x.Key.Type,
                // All 2,552 captured discoveries also had a report. Mirror this local observation without a global first-reporter claim.
                reported=new{region=x.Value.Region,time=x.Value.Time,systemAddr=x.Value.SystemAddr,systemName=x.Value.SystemName,id=0,xuid=0,name=""},
                records=Array.Empty<object>(),state="discovered",discovered=new{region=x.Value.Region,time=x.Value.Time,
                    systemAddr=x.Value.SystemAddr,systemName=x.Value.SystemName},expertise=new{level=0,progress=0}})});
    }
}
