using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// The staged data pack of the 4.5 ARX store (client 337337, docs/v2/STORE2.md): the official store/content replies per filter, store/featured,
/// store/new_products and the media/image_dxt_convert bodies of the owner's capture full-20261209-201817, staged by
/// testing_tools/living-world/backend/stage_store2.py into <c>&lt;workspace&gt;/native-resources/store2/</c>. Never in Git (the images alone are ~50 MB).
/// <para>Layout: <c>manifest.json</c> = {format:"edo-store2/1", content:{"&lt;filter&gt;":entry}, featured?:entry, newProducts?:entry,
/// images:{"&lt;size&gt; &lt;url&gt;":entry}} with entry = {file:"&lt;sha256&gt;.json|.dds", sha256, length}; the bodies sit next to it, named by hash.</para>
/// <para>The manifest is re-read on every request (hot reload, as NativeStoreMedia); its documents are loaded and validated once per manifest
/// hash and write stamp. A malformed manifest or document serves nothing (logged store2.pack.rejected once per stamp: the rejection is
/// cached like a loaded pack): the routes then answer the captured shapes empty.
/// A damaged image body is treated as absent.</para>
/// </summary>
internal sealed class NativeStore2Pack(string workspace,Func<NativeStore2Pack.Snapshot,HashSet<string>>? missingItems=null,bool localParts=false)
{
    internal const string Format="edo-store2/1";
    private const int MaximumManifest=1024*1024,MaximumDocument=4*1024*1024,MaximumImage=16*1024*1024,MaximumEntries=4096,MaximumKey=512;
    private readonly string root=Path.Combine(Path.GetFullPath(workspace),"native-resources","store2");
    private readonly object gate=new();
    private (string Stamp,Snapshot Value)? loaded;

    /// <summary>One sellable store product: the module object's purchase sku, current price, availability, included skus (key order) and the
    /// unavailable-entry fields of the basket (loc_name, product_image).</summary>
    internal sealed record Product(string Sku,int Price,bool Available,string[] Included,string Name,string Image);

    /// <summary>A loaded pack: verbatim reply bodies per filter, the union of every module in captured order (raw text and attribute ids), the
    /// product index (content first, then featured), the new-products document and the image index.</summary>
    internal sealed record Snapshot(Dictionary<uint,string> Content,List<(string Raw,HashSet<ulong> Attributes)> Modules,Dictionary<string,Product> Products,
        string? Featured,(string[] Skus,long Newest)? NewProducts,Dictionary<string,Entry> Images)
    {
        internal static readonly Snapshot Empty=new([],[],new(StringComparer.Ordinal),null,null,new(StringComparer.Ordinal));
        internal NativeStore2Feature.Cards? Promotion{get;init;}
        internal bool LocalParts{get;init;}
        internal HashSet<string> LocalOffers{get;}=new(StringComparer.Ordinal);
        internal bool Hidden(string sku)=>Unfittable.Contains(sku)||NativeStore2Services.Withdrawn(sku)&&!LocalOffers.Contains(sku);
        /// <summary>item_name (case-insensitive) → every content sku that grants it (included_skus keys, captured page order, distinct), for the
        /// cosmetic lookups of a 337337 commander (<see cref="NativeStoreServices.FindCosmetic45"/>). Ship-bundle loadout skus are left out (consumable).
        /// The 4.5 listing has no server_id: the module id of an item comes from elsewhere (the 4.5 loadouts, the legacy documents).</summary>
        internal IReadOnlyDictionary<string,string[]> Cosmetics{get;init;}=new Dictionary<string,string[]>(StringComparer.OrdinalIgnoreCase);
        /// <summary>Every included sku of the content and featured pages but the ship-bundle loadouts: a ship kit sku grants several parts but names one of them, so
        /// the other parts are matched by the loadouts' own sku when the store sells it (<see cref="NativeStoreServices.FindCosmetic45"/>).</summary>
        internal IReadOnlySet<string> Included{get;init;}=new HashSet<string>(StringComparer.Ordinal);
        internal IReadOnlySet<string> Unfittable{get;init;}=new HashSet<string>(StringComparer.Ordinal);
    }
    internal sealed record Entry(string File,string Sha256,int Length);

