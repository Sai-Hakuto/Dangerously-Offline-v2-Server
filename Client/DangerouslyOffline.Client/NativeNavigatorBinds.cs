using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace DangerouslyOffline.Client;

/// <summary>One keyboard key as SendInput sends it: the DirectInput-style code &amp; 0x7F and the extended flag (codes at or above 0x80).</summary>
public readonly record struct NavigatorKey(string Name,ushort Scan,bool Extended);
/// <summary>A key with its modifiers (pressed first, released last).</summary>
public sealed record NavigatorBinding(NavigatorKey Key,IReadOnlyList<NavigatorKey> Modifiers)
{
    public string Describe()=>string.Join("+",Modifiers.Select(m=>m.Name).Append(Key.Name));
}

/// <summary>
/// The key bindings of the TEST profile that are live while the commander flies his ship (edo-pilot README section 3 for the file layout).
/// <para>Files: Options/Bindings/StartPreset.4.start, then StartPreset.start (preset names, one per line); each name as &lt;name&gt;.&lt;major&gt;.&lt;minor&gt;.binds
/// with the highest version or &lt;name&gt;.binds in the profile, then the install's ControlSchemes; the file's PresetName must match; keyboard slots only
/// (Primary first, then Secondary). The newest-file shortcut is deliberately absent. Files are opened with full sharing (the game may hold them).</para>
/// <para>The lines are four control categories, each with its own preset (evidence 2026-11-16, testing_tools/edo-pilot/NAVIGATOR-PHASE0.md "Preset
/// lines"): the game's reader (334925 FUN_140902540) splits the file on LF into four slots, pads a short file with its last line and fills the fourth
/// slot only from a preset on a list (the Odyssey on-foot category); the owner's in-game rebind of SetSpeed50, SetSpeed75 and Supercruise (ship
/// controls) turned line 2 alone into "Custom". So line 2 is the ship category (proven) and line 4 on foot (the reader plus the community order
/// General, Ship, SRV, On foot); which of lines 1 and 3 is General is INFERRED from that order only, so both are treated alike.</para>
/// <para>Rule: <see cref="ShipActions"/> (throttle, supercruise) come from line 2 alone; every other navigator action (interface and panel keys, whose
/// category is not proven) must agree in lines 1 to 3; line 4 is never read. The jump check covers every preset of lines 1 to 3.</para>
/// <para>Keyboard macros need these actions (the same lists as edo-pilot's navbinds.py, which adds them as secondary bindings to a backed-up copy of
/// the owner's preset for the TEST profile). The owner may also bind them in the game's Controls options.</para>
/// </summary>
public static class NavigatorBinds
{
    /// <summary>Required actions (testing_tools/edo-pilot/edopilot/navbinds.py NAVIGATOR_ACTIONS: keep both lists equal).</summary>
    public static readonly IReadOnlyList<string> Actions=["UI_Up","UI_Down","UI_Left","UI_Right","UI_Select","UI_Back","CycleNextPanel","CyclePreviousPanel",
        "FocusLeftPanel","SetSpeedZero","SetSpeed50","SetSpeed75"];
    /// <summary>The dedicated supercruise action (navbinds.py NAVIGATOR_SUPERCRUISE). Required: the navigator never presses HyperSuperCombination, which starts
    /// a HYPERSPACE jump when a route is plotted or the target is in another system (review 2026-11-13).</summary>
    public const string SupercruiseAlias="Supercruise";
    /// <summary>The actions read from the ship line alone (line 2 of StartPreset.4.start: the owner's rebind of SetSpeed50, SetSpeed75 and Supercruise turned
    /// that line into his preset; SetSpeedZero sits with them in the throttle group).</summary>
    public static readonly IReadOnlySet<string> ShipActions=new HashSet<string>(StringComparer.Ordinal){"SetSpeedZero","SetSpeed50","SetSpeed75",SupercruiseAlias};
    /// <summary>The actions that can start a hyperspace jump (navbinds.py JUMP_ACTIONS). No navigator key may share its main key with one of them.</summary>
    public static readonly IReadOnlyList<string> JumpActions=["HyperSuperCombination","Hyperspace"];
    /// <summary>WIRE CONTRACT: the bit order of the <see cref="UnboundWord"/> mask (bit i = MaskOrder[i]). Append only; never reorder.</summary>
    public static readonly IReadOnlyList<string> MaskOrder=[..Actions,SupercruiseAlias];
    /// <summary>The report word when a jump action has a keyboard key but Supercruise has none (no dedicated Supercruise binding).</summary>
    public const string HyperOnlyWord="hyper-only-binding";
    /// <summary>The report word prefix when a navigator action shares its key with a jump action: "jump-key:&lt;action&gt;:&lt;index into
    /// <see cref="JumpActions"/>&gt;" (older clients sent "jump-key:&lt;action&gt;").</summary>
    public const string JumpKeyWord="jump-key";
    /// <summary>The report word prefix for the actions without a usable key: "unbound:&lt;hex mask over <see cref="MaskOrder"/>&gt;" (every such action; the
    /// mask survives the reason path's lower-casing and fits the 48-character word). Older clients sent "missing:&lt;action&gt;" (the first one only).</summary>
    public const string UnboundWord="unbound";
    public const string MissingWord="missing";
    public static readonly string[] StartFiles=["StartPreset.4.start","StartPreset.start"];
    /// <summary>The StartPreset line (0-based) of the ship category.</summary>
    public const int ShipLine=1;
    /// <summary>The lines live while flying the ship (0-based): General and SRV in an unproven order, and Ship. Line 4 (on foot) is never read.</summary>
    public static readonly IReadOnlyList<int> FlyingLines=[0,1,2];

