using DangerouslyOffline.Client;
namespace DangerouslyOffline.Core;

internal static class NativeStartupResources
{
    /// <summary>The loading screen texts (GET resources/loadingscreentips): the client shows the strings as sent. POLICY (owner request 2026-12-07): short facts about EDO's own features
    /// from the manual (docs/manual), each checked against the server code (no filler), one line each (English at most 120 characters).
    /// The Russian list for a client that asks with language=ru; every other client (en, another language, none) gets <see cref="LoadingTipsEnglish"/>,
    /// because the game's own font in an English client has no Cyrillic glyphs (owner report: squares). Same rule as the news (LIV-15, NativeNewsLanguage).</summary>
    internal static readonly string[] LoadingTipsRussian=
    [
        "Терминал командира: F10 (клавиша меняется в лаунчере). Работает в игре, не в главном меню.",
        "Одновременно можно держать до 20 активных миссий.",
        "Миссии к станциям далеко от звезды платят больше: x1,5 при 10 000 св. с, до x3 при 300 000 св. с.",
        "Доска миссий следует за спросом станций: доставка дефицитного товара платит больше.",
        "Вклады в банке растут каждую неделю. Если банк закроется, до 1 000 000 кр. на счёте застрахованы.",
        "Кредит: один за раз, на 1-4 недели, равными платежами раз в неделю. Погашение не в банке: +2%.",
        "Штраф из терминала: +25%, спишется при стыковке, скане навигационного маяка или в главном меню.",
        "Случайное попадание по чистому кораблю даёт гражданский иск (/account), а не розыск.",
        "Иск можно оспорить один раз: демократия прощает случайный выстрел, диктатура споров не слушает.",
        "Команды сервера пишутся в чат игры: /help покажет все, вместо / можно писать !.",
        "Маршрут носителя (терминал или /carrier route): прыжки до 500 св. лет, идут, даже когда вы не в игре.",
        "/carrier come вызывает носитель: до 500 св. лет одним прыжком примерно за 15 минут, дальше маршрутом; нужен тритий.",
        "Заказы на носитель: чем выше надбавка, тем быстрее найдётся перевозчик и тем крупнее корабли.",
        "/events в чате покажет события мира рядом; они меняют цены на станциях до 2,5 раза.",
        "Миссии против пиратов дают по 3 монеты наёмника; инженеры берут за работу монеты.",
        "Модули Mk II и награды Powerplay продаются в оснащении без звания и присяги.",
    ];
    /// <summary>The English tips, one per Russian tip in the same order. Basic Latin and the middle dot only (the English game font).</summary>
    internal static readonly string[] LoadingTipsEnglish=
    [
        "Commander terminal: F10 (change the key in the launcher). Works in the game world, not the main menu.",
        "You can hold up to 20 active missions at once.",
        "Missions to stations far from the star pay more: x1.5 at 10,000 ls, up to x3 at 300,000 ls.",
        "The mission board follows station supply and demand: delivering scarce goods pays more.",
        "Bank deposits grow every week. If a bank closes, up to 1,000,000 cr per account is insured.",
        "Loans: one at a time, 1-4 weeks, equal weekly payments. Repaying away from the bank costs +2%.",
        "Fines paid in the terminal: +25%, charged at your next docking, nav beacon scan or main menu.",
        "An accidental hit on a clean ship becomes a civil claim (/account), not a bounty.",
        "A claim can be disputed once: Democracy waives a misfire claim, Dictatorship hears no appeal.",
        "Type server commands in the game chat: /help lists them all, and ! works instead of /.",
        "Carrier routes (terminal or /carrier route): jumps up to 500 ly, flown even while you are offline.",
        "/carrier come calls your carrier: one jump of about 15 min within 500 ly, a route beyond; needs tritium.",
        "Carrier orders: a higher premium finds a hauler sooner and brings bigger ships.",
        "/events in chat lists world events nearby; they move station prices up to x2.5.",
        "Anti-pirate missions pay 3 mercenary coins each; engineers take coins for their work.",
        "Mk II modules and Powerplay rewards are sold in outfitting with no rank or pledge.",
    ];
    /// <summary>Tips 6-8 of the lists above (terminal fines, civil claims, claim disputes) are v1 justice, which a 337337 (Law and Disorder) commander never
    /// reaches (crime2 replaces it). A 337337 commander gets these three v2 facts in their place (owner request 2026-12-10), each checked against the code:
    /// the Copperhead credit price and hosts (V2-CONTENT.md, build_v2_prices.py), black markets only in criminal systems (EconomyTrade.CriminalSystem,
    /// owner POLICY 2026-12-10), the prison loan (NativeBankLoans.PrisonLoanFor: MinLoan up to PrisonLoanCap, one loan at a time).</summary>
    private static readonly string[] LawAndDisorderRussian=
    [
        "Copperhead: 30 000 000 кр. на любой верфи, где продаются Python или Krait Mk II.",
        "Чёрные рынки есть только в криминальных системах, где правит фракция-анархия.",
        "Не хватает денег в тюрьме? Федерация пилотов даст заём от 500 000 до 10 000 000 кр., если нет другого кредита.",
    ];
    private static readonly string[] LawAndDisorderEnglish=
    [
        "Copperhead: 30,000,000 cr at any shipyard that sells the Python or the Krait Mk II.",
        "Black markets exist only in criminal systems: those run by an Anarchy faction.",
        "Short of credits in prison? The Pilots' Federation lends 500,000 to 10,000,000 cr if you have no other loan.",
    ];
    internal const int LawAndDisorderFirst=6;
    internal static readonly string[] LoadingTipsRussian45=Replace(LoadingTipsRussian,LawAndDisorderRussian);
    internal static readonly string[] LoadingTipsEnglish45=Replace(LoadingTipsEnglish,LawAndDisorderEnglish);
    private static string[] Replace(string[] tips,string[] v2){var copy=(string[])tips.Clone();v2.CopyTo(copy,LawAndDisorderFirst);return copy;}
    /// <summary>The tips for the client's <c>language</c> query value (ru, ru-RU: Russian; anything else or none: English) and build (4.5 list for 337337).</summary>
    internal static string[] LoadingTips(string? language,bool lawAndDisorder=false)=>NativeNewsLanguage.Normalize(language)=="ru"
        ?lawAndDisorder?LoadingTipsRussian45:LoadingTipsRussian
        :lawAndDisorder?LoadingTipsEnglish45:LoadingTipsEnglish;

