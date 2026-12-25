using System.Globalization;
using System.Text;
using DangerouslyOffline.Client;
using static DangerouslyOffline.Core.NativeStationModel;

namespace DangerouslyOffline.Core;

/// <summary>
/// The custom engineering chat commands (docs/CUSTOM-ENGINEERING.md section 10; answered by inbox mail, plain English), Administrator accounts only: <c>/engineering list</c> and
/// <c>/engineering apply &lt;slot&gt; &lt;blueprint&gt; [grade]</c>. They exist because the client's workshop lists a blueprint only for a module tag it knows, and the anti-xeno weapons
/// are not offered one officially (section 10.2), while the client applies served module modifiers with no tag test (213BA70 -> 21341D0). A blueprint is given at the top of its grade:
/// no materials, no rank, no reputation (POLICY: an owner's test tool). It goes through the same checks as a craft (alive, docked, module fits, the roll must change the module) and the
/// standard commit, inside the chat dispatch's transaction. The client reloads the ship only at the next login, so the reply says to Save and Exit (the module's engineering is host-owned
/// across a stale save upload: <see cref="NativeModuleEngineering.Restore"/>).
/// </summary>
internal sealed partial class NativeEngineeringServices
{
    internal const string CommandSubject="Engineering";

    /// <summary>Words after "/engineering" (lower-case). Refusals are mail bodies; nothing is written before the last check passes.</summary>
    internal (string Subject,string Body,string Outcome) Command(AccountState account,string[] words)
    {
        if(account.Role!=AccountRoles.Administrator)return (CommandSubject,"The engineering commands are for server administrators.","denied");
        try
        {
            if(recipes.Get() is not {} catalogue)return (CommandSubject,"No engineering recipe catalogue is configured on this server.","off");
            return words switch
            {
                ["list"]=>List(account,catalogue),
                ["apply",var slot,var key]=>Apply(account,catalogue,slot,key,null),
                ["apply",var slot,var key,var grade]=>Apply(account,catalogue,slot,key,grade),
                _=>(CommandSubject,"Usage: /engineering list; /engineering apply <slot> <blueprint> [grade]. Slot names and blueprint keys are listed by /engineering list.","usage"),
            };
        }
        catch(NativeDataException error){return (CommandSubject,"Refused: "+error.Message,"refused");}
    }

    private static (string,string,string) List(AccountState account,NativeEngineeringCatalogue catalogue)
    {
        if(catalogue.PackBlueprints.Count==0)return (CommandSubject,"No custom engineering pack is loaded (EDO_ENGINEERING_PACK).","no-pack");
        var ship=CurrentShip(Current(account));
        var text=new StringBuilder("Pack blueprints that fit your current ship:\n");
        var found=false;
        foreach(var slot in ship.Modules)
        {
            if(slot.Module is not {Id:not 0} module)continue;
            var fits=catalogue.PackBlueprints.Values.Where(blueprint=>catalogue.Fits(catalogue.Recipes[blueprint.RecipeIds[0]],module.Name)).ToArray();
            if(fits.Length==0)continue;
            found=true;
            text.Append(slot.Name).Append(' ').Append(module.Name).Append(": ")
                .Append(string.Join(", ",fits.Select(blueprint=>blueprint.Key+" (grades 1-"+blueprint.RecipeIds.Count.ToString(CultureInfo.InvariantCulture)+")"))).Append('\n');
        }
        if(!found)return (CommandSubject,"No pack blueprint fits a module on your current ship.","none");
        text.Append("Apply one: /engineering apply <slot> <blueprint> [grade]");
        return (CommandSubject,text.ToString(),"list");
    }

