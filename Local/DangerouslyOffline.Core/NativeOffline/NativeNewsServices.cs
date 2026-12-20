using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// Station "Local News" (GET starport/news), GalNet (GET news/global) and GalNet audio (GET media/audio), stable host only
/// (NEWS-STATS.md sections 1, 2 and 5). Stories come only from the world-event log (WorldEventLog: BGS, community goals, the owned carrier,
/// engineer unlocks, Powerplay; written by NativeNewsStories in English or Russian by the request's language) plus an authorable feed file
/// (edo-news/1, env EDO_NEWS_FEED, a launcher test opt-in). The one direct state read is the per-faction status block of Local News
/// (NewsSummaryFactionStateTitle), the captured official mirror of the system's current BGS state, not a story.
/// <para>Local news, EVIDENCE (233 official replies): <c>data/news/item</c> with <c>date</c> ("31 OCT 3312"), <c>type</c>, optional
/// <c>substColon</c>/<c>sticky</c>/<c>authored</c>/<c>ugc</c>, and <c>params/item</c> rows of <c>key</c>, <c>value</c>, <c>type</c>, optional
/// <c>translate</c>. The reader FUN_141e3b360 (RVA 0x1E3B360) builds <c>$newsfeed_&lt;type&gt;</c> plus <c>:#key=value</c> pairs and hex-decodes
/// a <c>string</c> value of even length made only of 0-9/A-F (uppercase); free text is therefore always sent as uppercase hex UTF-8 (as
/// official sends system, faction and commander names), and <c>$token;</c> lists stay plain.</para>
/// <para>GalNet, EVIDENCE (284 official replies): <c>data/news/item</c> of date (unix midnight), uid (24 lowercase hex), news, news_short
/// (a prefix of news), title (all three lowercase hex UTF-8), quotes, powers, images, hyperlinks, media_available, tts_last_modified, and
/// <c>mainmenu</c>=1 on every item when the request has mainMenu=1. The reader FUN_144107200 creates the article's audio entry only when
/// media_available lists a file (FUN_144108920 rebuilds it as gnaudio/&lt;language&gt;/&lt;name&gt;); the player then fetches
/// media/audio?file=...&amp;type=GNAUDIO&amp;raw=1 and plays the bytes as a Wwise external source with codec id 4 (Vorbis; FUN_144108f70).
/// The client has no text-to-speech engine: official audio is a pre-rendered Wwise Vorbis .wem per article. A feed article may ship its
/// own .wem; generated articles have none (empty media_available, so no play button).</para>
/// </summary>
internal sealed class NativeNewsServices
{
    internal const string LocalPath="/2.0/elite/starport/news",GalnetPath="/2.0/elite/news/global",AudioPath="/2.0/elite/media/audio";
    internal const string FeedVariable="EDO_NEWS_FEED",Format="edo-news/1";
    internal const int MaximumGalnet=10,MaximumGenerated=8,MaximumFeedBytes=1<<20,MaximumAudioBytes=16<<20,MaximumFeedItems=256;
    /// <summary>Captured GalNet image names (the images field is "left,right"; official fills one slot).</summary>
    internal static readonly IReadOnlyList<string> Images=["NewsImageStation","NewsImageAnacondaMKII","NewsImage_fleetcarriers1","NewsImage_fleetcarriers3",
        "NewsImageWar","NewsImageCoriolisGasGiantSunrise","CommunityNewsFeed_9","CommunityNewsFeed_23"];
    private static readonly string[] Months=["JAN","FEB","MAR","APR","MAY","JUN","JUL","AUG","SEP","OCT","NOV","DEC"];

    private readonly string? feedPath;
    private readonly Func<long> clock;
    /// <summary>The system as served (BGS overlay applied), or null when no pack knows it.</summary>
    internal Func<ulong,SystemEconomy?> System{get;init;}=_=>null;
    internal Func<IReadOnlyList<BgsSystemView>> Simulated{get;init;}=()=>[];
    internal Func<ulong,string?> SystemName{get;init;}=_=>null;
    internal Func<ulong,ulong,string?> MarketName{get;init;}=(_,_)=>null;
    /// <summary>The next NPC carrier arrivals and departures of a system as one short item (NativeNpcCarriers.NewsSchedule; system, now, Russian); null: none.</summary>
    internal Func<ulong,long,bool,(string Title,string Text)?> CarrierSchedule{get;init;}=(_,_,_)=>null;
    private (string Path,DateTime Stamp,long Length,NewsFeed Feed)? cached;