    /// <summary>The current pack (empty when nothing is staged or the staged pack is invalid).</summary>
    internal Snapshot Current()
    {
        var manifest=Path.Combine(root,"manifest.json");
        if(!File.Exists(manifest))return Snapshot.Empty;
        string? stamp=null;
        try
        {
            // The file stamp (manifest write time and length, folder write time) lets a re-staged pack with the same manifest (a document that
            // was missing or damaged, written again) be loaded again instead of staying rejected until a restart. A manifest that cannot even be
            // read (empty, oversized, a link) is rejected under this stamp alone, so it is not re-read and re-logged on every request either.
            var file=new FileInfo(manifest);
            stamp=file.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture)+"+"+file.Length.ToString(CultureInfo.InvariantCulture)
                +"/"+Directory.GetLastWriteTimeUtc(root).Ticks.ToString(CultureInfo.InvariantCulture);
            lock(gate)if(loaded is {} unreadable&&unreadable.Stamp==stamp)return unreadable.Value;
            var bytes=ReadBounded(manifest,MaximumManifest);
            // The manifest hash names the pack.
            stamp=Convert.ToHexStringLower(SHA256.HashData(bytes))+"@"+stamp;
            lock(gate)
            {
                if(loaded is {} known&&known.Stamp==stamp)return known.Value;   // a rejected pack is cached too: parsed and logged once
                var snapshot=Load(bytes);
                loaded=(stamp,snapshot);
                return snapshot;
            }
        }
        // ArgumentException covers DecoderFallbackException (a document that is not strict UTF-8) and any other argument fault of the parsers.
        catch(Exception error)when(error is JsonException or InvalidDataException or IOException or UnauthorizedAccessException or KeyNotFoundException
            or FormatException or ArgumentException or InvalidOperationException)
        {
            OfflineDiagnostics.Current?.Write("error","business.store","store2.pack.rejected","The staged 4.5 store pack is invalid; the store answers empty.",exception:error);
            if(stamp is not null)lock(gate)loaded=(stamp,Snapshot.Empty);
            return Snapshot.Empty;
        }
    }

    /// <summary>The staged DDS body of (size, url), or null (not staged, or the body fails its length, hash or DDS magic check).</summary>
    internal byte[]? Image(Snapshot snapshot,string key)
    {
        if(!snapshot.Images.TryGetValue(key,out var entry))return null;
        try
        {
            var content=ReadBounded(Path.Combine(root,entry.File),MaximumImage);
            return content.Length==entry.Length&&Convert.ToHexStringLower(SHA256.HashData(content))==entry.Sha256&&NativeStoreMedia.IsDds(content)?content:null;
        }
        catch(Exception error)when(error is InvalidDataException or UnauthorizedAccessException or IOException){return null;}
    }

    private Snapshot Load(byte[] manifestBytes)
    {
        using var manifest=JsonDocument.Parse(manifestBytes);
        var top=manifest.RootElement;
        if(top.ValueKind!=JsonValueKind.Object||top.EnumerateObject().Any(member=>member.Name is not("format" or "source" or "content" or "featured" or "newProducts" or "images"))
            ||!top.TryGetProperty("format",out var format)||format.ValueKind!=JsonValueKind.String||format.GetString()!=Format)
            throw new InvalidDataException("Invalid 4.5 store pack manifest.");
        var content=new Dictionary<uint,string>();var modules=new List<(string,HashSet<ulong>)>();
        var products=new Dictionary<string,Product>(StringComparer.Ordinal);
        var cosmetics=new Dictionary<string,List<string>>(StringComparer.OrdinalIgnoreCase);var included=new HashSet<string>(StringComparer.Ordinal);
        if(top.TryGetProperty("content",out var pages))
        {
            if(pages.ValueKind!=JsonValueKind.Object||pages.EnumerateObject().Count()>MaximumEntries)throw new InvalidDataException("Invalid 4.5 store pack content.");
            foreach(var page in pages.EnumerateObject())
            {
                if(!uint.TryParse(page.Name,NumberStyles.None,CultureInfo.InvariantCulture,out var filter))throw new InvalidDataException("Invalid 4.5 store pack filter.");
                var text=Document(EntryOf(page.Value,".json"));
                using var document=JsonDocument.Parse(text);
                if(document.RootElement.ValueKind!=JsonValueKind.Array)throw new InvalidDataException("Invalid 4.5 store content page.");
                foreach(var module in document.RootElement.EnumerateArray())
                {
                    var product=ProductOf(module);
                    if(!products.TryAdd(product.Sku,product))continue; // a module listed on two pages counts once in the union
                    modules.Add((module.GetRawText(),module.GetProperty("attribute_list").EnumerateArray().Select(id=>id.GetUInt64()).ToHashSet()));
                    // included_skus {sku: item_name}; a value that is not a plain name is not indexed (the product itself stays valid).
                    foreach(var item in module.GetProperty("included_skus").EnumerateObject())
                    {
                        if(item.Name.Contains("_LOADOUT_",StringComparison.Ordinal))continue;
                        included.Add(item.Name);
                        if(item.Value.ValueKind==JsonValueKind.String&&item.Value.GetString() is {Length:>0 and <=128} name)
                        {
                            if(!cosmetics.TryGetValue(name,out var skus))cosmetics[name]=skus=[];
                            if(!skus.Contains(item.Name,StringComparer.Ordinal))skus.Add(item.Name);
                        }
                    }
                }
                content[filter]=text;
            }
        }
        string? featured=null;
        if(top.TryGetProperty("featured",out var featuredEntry))
        {
            featured=Document(EntryOf(featuredEntry,".json"));
            using var document=JsonDocument.Parse(featured);
            if(document.RootElement.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Invalid 4.5 store featured page.");
            foreach(var section in document.RootElement.EnumerateObject())
            {
                if(section.Value.ValueKind!=JsonValueKind.Array)throw new InvalidDataException("Invalid 4.5 store featured section.");
                // A featured module is sold as its content listing (featured lists its included skus without item names); only an unlisted one is added.
                foreach(var module in section.Value.EnumerateArray())
                {
                    var product=ProductOf(module);products.TryAdd(product.Sku,product);
                    included.UnionWith(product.Included.Where(sku=>!sku.Contains("_LOADOUT_",StringComparison.Ordinal)));
                }
            }
        }
        (string[],long)? newProducts=null;
        if(top.TryGetProperty("newProducts",out var newEntry))
        {
            using var document=JsonDocument.Parse(Document(EntryOf(newEntry,".json")));
            var value=document.RootElement;
            if(value.ValueKind!=JsonValueKind.Object||!value.TryGetProperty("skus",out var skus)||skus.ValueKind!=JsonValueKind.Array||skus.GetArrayLength()>MaximumEntries
                ||skus.EnumerateArray().Any(sku=>sku.ValueKind!=JsonValueKind.String||!NativeStoreServices.ValidSku(sku.GetString()!))
                ||!value.TryGetProperty("newest_item_time",out var newest)||!newest.TryGetInt64(out var time))
                throw new InvalidDataException("Invalid 4.5 store new-products document.");
            newProducts=(skus.EnumerateArray().Select(sku=>sku.GetString()!).ToArray(),time);
        }
        var images=new Dictionary<string,Entry>(StringComparer.Ordinal);
        if(top.TryGetProperty("images",out var list))
        {
            if(list.ValueKind!=JsonValueKind.Object||list.EnumerateObject().Count()>MaximumEntries)throw new InvalidDataException("Invalid 4.5 store pack images.");
            foreach(var image in list.EnumerateObject())
            {
                if(image.Name.Length>MaximumKey)throw new InvalidDataException("Invalid 4.5 store pack image key.");
                var entry=EntryOf(image.Value,".dds");
                if(entry.Length is <128 or >MaximumImage)throw new InvalidDataException("Invalid 4.5 store pack image entry.");
                images[image.Name]=entry;
            }
        }
        var snapshot=new Snapshot(content,modules,products,featured,newProducts,images)
            {Cosmetics=cosmetics.ToDictionary(entry=>entry.Key,entry=>entry.Value.ToArray(),StringComparer.OrdinalIgnoreCase),Included=included};
        if(localParts)
        {
            snapshot=snapshot with{LocalParts=true};
            NativeLocalCosmetics.EnableCompleteInteriors(snapshot);
            foreach(var (raw,_) in modules)
            {
                using var item=JsonDocument.Parse(raw);
                var sku=item.RootElement.GetProperty("purchase_sku").GetString()!;
                if(!snapshot.LocalOffers.Contains(sku))continue;
                if(item.RootElement.GetProperty("is_available").GetInt32()==1)
                    products[sku]=products[sku] with{Available=true};
                else snapshot.LocalOffers.Remove(sku);
            }
        }
        if(missingItems is null)return snapshot;
        var missing=missingItems(snapshot);
        foreach(var sku in missing)
            if(products.TryGetValue(sku,out var product))products[sku]=product with{Available=false};
        return snapshot with{Unfittable=missing};
    }

    /// <summary>The fields of a 4.5 store module (captured: 20 members; purchase_sku, included_skus {sku:item_name}, current_price, is_available,
    /// attribute_list, loc_name, product_image are the ones the server reads).</summary>
    internal static Product ProductOf(JsonElement module)
    {
        if(module.ValueKind!=JsonValueKind.Object
            ||!module.TryGetProperty("purchase_sku",out var sku)||sku.ValueKind!=JsonValueKind.String||!NativeStoreServices.ValidSku(sku.GetString()!)
            ||!module.TryGetProperty("current_price",out var price)||!price.TryGetInt32(out var cost)||cost is <0 or >NativeStoreServices.MaximumPrice
            ||!module.TryGetProperty("is_available",out var available)||available.ValueKind!=JsonValueKind.Number
            ||!module.TryGetProperty("included_skus",out var included)||included.ValueKind!=JsonValueKind.Object
            ||included.EnumerateObject().Any(item=>!NativeStoreServices.ValidSku(item.Name))
            ||!module.TryGetProperty("attribute_list",out var attributes)||attributes.ValueKind!=JsonValueKind.Array
            ||attributes.EnumerateArray().Any(id=>id.ValueKind!=JsonValueKind.Number||!id.TryGetUInt64(out _)))
            throw new InvalidDataException("Invalid 4.5 store module.");
        static string Text(JsonElement module,string name)=>module.TryGetProperty(name,out var value)&&value.ValueKind==JsonValueKind.String?value.GetString()!:"";
        return new(sku.GetString()!,cost,available.TryGetInt32(out var flag)&&flag==1&&!NativeStore2Services.Withdrawn(sku.GetString()!),
            included.EnumerateObject().Select(item=>item.Name).Distinct(StringComparer.Ordinal).ToArray(),
            Text(module,"loc_name"),Text(module,"product_image"));
    }

    private Entry EntryOf(JsonElement value,string extension)
    {
        if(value.ValueKind!=JsonValueKind.Object
            ||!value.TryGetProperty("file",out var file)||file.ValueKind!=JsonValueKind.String
            ||!value.TryGetProperty("sha256",out var sha)||sha.ValueKind!=JsonValueKind.String
            ||!value.TryGetProperty("length",out var length)||!length.TryGetInt32(out var bytes)||bytes<=0)
            throw new InvalidDataException("Invalid 4.5 store pack entry.");
        var hash=sha.GetString()!;
        if(hash.Length!=64||!hash.All(c=>char.IsAsciiDigit(c)||c is >='a' and <='f')||file.GetString()!=hash+extension)
            throw new InvalidDataException("Invalid 4.5 store pack entry.");
        return new(hash+extension,hash,bytes);
    }
    private string Document(Entry entry)
    {
        if(entry.Length>MaximumDocument)throw new InvalidDataException("A 4.5 store pack document exceeds its bound.");
        var content=ReadBounded(Path.Combine(root,entry.File),MaximumDocument);
        if(content.Length!=entry.Length||Convert.ToHexStringLower(SHA256.HashData(content))!=entry.Sha256)throw new InvalidDataException("A 4.5 store pack document fails its hash.");
        return new System.Text.UTF8Encoding(false,true).GetString(content);
    }
    private static byte[] ReadBounded(string path,int maximum)
    {
        if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("A 4.5 store pack file cannot use a filesystem link.");
        using FileStream source=new(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(source.Length is 0||source.Length>maximum)throw new InvalidDataException("Invalid 4.5 store pack file size.");
        var content=new byte[checked((int)source.Length)];source.ReadExactly(content);return content;
    }
}