    internal const string TipsPath="/2.0/elite/resources/loadingscreentips";
    /// <summary>A staged tips document (a shared galaxy definition or a reference pack entry, served before <see cref="Read"/>) for the client's
    /// <c>language</c>: unchanged for ru, and unchanged when it has no Cyrillic; otherwise <see cref="LoadingTipsEnglish"/> (the English game font has no
    /// Cyrillic glyphs). Raw and JSON-escaped (\u04xx) Cyrillic both count.</summary>
    internal static NativeDataReply StagedTips(NativeDataReply staged,string? language,bool lawAndDisorder=false)
        =>NativeNewsLanguage.Normalize(language)!="ru"&&(NativeNewsLanguage.Cyrillic(staged.Payload)||staged.Payload.Contains("\\u04",StringComparison.OrdinalIgnoreCase))
            ?NativeDataReply.Json(new{loadingscreentips=lawAndDisorder?LoadingTipsEnglish45:LoadingTipsEnglish}):staged;

    private const string XmlHeader = "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n";
    internal static NativeDataReply? Read(string path, string? language = null, bool lawAndDisorder = false)
    {
        // Fixed answers for a client that starts without staged documents. The caller has checked nothing yet and does so afterwards.
        // powerplay2/powers/list is left out on purpose: an empty Powerplay catalogue crashes the client.
        if (path == TipsPath) return NativeDataReply.Json(new { loadingscreentips = LoadingTips(language, lawAndDisorder) });
        var (status, document) = path switch
        {
            "/2.0/elite/resources/dictionary" => (200, "{\"blacklist\":[],\"whitelist\":[]}"),
            "/2.0/elite/resources/ussregion/list" => (200, XmlHeader + "<data><regions /></data>"),
            "/2.0/elite/resources/loadouts" => (200, "{}"),
            "/2.0/elite/crafting/engineer/list" => (200, "{\"engineers\":{},\"onfootengineers\":{}}"),
            // 204 ends the client's paging of the two colonisation digests before it decodes a body.
            "/2.0/elite/colonisation/galaxydigest_claimed_part" => (204, ""),
            "/2.0/elite/colonisation/galaxydigest_established_part" => (204, ""),
            "/2.0/elite/bodysitestatemachine/progressionstatus" => (200, XmlHeader + "<data></data>"),
            "/2.0/elite/colonisation/claim/deny_starsystems" => (200, "{\"colonisation_deny_starsystems\":[]}"),
            "/2.0/elite/server/news" => (200, ""),
            "/2.0/elite/powerplay2/microresource/list" => (200, "{\"microresources\":[]}"),
            "/2.0/elite/colonisation/management/architect/colonised_systems" => (200, "{}"),
            _ => (0, "")
        };
        return status == 0 ? null : new NativeDataReply(status, document);
    }
}
