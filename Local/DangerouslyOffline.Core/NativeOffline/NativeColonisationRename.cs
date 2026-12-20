using System.Globalization;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// Renaming the colony's facilities (docs/COLONISATION-PORT-FEATURES.md section 2). No official capture holds a rename call; every shape below is the
/// client's own code (exe 334925), so nothing is sent that the client does not read.
/// <list type="bullet">
/// <item><c>GET rename/getbinomialoptions?marketId</c> (the RENAME FACILITY popup opens; reader 0x1F3F280): <c>binomial_names{prefix[], postfix[]}</c>
/// (both must be arrays, strings only; the client shows prefix[i] + postfix[j]), <c>rename_remaining</c>, <c>rename_rights</c> (1 = bought) and
/// <c>rename_rights_cost</c> are read WITHOUT an existence check (numbers, always sent); <c>immediate_rename_available</c> (bool, default false),
/// <c>expected_rename_timestamp</c> (number, default 0), <c>pending_name</c> (string, optional) and <c>refetch_after_tries</c> (default 8) are guarded.
/// The RANDOM tab is usable when <c>rename_rights == 1</c> or <c>rename_remaining &gt; 0</c> ("no generated renames remaining" otherwise).</item>
/// <item><c>POST rename/renamemarket?freeform_rename=1&amp;starsystem_address&amp;marketId&amp;prefix=&lt;name&gt;&amp;validate=1</c> (builder 0x3414750; sent while
/// the CUSTOM field is edited): only the result is read (0x11A3B60): 2xx = allowed; 402, 403, 404 or 406 with <c>{"message":"&lt;code&gt;"}</c> names the
/// reason (SayNoToProfanity, UnacceptedCharacters, ReservedMarketName, DuplicateMarketName, NoMoreRenames, NoMatchingBinomialName, RightsRequired,
/// NoPermissionToRename); anything else (the earlier 501) reads as "other" and the field shows DISALLOWED.</item>
/// <item><c>... validate=0</c> (builder 0x34141A0, custom) and <c>freeform_rename=0&amp;...&amp;prefix&amp;postfix&amp;validate=0</c> (builder 0x3413DA0,
/// generated): the rename. Reply (0x11A39C0): <c>new_market_name</c> read without an existence check (string, always sent) and <c>immediate</c>
/// (number, default 1).</item>
/// <item><c>rename/renamerights?starsystem_address&amp;marketId</c> (builder 0x3414520; sent before a custom rename when the rights are not owned; handler
/// 0x118EDF0): 208 = already owned, another 2xx = bought, and the body goes to the ARX balance reader, then the pending custom rename is sent.</item>
/// </list>
/// POLICY: the primary port's rights cost <see cref="RightsCost"/> ARX of the local store ledger (HISTORICAL: the official price players report);
/// <see cref="FreeGeneratedRenames"/> generated renames are free, with the rights both kinds are unlimited. Every other facility of the architect's colony
/// (owner 2026-11-17: settlements, installations, Horizons hubs, satellites) is renamed free and without limit: through these routes when the facility is
/// dockable (an Odyssey settlement) or while its construction site is served (owner 2026-11-17: «я попытался переименовать стройку - не вышло»; the client
/// opened the panel docked at a secondary depot), and from the terminal's colony tab for every facility, finished or being built (<see cref="TerminalRename"/>).
/// A rename during construction names the facility (its planned name) and its site at once ("Planetary Construction Site: " + name); the finished facility
/// keeps it. The primary port's build-period construction site answers as the port (its rules, its rights). Every rename is immediate (no weekly tick
/// here); no profanity or reserved-name list (a private server). The name is the ledger record's, so the system document, the market routes, the
/// construction status, the terminal and the next run's generated station all carry it.
/// </summary>
internal sealed partial class NativeColonisationServices
{
    internal const string RenameOptions=Prefix+"rename/getbinomialoptions",RenameMarket=Prefix+"rename/renamemarket",RenameRights=Prefix+"rename/renamerights";
    internal const int RightsCost=100,FreeGeneratedRenames=5,MinimumPortName=3,MaximumPortName=40;
    /// <summary>The client's refusal codes (0x11A3B60), sent as <c>{"message":code}</c> with one of the four statuses it parses.</summary>
    internal const string BadCharacters="UnacceptedCharacters",Duplicate="DuplicateMarketName",NoMoreRenames="NoMoreRenames",NoBinomial="NoMatchingBinomialName",
        RightsRequired="RightsRequired",NoPermission="NoPermissionToRename";