    private static readonly Dictionary<string,int> Dik=new(StringComparer.OrdinalIgnoreCase)
    {
        ["Key_Escape"]=0x01,["Key_1"]=0x02,["Key_2"]=0x03,["Key_3"]=0x04,["Key_4"]=0x05,["Key_5"]=0x06,["Key_6"]=0x07,["Key_7"]=0x08,["Key_8"]=0x09,["Key_9"]=0x0A,
        ["Key_0"]=0x0B,["Key_Minus"]=0x0C,["Key_Equals"]=0x0D,["Key_Backspace"]=0x0E,["Key_Tab"]=0x0F,["Key_Q"]=0x10,["Key_W"]=0x11,["Key_E"]=0x12,["Key_R"]=0x13,
        ["Key_T"]=0x14,["Key_Y"]=0x15,["Key_U"]=0x16,["Key_I"]=0x17,["Key_O"]=0x18,["Key_P"]=0x19,["Key_LeftBracket"]=0x1A,["Key_RightBracket"]=0x1B,["Key_Enter"]=0x1C,
        ["Key_LeftControl"]=0x1D,["Key_A"]=0x1E,["Key_S"]=0x1F,["Key_D"]=0x20,["Key_F"]=0x21,["Key_G"]=0x22,["Key_H"]=0x23,["Key_J"]=0x24,["Key_K"]=0x25,["Key_L"]=0x26,
        ["Key_SemiColon"]=0x27,["Key_Apostrophe"]=0x28,["Key_Grave"]=0x29,["Key_LeftShift"]=0x2A,["Key_BackSlash"]=0x2B,["Key_Z"]=0x2C,["Key_X"]=0x2D,["Key_C"]=0x2E,
        ["Key_V"]=0x2F,["Key_B"]=0x30,["Key_N"]=0x31,["Key_M"]=0x32,["Key_Comma"]=0x33,["Key_Period"]=0x34,["Key_Slash"]=0x35,["Key_RightShift"]=0x36,
        ["Key_Numpad_Multiply"]=0x37,["Key_LeftAlt"]=0x38,["Key_Space"]=0x39,["Key_CapsLock"]=0x3A,["Key_F1"]=0x3B,["Key_F2"]=0x3C,["Key_F3"]=0x3D,["Key_F4"]=0x3E,
        ["Key_F5"]=0x3F,["Key_F6"]=0x40,["Key_F7"]=0x41,["Key_F8"]=0x42,["Key_F9"]=0x43,["Key_F10"]=0x44,["Key_ScrollLock"]=0x46,["Key_Numpad_7"]=0x47,
        ["Key_Numpad_8"]=0x48,["Key_Numpad_9"]=0x49,["Key_Numpad_Subtract"]=0x4A,["Key_Numpad_4"]=0x4B,["Key_Numpad_5"]=0x4C,["Key_Numpad_6"]=0x4D,
        ["Key_Numpad_Add"]=0x4E,["Key_Numpad_1"]=0x4F,["Key_Numpad_2"]=0x50,["Key_Numpad_3"]=0x51,["Key_Numpad_0"]=0x52,["Key_Numpad_Decimal"]=0x53,["Key_F11"]=0x57,
        ["Key_F12"]=0x58,["Key_F13"]=0x64,["Key_F14"]=0x65,["Key_F15"]=0x66,["Key_Numpad_Enter"]=0x9C,["Key_NumpadEnter"]=0x9C,["Key_RightControl"]=0x9D,
        ["Key_Numpad_Divide"]=0xB5,["Key_RightAlt"]=0xB8,["Key_Home"]=0xC7,["Key_UpArrow"]=0xC8,["Key_PageUp"]=0xC9,["Key_LeftArrow"]=0xCB,["Key_RightArrow"]=0xCD,
        ["Key_End"]=0xCF,["Key_DownArrow"]=0xD0,["Key_PageDown"]=0xD1,["Key_Insert"]=0xD2,["Key_Delete"]=0xD3,
    };
    private static readonly Regex PresetName=new(@"^[A-Za-z0-9_ ()+\-]{1,120}$",RegexOptions.CultureInvariant);
    private static readonly Regex Versioned=new(@"^(?<name>.+)\.(?<major>\d+)\.(?<minor>\d+)\.binds$",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);

