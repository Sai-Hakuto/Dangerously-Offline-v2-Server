using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// The local squadron bank, credits only (MP-06 minimum): the balance that pays for a squadron carrier (NativeCarrierVendor, CARRIER-VENDOR.md
/// "Squadron carrier"). Commodities, microresources, ships, permission groups and the client's own deposit and withdraw routes are not modelled.
/// <para>EVIDENCE (client 334925): the squadron offer's buy computes finalCredits from the squadron component's balance and debits that
/// component on success (1EC2750, 1EADD10), so the squadron carrier is paid from the squadron's money, not the commander's. The squadron bank
/// document is GET squadron/bank/state {bank{walletBeginningBalance, accounts[{account_id, name, type, storage, ranks, commander_id}],
/// credits[{account_id, balance}], ...}} (captured, PROFILE-IMPORT.md); the client has no "credits_balance" literal (member/info's member of
/// that name is not what it reads), and the bank parser 3234E40 references "walletBeginningBalance". In the imported document
/// walletBeginningBalance equals the one credit account's balance.</para>
/// <para>POLICY: the balance starts at the imported general credit account's balance; it is served as that account's credits balance and as
/// walletBeginningBalance (both kept equal, as imported). It changes only by a squadron carrier purchase and by the offline Tool
/// (squadron-bank-deposit: the commander's own credits moved into the bank; nothing is granted). UNKNOWN: the request and reply shapes of
/// squadron/bank/deposit/credits and withdraw/credits (route literals in the client, never captured), so the in-game bank screen cannot move money.</para>
/// </summary>
internal static class NativeSquadronBank
{
    /// <summary>The squadron bank's credit balance, or null when the commander is in no (imported) squadron.</summary>
    internal static long? Balance(AccountState account)
    {
        if(account.NativeProfile?.Squadron is not {} squadron)return null;
        return squadron.BankCredits??Imported(squadron)??0;
    }

