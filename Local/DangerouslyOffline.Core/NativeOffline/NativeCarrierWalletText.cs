using System.Globalization;
using static DangerouslyOffline.Core.TerminalLanguage;

namespace DangerouslyOffline.Core;

/// <summary>
/// Read-time display text of carrier wallet rows (CARRIER-WALLET.md): labels and descriptions from the category code and the row's params, in the
/// language of the terminal request (Russian outside one), so wording can change without migrating state. Glyph budget: Basic Latin, Latin-1,
/// Cyrillic (API-CONTRACT.md section 3).
/// </summary>
internal static class NativeCarrierWalletText
{
    /// <summary>Roster roles as the terminal names them (CARRIER-VENDOR.md role keys); a function, not a table: the language is per request.</summary>
    internal static string Role(string key)=>key switch
    {
        "refuel"=>Tr("Заправка","Refuel"),"repair"=>Tr("Ремонт","Repair"),"rearm"=>Tr("Перевооружение","Rearm"),
        "voucherredemption"=>Tr("Бюро обналичивания","Redemption Office"),"shipyard"=>Tr("Верфь","Shipyard"),"outfitting"=>Tr("Снаряжение","Outfitting"),
        "blackmarket"=>Tr("Тайный склад","Secure Warehouse"),"exploration"=>Tr("Картография","Universal Cartographics"),"bartender"=>Tr("Бар","Bar"),
        "vistagenomics"=>"Vista Genomics","pioneersupplies"=>"Pioneer Supplies",
        _=>key,
    };

    /// <summary>Credits with a space every three digits (the terminal's style), sign kept.</summary>
    internal static string Credits(long value)=>value.ToString("#,0",CultureInfo.InvariantCulture).Replace(',',' ');

    /// <summary>The Russian plural of <paramref name="count"/>: one (1, 21), few (2-4, 22-24) or many.</summary>
    internal static string Plural(long count,string one,string few,string many)
    {
        var n=Math.Abs(count)%100;
        var word=n is >=11 and <=14?many:(n%10) switch{1=>one,2 or 3 or 4=>few,_=>many};
        return count.ToString(CultureInfo.InvariantCulture)+" "+word;
    }
    /// <summary>The count with its noun in the language of the request: the Russian plural, or the English one ("1 pilot", "2 pilots"; lt/et: the
    /// catalogue's text of the English singular or plural, passed in through En).</summary>
    private static string Plural(long count,string one,string few,string many,string englishOne,string englishMany)
        =>English?count.ToString(CultureInfo.InvariantCulture)+" "+(Math.Abs(count)==1?englishOne:englishMany):Plural(count,one,few,many);
    private static string Pilots(long count)=>Plural(count,"пилот","пилота","пилотов",En("pilot"),En("pilots")); // lang-ok: plural
    private static string Purchases(long count)=>Plural(count,"покупка","покупки","покупок",En("purchase"),En("purchases")); // lang-ok: plural
    private static string Items(long count)=>Plural(count,"предмет","предмета","предметов",En("item"),En("items")); // lang-ok: plural
    private static string Batches(long count)=>Plural(count,"партия","партии","партий",En("batch"),En("batches")); // lang-ok: plural
    private static string Tonnes(long count)=>count.ToString(CultureInfo.InvariantCulture)+Tr(" т"," t");

    /// <summary>", <commodity>" from an order row's symbol param (spelled out), else "".</summary>
    private static string Good(NativeCarrierWalletRow row)=>row.Text("g") is {Length:>0} symbol?" ("+NativeCarrierOrderRules.Spell(symbol)+")":"";