    /// <summary>A key name of a .binds file, or null when it is not in the table (Pause and NumLock are deliberately absent).</summary>
    public static NavigatorKey? Key(string name)=>Dik.TryGetValue(name,out var code)?new(name,(ushort)(code&0x7F),code>=0x80):null;

    /// <summary>The result: the resolved actions, or a problem. <paramref name="MissingAction"/> is the first action without a usable key;
    /// <paramref name="Code"/> overrides the report word (<see cref="UnboundWord"/>, <see cref="HyperOnlyWord"/>, <see cref="JumpKeyWord"/>).</summary>
    public sealed record Result(IReadOnlyDictionary<string,NavigatorBinding> Bindings,string? Problem,string? MissingAction,string? Code=null)
    {
        public bool Ok=>Problem is null;
        /// <summary>The report word: "ok", "unbound:&lt;mask&gt;", "hyper-only-binding", "jump-key:&lt;action&gt;:&lt;jump&gt;" or "unreadable" (the legacy
        /// "missing:&lt;action&gt;" for a result built without a code).</summary>
        public string Word=>Problem is null?"ok":Code is {} code?code:MissingAction is {} action?MissingWord+":"+action:"unreadable";
    }

    /// <summary>The Options/Bindings folder of a profile root (the bootstrapper's game profile has its own LocalAppData), or null.</summary>
    public static string? BindingsFolder(string profileRoot)
    {
        foreach(var candidate in new[]{Path.Combine(profileRoot,"LocalAppData","Frontier Developments","Elite Dangerous","Options","Bindings"),
            Path.Combine(profileRoot,"Frontier Developments","Elite Dangerous","Options","Bindings"),Path.Combine(profileRoot,"Options","Bindings")})
            if(Directory.Exists(candidate))return candidate;
        return null;
    }

    /// <summary>One preset file: its action bindings and the main keys of its jump actions (key -> index into <see cref="JumpActions"/>).</summary>
    private sealed record Preset(string Name,Dictionary<string,NavigatorBinding?> Actions,Dictionary<(ushort Scan,bool Extended),int> JumpKeys);