    /// <summary>Sets the balance (the caller validated it: 0 or more). No squadron: nothing to set.</summary>
    internal static void Set(AccountState account,long balance)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(balance);
        if(account.NativeProfile?.Squadron is {} squadron)squadron.BankCredits=balance;
    }

    /// <summary>The imported bank/state's credits balance of its first credit account (storage "credits", else the first row), or null.</summary>
    internal static long? Imported(NativeSquadronMembership squadron)
    {
        if(!squadron.Documents.TryGetValue("bankState",out var document)||document.ValueKind!=JsonValueKind.Object
            ||!document.TryGetProperty("bank",out var bank)||bank.ValueKind!=JsonValueKind.Object)return null;
        var account=CreditAccount(bank);
        if(!bank.TryGetProperty("credits",out var credits)||credits.ValueKind!=JsonValueKind.Array)return null;
        foreach(var row in credits.EnumerateArray())
        {
            if(row.ValueKind!=JsonValueKind.Object||!row.TryGetProperty("balance",out var value)||!value.TryGetInt64(out var balance))continue;
            if(account is null||row.TryGetProperty("account_id",out var id)&&id.TryGetUInt64(out var number)&&number==account)return Math.Max(0,balance);
        }
        return null;
    }

    /// <summary>bank.accounts[].account_id of the first account with storage "credits"; null when none says so.</summary>
    private static ulong? CreditAccount(JsonElement bank)
    {
        if(!bank.TryGetProperty("accounts",out var accounts)||accounts.ValueKind!=JsonValueKind.Array)return null;
        foreach(var account in accounts.EnumerateArray())
            if(account.ValueKind==JsonValueKind.Object&&account.TryGetProperty("storage",out var storage)&&storage.ValueKind==JsonValueKind.String
                &&storage.GetString()=="credits"&&account.TryGetProperty("account_id",out var id)&&id.TryGetUInt64(out var number))return number;
        return null;
    }

    /// <summary>
    /// GET squadron/bank/state: the local balance laid over the stored document (that credit account's balance and walletBeginningBalance) once it
    /// differs from the imported one; an untouched bank serves the imported document unchanged.
    /// </summary>
    internal static void Overlay(JsonNode reply,AccountState account)
    {
        if(account.NativeProfile?.Squadron is not {BankCredits:{} balance}||reply["bank"] is not JsonObject bank)return;
        var target=bank["accounts"] is JsonArray accounts?accounts.OfType<JsonObject>().Where(row=>row["storage"]?.GetValueKind()==JsonValueKind.String
            &&row["storage"]!.GetValue<string>()=="credits").Select(row=>row["account_id"]?.GetValueKind()==JsonValueKind.Number?row["account_id"]!.GetValue<ulong>():(ulong?)null)
            .FirstOrDefault():null;
        if(bank["credits"] is JsonArray credits)
            foreach(var row in credits.OfType<JsonObject>())
            {
                if(target is {} id&&(row["account_id"]?.GetValueKind()!=JsonValueKind.Number||row["account_id"]!.GetValue<ulong>()!=id))continue;
                row["balance"]=balance;
                break;
            }
        if(bank.ContainsKey("walletBeginningBalance"))bank["walletBeginningBalance"]=balance;
    }

    /// <summary>Largest single chat transfer (POLICY): the private credit bound.</summary>
    internal const long MaximumTransfer=NativeStationModel.MaximumCredits;

    /// <summary>
    /// /squadron deposit|withdraw (chat, NativeChatCommands): queues <paramref name="signed"/> credits (positive into the bank, negative out of
    /// it) on top of what is already queued. Nothing moves now.
    /// <para>Why queued (EVIDENCE, TEST-CHEATS.md "Why credits wait"): no reply the server sends on its own carries an absolute credit balance,
    /// and every purchase, station service and trade request carries the client's own finalCredits, which the server compares with its balance;
    /// a commander balance changed in flight makes every later purchase 409 (some refusals disconnect the client) until the client reloads the
    /// commander. The client reads the commander at load, on the way into the main menu and on Continue. So the transfer is applied at the first
    /// data call made from the main menu (<see cref="ApplyPending"/>), the same window the live credit grant uses.</para>
    /// Returns the queued total; refusals are InvalidDataException (no squadron; the queue would leave the commander's credits or the bank below 0
    /// or above the private bound at today's balances).
    /// </summary>
    internal static long Queue(AccountState account,long signed)
    {
        if(account.NativeProfile?.Squadron is not {} squadron||Balance(account) is not {} bank)
            throw new InvalidDataException("You are not in a squadron. The squadron bank needs one (an imported profile with a squadron).");
        if(signed==0||Math.Abs(signed)>MaximumTransfer)throw new InvalidDataException("The amount must be 1 to "+Text(MaximumTransfer)+".");
        var credits=account.NativeSave is {} save?NativeStationModel.Current(account).Snapshot.Credits:throw new InvalidDataException("No local commander is loaded.");
        var total=squadron.PendingBankTransfer+signed;
        if(Exceeds(credits,total,bank))throw new InvalidDataException("That would exceed the credit bound.");
        // Credits held for shipyard contracts (charged at the same main menu, after this transfer) are not free to deposit.
        var held=checked(NativeCarrierContractRules.Held(account)+NativePermitShop.Held(account));   // shipyard contracts and permit purchases queued for the main menu
        if(credits-held-total<0)throw new InvalidDataException("You have "+Text(credits)+(squadron.PendingBankTransfer>0?" ("+Text(squadron.PendingBankTransfer)+" already queued for the bank)":"")
            +(held>0?" ("+Text(held)+" held for shipyard contracts and permits)":"")+".");
        if(bank+total<0)throw new InvalidDataException("The squadron bank holds "+Text(bank)+(squadron.PendingBankTransfer<0?" ("+Text(-squadron.PendingBankTransfer)+" already queued for withdrawal)":"")+".");
        squadron.PendingBankTransfer=total;
        return total;
    }

    /// <summary>/squadron cancel: drops the queued transfer; returns what was queued (0 when nothing was).</summary>
    internal static long Cancel(AccountState account)
    {
        if(account.NativeProfile?.Squadron is not {} squadron)return 0;
        var queued=squadron.PendingBankTransfer;squadron.PendingBankTransfer=0;return queued;
    }

    /// <summary>
    /// Applies the queued transfer (the caller runs it only while no game session is selected: main menu or launch, see <see cref="Queue"/>):
    /// the commander's credits and the bank move in one commit, checked again at today's balances. Returns null when nothing was queued, else
    /// (applied, the queued amount, the reason when refused). A refused transfer is dropped (never retried), and nothing moves.
    /// </summary>
    internal static (bool Applied,long Amount,long Credits,long Bank,string? Reason)? ApplyPending(AccountState account)
    {
        if(account.NativeProfile?.Squadron is not {PendingBankTransfer:not 0 and var amount} squadron)return null;
        squadron.PendingBankTransfer=0;
        if(Balance(account) is not {} bank||account.NativeSave is null)return (false,amount,0,0,"no local commander or squadron");
        var save=NativeStationModel.Current(account);var credits=save.Snapshot.Credits;
        if(Exceeds(credits,amount,bank))return (false,amount,credits,bank,"the credit bound would be exceeded");
        if(credits-amount<0)return (false,amount,credits,bank,"you have only "+Text(credits));
        if(bank+amount<0)return (false,amount,credits,bank,"the squadron bank holds only "+Text(bank));
        try{NativeStationModel.Commit(account,save with{Snapshot=save.Snapshot with{Credits=credits-amount}});}
        catch(NativeDataException error){return (false,amount,credits,bank,error.Message);}
        Set(account,bank+amount);
        NativeWallet.Record(account,-amount,NativeWallet.Other,"squadron.bank",amount>0?"Перевод в банк эскадрильи":"Перевод из банка эскадрильи",transfer:true);
        OfflineDiagnostics.Current?.Write("info","business.squadron","squadron.bank.transfer","Queued squadron bank transfer applied at the main menu.",
            new Dictionary<string,string?>{["amount"]=amount.ToString(CultureInfo.InvariantCulture),["credits"]=(credits-amount).ToString(CultureInfo.InvariantCulture),
                ["bank"]=(bank+amount).ToString(CultureInfo.InvariantCulture)});
        return (true,amount,credits-amount,bank+amount,null);
    }

    /// <summary>
    /// True when moving <paramref name="total"/> (signed, into the bank) would take the commander above the private credit bound, or the bank
    /// above it while growing (a bank already above the bound, e.g. imported, may still be drawn down). Overflow-safe: every value is at most
    /// a few times the bound, far below the long range.
    /// </summary>
    private static bool Exceeds(long credits,long total,long bank)
        =>credits-total>NativeStationModel.MaximumCredits||total>0&&bank>MaximumTransfer-total;

    /// <summary>A credit amount as mails show it ("25,000,000,000 CR").</summary>
    internal static string Text(long value)=>value.ToString("#,0",CultureInfo.InvariantCulture)+" CR";

    /// <summary>
    /// A chat amount: digits with optional "," or "_" separators and an optional k, m or b suffix (thousand, million, billion; "25b"); null when
    /// not a positive whole number within <see cref="MaximumTransfer"/>.
    /// </summary>
    internal static long? ParseAmount(string text)
    {
        text=text.Replace(",","").Replace("_","").ToLowerInvariant();
        long scale=1;
        if(text.Length>1&&text[^1] is 'k' or 'm' or 'b'){scale=text[^1] switch{'k'=>1_000,'m'=>1_000_000,_=>1_000_000_000};text=text[..^1];}
        if(text.Length is 0 or >16||!text.All(char.IsAsciiDigit)||!long.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var value))return null;
        try{value=checked(value*scale);}catch(OverflowException){return null;}
        return value is >0 and <=MaximumTransfer?value:null;
    }

    /// <summary>
    /// The offline Tool's squadron-bank-deposit: moves <paramref name="amount"/> of the commander's own credits into the squadron bank (1 .. the
    /// commander's credits). Returns (commander credits after, bank after). Refusals are InvalidDataException; nothing changes then.
    /// </summary>
    internal static (long Credits,long Bank) Deposit(AccountState account,long amount)
    {
        if(amount<=0)throw new InvalidDataException("The deposit must be at least 1 credit.");
        if(Balance(account) is not {} bank)throw new InvalidDataException("This commander is not in a squadron (import a profile with a squadron first).");
        if(account.NativeSave is null)throw new InvalidDataException("This commander has no local save.");
        var save=NativeStationModel.Current(account);
        var held=checked(NativeCarrierContractRules.Held(account)+NativePermitShop.Held(account));   // shipyard contracts and permit purchases queued for the main menu
        if(save.Snapshot.Credits-held<amount)throw new InvalidDataException("The commander has only "+save.Snapshot.Credits.ToString(CultureInfo.InvariantCulture)+" credits"
            +(held>0?" ("+held.ToString(CultureInfo.InvariantCulture)+" held for shipyard contracts and permits)":"")+".");
        var credits=save.Snapshot.Credits-amount;var after=checked(bank+amount);
        NativeStationModel.Commit(account,save with{Snapshot=save.Snapshot with{Credits=credits}});
        Set(account,after);
        return (credits,after);
    }
}
