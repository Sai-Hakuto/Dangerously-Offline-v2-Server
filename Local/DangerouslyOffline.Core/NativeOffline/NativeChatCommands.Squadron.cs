namespace DangerouslyOffline.Core;

internal sealed partial class NativeChatCommands
{
    // The native write request and response formats are unknown. The offline chat command only
    // changes this account's active membership, served through the existing squadron reads.
    private static (string,string,string) Membership(AccountState account,string[] args,long now)
    {
        static (string,string,string) Refused(string message)=>(SquadronSubject,message,"refused");
        static (string,string,string) Changed(string message)=>(SquadronSubject,message+" Return to the main menu and re-enter to refresh the squadron panel.","changed");
        var profile=account.NativeProfile;
        var active=profile.Squadron;
        if(account.NativeFleetCarrier?.SquadronCarrier is not null)
            return Refused("Membership cannot change while a squadron carrier is attached.");
        if(args[0] is "leave" or "disband")
        {
            if(active is null)return Refused("You are not in a squadron.");
            if(args.Length!=2||!active.Tag.Equals(args[1],StringComparison.OrdinalIgnoreCase))
                return Refused("Confirm the current tag with /squadron leave "+active.Tag+".");
            if(active.PendingBankTransfer!=0)return Refused("Settle the pending bank transfer or use /squadron cancel first.");
            if(active.LocalFounder)
            {
                if(NativeSquadronBank.Balance(account)!=0)return Refused("Withdraw the local squadron bank balance before disbanding.");
                profile.Squadron=null;
                return Changed("Local squadron ["+active.Tag+"] disbanded."+(profile.ParkedSquadron is null?"":" Use /squadron restore to return to your imported squadron."));
            }
            if(args[0]=="disband")return Refused("Only a locally founded squadron can be disbanded. Use /squadron leave "+active.Tag+" to keep the imported squadron.");
            if(profile.ParkedSquadron is not null)return Refused("An imported membership is already parked.");
            profile.ParkedSquadron=active;
            profile.Squadron=null;
            return Changed("Left ["+active.Tag+"]. Its bank and membership are preserved. Use /squadron restore to return.");
        }
        if(active is not null)return Refused("Already a member of ["+active.Tag+"]. Leave it before changing membership.");
        if(args[0]=="restore")
        {
            if(args.Length!=1||profile.ParkedSquadron is not {} parked)return Refused("No matching membership to restore. Use /squadron restore without arguments.");
            profile.Squadron=parked;
            profile.ParkedSquadron=null;
            return Changed("Restored ["+parked.Tag+"] with its original bank.");
        }
        if(args.Length<3||args[1].Length!=4||!args[1].All(char.IsAsciiLetterOrDigit))
            return Refused("Usage: /squadron create TAG1 Squadron Name. Use four ASCII letters or digits for the tag.");
        var tag=args[1].ToUpperInvariant();
        var name=string.Join(' ',args[2..]);
        if(name.Length is <1 or >40||!name.Any(char.IsLetterOrDigit)||name.Any(c=>!char.IsLetterOrDigit(c)&&c is not (' ' or '-' or '\'' or '.')))
            return Refused("Use 1 to 40 characters for the name. Letters, digits, spaces, hyphens, periods and apostrophes are allowed.");
        if(profile.ParkedSquadron is {} previous&&(previous.Tag.Equals(tag,StringComparison.OrdinalIgnoreCase)||previous.Name.Equals(name,StringComparison.OrdinalIgnoreCase)))
            return Refused("That tag or name belongs to your saved membership. Use /squadron restore or choose another.");
        // Avoid reusing an id from a previous session when the client still has cached reads.
        uint id;
        do id=(uint)System.Security.Cryptography.RandomNumberGenerator.GetInt32(1,int.MaxValue);
        while(id==profile.ParkedSquadron?.Id);
        profile.Squadron=NativeSquadronFactory.Create(account,id,name,tag,now);
        return Changed("Founded "+name+" ["+tag+"]. You are the leader. The local bank starts at 0 CR.");
    }
}