    /// <summary>
    /// The module's load inside the maxima of the blueprint being given. A lower grade or another blueprint can shrink them, and a load above its maximum loses its rearm basis
    /// (<see cref="RearmBasis"/>: reported full, restock unpriced). Without a catalogue capacity the maxima are unknowable, so the apply is refused rather than risk that.
    /// </summary>
    private NativeModuleAmmo? FittedLoad(NativeModuleSnapshot module,NativeModuleEngineering engineering)
    {
        if(module.Ammo is not {} load)return null;
        var maximum=AmmoEntry(moduleStats?.Invoke(),module.Id,module.Name)?.Ammo
            ??throw new NativeDataException(409,"The module catalogue has no ammunition capacity for "+module.Name+", so this blueprint cannot be applied safely.");
        if(AmmoEngineered(module with{Engineering=engineering}))
            maximum=NativeEngineeringPack.EngineeredAmmo(maximum,engineering)??throw new NativeDataException(409,"The new ammunition capacity of "+module.Name+" cannot be computed.");
        return load with{Clip=Math.Min(load.Clip,maximum.Clip),Hopper=Math.Min(load.Hopper,maximum.Hopper)};
    }

    private (string,string,string) Apply(AccountState account,NativeEngineeringCatalogue catalogue,string slotWord,string key,string? gradeWord)
    {
        if(!catalogue.PackBlueprints.TryGetValue(key,out var blueprint))return (CommandSubject,"Unknown pack blueprint: "+key+". /engineering list shows the keys.","unknown");
        var grade=blueprint.RecipeIds.Count;
        if(gradeWord is not null&&(!int.TryParse(gradeWord,NumberStyles.None,CultureInfo.InvariantCulture,out grade)||grade<1||grade>blueprint.RecipeIds.Count))
            return (CommandSubject,"Grade must be 1 to "+blueprint.RecipeIds.Count.ToString(CultureInfo.InvariantCulture)+".","usage");
        NativeCombatServices.RequireAlive(account);
        var save=Current(account);
        RequireDockedAt(save,null);
        var ship=CurrentShip(save);
        // Chat words are lower-case, slot names are not (NativeChatCommands.Parse).
        var slot=ship.Modules.FirstOrDefault(value=>string.Equals(value.Name,slotWord,StringComparison.OrdinalIgnoreCase))??throw new NativeDataException(404,"Unknown slot "+slotWord+" on your current ship.");
        var module=slot.Module??throw new NativeDataException(409,"The slot "+slot.Name+" is empty.");
        if(module.Engineering?.IsMerc==true)throw new NativeDataException(409,"Factory Merc Gear modifiers are locked.");
        var recipe=catalogue.Recipes[blueprint.RecipeIds[grade-1]];
        if(module.Id==0||!catalogue.Fits(recipe,module.Name))throw new NativeDataException(409,"That blueprint does not fit the module in "+slot.Name+".");
        // The top of the grade: value = min + (max - min) x 1. Experimental rows are dropped, as a craft with overwrite drops them.
        var modifiers=recipe.Modifiers.Select(range=>new NativeModuleModifier(range.Name,range.Max,1)).ToList();
        if(module.Engineering is {} current&&current.Modifiers.SequenceEqual(modifiers))throw new NativeDataException(409,"This would not change the module.");
        var engineering=new NativeModuleEngineering{RecipeId=recipe.Id,EngineerId=blueprint.Engineers[0],RecipeName=recipe.Name,RecipeLevel=recipe.Level,
            RecipeVersion=recipe.Version,CraftCount=(uint)RollProgress.Length,Progress=RollProgress[^1],Modifiers=modifiers};
        CommitModule(account,save,ship,slot.Name,module with{Engineering=engineering,Ammo=FittedLoad(module,engineering)},save.Materials);
        var rows=string.Join(", ",modifiers.Select(row=>row.Name.StartsWith(NativeEngineeringPack.SpecialPrefix,StringComparison.Ordinal)?row.Name
            :row.Name.Replace("mod_weapon_","").Replace("mod_","")+" "+(row.Value>=0?"+":"")+(row.Value*100).ToString("0.#",CultureInfo.InvariantCulture)+"%"));
        return (CommandSubject,"Applied "+blueprint.Key+" grade "+grade.ToString(CultureInfo.InvariantCulture)+" to "+slot.Name+" ("+module.Name+"): "+rows+".\nNow Save and Exit to the main menu and Continue, before you open Outfitting: "
            +"the game shows the new modifiers only after it reloads your ship. Rearm at the station to fill the bigger clip and reserve.","applied");
    }
}
