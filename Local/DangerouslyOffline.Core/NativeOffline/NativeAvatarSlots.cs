using System.Globalization;
using System.Text.Json.Nodes;

namespace DangerouslyOffline.Core;

/// <summary>One saved Holo-Me look: the quoted hex avatar and the quoted avatar XML exactly as PUT commander/avatar sent them, and when.</summary>
public sealed record NativeAvatarSlot(string Avatar,string AvatarXml,long UpdatedMs) : StateRecord;

/// <summary>
/// Holo-Me save slots (GET commander/avatarslots, PUT commander/avatar?slotId&amp;active).
/// <para>EVIDENCE (official capture full-20261026-230732, 334925 era, the only avatarslots sample): {avatar, avatarXML, avatars{slotQty 1,
/// slots[{avatar, avatarXML, time{$date{$numberLong}}}], activeSlot "0"}}; the slot entries carry no index, so a slot's id is its array
/// position. The one PUT in the same session was ?slotId=0&amp;active=1. On a test system (2026-12-19, 337764) the client offered a second slot
/// while slotQty was 1, so slotQty is not the client's slot cap: it is served as the number of stored slots, which also matches the
/// official sample.</para>
/// <para>LOCAL POLICY: at most <see cref="MaximumSlots"/> slots (the client's own limit is not known: no capture or client-library string
/// names it). A slotId past the stored slots pads the gap with empty slots (the client already renders the empty starter slot); a slotId at
/// or beyond the cap is refused with 409 and changes nothing. active=1 makes the slot the active look; active=0 stores it only.</para>
/// <para>Storage (backward compatible): <see cref="NativeCommanderSave.AvatarSlots"/> is absent in older files and while only one slot
/// exists, which then is the profile avatar. The profile (<see cref="NativeFullSavegameProfile.Avatar"/>, <see cref="NativeFullSavegameProfile.AvatarXml"/>
/// and <see cref="NativeCommanderSave.AvatarUpdatedMs"/>) stays the only authority for the active slot: every other reader (savegame,
/// Powerplay leaderboard, GET commander/avatar) sees the active look, and the stored copy of the active slot is replaced by the profile on read.</para>
/// </summary>
internal static class NativeAvatarSlots
{
    /// <summary>LOCAL POLICY cap on stored Holo-Me slots (unverified against the official client; see the class remarks).</summary>
    internal const int MaximumSlots=8;
    private const int MaximumText=262_144;

    /// <summary>The stored slots with the active one taken from the profile; a save without stored slots has exactly the profile slot.</summary>
    internal static IReadOnlyList<NativeAvatarSlot> Slots(NativeCommanderSave save)
    {
        var active=new NativeAvatarSlot(save.Profile.Avatar,save.Profile.AvatarXml,save.AvatarUpdatedMs);
        if(save.AvatarSlots is not {Count:>0} stored)return [active];
        var slots=stored.ToArray();
        if(save.ActiveAvatarSlot>=0&&save.ActiveAvatarSlot<slots.Length)slots[save.ActiveAvatarSlot]=active;
        return slots;
    }

    internal static int Active(NativeCommanderSave save)=>save.AvatarSlots is {Count:>0}?save.ActiveAvatarSlot:0;

    /// <summary>The captured avatarslots document.</summary>
    internal static JsonObject Document(NativeCommanderSave save)
    {
        var slots=Slots(save);var active=Active(save);var list=new JsonArray();
        foreach(var slot in slots)
            list.Add(new JsonObject{["avatar"]=slot.Avatar,["avatarXML"]=slot.AvatarXml,
                ["time"]=new JsonObject{["$date"]=new JsonObject{["$numberLong"]=slot.UpdatedMs.ToString(CultureInfo.InvariantCulture)}}});
        return new JsonObject
        {
            ["avatar"]=save.Profile.Avatar,["avatarXML"]=save.Profile.AvatarXml,
            ["avatars"]=new JsonObject{["slotQty"]=slots.Count,["slots"]=list,["activeSlot"]=active.ToString(CultureInfo.InvariantCulture)}
        };
    }

    /// <summary>The save with <paramref name="slotId"/> holding the given look (and active when <paramref name="activate"/>). Nothing is changed on a refusal.</summary>
    internal static NativeCommanderSave Store(NativeCommanderSave save,int slotId,bool activate,string avatar,string xml,long updatedMs)
    {
        if(slotId is <0 or >=MaximumSlots)throw new NativeDataException(409,"Native avatar slot is outside the local slot limit.");
        var slots=Slots(save).ToList();var active=Active(save);
        while(slots.Count<=slotId)slots.Add(new NativeAvatarSlot("","",0));
        var written=new NativeAvatarSlot(avatar,xml,updatedMs);
        slots[slotId]=written;
        if(activate)active=slotId;
        var current=slots[active];
        return save with
        {
            Profile=save.Profile with{Avatar=current.Avatar,AvatarXml=current.AvatarXml},AvatarUpdatedMs=current.UpdatedMs,
            // One slot at position 0 is exactly the legacy form: nothing extra is written.
            AvatarSlots=slots.Count==1?null:slots,ActiveAvatarSlot=slots.Count==1?0:active
        };
    }

    /// <summary>The stored slot list is bounded, the active slot exists and every text keeps the profile's avatar rules.</summary>
    internal static void Validate(NativeCommanderSave save)
    {
        if(save.AvatarSlots is not {} stored)
        {
            if(save.ActiveAvatarSlot!=0)throw new ArgumentException("Native save: an active avatar slot is named without stored slots.");
            return;
        }
        if(stored.Count is <1 or >MaximumSlots)throw new ArgumentException("Native save: the avatar slot count is out of range.");
        if(save.ActiveAvatarSlot<0||save.ActiveAvatarSlot>=stored.Count)throw new ArgumentException("Native save: the active avatar slot does not exist.");
        foreach(var slot in stored)
            if(slot?.Avatar is not {Length:<=MaximumText} avatar||slot.AvatarXml is not {Length:<=MaximumText} xml||avatar.Contains('\0')||xml.Contains('\0')||slot.UpdatedMs<0)
                throw new ArgumentException("Native save: an avatar slot is incomplete, too long or holds a NUL.");
    }
}
