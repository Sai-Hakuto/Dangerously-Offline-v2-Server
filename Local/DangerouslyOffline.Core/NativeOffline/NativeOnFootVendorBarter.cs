using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DangerouslyOffline.Core;

internal static partial class NativeOnFootVendorServices
{
    internal const string Barter=Root+"microresources/trade";
    private sealed record ComponentChange(JsonArray Rows,uint Id,int Before,int After);

    // 337337 TEST, Dec 13: the quote and the two inventory deltas travel together.
    // Overpayment is possible (two 5-point components for a 7-point one).
    private static JsonObject BarterComponents(AccountState account,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        RequireVendor(query,Bartender);
        var locker=NativeOnFootLocker.Locker(account);
        var backpack=NativeOnFootLocker.Backpack(account);
        var changes=new List<ComponentChange>();
        var expected=new Dictionary<uint,int>();
        static NativeDataException Invalid()=>new(400,"Invalid bartender exchange.");
        static (BartenderRow Row,int Quantity) Component(JsonElement element)
        {
            var id=element.GetProperty("id").GetUInt32();
            int count=element.GetProperty("quantity").GetInt32();
            if(count is <1 or >MaximumStack)throw Invalid();
            if(BartenderById.GetValueOrDefault(id) is not {Locker:"components",TradeIn:>0,TradeFor:>0} row)
                throw Refuse(409,"This component cannot be exchanged.","barter-item");
            return (row,count);
        }
        NativeMicroresourceServices.Parse(body,root=>
        {
            var (target,wanted)=Component(root.GetProperty("tradeForItem"));
            expected.Add(target.Id,wanted);
            long offered=0;
            foreach(var entry in root.GetProperty("tradeInItems").EnumerateObject())
            {
                var (row,count)=Component(entry.Value);
                if(entry.Name!=row.Id.ToString(CultureInfo.InvariantCulture)||!expected.TryAdd(row.Id,-count))throw Invalid();
                offered+=(long)count*row.TradeIn;
            }
            if(offered<(long)target.TradeFor*wanted)throw Refuse(409,"Insufficient exchange value.","barter-value");
            int rows=0;
            void Side(string name,JsonObject inventory)
            {
                var side=root.GetProperty(name);
                if(side.EnumerateObject().Select(x=>x.Name).Distinct().Count()!=side.EnumerateObject().Count())throw Invalid();
                NativeMicroresourceServices.Categories(side,ref rows,(category,id,after,before,item)=>
                {
                    if(category!="components"||item.TryGetProperty("missionId",out _)||before>MaximumStack||after>MaximumStack
                        ||!expected.TryGetValue(id,out int remaining))throw Invalid();
                    int delta=after-before;
                    if(delta==0||Math.Sign(delta)!=Math.Sign(remaining)||Math.Abs(delta)>Math.Abs(remaining))throw Invalid();
                    expected[id]=remaining-delta;
                    changes.Add(new(inventory[category]!.AsArray(),id,before,after));
                });
            }
            Side("lockerUpdateData",locker);
            Side("backpackUpdateData",backpack);
            if(expected.Values.Any(delta=>delta!=0))throw Invalid();
        });

        // A retransmission must match the whole post-state. A mixture of old and new
        // rows cannot be repaired by replaying only one half of the exchange.
        static int Held(ComponentChange c)=>NativeOnFootLocker.Row(c.Rows,c.Id,0) is {} row?NativeOnFootLocker.Quantity(row):0;
        if(!changes.All(c=>Held(c)==c.After))
        {
            if(!changes.All(c=>Held(c)==c.Before))throw Refuse(409,"The component inventory changed.","barter-inventory");
            foreach(var change in changes)
            {
                var row=NativeOnFootLocker.Row(change.Rows,change.Id,0);
                if(row is null)change.Rows.Add(NativeOnFootLocker.NewRow(change.Id,change.After));
                else if(change.After==0)change.Rows.Remove(row);
                else row["quantity"]=change.After;
            }
            try{NativeOnFootLocker.Store(account,locker,backpack);}
            catch(InvalidDataException){throw Refuse(409,"Cannot store this exchange.","barter-capacity");}
            Trade("vendor.barter",("rows",Number((ulong)changes.Count)));
        }
        var save=NativeStationModel.Current(account);
        return new JsonObject{["locker"]=locker,["backpack"]=backpack,["credits"]=save.Snapshot.Credits,["debt"]=save.Profile.Debt};
    }
}