    internal NativeNewsServices(string? feedPath,Func<long> clock){this.feedPath=string.IsNullOrWhiteSpace(feedPath)?null:feedPath;this.clock=clock;}
    internal static string? FeedFromEnvironment()=>Environment.GetEnvironmentVariable(FeedVariable);

    /// <param name="events">The world-event log of this transaction (read only for the two news routes); null = none.</param>
    /// <param name="audience">Faction wars (S3 P7): the GalNet audience of this commander (null: no faction-war story is shown, as with the switch off).</param>
    internal NativeDataReply? Handle(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body,Func<IReadOnlyList<WorldEvent>>? events=null,
        Func<NativeNewsStories.FactionWarAudience?>? audience=null)
    {
        if(path is not(LocalPath or GalnetPath or AudioPath))return null;
        NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);NativeProfileData.OwnCommander(account,query);
        var now=clock();
        var language=NativeNewsLanguage.Audience(query.GetValueOrDefault("language"));
        return path switch
        {
            LocalPath=>Xml(Local(account,Address(query),now,language,SafeEvents(events))),
            GalnetPath=>Xml(Galnet(account,now,query.GetValueOrDefault("mainMenu")=="1",language,SafeEvents(events),SafeAudience(audience))),
            _=>Audio(query,now),
        };
    }
    private static IReadOnlyList<WorldEvent> SafeEvents(Func<IReadOnlyList<WorldEvent>>? events)
    {
        try{return events?.Invoke()??[];}
        catch(Exception error)when(error is not OutOfMemoryException){Failed("events",error);return [];}
    }
    private static NativeNewsStories.FactionWarAudience? SafeAudience(Func<NativeNewsStories.FactionWarAudience?>? audience)
    {
        try{return audience?.Invoke();}
        catch(Exception error)when(error is not OutOfMemoryException){Failed("factionwars",error);return null;}
    }
    private NativeNewsStories.Names Names=>new(NameOf,MarketOf);
    private static ulong Address(IReadOnlyDictionary<string,string> query)
        =>ulong.TryParse(NativeProfileData.Field(query,"systemAddr"),NumberStyles.None,CultureInfo.InvariantCulture,out var address)?address:throw new NativeDataException(400,"Invalid system address.");
    private static NativeDataReply Xml(XElement root)=>new(200,"<?xml version=\"1.0\" encoding=\"utf-8\"?>\n"+root.ToString(SaveOptions.DisableFormatting));

    // ------------------------------------------------------------------ local news (starport/news)

    internal XElement Local(AccountState account,ulong system,long now,string language="en",IReadOnlyList<WorldEvent>? events=null)
    {
        language=NativeNewsLanguage.Normalize(language);
        var news=new XElement("news");var date=GameDate(now);
        var feed=Feed();
        foreach(var item in feed.Local.Where(item=>item.Visible(now)&&(item.Systems.Count==0||item.Systems.Contains(system))).OrderByDescending(item=>item.Sticky).ThenByDescending(item=>item.From))
        {
            var shown=Presentation(item,language,false);
            news.Add(Custom(item.From>0?GameDate(item.From):date,shown.Title,shown.Text,item.Sticky));
        }
        // Stories of this system from the world-event log (goals, conflicts, factions, carriers, engineer workshops) and the goals elsewhere.
        foreach(var story in NativeNewsStories.Local(events??[],account.Id,system,now,NativeNewsStories.Russian(language),Names))
            news.Add(Custom(GameDate(story.Time),story.Title,story.Text,story.Sticky));
        // POLICY (NPC-CARRIERS.md): the next NPC carrier arrivals and departures of this system, at most 3 (none: no item).
        try{if(CarrierSchedule(system,now,NativeNewsStories.Russian(language)) is {} schedule)news.Add(Custom(date,schedule.Title,schedule.Text,false));}
        catch(Exception error)when(error is not OutOfMemoryException){Failed("carriers",error);}
        foreach(var summary in FactionSummaries(system,date,language=="ru"))news.Add(summary);
        return new XElement("data",news);
    }
    /// <summary>An authored story item, as official sends its squadron and colonisation items (type custom, authored 1, translate 1).</summary>
    internal static XElement Custom(string date,string title,string text,bool sticky)=>new("item",new XElement("date",date),new XElement("type","custom"),
        new XElement("substColon",0),new XElement("params",Param("title",UpperHex(LocalText(title,200)),translate:true),Param("text",UpperHex(LocalText(text,4000)),translate:true)),
        new XElement("authored",1),sticky?new XElement("sticky",1):null);
    private static XElement Param(string key,string value,string type="string",bool translate=false)=>new("item",new XElement("key",key),new XElement("value",value),
        new XElement("type",type),translate?new XElement("translate",1):null);

    /// <summary>
    /// One NewsSummaryFactionStateTitle item per faction present (captured token grammar; NEWS-STATS.md 1.3): influence with one decimal,
    /// happiness (POLICY: band 2, happiness is not modelled), the faction's conflicts in every simulated system, then its other states.
    /// </summary>
    internal IReadOnlyList<XElement> FactionSummaries(ulong address,string date,bool russian=false)
    {
        SystemEconomy? system;
        try{system=System(address);}
        catch(Exception error)when(error is not OutOfMemoryException){Failed("system",error);return [];}
        if(system is null)return [];
        IReadOnlyList<BgsSystemView> simulated;
        try{simulated=Simulated();}
        catch(Exception error)when(error is not OutOfMemoryException){Failed("bgs",error);simulated=[];}
        var output=new List<XElement>();
        foreach(var faction in system.Factions.Where(value=>value.Influence is >0).OrderByDescending(value=>value.Influence))
        {
            var list=new StringBuilder();
            list.Append("$newsfeed_NewsSummaryHeadlines:#Influence=").Append(Math.Round(faction.Influence!.Value*100,1).ToString("0.#",CultureInfo.InvariantCulture))
                .Append(":#Happiness=$Faction_HappinessBand2;;");
            foreach(var view in simulated)
                foreach(var conflict in view.Conflicts.Where(value=>value.A==faction.Name||value.B==faction.Name))
                    list.Append(Conflict(view.Address,conflict,faction.Name,russian));
            foreach(var (phase,states) in new[]{("Active",faction.ActiveStates),("Pending",faction.PendingStates),("CoolDown",faction.RecoveringStates)})
                foreach(var state in states.Select(MarketModel.NormalizeState).Distinct())
                {
                    if(state is "" or "none" or BgsModel.War or BgsModel.CivilWar or BgsModel.Election or BgsModel.Retreat)continue;
                    list.Append("$newsfeed_NewsSummary").Append(char.ToUpperInvariant(state[0])).Append(state[1..]).Append(phase);
                    if(state==BgsModel.Expansion)list.Append(":#FromSystem=").Append(ListText(NativeNewsLanguage.Name(system.Name,russian)));
                    else if(state=="investment")list.Append(":#System=").Append(ListText(NativeNewsLanguage.Name(system.Name,russian)));
                    list.Append(';');
                }
            output.Add(new XElement("item",new XElement("type","NewsSummaryFactionStateTitle"),new XElement("substColon",0),new XElement("date",date),new XElement("sticky",0),
                new XElement("params",Param("system",UpperHex(NativeNewsLanguage.Name(system.Name,russian))),Param("factionName",UpperHex(NativeNewsLanguage.Name(faction.Name,russian))),Param("list",list.ToString()))));
        }
        return output;
    }
    private string Conflict(ulong system,BgsConflictView conflict,string faction,bool russian)
    {
        var ours=conflict.A==faction;
        var other=ours?conflict.B:conflict.A;
        var stake=ours?conflict.StakeA:conflict.StakeB;var theirs=ours?conflict.StakeB:conflict.StakeA;
        var where=ListText(NativeNewsLanguage.Name(NameOf(system)??"",russian));var against=ListText(NativeNewsLanguage.Name(other,russian));
        string? Asset(ulong market)=>market==0?null:MarketOf(system,market) is {Length:>0} name?ListText(NativeNewsLanguage.Name(name,russian)):null;
        var text=new StringBuilder("<br>$newsfeed_NewsSummary").Append(conflict.Type);
        switch(conflict.Status)
        {
            case BgsModel.Pending:
            case BgsModel.Active:
                text.Append(conflict.Status==BgsModel.Active?"Active":"Pending").Append(":#OtherFaction=").Append(against).Append(":#System=").Append(where).Append(";  ");
                text.Append(Asset(stake) is {} ourAsset?"$newsfeed_NewsSummaryAssetOursMarket:#Asset="+ourAsset+";":"$newsfeed_NewsSummaryAssetOursNone;");
                // Round 5: clamped like the served document's won_days (the flat BGS never exceeds it, so the off path is unchanged).
                if(conflict.Status==BgsModel.Active)text.Append(" $newsfeed_NewsSummaryConflictScore:#Days=").Append(Math.Min(ours?conflict.WonA:conflict.WonB,Economy.StarsystemDocumentBuilder.MaximumWonDays)).Append(';');
                return text.ToString();
            default:
            {
                var outcome=conflict.Winner.Length==0?"Drawn":conflict.Winner==faction?"Won":"Lost";
                var asset=outcome switch{"Won"=>Asset(theirs),"Lost"=>Asset(stake),_=>null};
                if(asset is not null)text.Append(outcome).Append("Asset:#Asset=").Append(asset);else text.Append(outcome);
                return text.Append(":#OtherFaction=").Append(against).Append(":#System=").Append(where).Append(';').ToString();
            }
        }
    }

    // ------------------------------------------------------------------ GalNet (news/global)

    internal XElement Galnet(AccountState account,long now,bool mainMenu,string language,IReadOnlyList<WorldEvent>? events=null,NativeNewsStories.FactionWarAudience? audience=null)
    {
        language=NativeNewsLanguage.Audience(language);
        var articles=new List<Article>();
        var feed=Feed();
        foreach(var item in feed.Galnet.Where(item=>item.Visible(now)&&(item.Languages.Count==0||item.Languages.Contains(language))))
        {
            var shown=Presentation(item,language,true);
            articles.Add(new(Uid("feed:"+item.Id),Midnight(item.From>0?item.From:now),shown.Title,shown.Text,shown.Short,item.Image,shown.Links,shown.Audio));
        }
        // Generated articles: world events written as stories (uid fixed by the event id; never audio, the client has no TTS).
        foreach(var story in NativeNewsStories.Galnet(events??[],account.Id,now,NativeNewsStories.Russian(language),Names,MaximumGenerated,audience))
            articles.Add(new(Uid("event:"+story.EventId),Midnight(story.Time),story.Title,story.Text,"",story.Image,story.Links));
        var news=new XElement("news");
        foreach(var article in articles.GroupBy(article=>article.Uid).Select(group=>group.First()).OrderByDescending(article=>article.Date).Take(MaximumGalnet))
        {
            var audio=AudioFile(article);
            var links=new XElement("hyperlinks");
            foreach(var link in article.Links)
                links.Add(new XElement("item",new XElement("label_16",UpperHex(link.Label)),new XElement("target","StateId:System Map,SystemAddress:"+link.System.ToString(CultureInfo.InvariantCulture)),
                    new XElement("label",link.Label)));
            var text=article.Text.Length>0?article.Text:article.Title;
            var summary=article.Short.Length>0&&text.StartsWith(article.Short,StringComparison.Ordinal)?article.Short:FirstSentence(text);
            news.Add(new XElement("item",new XElement("date",article.Date),new XElement("uid",article.Uid),new XElement("news",LowerHex(text)),
                new XElement("news_short",LowerHex(summary)),new XElement("title",LowerHex(article.Title)),new XElement("quotes"),new XElement("powers"),
                new XElement("images",(Images.Contains(article.Image)?article.Image:Images[0])+","),links,
                new XElement("media_available",audio is null?null:new XElement("item",$"gnaudio/{language}/{article.Uid}.wem")),
                new XElement("tts_last_modified",audio?.Stamp??article.Date),mainMenu?new XElement("mainmenu",1):null));
        }
        return new XElement("data",news);
    }
    internal sealed record Link(string Label,ulong System);
    internal sealed record Article(string Uid,long Date,string Title,string Text,string Short,string Image,IReadOnlyList<Link> Links,string? Audio=null);

    // ------------------------------------------------------------------ GalNet audio (media/audio)

    /// <summary>
    /// A feed article's own .wem for file=gnaudio/&lt;language&gt;/&lt;uid&gt;.wem (type GNAUDIO, raw=1, captured); everything else 204, the
    /// captured answer for an absent file (inbox voice logs included).
    /// </summary>
    private NativeDataReply Audio(IReadOnlyDictionary<string,string> query,long now)
    {
        var file=query.GetValueOrDefault("file")??"";
        var parts=file.Split('/');
        if(parts.Length!=3||parts[0]!="gnaudio"||!parts[2].EndsWith(".wem",StringComparison.Ordinal))return new(204,"");
        var uid=parts[2][..^4];
        var item=Feed().Galnet.FirstOrDefault(value=>value.Audio is not null&&Uid("feed:"+value.Id)==uid);
        if(item is null||AudioFile(new(uid,0,"","","","",[],Presentation(item,parts[1],true).Audio)) is not {} audio)return new(204,"");
        try{return NativeDataReply.Bytes(ReadBounded(audio.Path,MaximumAudioBytes),"audio/wem");}
        catch(Exception error)when(error is IOException or InvalidDataException or UnauthorizedAccessException){Failed("audio",error);return new(204,"");}
    }
    private (string Path,long Stamp)? AudioFile(Article article)
    {
        if(article.Audio is not {Length:>0} relative||feedPath is null)return null;
        try
        {
            var root=Path.GetDirectoryName(Path.GetFullPath(feedPath))!;
            var full=Path.GetFullPath(Path.Combine(root,relative));
            if(!full.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)||!File.Exists(full))return null;
            var info=new FileInfo(full);
            if((info.Attributes&FileAttributes.ReparsePoint)!=0||info.Length is 0 or >MaximumAudioBytes)return null;
            // The client keys its audio cache by uid and tts_last_modified: a changed file gets a new stamp.
            return (full,new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeSeconds());
        }
        catch(Exception error)when(error is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException){return null;}
    }
    private static byte[] ReadBounded(string path,int maximum)
    {
        if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("A news audio file cannot use a filesystem link.");
        using FileStream source=new(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(source.Length is 0||source.Length>maximum)throw new InvalidDataException("Invalid news audio size.");
        var content=new byte[checked((int)source.Length)];source.ReadExactly(content);return content;
    }

    // ------------------------------------------------------------------ feed (edo-news/1)

    internal sealed record Translation(string Title,string Text,string Short,IReadOnlyList<string>? LinkLabels);
    private sealed record Presented(string Title,string Text,string Short,IReadOnlyList<Link> Links,string? Audio);
    private static Presented Presentation(FeedItem item,string language,bool galnet)
    {
        language=NativeNewsLanguage.Normalize(language);
        var ru=language=="ru";var variant=item.Translations?.GetValueOrDefault(language);
        var title=variant?.Title??item.Title;var text=variant?.Text??item.Text;var summary=variant?.Short??item.Short;
        var fallback=!ru&&(NativeNewsLanguage.Cyrillic(title)||NativeNewsLanguage.Cyrillic(text)||NativeNewsLanguage.Cyrillic(summary));
        if(fallback){title=galnet?"GalNet update":"Local news update";text=NativeNewsLanguage.MissingText;summary="";}
        var links=item.Links.Select((link,i)=>link with{Label=NativeNewsLanguage.Prose(variant?.LinkLabels?[i]??link.Label,ru,"Open system map")}).ToArray();
        // A translated/fallback article has no newly generated audio. Keep legacy RU media; never relabel Cyrillic legacy prose/audio as EN.
        var audio=variant is null&&!fallback?item.Audio:null;
        return new(title,text,summary,links,audio);
    }
    internal sealed record FeedItem(string Id,string Title,string Text,string Short,long From,long Until,bool Sticky,IReadOnlySet<ulong> Systems,
        IReadOnlySet<string> Languages,string Image,IReadOnlyList<Link> Links,string? Audio,IReadOnlyDictionary<string,Translation>? Translations=null)
    {
        internal bool Visible(long now)=>(From==0||From<=now)&&(Until==0||now<Until);
    }
    internal sealed record NewsFeed(IReadOnlyList<FeedItem> Local,IReadOnlyList<FeedItem> Galnet)
    {
        internal static readonly NewsFeed Empty=new([],[]);
    }
    /// <summary>The feed file, re-read when it changes (edit it while the game runs). Missing or invalid: no feed items (logged once per change).</summary>
    internal NewsFeed Feed()
    {
        if(feedPath is null)return NewsFeed.Empty;
        try
        {
            var info=new FileInfo(feedPath);
            if(!info.Exists)return NewsFeed.Empty;
            if(cached is {} hit&&hit.Path==feedPath&&hit.Stamp==info.LastWriteTimeUtc&&hit.Length==info.Length)return hit.Feed;
            NewsFeed feed;
            try{using var document=JsonDocument.Parse(ReadBounded(feedPath,MaximumFeedBytes));feed=Parse(document.RootElement);}
            // Any parse failure (also InvalidOperationException from GetString on invalid UTF-8 or a lone surrogate) rejects the file; the
            // rejection is cached by modification time and size like a good feed, so a bad file is not re-parsed on every request.
            catch(Exception error)when(error is not OutOfMemoryException)
            {
                OfflineDiagnostics.Current?.Write("error","news","feed.rejected","The news feed file is invalid; no feed items are served.",exception:error);
                feed=NewsFeed.Empty;
            }
            cached=(feedPath,info.LastWriteTimeUtc,info.Length,feed);
            return feed;
        }
        catch(Exception error)when(error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException){Failed("feed",error);return NewsFeed.Empty;}
    }
    internal static NewsFeed Parse(JsonElement root)
    {
        if(root.ValueKind!=JsonValueKind.Object||root.EnumerateObject().Any(member=>member.Name is not("format" or "local" or "galnet"))
            ||!root.TryGetProperty("format",out var format)||format.ValueKind!=JsonValueKind.String||format.GetString()!=Format)
            throw new InvalidDataException("The news feed must be an edo-news/1 object with local and galnet arrays.");
        return new(Items(root,"local",galnet:false),Items(root,"galnet",galnet:true));
    }
    private static IReadOnlyList<FeedItem> Items(JsonElement root,string name,bool galnet)
    {
        if(!root.TryGetProperty(name,out var array))return [];
        if(array.ValueKind!=JsonValueKind.Array||array.GetArrayLength()>MaximumFeedItems)throw new InvalidDataException($"Invalid news feed {name} list.");
        var items=new List<FeedItem>();var ids=new HashSet<string>(StringComparer.Ordinal);
        string[] allowed=galnet?["id","title","text","short","date","until","languages","image","links","audio","translations"]:["id","title","text","date","until","sticky","systems","translations"];
        foreach(var item in array.EnumerateArray())
        {
            if(item.ValueKind!=JsonValueKind.Object||item.EnumerateObject().Any(member=>!allowed.Contains(member.Name)))
                throw new InvalidDataException($"Invalid news feed {name} item (allowed members: {string.Join(", ",allowed)}).");
            var id=Text(item,"id",64,required:true);
            if(!id.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.')||!ids.Add(id))throw new InvalidDataException("A news feed id must be unique ASCII letters, digits, '-', '_' or '.'.");
            var systems=new HashSet<ulong>();
            if(item.TryGetProperty("systems",out var list))
            {
                if(list.ValueKind!=JsonValueKind.Array||list.GetArrayLength()>256)throw new InvalidDataException("Invalid news feed systems list.");
                foreach(var value in list.EnumerateArray())
                    if(!value.TryGetUInt64(out var address)||address==0)throw new InvalidDataException("A news feed system is a nonzero system address.");else systems.Add(address);
            }
            var languages=new HashSet<string>(StringComparer.Ordinal);
            if(item.TryGetProperty("languages",out var codes))
            {
                if(codes.ValueKind!=JsonValueKind.Array||codes.GetArrayLength()>16)throw new InvalidDataException("Invalid news feed languages list.");
                foreach(var code in codes.EnumerateArray())languages.Add(code.ValueKind==JsonValueKind.String&&code.GetString() is {Length:>0 and <=8} text?NativeNewsLanguage.Known(text)??text:throw new InvalidDataException("Invalid news feed language."));
            }
            var links=new List<Link>();
            if(item.TryGetProperty("links",out var linkArray))
            {
                if(linkArray.ValueKind!=JsonValueKind.Array||linkArray.GetArrayLength()>16)throw new InvalidDataException("Invalid news feed links list.");
                foreach(var link in linkArray.EnumerateArray())
                {
                    if(link.ValueKind!=JsonValueKind.Object||!link.TryGetProperty("system",out var address)||!address.TryGetUInt64(out var system)||system==0)
                        throw new InvalidDataException("A news feed link is {\"label\":\"text\",\"system\":<address>}.");
                    links.Add(new(Text(link,"label",128,required:true),system));
                }
            }
            var audio=item.TryGetProperty("audio",out _)?Text(item,"audio",260,required:true):null;
            if(audio is not null&&(!audio.EndsWith(".wem",StringComparison.OrdinalIgnoreCase)||Path.IsPathRooted(audio)||audio.Contains("..",StringComparison.Ordinal)))
                throw new InvalidDataException("A news feed audio file is a relative .wem path inside the feed's directory.");
            var image=item.TryGetProperty("image",out _)?Text(item,"image",64,required:true):Images[0];
            if(!Images.Contains(image))throw new InvalidDataException("Unknown news feed image; use one of: "+string.Join(", ",Images));
            var sticky=item.TryGetProperty("sticky",out var flag)&&(flag.ValueKind is JsonValueKind.True||flag.ValueKind is JsonValueKind.False?flag.GetBoolean():throw new InvalidDataException("Invalid news feed sticky flag."));
            var translations=new Dictionary<string,Translation>(StringComparer.Ordinal);
            if(item.TryGetProperty("translations",out var variants))
            {
                if(variants.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("News translations must be an en/ru object.");
                foreach(var variant in variants.EnumerateObject())
                {
                    var v=variant.Value;
                    if(variant.Name is not ("en" or "ru")||v.ValueKind!=JsonValueKind.Object
                        ||v.EnumerateObject().Any(p=>p.Name is not ("title" or "text" or "short" or "linkLabels")))throw new InvalidDataException("Invalid news translation.");
                    string[]? labels=null;
                    if(v.TryGetProperty("linkLabels",out var labelsJson))
                    {
                        if(!galnet||labelsJson.ValueKind!=JsonValueKind.Array||labelsJson.GetArrayLength()!=links.Count)throw new InvalidDataException("Translated link labels must match existing links.");
                        labels=labelsJson.EnumerateArray().Select(l=>l.ValueKind==JsonValueKind.String&&l.GetString() is {Length:>0 and <=128} value?Clean(value):throw new InvalidDataException("Invalid translated link label.")).ToArray();
                    }
                    var translated=new Translation(Text(v,"title",200,true),Text(v,"text",8000,galnet),Text(v,"short",600,false),labels);
                    // Like other JSON feed fields, duplicate locale members use the last value. Bad-language prose is retained;
                    // the per-request presentation policy supplies the English fallback without discarding the valid RU item.
                    translations[variant.Name]=translated;
                }
            }
            items.Add(new(id,Text(item,"title",200,required:true),Text(item,"text",8000,required:galnet),galnet?Text(item,"short",600,required:false):"",
                Date(item,"date"),Date(item,"until"),sticky,systems,languages,image,links,audio,translations));
        }
        return items;
    }
    private static string Text(JsonElement item,string name,int maximum,bool required)
    {
        if(!item.TryGetProperty(name,out var value))return required?throw new InvalidDataException($"A news feed item needs \"{name}\"."):"";
        return value.ValueKind==JsonValueKind.String&&value.GetString() is {} text&&text.Length<=maximum&&(text.Length>0||!required)
            ?text:throw new InvalidDataException($"Invalid news feed \"{name}\" (a string of at most {maximum} characters).");
    }
    /// <summary>A feed date: unix seconds, or a real-world UTC date "YYYY-MM-DD" (the game shows the year + 1286). Absent: 0.</summary>
    private static long Date(JsonElement item,string name)
    {
        if(!item.TryGetProperty(name,out var value))return 0;
        if(value.ValueKind==JsonValueKind.Number&&value.TryGetInt64(out var unix)&&unix>0)return unix;
        if(value.ValueKind==JsonValueKind.String&&DateTime.TryParseExact(value.GetString(),"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.AdjustToUniversal|DateTimeStyles.AssumeUniversal,out var day))
            return new DateTimeOffset(day,TimeSpan.Zero).ToUnixTimeSeconds();
        throw new InvalidDataException($"Invalid news feed \"{name}\" (unix seconds or \"YYYY-MM-DD\").");
    }

    // ------------------------------------------------------------------ formatting

    /// <summary>EVIDENCE: "31 OCT 3312", "9 NOV 3312" (day without padding, game year = UTC year + 1286).</summary>
    internal static string GameDate(long unix)
    {
        var day=DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(unix,0,253402300799)).UtcDateTime;
        return $"{day.Day} {Months[day.Month-1]} {day.Year+1286}";
    }
    internal static long Midnight(long unix)=>unix-((unix%86400)+86400)%86400;
    internal static string Uid(string key)=>Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("edo-news:"+key)))[..24];
    internal static string UpperHex(string text)=>Convert.ToHexString(Encoding.UTF8.GetBytes(text));
    internal static string LowerHex(string text)=>Convert.ToHexStringLower(Encoding.UTF8.GetBytes(Clean(text)));
    /// <summary>
    /// Free text for a local-news value: '$' would start a localisation token and ":#" a parameter in the line the reader builds, so '$' is
    /// dropped, ':' becomes " -" and ';' a comma (official free text has none of them); control characters other than newlines are removed.
    /// </summary>
    internal static string LocalText(string text,int maximum)
    {
        var clean=Clean(text).Replace("$","",StringComparison.Ordinal).Replace(":"," -",StringComparison.Ordinal).Replace(";",",",StringComparison.Ordinal);
        return clean.Length<=maximum?clean:clean[..maximum];
    }
    /// <summary>A name inside a plain token list (OtherFaction=, System=, Asset=): the separators ':' ';' '$' and '&lt;' are removed.</summary>
    private static string ListText(string text)=>new(text.Where(c=>c is not(':' or ';' or '$' or '<' or '>')&&!char.IsControl(c)).ToArray());
    private static string Clean(string text)=>new(text.Replace("\r\n","\n",StringComparison.Ordinal).Where(c=>c=='\n'||!char.IsControl(c)).ToArray());
    /// <summary>EVIDENCE: news_short is the article's opening (a prefix of news); the first sentence, at most 300 characters.</summary>
    internal static string FirstSentence(string text)
    {
        var line=text.Split('\n')[0];
        var end=line.IndexOf(". ",StringComparison.Ordinal);
        var sentence=end>0?line[..(end+1)]:line;
        return sentence.Length<=300?sentence:sentence[..300];
    }
    private string? NameOf(ulong system)
    {
        try{return SystemName(system);}
        catch(Exception error)when(error is not OutOfMemoryException){Failed("name",error);return null;}
    }
    private string? MarketOf(ulong system,ulong market)
    {
        try{return MarketName(system,market);}
        catch(Exception error)when(error is not OutOfMemoryException){Failed("market",error);return null;}
    }
    private static void Failed(string part,Exception error)=>OfflineDiagnostics.Current?.Write("warning","news","news.part.failed",
        "A news source failed; the reply is served without it.",new Dictionary<string,string?>{["part"]=part},error);
}