    /// <summary>Generated name parts (POLICY: our own lists; the official generator's are unknown). Surnames of explorers, astronomers and engineers; station nouns.</summary>
    internal static readonly string[] NamePrefixes=
    [
        "Amundsen","Banneker","Cassini","Darwin","Eratosthenes","Franklin","Galilei","Herschel","Ibn Battuta","Jemison","Kepler","Lovelace","Magellan","Noether",
        "Oppolzer","Piazzi","Quimby","Ride","Shackleton","Tereshkova","Ulugh Beg","Vespucci","Wegener","Xuanzang","Yamazaki","Zheng He","Brahe","Curie",
        "Hypatia","Tsiolkovsky","Humboldt","Nansen",
    ];
    internal static readonly string[] NamePostfixes=
        ["Station","Port","Hub","Terminal","Gateway","Orbital","Ring","City","Dock","Enterprise","Vision","Landing","Holdings","Works","Platform","Reach"];

    /// <summary>
    /// A facility the architect may rename: the colony's primary port (<see cref="Facility"/> null) or one of its secondary facilities.
    /// <see cref="Free"/>: custom and generated names cost nothing and have no limit (POLICY: every secondary facility; the port once its rights are bought).
    /// </summary>
    internal readonly record struct RenameTarget(NativeColonyClaim Claim,NativeColonyFacility? Facility)
    {
        internal NativeColonyStation? Port=>Facility is null?Claim.Station:null;
        internal ulong MarketId=>Facility is {} facility?facility.BuiltMarketId:Claim.Station!.MarketId;
        internal string Name=>Facility is {} facility?facility.Name:Claim.Station!.Name;
        internal bool Free=>Facility is not null||Claim.Station!.RenameRights;
        internal int GeneratedRenames=>Facility is null?Claim.Station!.GeneratedRenames:0;
        /// <summary>The last rename: the finished facility's, else its site's (a rename while it was built); the port's.</summary>
        internal long? RenamedUnix=>Facility is {} facility?Latest(facility.RenamedUnix,facility.Depot!.RenamedUnix):Claim.Station!.RenamedUnix;
        /// <summary>Every market id that serves this target: the facility's and its depot's; the port's, its build-period site's and its hub's.</summary>
        internal bool Owns(ulong market)=>Facility is {} facility?market==facility.BuiltMarketId||market==facility.Depot!.MarketId
            :market==Claim.Station!.MarketId||market==Claim.Station.SiteMarketId&&market!=0||market==Claim.Depot!.MarketId;
        private static long? Latest(long? a,long? b)=>a is null?b:b is null?a:Math.Max(a.Value,b.Value);
    }

    /// <summary>The construction site's served name of the facility <paramref name="name"/>: the depot's own prefix ("Planetary Construction Site: ",
    /// "Orbital Construction Site: ") with the new name; a depot name without the marker takes the class prefix.</summary>
    internal static string SiteName(string depotName,string name,bool planetary)
    {
        const string marker="Construction Site: ";
        var index=depotName.IndexOf(marker,StringComparison.OrdinalIgnoreCase);
        return (index<0?(planetary?"Planetary ":"Orbital ")+marker:depotName[..(index+marker.Length)])+name;
    }

    /// <summary>The name the request's market is served under after a rename: the depot's site name when the client is docked at a construction site
    /// (INFERRED: the reply's new_market_name names the market the request named; the document serves the site under its prefixed name), else the name.</summary>
    private string ServedName(RenameTarget target,ulong market)
    {
        if(target.Facility is {} facility)return market==facility.Depot!.MarketId?facility.Depot.Name:facility.Name;
        var station=target.Claim.Station!;
        return market==station.MarketId?station.Name:market==target.Claim.Depot!.MarketId?HubName(target.Claim.Depot):target.Claim.Depot.Name;
    }