    /// <summary>Reads the presets live while flying and resolves <see cref="MaskOrder"/>. Never throws for a file problem: it is the Problem.</summary>
    public static Result Load(string profileRoot,string? controlSchemes)
    {
        try
        {
            if(BindingsFolder(profileRoot) is not {} folder)return Fail("no Options/Bindings folder in the profile");
            var names=StartNames(folder);
            var presets=new Dictionary<string,Preset>(StringComparer.Ordinal);
            foreach(var line in FlyingLines)
                if(!presets.ContainsKey(names[line]))presets[names[line]]=Parse(FindFile(names[line],folder,controlSchemes),names[line]);
            var ship=presets[names[ShipLine]];
            var flying=presets.Values.ToArray();
            var bindings=new Dictionary<string,NavigatorBinding>(StringComparer.Ordinal);
            var missing=new List<string>();var details=new List<string>();
            foreach(var action in MaskOrder)
            {
                if(Agreed(ShipActions.Contains(action)?[ship]:flying,action,out var why) is {} binding)bindings[action]=binding;
                else{missing.Add(action);details.Add(action+" ("+why+")");}
            }
            if(missing.Count>0)
            {
                // Only Supercruise lacks a key while a jump action has one: its own word (the navigator never presses a jump action).
                if(missing is [SupercruiseAlias]&&JumpActions.Any(jump=>ship.Actions.TryGetValue(jump,out var bound)&&bound is not null))
                    return new(bindings,"only a jump action (HyperSuperCombination or Hyperspace) has a keyboard key; it can start a hyperspace jump, so the navigator "
                        +"needs a dedicated Supercruise binding (bind it in the game's ship controls or run pilot navbinds)",SupercruiseAlias,HyperOnlyWord);
                return new(bindings,"no usable keyboard binding: "+string.Join("; ",details),missing[0],UnboundWord+":"+Mask(missing));
            }
            // No navigator key may also start a jump: the game may fire every action bound to a pressed key. The jump's main key is compared with the main key
            // AND the modifiers of every navigator binding (a modifier is pressed first and alone for 10 ms). So Shift+J is refused against a plain-J jump:
            // whether the game fires J's action while Shift is held is not proven (owner test in NAVIGATOR-PHASE0.md "Preset lines").
            foreach(var preset in flying)
                foreach(var action in MaskOrder)
                {
                    var binding=bindings[action];
                    foreach(var key in binding.Modifiers.Append(binding.Key))
                        if(preset.JumpKeys.TryGetValue((key.Scan,key.Extended),out var jump))
                            return new(bindings,"the key of "+action+" ("+binding.Describe()+") also starts "+JumpActions[jump]+" (a hyperspace jump) in preset "
                                +preset.Name+"; bind "+action+" to a key that no jump action uses",action,
                                JumpKeyWord+":"+action+":"+jump.ToString(CultureInfo.InvariantCulture));
                }
            return new(bindings,null,null);
        }
        catch(Exception error)when(error is IOException or UnauthorizedAccessException or XmlException or InvalidDataException)
        {
            return Fail(error.Message);
        }
        static Result Fail(string problem)=>new(new Dictionary<string,NavigatorBinding>(),problem,null);
    }

    /// <summary>The hex mask of <paramref name="actions"/> over <see cref="MaskOrder"/> (unknown names are ignored).</summary>
    public static string Mask(IEnumerable<string> actions)
    {
        var mask=0;
        foreach(var action in actions)if(IndexOf(action) is var i and >=0)mask|=1<<i;
        return mask.ToString("x",CultureInfo.InvariantCulture);
    }

    private static int IndexOf(string action)
    {
        for(var i=0;i<MaskOrder.Count;i++)if(string.Equals(MaskOrder[i],action,StringComparison.OrdinalIgnoreCase))return i;
        return -1;
    }

    /// <summary>A report word decoded for the terminal: its kind, the actions it names (canonical case) and the clashing jump action (null = not named).</summary>
    public sealed record WordInfo(string Kind,IReadOnlyList<string> Actions,string? JumpAction=null);

    /// <summary>Decodes a report word, also in the reason path's form (lower case, '-' for ':'): kind "ok", "unreadable", "hyper-only", "unbound" (the
    /// legacy "missing:&lt;action&gt;" included), "jump-key" or "other".</summary>
    public static WordInfo Decode(string word)
    {
        if(word=="ok")return new("ok",[]);
        if(word=="unreadable")return new("unreadable",[]);
        if(word==HyperOnlyWord)return new("hyper-only",[SupercruiseAlias]);
        if(After(word,UnboundWord) is {} mask)
        {
            if(!int.TryParse(mask,NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out var bits)||bits<=0)return new("other",[]);
            var named=MaskOrder.Where((_,i)=>(bits&(1<<i))!=0).ToArray();
            return named.Length>0?new("unbound",named):new("other",[]);
        }
        if(After(word,MissingWord) is {} one)return new("unbound",[Canonical(one)]);
        if(After(word,JumpKeyWord) is {} rest)
        {
            var cut=rest.LastIndexOfAny([':','-']);
            if(cut>0&&int.TryParse(rest[(cut+1)..],NumberStyles.None,CultureInfo.InvariantCulture,out var jump)&&jump<JumpActions.Count)
                return new("jump-key",[Canonical(rest[..cut])],JumpActions[jump]);
            return new("jump-key",[Canonical(rest)]);
        }
        return new("other",[]);
        static string? After(string word,string prefix)=>word.Length>prefix.Length+1&&word.StartsWith(prefix,StringComparison.Ordinal)&&word[prefix.Length] is ':' or '-'
            ?word[(prefix.Length+1)..]:null;
        static string Canonical(string action)=>IndexOf(action) is var i and >=0?MaskOrder[i]:action;
    }