    /// <summary>The description of <paramref name="row"/> (the category label when its code has no text of its own).</summary>
    internal static string Text(NativeCarrierWalletRow row)
    {
        var n=row.Number("n");
        if(row.Roll==NativeCarrierWalletRow.DailyTotal)switch(row.Code)
        {
            // Simulated hours rolled up into one row per UTC day (NativeCarrierWallet.RollUp).
            case NativeCarrierWallet.Services:
                return Tr("Услуги пилотам за сутки: ","Pilot services for the day: ")+Pilots(row.Number("v"))+", "+Purchases(n)
                    +(row.Number("tax") is >0 and var dayTax?Tr(" (налог "," (tax ")+Credits(dayTax)+" cr)":"");
            case NativeCarrierWallet.Redemption:
                return Tr("Обналичивание за сутки: ","Redemption Office for the day: ")+Pilots(n)+Tr(", ваучеры на ",", vouchers worth ")+Credits(row.Number("val"))
                    +Tr(" cr (доля 25%)"," cr (25% share)");
            case NativeCarrierWallet.BarSales:
                return row.Text("who")=="cmdr"?Tr("Бар за сутки: командир купил ","Bar for the day: commander bought ")+Items(n)+" ("+Purchases(row.Number("h"))+")"
                    :Tr("Бар за сутки: продано посетителям ","Bar for the day: sold to visitors ")+Items(n);
            case NativeCarrierWallet.BarPurchases:return Tr("Бар за сутки: куплено у посетителей ","Bar for the day: bought from visitors ")+Items(n);
            case NativeCarrierWallet.WarehouseSales:return Tr("Тайный склад за сутки: продано ","Secure Warehouse for the day: sold ")+Tonnes(n);
            case NativeCarrierWallet.WarehousePurchases:return Tr("Тайный склад за сутки: куплено ","Secure Warehouse for the day: bought ")+Tonnes(n);
            case NativeCarrierWallet.Orders:
                return Tr("Заказ ","Order ")+(row.Text("o")??"")+Tr(" за сутки: доставлено "," for the day: delivered ")+Tonnes(row.Number("q"))+Good(row)
                    +" ("+Batches(row.Number("h"))+")";
            default:return NativeCarrierWallet.Of(row.Code).Label+Tr(" за сутки"," for the day");
        }
        switch(row.Code)
        {
            case NativeCarrierWallet.Services:
                return Tr("Заправка, ремонт, перевооружение: ","Refuel, repair, rearm: ")+Pilots(row.Number("v"))+", "+Purchases(n)
                    +(row.Number("tax") is >0 and var tax?Tr(" (налог "," (tax ")+Credits(tax)+" cr)":"");
            case NativeCarrierWallet.Redemption:
                return Tr("Обналичивание ваучеров: ","Voucher redemption: ")+Pilots(n)+Tr(", ваучеры на ",", vouchers worth ")+Credits(row.Number("val"))
                    +Tr(" cr (доля 25%)"," cr (25% share)");
            case NativeCarrierWallet.BarSales:
                return row.Text("who")=="cmdr"?Tr("Бар: командир купил ","Bar: commander bought ")+Items(n):Tr("Бар: продано посетителям ","Bar: sold to visitors ")+Items(n);
            case NativeCarrierWallet.BarPurchases:return Tr("Бар: куплено у посетителей ","Bar: bought from visitors ")+Items(n);
            case NativeCarrierWallet.WarehouseSales:return Tr("Тайный склад: продано ","Secure Warehouse: sold ")+Tonnes(n);
            case NativeCarrierWallet.WarehousePurchases:return Tr("Тайный склад: куплено ","Secure Warehouse: bought ")+Tonnes(n);
            case NativeCarrierWallet.Upkeep:
            {
                var parts=new List<string>{Tr("ядро ","core ")+Credits(row.Number("core"))};
                foreach(var key in NativeCarrierManagement.Roles.Select(spec=>spec.Key))
                    if(row.Params?.ContainsKey(key)==true)parts.Add(Role(key)+(row.Text(key+".off")=="1"?Tr(" (приостановлено)"," (suspended)"):"")+" "+Credits(row.Number(key)));
                var text=Tr("Содержание за неделю: ","Weekly upkeep: ")+string.Join(", ",parts);
                return row.Number("short") is >0 and var shortfall?text+Tr("; не хватило ","; short by ")+Credits(shortfall)+" cr":text;
            }
            case NativeCarrierWallet.Modules:
                return row.Text("role") is {} role?Tr("Установка: ","Installed: ")+Role(role):row.Text("theme") is {} theme?Tr("Оформление: ","Livery: ")+theme:NativeCarrierWallet.Of(row.Code).Label;
            // Shipyard contracts (CARRIER-CONTRACTS.md): paid at the order, refunded at a cancel (the units not bought).
            case NativeCarrierWallet.Contracts:
            {
                var item=row.Text("i") is {Length:>0} symbol?NativeCarrierContractRules.DisplayName(row.Text("k")??NativeCarrierContract.Module,symbol):"";
                var units=row.Number("q") is >1 and var q?q.ToString(CultureInfo.InvariantCulture)+" x ":"";
                return (row.Amount>0?Tr("Возврат за контракт ","Refund for contract "):Tr("Контракт ","Contract "))+(row.Text("c")??"")+(item.Length>0?": "+units+item:"");
            }
            case NativeCarrierWallet.Owner:return row.Text("d")=="out"?Tr("Вывод командиру","Withdrawal to commander"):Tr("Пополнение от командира","Deposit from commander");
            // Delivery orders (CARRIER-ORDERS.md): a batch paid from the reserve; the reserve at placement (or a premium change) and its refund.
            case NativeCarrierWallet.Orders:
                return Tr("Заказ ","Order ")+(row.Text("o")??"")+Tr(": доставлено ",": delivered ")+Tonnes(row.Number("q"))+Good(row);
            case NativeCarrierWallet.Reserve when row.Text("o") is {} order:
                return row.Amount<0?Tr("Возврат резерва: заказ ","Reserve refund: order ")+order
                    :Tr("Резерв под заказ ","Reserve for order ")+order+(row.Number("q") is >0 and var tonnes?": "+Tonnes(tonnes)+Good(row):"");
            default:return NativeCarrierWallet.Of(row.Code).Label;
        }
    }
}
