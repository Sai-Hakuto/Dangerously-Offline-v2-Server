using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>Operation completion rewards stored on the account until they are paid (<see cref="NativeOperationRewards"/>). Null in older state
/// files and until the first completion; omitted while null.</summary>
public sealed class NativeOperationLedger
{
    /// <summary>Completed operations whose reward is not paid yet (the commander has not returned to the main game), oldest first.</summary>
    public List<NativeOperationReward> Pending{get;set;}=[];
    /// <summary>Tokens of the last paid rewards (a reward is never stored or paid twice), oldest first.</summary>
    public List<string> Paid{get;set;}=[];

    internal static bool Valid(NativeOperationLedger? ledger)=>ledger is null||ledger.Pending is {} pending&&ledger.Paid is {} paid
        &&pending.Count<=NativeOperationRewards.MaximumPending&&paid.Count<=NativeOperationRewards.MaximumPaid
        &&pending.All(row=>row is not null&&Token(row.Token)&&row.Template is {Length:>0 and <=NativeOperationRewards.MaximumTemplateChars}
            &&row.Reward is {Length:>0 and <=NativeOperationRewards.MaximumRewardChars}&&row.CompletedUnix>=0)
        &&paid.All(Token)&&pending.Select(row=>row.Token).Concat(paid).Distinct(StringComparer.Ordinal).Count()==pending.Count+paid.Count;
    private static bool Token(string? value)=>value is {Length:32}&&value.All(char.IsAsciiHexDigitLower);
}

/// <summary>One completed operation's reward: the recorded RPC114 JSON without the balance (creditsDelta, mercCoinsDelta, microresources ...).</summary>
public sealed class NativeOperationReward
{
    public string Token{get;set;}="";
    public uint OperationId{get;set;}
    public string Template{get;set;}="";
    public string Reward{get;set;}="";
    public long CompletedUnix{get;set;}
}

/// <summary>
/// Pays operation completion rewards (OPERATIONS.md section 8b "Rewards"). EVIDENCE (1 of 1, an official completed run): the RPC114 reward named
/// creditsDelta 4,000,000, mercCoinsDelta 31 and 11 microresources {creditreplacement 0, awarded n, grade g}; the first GET commander/savegame
/// after the return (login gameMode=solo) already held all of it, before the client wrote any save:
/// <list type="bullet">
/// <item>credits +3,000,000 = creditsDelta less the two paid crew members' wages, floor(4,000,000 x 0.13) and floor(4,000,000 x 0.12), which
/// their totalWages grew by (the voucher rule, <see cref="NativeProfileImport.Voucher"/>; no squadron boost). RPC114 "credits" was already
/// that net balance.</item>
/// <item>commander mercCoins 0 -> 31 (mercCoinsDelta).</item>
/// <item>the ship locker: every microresource id grew by exactly its "awarded" (no perk factor; components, items and data). The ship-material
/// inventory did not change.</item>
/// </list>
/// POLICY: the save is not written inside an operation, so the reward is stored on the account at the completion (<see cref="Store"/>) and paid
/// in the first data call once the commander is out of the operation (<see cref="Pay"/>, at the latest in the login back), once per token, in
/// the same transaction that removes it; a refused payment (credit bound, no save) stays stored and is tried again with the next call.
/// </summary>
internal static class NativeOperationRewards
{
    internal const int MaximumPending=8,MaximumPaid=16,MaximumTemplateChars=64,MaximumRewardChars=8192;
    internal const string WalletSource="operation.reward";

    /// <summary>The parsed reward: gross credits, merc coins, the microresources (id, awarded) and how many named a credit replacement.</summary>
    internal sealed record Parsed(long Credits,long MercCoins,IReadOnlyList<(uint Id,int Quantity)> Items,int Replacements);

    /// <summary>The reward after crew wages: each share takes floor(share x gross) (the voucher rule).</summary>
    internal static long Net(long gross,IReadOnlyList<decimal> shares)
        =>gross<=0?gross:gross-shares.Aggregate(0L,(sum,share)=>checked(sum+(long)decimal.Truncate(gross*share)));

