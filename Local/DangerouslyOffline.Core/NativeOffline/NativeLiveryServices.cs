using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace DangerouslyOffline.Core;

/// <summary>
/// PUT shipyard/livery/name: the ship design screen's rename / ship ident request. No official capture exists; the contract
/// is from the client (EliteDangerous64.exe sha ed5a8f8c, builder 0x343c1c0, send 0x47e162e, completion 0x4817b5b):
/// - query: vesselId (always) and, each only when non-empty, name, id, filteredName, filteredId. The text values are the
///   UTF-8 bytes hex-encoded (encoder 0x5460d0: two digits per byte, table "0123456789ABCDEF"), as carrier vanity names.
///   Only this request is hex: the labels are stored decoded and every served document carries them as plain text (Vanity);
/// - the request class sends Accept: application/xml; the completion only distinguishes success from failure (a failure shows
///   $DIALOG_Livery_Server_Error_*), and the client writes its own SetUserShipName journal entry when it sends.
/// The labels live in NativeCommanderSave.ShipLabels as plain text (raw values; filtered values only stand in when the raw one is absent).
/// An absent field leaves that label part unchanged. Bounds are the private label bounds (name 100, ident 24 characters).
/// </summary>
internal static class NativeLiveryServices
{
    internal const string Name="/2.0/elite/shipyard/livery/name";
    internal const int MaximumName=100,MaximumIdent=24;
    private const string Ack="<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<data />";

    internal static NativeDataReply? Handle(AccountState account,string method,string path,
        IReadOnlyDictionary<string,string> query,byte[] body)
    {
        if(path!=Name)return null;
        NativeProfileData.Verb(method,"PUT");NativeProfileData.NoBody(body);NativeProfileData.OwnCommander(account,query);
        NativeCombatServices.RequireAlive(account);
        if(!uint.TryParse(NativeProfileData.Field(query,"vesselId"),NumberStyles.None,CultureInfo.InvariantCulture,out var vesselId)||vesselId==uint.MaxValue)throw new NativeDataException(400,"Invalid native vessel identity.");
        var name=Field(query,"name",MaximumName)??Field(query,"filteredName",MaximumName);
        var ident=Field(query,"id",MaximumIdent)??Field(query,"filteredId",MaximumIdent);
        // Validate both filtered values even when the raw value wins.
        Field(query,"filteredName",MaximumName);Field(query,"filteredId",MaximumIdent);
        if(name is null&&ident is null)throw new NativeDataException(400,"The livery name request carries no name or ident.");
        var save=NativeStationModel.Current(account);
        var vessel=save.Snapshot.Vessels.SingleOrDefault(value=>value.Id==vesselId)??throw new NativeDataException(404,"Private vessel not found.");
        if(vessel.ParentShipId is not null)throw new NativeDataException(409,"Only a ship can be named.");
        var previous=save.ShipLabels.GetValueOrDefault(vesselId);
        var label=(previous??new NativeShipLabel("","")) with{Name=name??previous?.Name??"",Ident=ident??previous?.Ident??""};
        if(label==previous||previous is null&&label.Name.Length==0&&label.Ident.Length==0)return new(200,Ack);
        var labels=new Dictionary<uint,NativeShipLabel>(save.ShipLabels){[vesselId]=label};
        NativeStationModel.Commit(account,save with{ShipLabels=labels});
        return new(200,Ack);
    }

    /// <summary>A hex-encoded UTF-8 text field (case-insensitive digits), or null when absent or empty (the client omits empty fields).</summary>
    internal static string? Field(IReadOnlyDictionary<string,string> query,string field,int maximum)
    {
        if(!query.TryGetValue(field,out var hex)||hex.Length==0)return null;
        return TryDecode(hex,maximum,out var text)?text:throw new NativeDataException(400,"Invalid native livery text: "+field);
    }

    /// <summary>
    /// Decodes hex-encoded UTF-8 (even length, ASCII hex digits, strict UTF-8) into a non-empty label part within the label
    /// bounds: at most maximum characters, no control characters, not blank.
    /// </summary>
    internal static bool TryDecode(string hex,int maximum,out string text)
    {
        text="";
        if(hex.Length==0||hex.Length%2!=0||hex.Length>maximum*8||!hex.All(char.IsAsciiHexDigit))return false;
        string decoded;
        try{decoded=new UTF8Encoding(false,true).GetString(Convert.FromHexString(hex));}
        catch(Exception error)when(error is DecoderFallbackException or FormatException){return false;}
        if(decoded.Length==0||!Valid(decoded,maximum))return false;
        text=decoded;return true;
    }

    /// <summary>A plain label part within the label bounds (empty allowed).</summary>
    internal static bool Valid(string text,int maximum)=>text.Length==0||text.Length<=maximum&&!text.Any(char.IsControl)&&!string.IsNullOrWhiteSpace(text);

    /// <summary>A stored label part from a file written before labels were marked plain: hex UTF-8 is decoded, anything else is kept.</summary>
    internal static string DecodeLegacy(string text,int maximum)=>text is not null&&TryDecode(text,maximum,out var plain)?plain:text!;

    /// <summary>
    /// A savegame upload delta echoing a vanity member (vanity.name/suppliedName: name bounds, vanity.shipid/suppliedShipId: ident
    /// bounds). Labels are host-owned, so the echo never changes them; it must be null, plain label text, or (a client still
    /// holding a document served before labels went out as plain text) hex UTF-8 that decodes to label text.
    /// </summary>
    internal static bool ValidEcho(string? value,bool ident)
    {
        var maximum=ident?MaximumIdent:MaximumName;
        return value is null||Valid(value,maximum)||TryDecode(value,maximum,out _);
    }

    /// <summary>
    /// The savegame vessel's vanity member for a labelled ship (the reader at 0x2405a20 takes vanity.{name, shipid, suppliedName,
    /// suppliedShipId}); unlabelled ships keep the captured empty array. Offline the filtered and supplied values are the same.
    /// The values are plain text: the client shows them as served (v13 served hex and the HUD showed the hex digits). No
    /// capture holds a named ship; every captured vanity (savegame, commander/ship, ship transfer, shipyard XML) is empty,
    /// so the plain form rests on that live symptom. Carrier vanityName, by contrast, is hex on the wire.
    /// </summary>
    internal static JsonNode Vanity(NativeShipLabel? label)
    {
        if(label is null||label.Name.Length==0&&label.Ident.Length==0)return new JsonArray();
        return new JsonObject{["name"]=label.Name,["shipid"]=Ident(label),["suppliedName"]=label.Name,["suppliedShipId"]=Ident(label)};
    }

    /// <summary>The vanity shipid value: the plain ident, or null when the ship has none (the captured unlabelled shape).</summary>
    internal static JsonNode? Ident(NativeShipLabel? label)=>label is null||label.Ident.Length==0?null:JsonValue.Create(label.Ident);
}