    private static NavigatorBinding? Agreed(IReadOnlyList<Preset> presets,string action,out string why)
    {
        NavigatorBinding? first=null;why="";
        foreach(var preset in presets)
        {
            if(!preset.Actions.TryGetValue(action,out var binding)||binding is null){why="no keyboard key in preset "+preset.Name;return null;}
            if(first is null)first=binding;
            else if(first.Key!=binding.Key||!first.Modifiers.SequenceEqual(binding.Modifiers))
            {
                why="presets "+presets[0].Name+" and "+preset.Name+" disagree: "+first.Describe()+" / "+binding.Describe();
                return null;
            }
        }
        return first;
    }

    /// <summary>The four preset names as the game reads them: split on LF, a short file padded with its last line, lines after the fourth ignored.</summary>
    public static string[] StartNames(string folder)
    {
        foreach(var file in StartFiles)
        {
            var path=Path.Combine(folder,file);
            if(!File.Exists(path))continue;
            var lines=ReadShared(path).TrimStart('﻿').Split('\n').Select(line=>line.TrimEnd('\r')).ToList();
            while(lines.Count>0&&string.IsNullOrWhiteSpace(lines[^1]))lines.RemoveAt(lines.Count-1);
            if(lines.Count==0)throw new InvalidDataException(file+" holds no preset name");
            while(lines.Count<4)lines.Add(lines[^1]);
            var names=lines.Take(4).ToArray();
            if(names.Any(line=>!PresetName.IsMatch(line)))throw new InvalidDataException(file+" must hold preset names, one per line");
            return names;
        }
        throw new InvalidDataException("no StartPreset file: the active preset is unknown");
    }

    internal static string FindFile(string name,string folder,string? controlSchemes)
    {
        string? best=null;(int,int) version=(-1,-1);string? plain=null;
        foreach(var path in Directory.EnumerateFiles(folder,"*.binds"))
        {
            var file=Path.GetFileName(path);
            var match=Versioned.Match(file);
            if(match.Success&&string.Equals(match.Groups["name"].Value,name,StringComparison.OrdinalIgnoreCase))
            {
                // A version too large for an int is no version the game writes: skipped (never an OverflowException out of Load).
                if(!int.TryParse(match.Groups["major"].Value,NumberStyles.None,CultureInfo.InvariantCulture,out var major)
                    ||!int.TryParse(match.Groups["minor"].Value,NumberStyles.None,CultureInfo.InvariantCulture,out var minor))continue;
                if((major,minor).CompareTo(version)>0){version=(major,minor);best=path;}
            }
            else if(string.Equals(file,name+".binds",StringComparison.OrdinalIgnoreCase))plain=path;
        }
        if(best is not null)return best;
        if(plain is not null)return plain;
        if(controlSchemes is not null&&Path.Combine(controlSchemes,name+".binds") is var shipped&&File.Exists(shipped))return shipped;
        throw new InvalidDataException("preset "+name+" has no .binds file");
    }