    internal static Parsed Parse(string reward)
    {
        if(reward.Length is 0 or >MaximumRewardChars)throw new InvalidDataException("Invalid operation reward length.");
        if(JsonNode.Parse(reward) is not JsonObject root)throw new InvalidDataException("The operation reward is not a JSON object.");
        static long Amount(JsonObject root,string name)=>root[name] switch
        {
            null=>0,
            JsonValue value when value.TryGetValue<long>(out var amount)&&amount is >=0 and <=NativeStationModel.MaximumCredits=>amount,
            _=>throw new InvalidDataException("Invalid operation reward field: "+name),
        };
        var items=new List<(uint,int)>();var replacements=0;
        if(root["microresources"] is JsonObject resources)
            foreach(var (key,node) in resources)
            {
                if(!uint.TryParse(key,NumberStyles.None,CultureInfo.InvariantCulture,out var id)||id==0||node is not JsonObject row
                    ||row["awarded"] is not JsonValue awarded||!awarded.TryGetValue<int>(out var quantity)||quantity is <0 or >NativeOnFootLocker.MaximumStack)
                    throw new InvalidDataException("Invalid operation reward microresource.");
                if(row["creditreplacement"] is JsonValue replacement&&replacement.TryGetValue<long>(out var credits)&&credits!=0)replacements++;
                if(quantity>0)items.Add((id,quantity));
            }
        else if(root["microresources"] is not null)throw new InvalidDataException("Invalid operation reward microresources.");
        return new(Amount(root,"creditsDelta"),Math.Min(Amount(root,"mercCoinsDelta"),NativeMercCoinPolicy.MaximumBalance),items,replacements);
    }

    /// <summary>Stores a completion reward on the account unless its token is already there (stored or paid). Returns whether it was added.</summary>
    internal static bool Store(AccountState account,NativeOperationReward reward)
    {
        var ledger=account.NativeOperations;
        if(ledger is not null&&(ledger.Paid.Contains(reward.Token,StringComparer.Ordinal)||ledger.Pending.Any(row=>row.Token==reward.Token)))return false;
        ledger=account.NativeOperations??=new();
        if(ledger.Pending.Count>=MaximumPending)
        {
            Log("warning","operations.reward.dropped","Too many unpaid operation rewards; the oldest is dropped.",ledger.Pending[0]);
            ledger.Pending.RemoveAt(0);
        }
        ledger.Pending.Add(UnknownMembers.Carry(reward,new NativeOperationReward{Token=reward.Token,OperationId=reward.OperationId,Template=reward.Template,Reward=reward.Reward,CompletedUnix=reward.CompletedUnix}));
        Log("info","operations.reward.stored","Operation reward stored on the account until the return.",reward);
        return true;
    }

    /// <summary>Pays every stored reward the save accepts (oldest first); the rest stay stored. <paramref name="nowUnix"/>: the payment time (the
    /// merc coin week; default the wall clock).</summary>
    internal static void Pay(AccountState account,long? nowUnix=null)
    {
        if(account.NativeOperations is not {Pending.Count:>0} ledger)return;
        var now=nowUnix??DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach(var reward in ledger.Pending.ToArray())
        {
            Parsed parsed;
            try{parsed=Parse(reward.Reward);}
            catch(Exception error)when(error is InvalidDataException or JsonException)
            {
                // A reward that can never be read is not kept forever (the pack is validated at load; this guards an edited state file).
                Log("error","operations.reward.invalid","An unreadable operation reward was removed unpaid.",reward,("error",error.Message));
                ledger.Pending.Remove(reward);continue;
            }
            // Every check runs before anything is assigned: a refusal leaves the account as it was. The assignment step itself is not caught (a
            // throw there fails the whole transaction, so nothing is written), never a half payment.
            Action assign;
            try{assign=Prepare(account,parsed,reward,now);}
            catch(Exception error)when(error is NativeDataException or OverflowException or InvalidDataException)
            {
                Log("warning","operations.reward.refused","The save refused the operation reward; it stays stored and is tried again.",reward,("error",error.Message));
                continue;
            }
            assign();
            ledger.Pending.Remove(reward);ledger.Paid.Add(reward.Token);
            if(ledger.Paid.Count>MaximumPaid)ledger.Paid.RemoveRange(0,ledger.Paid.Count-MaximumPaid);
        }
    }

