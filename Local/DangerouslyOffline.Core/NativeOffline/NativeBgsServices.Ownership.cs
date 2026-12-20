using System.Text.Json;
using System.Text.Json.Serialization;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

// A faction introduced by expansion can control a system or a market. In that case only, keep the
// local membership needed to resolve its identity without reintroducing displaced pack factions.
internal sealed record OwnerMember(string Name,double Influence,string Government,string Allegiance,string Ethos);
internal sealed record OwnerProjection(ulong Address,long Version,long Stamp,string? Controller,
    Dictionary<ulong,string> Markets,OwnerMember[]? Members);

[JsonSourceGenerationOptions(GenerationMode=JsonSourceGenerationMode.Metadata,DefaultIgnoreCondition=JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(OwnerProjection))]
internal partial class OwnerProjectionJson:JsonSerializerContext {}

internal sealed partial class NativeBgsServices
{
    internal const string RetainOwnersVariable="EDO_BGS_RETAIN_OWNERS";
    internal bool RetainOwners{get;init;}

    private OwnerProjection? Ownership(Snapshot current,ulong address)
    {
        if(!RetainOwners||current.Ownership is null||!current.Ownership.TryGetValue(Text(address),out var value)
           ||current.Invalid.Contains(address)||Excluded?.Invoke(address)==true)return null;
        try
        {
            var row=value.Deserialize(OwnerProjectionJson.Default.OwnerProjection);
            static bool Name(string? text)=>text is {Length:>0 and <=256};
            if(row is null||row.Address!=address||row.Version is <1 or >=long.MaxValue-1||row.Stamp<0
               ||row.Controller is not null&&!Name(row.Controller)||row.Markets is not {Count:<=1024}
               ||row.Markets.Any(x=>x.Key==0||!Name(x.Value))
               ||row.Members is {} m&&(m.Length is <1 or >32||m.Any(f=>f is null||!Name(f.Name)||f.Influence is <0 or >1
                   ||f.Ethos is null||f.Allegiance is null||f.Government is null)||m.DistinctBy(f=>f.Name).Count()!=m.Length))
                throw new InvalidDataException("Invalid stored BGS ownership.");
            return row;
        }
        catch(Exception error)when(error is JsonException or InvalidDataException or InvalidOperationException)
        {
            Report(address,Text(address),error);
            return null;
        }
    }

    private Dictionary<string,JsonElement>? RetainedOwnership(Work work,ulong[] evicted)
    {
        var prior=work.State.BgsOwnership;
        if(prior is null&&!RetainOwners)return null;
        Dictionary<string,JsonElement>? next=null;
        Dictionary<string,JsonElement> Edit()=>next??=new(prior??[],StringComparer.Ordinal);
        // A warm write supersedes its cold copy, even if the feature was switched off between visits.
        if(prior is not null)
            foreach(var address in work.Dirty)
                if(prior.ContainsKey(Text(address)))Edit().Remove(Text(address));
        if(RetainOwners)foreach(var address in evicted)
        {
            var state=work.Systems[address];
            if(Excluded?.Invoke(address)==true)continue;
            // Exact comparison also handles warm saves written before retention existed. A missing baseline
            // must never silently discard a conquest. The outer write reports the failure and can retry.
            if(Baseline(address) is not {} pack||BgsModel.Seed(pack,0) is not {} original)
                throw new InvalidDataException($"Cannot compare BGS ownership for system {address}.");
            var originalOwners=original.Assets.ToDictionary(a=>a.Market,a=>a.Owner);
            var markets=state.Assets.Where(a=>a.Owner.Length>0&&originalOwners.TryGetValue(a.Market,out var owner)&&a.Owner!=owner)
                .ToDictionary(a=>a.Market,a=>a.Owner);
            var controller=state.Controller.Length>0&&state.Controller!=original.Controller?state.Controller:null;
            // A marker for a resolved pack conflict prevents an old war from reappearing after a recapture.
            if(markets.Count==0&&controller is null&&original.Conflicts.Count==0)continue;
            var owners=markets.Values.ToHashSet(StringComparer.Ordinal);
            if(controller is not null)owners.Add(controller);
            var members=state.Factions.Any(f=>f.Added&&!f.Gone&&owners.Contains(f.Name))
                ?state.Factions.Where(f=>!f.Gone).Select(f=>new OwnerMember(f.Name,f.Influence,f.Government,f.Allegiance,f.Ethos)).ToArray()
                :null;
            var row=new OwnerProjection(address,state.Version+1,Math.Max(state.Stamp,Now),controller,markets,members);
            Edit()[Text(address)]=JsonSerializer.SerializeToElement(row,OwnerProjectionJson.Default.OwnerProjection);
        }
        return next is null?prior:next.Count==0?null:next;
    }

    private static void RestoreOwnership(BgsSystemState system,OwnerProjection row)
    {
        // Seed supplies current pack identities. Never restore an old conflict, its timers, queued effects or zone points.
        system.Conflicts.Clear();
        system.Timers.Clear();
        system.Version=row.Version;
        system.Stamp=row.Stamp;
        if(row.Members is {} members)
        {
            foreach(var f in system.Factions)
                if(!members.Any(m=>m.Name==f.Name)){f.Gone=true;f.Influence=0;}
            foreach(var member in members)
            {
                var f=system.Factions.FirstOrDefault(x=>x.Name==member.Name);
                if(f is null)
                {
                    if(system.Factions.Count>=32)continue;
                    system.Factions.Add(f=new BgsFaction{Name=member.Name,Government=member.Government,Allegiance=member.Allegiance,
                        Ethos=member.Ethos,Added=true});
                }
                f.Influence=f.Base=member.Influence;
            }
        }
        bool Present(string name)=>system.Factions.Any(f=>!f.Gone&&f.Name==name);
        if(row.Controller is {} controller&&Present(controller))system.Controller=controller;
        foreach(var asset in system.Assets)
            if(row.Markets.TryGetValue(asset.Market,out var owner)&&Present(owner))asset.Owner=owner;
    }
}
