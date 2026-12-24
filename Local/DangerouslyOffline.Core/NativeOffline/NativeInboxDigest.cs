using System.Globalization;
using System.Text.RegularExpressions;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// The weekly report (POLICY, our own letter; docs/v2/INBOX.md): at a login the routine notices of past days are replaced by one letter a week, one line
/// a notice. Only a login folds: the client reads the whole inbox right after it, so a letter it already shows never disappears under its hands.
/// Routine: reputation changes, and the EDO payment, carrier route and carrier arrival notices once they were read (unread they may ask for a step, such as
/// a paused route, and NativeChatCommands.ServerMail still replaces them by newer ones). Every other letter stays as it is.
/// </summary>
internal static class NativeInboxDigest
{
    private const long Day=86400;
    private static readonly string[] Titles=
        [NativeChatCommands.PaymentSubject,NativeChatCommands.FinePaymentSubject,NativeCarrierManagement.RouteMailSubject,"Carrier arrived","Носитель прибыл"];
    // The body NativeReputationServices.BandMail writes (and the official server wrote).
    private static readonly Regex Standing=new(@"^\$MISSION_UTIL_FACTION_(UP|DOWN)_(\w+):#MinorFaction=([^$].*?):#CommanderName=",
        RegexOptions.CultureInvariant|RegexOptions.Singleline);

    /// <summary>Folds the notices older than today (UTC) in the caller's transaction. Returns how many letters were replaced. A login never fails for it.</summary>
    internal static int Fold(AccountState account,long now)
    {
        if(account.NativeSave is null)return 0;
        try
        {
            var save=NativeStationModel.Current(account);
            var (inbox,folded)=Fold(save.Inbox,now,NativeGameLanguage.Russian(account));
            if(folded>0)NativeStationModel.Commit(account,save with{Inbox=inbox});
            return folded;
        }
        catch(Exception error)when(error is NativeDataException or ArgumentException or InvalidOperationException or InvalidDataException or OverflowException)
        {
            OfflineDiagnostics.Current?.Write("warning","inbox","inbox.digest.failed","The weekly mail report could not be stored; the letters stay as they are.",exception:error);
            return 0;
        }
    }

    internal static (IReadOnlyList<NativeInboxMessage> Inbox,int Folded) Fold(IReadOnlyList<NativeInboxMessage> inbox,long now,bool russian)
    {
        var today=now/Day;
        var output=inbox.ToList();var folded=0;
        foreach(var week in inbox.Where(message=>message.Date/Day<today&&Line(message,russian) is not null).GroupBy(message=>Monday(message.Date)).ToArray())
        {
            var report=inbox.FirstOrDefault(message=>IsReport(message,russian)&&Monday(message.Date)==week.Key);
            var notices=week.OrderByDescending(message=>message.Date).ToArray();
            if(report is null&&notices.Length<2)continue; // one letter is no pile
            var lines=notices.Select(message=>Line(message,russian)!).ToList();
            if(report is not null) // stable: within a day the added notices come first
                lines=lines.Concat(report.Body.Split('\n').Skip(1)).OrderByDescending(line=>DayOf(line,week.Key,russian)).ToList();
            var body=russian?"Уведомления за неделю, сначала новые:":"Notices of the week, newest first:";
            foreach(var line in lines)
            {
                if(body.Length+1+line.Length>NativeInboxMessage.MaximumText)break; // the oldest lines give way
                body+="\n"+line;
            }
            var date=Math.Max(notices[0].Date,report?.Date??0);
            var letter=NativeInboxMessage.Create(output,date,0,Subject(week.Key,russian),body) with
            {
                From=NativeChatCommands.Sender,Read=notices.All(message=>message.Read)&&report?.Read!=false,
            };
            var gone=notices.Select(message=>message.Id).Append(report?.Id).ToHashSet();
            output.RemoveAll(message=>gone.Contains(message.Id));
            var place=output.FindIndex(message=>message.Date<=date); // the inbox is stored newest first
            output.Insert(place<0?output.Count:place,letter);
            folded+=notices.Length;
        }
        return (output,folded);
    }

    /// <summary>Unix day of the Monday that starts the week of a moment (1970-01-01 was a Thursday).</summary>
    private static long Monday(long date){var day=date/Day;return day-(day+3)%7;}
    private const string English="Weekly report: ",Russian="Сводка за неделю: ";
    // A report of the other language is not extended: the English game font has no Cyrillic, so each language keeps its own letter.
    private static bool IsReport(NativeInboxMessage message,bool russian)=>message.From==NativeChatCommands.Sender
        &&message.Subject.StartsWith(russian?Russian:English,StringComparison.Ordinal);
    private static long DayOf(string line,long monday,bool russian)
    {
        for(var day=6;day>=0;day--)if(line.StartsWith(Date(monday+day,russian)+": ",StringComparison.Ordinal))return day;
        return -1;
    }
    private static string Subject(long monday,bool russian)=>(russian?Russian:English)+Date(monday,russian)+" - "+Date(monday+6,russian);
    private static string Date(long day,bool russian)=>DateTimeOffset.FromUnixTimeSeconds(day*Day).ToString(russian?"dd.MM":"d MMM",CultureInfo.InvariantCulture);

    /// <summary>The report line of a routine notice; null for every other letter.</summary>
    private static string? Line(NativeInboxMessage message,bool russian)
    {
        if(message.MissionId is not (null or 0)||message.MessageType!=0||message.EmbargoDate!=0||message.OriginSystemAddress is not null)return null;
        string text;
        if(message.From.Length==0&&Standing.Match(message.Body) is {Success:true} change)
        {
            var (up,band,name)=(change.Groups[1].Value=="UP",change.Groups[2].Value,change.Groups[3].Value);
            text=russian?name+": репутация "+(up?"выросла":"упала")+" до \""+RussianBand(band)+"\"":name+": reputation "+(up?"up":"down")+" to "+band;
        }
        else if(message.Read&&message.From==NativeChatCommands.Sender&&Titles.Contains(message.Subject))
            text=message.Subject+": "+string.Join(" ",message.Body.Split('\n',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries));
        else return null;
        return Date(message.Date/Day,russian)+": "+text;
    }
    private static string RussianBand(string band)=>band switch
    {
        "Hostile"=>"Враждебная","Unfriendly"=>"Недружественная","Neutral"=>"Нейтральная","Cordial"=>"Приветливая","Friendly"=>"Дружественная","Allied"=>"Союзническая",
        _=>band,
    };
}