    private static NativeDataReply RenameRefusal(int status,string code)=>NativeDataReply.Json(new JsonObject{["message"]=code},status);

    /// <summary>The colonies whose facilities can be renamed: the architect's own established claims, oldest first.</summary>
    private static IEnumerable<NativeColonyClaim> RenameColonies(AccountState account)=>
        account.NativeColonisation.Claims.Where(claim=>claim?.Valid()==true&&!claim.IsFailed&&claim.Established);

    /// <summary>
    /// The facility the game's rename routes may rename as <paramref name="market"/>: the primary port, also by its served build-period construction site
    /// (and, with the depot hub served instead of the megaship, by that hub while the build period lasts); a finished, served, dockable secondary facility
    /// (an Odyssey settlement; the client could open the panel there); or a secondary facility by its served construction depot, being built or finished
    /// (owner 2026-11-17, TEST: the client sent the rename docked at a planetary construction site). Null: anything else (NoPermissionToRename), also the
    /// megaship hub (its served name is generated, not the port's) and a colony not yet established (no port record holds the rights yet).
    /// </summary>
    private RenameTarget? GameRenameTarget(AccountState account,ulong market)
    {
        if(RenameColonies(account).LastOrDefault(claim=>claim.Station!.MarketId==market) is {} claim)return new(claim,null);
        foreach(var colony in RenameColonies(account).Reverse())
        {
            var station=colony.Station!;
            if(Megaship&&station.SiteServed&&station.SiteMarketId==market||!Megaship&&station.HubServed&&colony.Depot!.MarketId==market)return new(colony,null);
            if(colony.Facilities.FirstOrDefault(facility=>facility.BuiltMarketId==market&&facility.IsBuilt&&facility.FacilityServed&&Dockable(facility)
                ||facility.DepotServed&&facility.Depot!.MarketId==market) is {} found)
                return new(colony,found);
        }
        return null;
    }

    /// <summary>A finished facility a ship can dock at (<see cref="ColonyDepots.FacilityShape"/>: an Odyssey settlement, the only dockable class).</summary>
    internal static bool Dockable(NativeColonyFacility facility)=>ColonyDepots.FacilityShape(facility.TemplateId,facility.Planetary)?.Settlement==true;

    /// <summary>A rename text parameter as the player typed or picked it. Client 334925 hex-encodes the UTF-8 of prefix/postfix
    /// (TEST log 2026-11-17: "Ride" arrived as 52696465, "Dock" as 446F636B); a value that is not even-length hex or not valid UTF-8 is taken as is.</summary>
    internal static string? RenameText(IReadOnlyDictionary<string,string> query,string key)
    {
        if(!query.TryGetValue(key,out var raw)||raw.Length==0||raw.Length%2!=0||!raw.All(Uri.IsHexDigit))return raw;
        try{return new System.Text.UTF8Encoding(false,true).GetString(Convert.FromHexString(raw));}
        catch(System.Text.DecoderFallbackException){return raw;}
    }