    /// <summary>A file opened with full sharing: the game may hold it open while it saves a rebind.</summary>
    private static FileStream OpenShared(string path)=>new(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
    private static string ReadShared(string path){using var stream=OpenShared(path);using var reader=new StreamReader(stream);return reader.ReadToEnd();}

    /// <summary>One preset: action -> its keyboard binding (Primary, else Secondary; null when neither slot is a usable keyboard binding), and the main keys
    /// of every keyboard slot (Primary, Secondary, with or without modifiers) of the jump actions.</summary>
    private static Preset Parse(string path,string expectedName)
    {
        XElement root;
        using(var stream=OpenShared(path))root=XDocument.Load(stream,LoadOptions.None).Root??throw new InvalidDataException(path+" is empty");
        if(root.Name.LocalName!="Root")throw new InvalidDataException(path+" is not a .binds file");
        if(!string.Equals((string?)root.Attribute("PresetName")??"",expectedName,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException(path+" declares another preset");
        var actions=new Dictionary<string,NavigatorBinding?>(StringComparer.Ordinal);
        foreach(var element in root.Elements())
        {
            var primary=element.Element("Primary");var secondary=element.Element("Secondary");
            if(primary is null&&secondary is null)continue;
            actions[element.Name.LocalName]=Slot(primary)??Slot(secondary);
        }
        var jumps=new Dictionary<(ushort,bool),int>();
        for(var i=0;i<JumpActions.Count;i++)
            foreach(var element in root.Elements(JumpActions[i]))
                foreach(var slot in element.Elements())
                    if((string?)slot.Attribute("Device")=="Keyboard"&&Key((string?)slot.Attribute("Key")??"") is {} key)jumps.TryAdd((key.Scan,key.Extended),i);
        return new(expectedName,actions,jumps);
    }

    private static NavigatorBinding? Slot(XElement? element)
    {
        if(element is null||(string?)element.Attribute("Device")!="Keyboard"||Key((string?)element.Attribute("Key")??"") is not {} key)return null;
        var modifiers=new List<NavigatorKey>();
        foreach(var modifier in element.Elements("Modifier"))
        {
            if((string?)modifier.Attribute("Device")!="Keyboard"||Key((string?)modifier.Attribute("Key")??"") is not {} m)return null;
            modifiers.Add(m);
        }
        return new(key,modifiers);
    }
}

/// <summary>
/// Re-reads the binds when the player rebinds in the game (no relaunch): every <see cref="CheckMilliseconds"/> it fingerprints the Bindings folder
/// (name, size and write time of every *.binds and StartPreset file: a new Custom.4.3.binds counts too) and reloads once the fingerprint has stayed the
/// same for one more check (a file the game is still writing is not read half-done). Cheap: one directory listing per check. Not thread-safe: one caller.
/// </summary>
public sealed class NavigatorBindsWatcher
{
    public const long CheckMilliseconds=2_000;
    private readonly string profileRoot;
    private readonly string? controlSchemes;
    private string? loaded,pending;
    private long next;

    public NavigatorBindsWatcher(string profileRoot,string? controlSchemes)
    {
        this.profileRoot=profileRoot;this.controlSchemes=controlSchemes;
        loaded=Fingerprint();Current=NavigatorBinds.Load(profileRoot,controlSchemes);
    }

    /// <summary>The binds as last read.</summary>
    public NavigatorBinds.Result Current { get; private set; }

    /// <summary>The new binds when the files changed and settled since the last read; null otherwise (also between checks).</summary>
    public NavigatorBinds.Result? Poll(long now)
    {
        if(now<next)return null;
        next=now+CheckMilliseconds;
        var print=Fingerprint();
        if(print is null||print==loaded){pending=null;return null;}
        if(print!=pending){pending=print;return null;}
        loaded=print;pending=null;
        return Current=NavigatorBinds.Load(profileRoot,controlSchemes);
    }

    /// <summary>The folder's fingerprint ("" without a folder), or null when it could not be listed now (the next check tries again).</summary>
    internal string? Fingerprint()
    {
        try
        {
            if(NavigatorBinds.BindingsFolder(profileRoot) is not {} folder)return "";
            var rows=new List<string>();
            foreach(var file in new DirectoryInfo(folder).EnumerateFiles())
                if(file.Name.EndsWith(".binds",StringComparison.OrdinalIgnoreCase)||file.Name.StartsWith("StartPreset",StringComparison.OrdinalIgnoreCase))
                    rows.Add(file.Name+"|"+file.Length.ToString(CultureInfo.InvariantCulture)+"|"+file.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture));
            rows.Sort(StringComparer.Ordinal);
            return folder+"\n"+string.Join("\n",rows);
        }
        catch(Exception error)when(error is IOException or UnauthorizedAccessException){return null;}
    }
}