    /// <summary>Builds and validates the paid save and ship locker; returns the step that assigns them (nothing is assigned here).</summary>
    private static Action Prepare(AccountState account,Parsed parsed,NativeOperationReward reward,long nowUnix)
    {
        var save=NativeStationModel.Current(account);
        var settlement=NativeProfileImport.Voucher(account,parsed.Credits);
        // The reward's coins are an earning under the official caps (NativeMercCoinPolicy.Earn, decision D64), counted in the week it is paid.
        var (next,_)=NativeMercCoinPolicy.Earn(account,save with{Snapshot=save.Snapshot with{Credits=checked(save.Snapshot.Credits+settlement.Credited)}},
            parsed.MercCoins,nowUnix);
        var locker=NativeOnFootLocker.Locker(account);var lockerChanged=false;var unknown=0;var capped=0;
        List<NativeMaterialStack>? held=null;
        foreach(var (id,quantity) in parsed.Items)
        {
            if(NativeOnFootLocker.ListOf(id) is {} list)
            {
                if(NativeOnFootLocker.Add(locker,list,id,quantity)<quantity)capped++;
                lockerChanged=true;continue;
            }
            // A ship material (none in the captured reward, which named on-foot ids only) goes to the save's materials, capped at its capacity.
            var rows=NativeMicroresourceServices.Rows(next.Materials,BundledData.NativeMaterials).ToList();
            var index=rows.FindIndex(row=>row.Id==id);
            if(index<0){unknown++;continue;}
            held??=next.Materials.ToList();
            var row=rows[index];var total=Math.Min(row.Capacity,row.Quantity+quantity);
            if(total-row.Quantity<quantity)capped++;
            var own=held.FindIndex(stack=>stack.Id==id);
            if(own>=0)held[own]=held[own] with{Quantity=total};else held.Add(row with{Quantity=total});
            next=next with{Materials=held.ToArray()};
        }
        var validated=lockerChanged?NativeOnFootLocker.Validate(account,locker):default;
        var (paid,inventory)=NativeStationModel.Validate(account,next);
        // The crew totals grow by checked additions: checked here, so the assignment step cannot fail on them.
        foreach(var wage in settlement.Wages)_=checked(wage.Member.TotalWages+wage.Amount);
        return ()=>
        {
            account.NativeSave=paid;account.Commander=inventory;
            if(lockerChanged)NativeOnFootLocker.Assign(account,validated);
            NativeWallet.Record(account,parsed.Credits,NativeWallet.Mission,WalletSource,"Награда за операцию"); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
            NativeProfileImport.Pay(account,settlement);
            NativeCommanderStatistics.MercCoinsEarned(account,paid.MercCoins-save.MercCoins);   // 337337 commander/stats: the coins actually credited
            Log("info","operations.reward.applied","Operation reward paid into the save.",reward,
                ("creditsDelta",parsed.Credits.ToString(CultureInfo.InvariantCulture)),("credited",settlement.Credited.ToString(CultureInfo.InvariantCulture)),
                ("crewWages",(parsed.Credits-settlement.Credited).ToString(CultureInfo.InvariantCulture)),("mercCoins",parsed.MercCoins.ToString(CultureInfo.InvariantCulture)),
                ("microresources",parsed.Items.Count.ToString(CultureInfo.InvariantCulture)),("unknown",unknown.ToString(CultureInfo.InvariantCulture)),
                ("capped",capped.ToString(CultureInfo.InvariantCulture)),("creditReplacements",parsed.Replacements.ToString(CultureInfo.InvariantCulture)));
        };
    }

    private static void Log(string level,string name,string message,NativeOperationReward reward,params (string Key,string Value)[] extra)
    {
        var fields=new Dictionary<string,string?>{["template"]=reward.Template,["operation"]=reward.OperationId.ToString(CultureInfo.InvariantCulture)};
        foreach(var (key,value) in extra)fields[key]=value;
        OfflineDiagnostics.Current?.Write(level,"business.operations",name,message,fields);
    }
}