    private static ulong? RenameMarketId(IReadOnlyDictionary<string,string> query)=>
        query.TryGetValue("marketId",out var text)&&ulong.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var id)&&id!=0?id:null;

    /// <summary>The offered parts of a port: both lists rotated by the port's id and its rename count, so the first suggestion (prefix[0] postfix[0])
    /// differs per port and after every rename; the current name is never the first suggestion.</summary>
    internal static (string[] Prefix,string[] Postfix) NameOptions(NativeColonyStation station)=>NameOptions(station.MarketId,station.GeneratedRenames,station.RenamedUnix,station.Name);

    /// <summary>The offered parts of any facility (<see cref="NameOptions(NativeColonyStation)"/>): rotated by its market id, its generated renames and its
    /// last rename.</summary>
    internal static (string[] Prefix,string[] Postfix) NameOptions(ulong market,int generated,long? renamedUnix,string current)
    {
        var turn=market+(ulong)generated*7+(ulong)(renamedUnix??0);
        var prefix=Rotate(NamePrefixes,(int)(turn%(ulong)NamePrefixes.Length));var postfix=Rotate(NamePostfixes,(int)(turn/31%(ulong)NamePostfixes.Length));
        if(string.Equals(prefix[0]+" "+postfix[0],current,StringComparison.OrdinalIgnoreCase))postfix=Rotate(postfix,1);
        return (prefix,postfix);
        static string[] Rotate(string[] values,int by)=>[..values.Skip(by),..values.Take(by)];
    }

    /// <summary>A custom name as stored: trimmed, inner runs of spaces collapsed. Null: not acceptable (<paramref name="code"/> says why).</summary>
    internal static string? CleanPortName(string? raw,out string code)
    {
        code=BadCharacters;
        if(raw is null)return null;
        var name=string.Join(' ',raw.Split(' ',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries));
        if(name.Length is <MinimumPortName or >MaximumPortName)return null;
        // Letters, digits, spaces and the three marks station names carry (apostrophe, hyphen, full stop); at least one letter. Nothing the documents,
        // the XML routes or the terminal would have to escape specially.
        if(!name.All(c=>char.IsLetterOrDigit(c)||c is ' ' or '\'' or '-' or '.')||!name.Any(char.IsLetter)||name.Any(char.IsSurrogate))return null;
        return name;
    }

    /// <summary>The target already carries <paramref name="name"/> (letter case ignored: a case-only change is not a rename the documents would show apart).</summary>
    private static bool SameName(RenameTarget target,string name)=>string.Equals(target.Name,name,StringComparison.OrdinalIgnoreCase);

    /// <summary>Another name of the system (its markets as the host serves them, the colony's port and other facilities, finished or being built: their
    /// planned names): the duplicate rule. The target's own markets (a facility's and its depot's, the port's and its sites') are not "another";
    /// <see cref="SameName"/> covers its current name. A construction site's served name carries its prefix ("... Construction Site: X") and a name cannot
    /// hold ':', so a site never collides; its facility's planned name does.</summary>
    private bool NameTaken(RenameTarget target,string name)
    {
        var claim=target.Claim;
        static bool Equal(string a,string b)=>string.Equals(a,b,StringComparison.OrdinalIgnoreCase);
        if(target.Facility is not null&&claim.Station is {} port&&Equal(port.Name,name))return true;
        if(claim.Facilities.Any(facility=>!ReferenceEquals(facility,target.Facility)&&Equal(facility.Name,name)))return true;
        try{return systems(claim.SystemAddress)?.Markets.Any(market=>!target.Owns(market.MarketId)&&Equal(market.Name,name))==true;}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){return false;}
    }

    /// <summary>Gives the target its new name: the ledger record, a later rename stamp (the system document's stamp takes it, so a client holding the old name
    /// refetches) and <see cref="Changed"/> (the host stages systemDataChanged after the commit). The construction site that stands for the target takes the
    /// name with it (its depot's <see cref="NativeColonyDepot.Name"/>, prefix kept, and stamp): a facility's depot while it is served (being built, or
    /// finished until it gives way), the port's hub depot (served as the build-period site, or as the hub with the depot switch).</summary>
    private void ApplyRename(RenameTarget target,string name,string source)
    {
        var before=target.Name;var now=Clock();
        static void Site(NativeColonyDepot depot,string name,bool planetary,bool served,long now)
        {
            depot.Name=SiteName(depot.Name,name,planetary);
            if(served)depot.RenamedUnix=Math.Max(now,Math.Max(depot.RenamedUnix??0,depot.CreatedUnix)+1);
        }
        if(target.Facility is {} facility)
        {
            facility.Name=name;
            Site(facility.Depot!,name,facility.Planetary,facility.DepotServed,now);
            // A facility's served stamp is its depot's departure until the first rename: the rename lies past it, so a copy fetched in the same second is
            // refetched. Unfinished: the depot carries the stamp (the record stays valid for an older build); the finished facility keeps the name.
            if(facility.IsBuilt)facility.RenamedUnix=Math.Max(now,Math.Max(facility.RenamedUnix??0,facility.DepotGoneUnix??0)+1);
        }
        else
        {
            // Past the publication too: a rename in the publication's second (its site's Created) still moves the document stamp.
            var port=target.Port!;port.Name=name;port.RenamedUnix=Math.Max(now,Math.Max(port.RenamedUnix??0,port.EstablishedUnix)+1);
            // The planned name (PortName) prefers the station's; the depot name only feeds the served site (and the depot hub) of the build period.
            Site(target.Claim.Depot!,name,false,port.SiteServed||port.HubServed,now);
        }
        Changed=target.Claim.SystemAddress;
        OfflineDiagnostics.Current?.Write("info","business.colonisation",target.Facility is null?"colonisation.port.renamed":"colonisation.facility.renamed",
            target.Facility is null?"The architect renamed the colony's primary port.":"The architect renamed a facility of the colony.",
            new Dictionary<string,string?>{["target"]=Number(target.Claim.SystemAddress),["market"]=Number(target.MarketId),["template"]=target.Facility?.TemplateId,
                ["from"]=before,["to"]=name,["source"]=source});
    }

    private NativeDataReply Rename(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        NativeProfileData.OwnCommander(account,query);
        var market=RenameMarketId(query);
        var target=market is {} id?GameRenameTarget(account,id):null;
        void Log(string outcome,string? name=null)=>OfflineDiagnostics.Current?.Write("info","business.colonisation","colonisation.rename",path[Prefix.Length..],new Dictionary<string,string?>
        {
            ["method"]=method,["marketId"]=market is {} value?Number(value):"",["freeform"]=query.GetValueOrDefault("freeform_rename"),["validate"]=query.GetValueOrDefault("validate"),
            ["prefix"]=query.GetValueOrDefault("prefix"),["postfix"]=query.GetValueOrDefault("postfix"),["outcome"]=outcome,["name"]=name,
            ["facility"]=target is {Facility:{} facility}?facility.TemplateId:null,
        });
        if(path==RenameOptions)
        {
            NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);
            // Not a facility of the architect's: a refusal the reader ignores (it only clears its lists on a failed request).
            if(target is not {} shown){Log("not-renamable");return RenameRefusal(404,NoPermission);}
            var (prefix,postfix)=NameOptions(shown.MarketId,shown.GeneratedRenames,shown.RenamedUnix,shown.Name);
            Log("options");
            return NativeDataReply.Json(new JsonObject
            {
                ["binomial_names"]=new JsonObject{["prefix"]=new JsonArray([..prefix.Select(value=>(JsonNode)value)]),["postfix"]=new JsonArray([..postfix.Select(value=>(JsonNode)value)])},
                ["rename_remaining"]=shown.Free?FreeGeneratedRenames:Math.Max(0,FreeGeneratedRenames-shown.GeneratedRenames),
                // A secondary facility: free, so its "rights" are owned and cost nothing (the custom tab is open, the purchase step answers 208).
                ["rename_rights"]=shown.Free?1:0,["rename_rights_cost"]=shown.Facility is null?RightsCost:0,
                ["immediate_rename_available"]=true,["expected_rename_timestamp"]=0,["refetch_after_tries"]=8,
            });
        }
        // Client 334925 sends the rights purchase as GET (TEST log 2026-11-17 16:14:29Z; owner: error when buying the rename).
        if(!(method is "POST" or "PUT"||(method=="GET"&&path==RenameRights)))throw new NativeDataException(405,"Invalid native method.");
        if(body.Length>MaximumBody)throw new NativeDataException(413,"The rename request is too large.");
        if(target is not {} chosen){Log("not-renamable");return RenameRefusal(403,NoPermission);}
        if(path==RenameRights)
        {
            var ledger=account.NativeArx;
            if(chosen.Free){Log("rights-owned");return NativeDataReply.Json(Balance(ledger.TotalBalance,0),208);}
            var port=chosen.Port!;
            // Any failed request reads as "purchasing rights failed"; nothing is charged.
            if(ledger.TotalBalance<RightsCost){Log("rights-unaffordable");return RenameRefusal(402,"InsufficientBalance");}
            ledger.TotalBalance-=RightsCost;port.RenameRights=true;
            Log("rights-bought");
            return NativeDataReply.Json(Balance(ledger.TotalBalance,RightsCost));
        }
        var validate=query.GetValueOrDefault("validate")=="1";
        string name;
        if(query.GetValueOrDefault("freeform_rename")=="1")
        {
            if(CleanPortName(RenameText(query,"prefix"),out var code) is not {} custom){Log(code);return RenameRefusal(406,code);}
            // The current name is a duplicate for the client (it has no code of its own).
            if(SameName(chosen,custom)||NameTaken(chosen,custom)){Log(Duplicate,custom);return RenameRefusal(406,Duplicate);}
            if(validate){Log("valid",custom);return NativeDataReply.Json(new JsonObject{["valid"]=true});}
            if(!chosen.Free){Log(RightsRequired,custom);return RenameRefusal(402,RightsRequired);}
            name=custom;
        }
        else
        {
            // A generated name: both parts must be ones this host offers (any pair of them; the client picks the indices).
            var prefix=RenameText(query,"prefix");var postfix=RenameText(query,"postfix");
            if(prefix is null||postfix is null||!NamePrefixes.Contains(prefix,StringComparer.Ordinal)||!NamePostfixes.Contains(postfix,StringComparer.Ordinal))
            {Log(NoBinomial);return RenameRefusal(404,NoBinomial);}
            name=prefix+" "+postfix;
            if(SameName(chosen,name)||NameTaken(chosen,name)){Log(Duplicate,name);return RenameRefusal(406,Duplicate);}
            if(!chosen.Free&&chosen.GeneratedRenames>=FreeGeneratedRenames){Log(NoMoreRenames,name);return RenameRefusal(403,NoMoreRenames);}
            if(validate){Log("valid",name);return NativeDataReply.Json(new JsonObject{["valid"]=true});}
            if(!chosen.Free)chosen.Port!.GeneratedRenames++;
        }
        // The system's document names the facility: it is rebuilt and the client is told (systemDataChanged), as for a hub that appeared.
        ApplyRename(chosen,name,"game");
        // Docked at a construction site: the name the document now serves for that market ("Planetary Construction Site: " + name).
        var served=ServedName(chosen,market!.Value);
        Log("renamed",served);
        return NativeDataReply.Json(new JsonObject{["new_market_name"]=served,["immediate"]=1});
    }

    /// <summary>The ARX result of the rights purchase in both shapes the client's balance readers take (0x2575B60: balance_remaining / balance_consumed;
    /// 0x257AD60, the store order's: balance.total_balance and a purchases map), every member guarded there.</summary>
    private static JsonObject Balance(int remaining,int consumed)=>new()
    {
        ["balance_remaining"]=remaining,["balance_consumed"]=consumed,
        ["balance"]=new JsonObject{["total_balance"]=remaining,["debit"]=consumed,["credit"]=0},["purchases"]=new JsonObject(),
    };

    /// <summary>The colony's finished secondary facilities in <paramref name="system"/> (the port's stock level, ColonyPortStock); 0 without a colony.</summary>
    internal int FinishedFacilities(AccountState account,ulong system)=>
        Enabled&&account.NativeColonisation.ForSystem(system) is {Established:true} claim?claim.Facilities.Count(facility=>facility.IsBuilt):0;

    // ---- the terminal's colony tab (TERMINAL-API.md section 17) --------------------------------------------------------------------------------------

    /// <summary>The terminal's refusal codes of a rename (TERMINAL-API.md 17).</summary>
    internal const string RenameNotFound="not_found",RenameRightsRequired="rights_required",RenameInvalid="name_invalid",RenameSame="name_same",RenameTaken="name_taken";

    /// <summary>One facility row of the terminal's colony tab. <see cref="Kind"/>: port, installation, settlement or hub. <see cref="Refusal"/>: why the
    /// rename button is not usable (<see cref="RenameRightsRequired"/>: the port without its rights), null when it is.</summary>
    internal sealed record ColonyFacilityRow(ulong MarketId,string Name,string Kind,bool Planetary,bool Finished,bool Served,bool Dockable,bool Free,long? RenamedUnix,string? Refusal);

    /// <summary>The facility kind for the terminal: the served class when the host can serve the template, else its catalogue prefix.</summary>
    internal static string FacilityClass(NativeColonyFacility facility)=>ColonyDepots.FacilityShape(facility.TemplateId,facility.Planetary)?.Kind switch
    {
        ColonyFacilityKind.OdysseySettlement=>"settlement",ColonyFacilityKind.HorizonsSettlement=>"hub",ColonyFacilityKind.Installation=>"installation",
        _=>facility.TemplateId.StartsWith("Horizon_Settlement_",StringComparison.Ordinal)?"hub":facility.TemplateId.StartsWith("Settlement_",StringComparison.Ordinal)?"settlement":"installation",
    };

    /// <summary>Every established colony of the commander with its rows: the primary port first, then the facilities in build order. Empty while the opt-in is off.</summary>
    internal IReadOnlyList<(NativeColonyClaim Claim,IReadOnlyList<ColonyFacilityRow> Rows)> ColonyFacilities(AccountState account)
    {
        if(!Enabled)return [];
        var colonies=new List<(NativeColonyClaim,IReadOnlyList<ColonyFacilityRow>)>();
        foreach(var claim in RenameColonies(account))
        {
            var port=claim.Station!;
            var rows=new List<ColonyFacilityRow>
            {
                // Every primary port this host builds is orbital (ColonyDepots.Shape); it is generated once its construction site gave way.
                new(port.MarketId,port.Name,"port",false,true,!port.SiteServed,true,port.RenameRights,port.RenamedUnix,port.RenameRights?null:RenameRightsRequired),
            };
            // Every facility, finished or being built (owner 2026-11-17: a construction site is renamed too; its site shows the name at once).
            foreach(var facility in claim.Facilities)
                rows.Add(new(facility.BuiltMarketId,facility.Name,FacilityClass(facility),facility.Planetary,facility.IsBuilt,facility.FacilityServed,Dockable(facility),true,
                    new RenameTarget(claim,facility).RenamedUnix,null));
            colonies.Add((claim,rows));
        }
        return colonies;
    }

    /// <summary>Forgets the system the last handled request changed (a terminal colony call starts with it, so an idempotent replay announces nothing).</summary>
    internal void ClearChanged()=>Changed=null;

    /// <summary>
    /// The terminal's rename (TERMINAL-API.md 17): any facility of the architect's colonies by its row's market id (a facility's finished market id, also
    /// while it is being built: its construction site takes the name at once, <see cref="ApplyRename"/>), a custom name by the port's rules
    /// (<see cref="CleanPortName"/>, <see cref="SameName"/>, <see cref="NameTaken"/>). POLICY (owner 2026-11-17): free and unlimited for every facility but the
    /// primary port; the port keeps its rules, so a custom name needs its rename rights (bought in the game; the terminal sells none). Returns null and the
    /// stored name, or a refusal code (<see cref="RenameNotFound"/> ...). <see cref="Changed"/> names the system on success.
    /// </summary>
    internal string? TerminalRename(AccountState account,ulong market,string? raw,out string? name)
    {
        Changed=null;name=null;
        if(!Enabled||market==0)return RenameNotFound;
        RenameTarget? found=null;
        foreach(var claim in RenameColonies(account).Reverse())
        {
            if(claim.Station!.MarketId==market){found=new(claim,null);break;}
            if(claim.Facilities.FirstOrDefault(facility=>facility.BuiltMarketId==market) is {} facility){found=new(claim,facility);break;}
        }
        if(found is not {} target)return RenameNotFound;
        if(!target.Free)return RenameRightsRequired;
        if(CleanPortName(raw,out _) is not {} custom)return RenameInvalid;
        if(SameName(target,custom))return RenameSame;
        if(NameTaken(target,custom))return RenameTaken;
        ApplyRename(target,custom,"terminal");
        name=custom;
        return null;
    }
}
