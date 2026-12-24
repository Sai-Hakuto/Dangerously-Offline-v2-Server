using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core.Settings;

public enum GameSettingLocation { SettingsJson, ServerJson }

/// <summary>The value shape. A bool in settings.json is switched by the literals in <see cref="GameSetting.Values"/>; a path may also take the literal values listed there.</summary>
public enum GameSettingKind { Bool, Enum, Number, Path, List, Text }

/// <param name="Setting">Name of the other setting.</param>
/// <param name="Enforced">True: verify_staged_server.py refuses the combination. False: the setting simply has no effect without the other one.</param>
public sealed record GameSettingDependency(string Setting, bool Enforced = false);

/// <summary>One server-owned setting: what the deployment gate checks and what a future admin screen shows.</summary>
/// <param name="Name">EDO_* name, or the server.json path (online.economy.liveImpact).</param>
/// <param name="DefaultValue">The value in force when the setting is absent, as text; null means "feature absent, no value".</param>
/// <param name="Values">Enum and list: the accepted values. Bool in settings.json: the literals that leave the default state, canonical one first. Path: literals allowed instead of a path.</param>
/// <param name="Title">English title for the admin screen (the default language).</param>
/// <param name="Description">English description for the admin screen.</param>
public sealed record GameSetting(string Name, GameSettingLocation Location, GameSettingKind Kind, string? DefaultValue, string Group, string Title, string Description)
{
    /// <summary>Russian title, shown only to a launcher whose user explicitly chose Russian (<see cref="AdminLanguage"/>). Display text only: never an identifier.</summary>
    public string? TitleRu { get; init; }
    /// <summary>Russian description, see <see cref="TitleRu"/>.</summary>
    public string? DescriptionRu { get; init; }
    /// <summary>The title in the requested admin language; English unless the language is Russian and a Russian title exists.</summary>
    public string TitleIn(string? language) => AdminLanguage.IsRussian(language) && TitleRu is { } russian ? russian : Title;
    /// <summary>The description in the requested admin language, see <see cref="TitleIn"/>.</summary>
    public string DescriptionIn(string? language) => AdminLanguage.IsRussian(language) && DescriptionRu is { } russian ? russian : Description;
    /// <summary>Registry helper: the same row with its Russian texts.</summary>
    public GameSetting Russian(string title, string description) => this with { TitleRu = title, DescriptionRu = description };

    public IReadOnlyList<string> Values { get; init; } = [];
    public decimal? Minimum { get; init; }
    public decimal? Maximum { get; init; }
    public IReadOnlyList<GameSettingDependency> Needs { get; init; } = [];
    /// <summary>Settings are read when the host starts (or once, lazily), so a change needs a restart unless stated otherwise.</summary>
    public bool RestartRequired { get; init; } = true;
}

/// <summary>An EDO_* variable that code reads but that is deliberately neither a server setting nor a frozen client name (see <see cref="GameSettingsRegistry.Internal"/>).</summary>
/// <param name="ReadBy">The type (or file) that reads it.</param>
/// <param name="Reason">What it does and why it is not a setting.</param>
public sealed record InternalSwitch(string Name, string ReadBy, string Reason);

/// <summary>
/// The single list of gameplay settings the server owns (docs/REMOTE-SOLO-CUTOVER.md "Adding a server setting"). It drives the exported settings contract, the startup check of
/// the server and, for local offline play, the allowlist of the game process. A new gameplay switch is one row here: no launcher change, and on a remote server no client change.
/// Client hooks stay in <see cref="OfflineLaunchEnvironment.RemoteClientSetting"/>, because they act inside the game process.
/// </summary>
public static class GameSettingsRegistry
{
    private const string Data = "data", Economy = "economy", Missions = "missions", Engineering = "engineering", Carrier = "carrier", Galaxy = "galaxy",
        Director = "director", Justice = "justice", Store = "store", Thargoid = "thargoid", Diagnostics = "diagnostics", Powerplay = "powerplay";
    private static readonly string[] OnWords = ["1", "on", "true"], OneOnly = ["1"], OffWords = ["0", "false", "off"];

    public const string ContractFormat = "edo-server-settings/1";

    /// <summary>Switches of the local in-process hub: remote IRC does not use them, so they are never accepted in settings.json.</summary>
    public static IReadOnlyList<string> LocalOnlyExcluded { get; } = Array.AsReadOnly(new[] { "EDO_PUSH", "EDO_PUSH_PROBE", "EDO_PUSH_ENVELOPE" });

    public static IReadOnlyList<GameSetting> All { get; } = Array.AsReadOnly(new[]
    {
        // Order of the settings.json rows = the order of the former client-exported contract, so a regenerated contract lists the same names in the same order.
        Pack("EDO_ECONOMY_PACK", Data, "Economy pack", "Economy pack directory. Required on the server.")
            .Russian("Экономический пакет", "Каталог пакета экономики. Обязателен на сервере."),
        Pack("EDO_REFERENCE_PRICES", Data, "Reference prices", "Reference price file for modules and ships. Required on the server.")
            .Russian("Эталонные цены", "Файл эталонных цен модулей и кораблей. Обязателен на сервере."),
        Pack("EDO_ENGINEERING_RECIPES", Data, "Engineer recipes", "Engineer recipe file. Required on the server.")
            .Russian("Рецепты инженеров", "Файл рецептов инженеров. Обязателен на сервере."),
        Pack("EDO_PINNED_STARSYSTEMS", Data, "Pinned systems", "Directory of pinned star systems. Required on the server.")
            .Russian("Закреплённые системы", "Каталог закреплённых звёздных систем. Обязателен на сервере."),
        Choice("EDO_ENGINEER_ACCESS", "simplified", Engineering, "Engineer access", "How engineers are unlocked.", "simplified", "open", "missions", "progression", "faithful", "easy")
            .Russian("Доступ к инженерам", "Как открываются инженеры."),
        Choice("EDO_ONFOOT_ENGINEER_ACCESS", "same", Engineering, "On-foot engineer access", "How the 13 on-foot engineers (suits and weapons) are unlocked. same: as the Engineer access setting says. faithful: each asks for an introduction and an invitation. open: all are unlocked, the saved progress is kept.", "same", "faithful", "open")
            .Russian("Доступ к пешим инженерам", "Как открываются 13 пеших инженеров (костюмы и оружие). same: как в настройке «Доступ к инженерам». faithful: у каждого своё знакомство и приглашение. open: открыты все, сохранённый прогресс не меняется."),
        Number("EDO_ENGINEER_OPEN_RANK", 5, 1, 5, Engineering, "Open engineer rank", "The rank at which an engineer is available in open mode.")
            .Russian("Ранг открытых инженеров", "С каким рангом инженер доступен в режиме open."),
        Number("EDO_ENGINEER_INVITE_QTY", 3, 1, 100, Engineering, "Missions before invitation", "How many missions unlock an engineer in missions mode.")
            .Russian("Миссий до приглашения", "Сколько миссий открывают инженера в режиме missions.") with { Needs = [new("EDO_ENGINEER_ACCESS")] },
        Pack("EDO_POWERPLAY_PACK", Data, "Powerplay pack", "Directory of Powerplay digests. Without it the digests are empty.")
            .Russian("Пакет Powerplay", "Каталог дайджестов Powerplay. Без него дайджесты пустые."),
        Pack("EDO_SYSTEM_POI_OVERLAY", Data, "System markers", "File of recorded system markers (RPC18).")
            .Russian("Маркеры систем", "Файл записанных маркеров систем (RPC18)."),
        Pack("EDO_POSTGEN_OVERRIDES", Data, "System overrides", "Directory of system overrides (RPC67). Without it there are no colony stations.")
            .Russian("Правки систем", "Каталог правок систем (RPC67). Без него станций колоний нет."),
        Pack("EDO_SCENARIO_TEMPLATES", Data, "Scenario templates", "File of recorded conflict zone starts and mission encounters (assassination target, settlement massacre).")
            .Russian("Шаблоны сценариев", "Файл записанных стартов зон конфликта и миссионных встреч (убийство цели, бойня в поселении)."),
        Pack("EDO_CONFLICT_OVERRIDES", Data, "War list", "File of wars and civil wars on top of the pack's states.")
            .Russian("Список войн", "Файл войн и гражданских войн поверх состояний пакета."),
        Pack("EDO_MODULE_CATALOGUE", Data, "Module catalogue", "File of module ammunition and rearm prices.")
            .Russian("Каталог модулей", "Файл боезапаса модулей и цен перезарядки."),
        Pack("EDO_MODULE_NAMES", Data, "Module names", "File of module names in English and Russian (the mod manager's table with module clones). Without it the built-in names are used.")
            .Russian("Названия модулей", "Файл названий модулей на английском и русском (таблица менеджера модов с клонами модулей). Без него используются встроенные названия."),
        Pack("EDO_REFERENCE_PRICES_337337", Data, "Reference prices 4.5", "Price file of the 4.5 (client 337337) ships and modules, added on top of the reference prices for 337337 commanders only. Without it they get the reference prices alone.")
            .Russian("Эталонные цены 4.5", "Файл цен кораблей и модулей 4.5 (клиент 337337), добавляется к эталонным ценам только для командиров 337337. Без него им служат одни эталонные цены."),
        Pack("EDO_SECURITY_LEVELS_337337", Data, "Security levels 4.5", "File of the official 4.5 security level of every populated system. 337337 commanders see anarchy systems at these levels (Low, Medium or High Criminal). Without it every anarchy is Low.")
            .Russian("Уровни безопасности 4.5", "Файл официальных уровней безопасности 4.5 всех населённых систем. Командиры 337337 видят анархии с этими уровнями (низкий, средний или высокий криминал). Без него каждая анархия низкая."),
        Choice("EDO_LOG_PACKETS", null, Diagnostics, "Detailed packet log", "full writes a line for every packet; without it only summaries are written.", "full")
            .Russian("Подробный журнал пакетов", "full пишет строку на каждый пакет; без него идут сводки."),
        // DatagramRecorder (server host, docs/PACKET-RECORDER-SPEC.md): a TEST aid for the protocol rewrite. The live server never sets it.
        Toggle("EDO_RECORD_DATAGRAMS", false, OneOnly, Diagnostics, "Record game datagrams", "Test server only: 1 writes every game datagram and the session keys that decrypt it to recordings/datagrams in the workspace. The files hold keys and are never logged. Off: nothing is created or written.")
            .Russian("Запись игровых датаграмм", "Только тестовый сервер: 1 пишет каждую игровую датаграмму и ключи сессии для расшифровки в recordings/datagrams в рабочей папке. В файлах есть ключи, в журнал они не попадают. Выключено: ничего не создаётся и не пишется."),
        Number("EDO_RECORD_DATAGRAMS_MAX_MB", 64, 1, 1024, Diagnostics, "Datagram recording: file size", "Test server only. Largest size of one recording file in MiB; a new file starts when it is reached.")
            .Russian("Запись датаграмм: размер файла", "Только тестовый сервер. Наибольший размер одного файла записи в МиБ; после него начинается новый файл.") with { Needs = [new("EDO_RECORD_DATAGRAMS")] },
        Number("EDO_RECORD_DATAGRAMS_FILES", 16, 1, 64, Diagnostics, "Datagram recording: file count", "Test server only. Most recording files kept in the folder; the oldest is deleted when a new one would exceed it.")
            .Russian("Запись датаграмм: число файлов", "Только тестовый сервер. Наибольшее число файлов записи в папке; самый старый удаляется, когда новый превысил бы его.") with { Needs = [new("EDO_RECORD_DATAGRAMS")] },
        // Session application worker (R3, docs/R3-SESSION-WORKER-SPEC.md; LocalSessionWorkerSettings): the network side of a game session keeps
        // acknowledging and retransmitting while game logic runs. On in the server host; 0 is the rollback to the synchronous path.
        Toggle("EDO_SESSION_WORKER", true, OffWords, Diagnostics, "Session worker", "Game logic of a session runs on its own worker, so the session keeps answering the client while a slow call (a cold mission board) is computed. 0: the previous synchronous path.")
            .Russian("Обработчик сессии", "Игровая логика сессии идёт в отдельном обработчике: сессия отвечает клиенту, пока считается долгий вызов (холодная доска миссий). 0: прежний синхронный путь."),
        Number("EDO_SESSION_INLINE_BUDGET_MS", 250, 0, 600000, Diagnostics, "Session worker: inline budget", "Milliseconds a session waits for a call before it acknowledges the client and sends the reply later. 0: every reply is sent later.")
            .Russian("Обработчик сессии: время ожидания", "Сколько миллисекунд сессия ждёт вызов, прежде чем подтвердить пакет клиенту и отправить ответ позже. 0: каждый ответ уходит позже.") with { Needs = [new("EDO_SESSION_WORKER")] },
        Text("EDO_TEST_DELAY_RPC", null, Diagnostics, "Test delay of a session call", "Test server only: method:milliseconds (for example 80:60000) delays that session call inside its work item, to reproduce a slow handler. The live server never sets it.")
            .Russian("Тестовая задержка вызова сессии", "Только тестовый сервер: метод:миллисекунды (например 80:60000) задерживает этот вызов сессии внутри его задания, чтобы воспроизвести медленный обработчик. Боевой сервер это не задаёт."),
        // Live leases across a restart (server host, OnlineGameHost.LeasePersistVariable, docs/LEASE-RESTART.md). Read once at start.
        Toggle("EDO_LEASE_PERSIST", false, OnWords, Diagnostics, "Keep game sessions over a restart", "Test server first; needs the game runtime that reconnects its tunnel. 1: a game that was connected when the server restarted reconnects with Continue in its main menu, without a relaunch. Only a hash of each session token is kept (live-leases.json beside admin-access.json, owner-only); a lease never lasts longer than its 12 hours. Off: a restart ends every session.")
            .Russian("Сессии переживают перезапуск", "Сначала тестовый сервер; нужен игровой модуль, который переподключает туннель. 1: игра, подключённая во время перезапуска сервера, возвращается кнопкой «Продолжить» в главном меню, без перезапуска через лаунчер. Хранится только хэш токена сессии (live-leases.json рядом с admin-access.json, доступ только владельцу); аренда не живёт дольше своих 12 часов. Выключено: перезапуск завершает все сессии."),
        // Server-owned mod sets, phase S1 (server host, ServerModStore.Variable, docs/mods/SERVER-MODS-S1.md). Read once at start; TEST only.
        Toggle("EDO_SERVER_MODS", false, OnWords, Diagnostics, "Server mod sets (visual)", "Test server only; the live server never sets it. 1: the server keeps one active set of visual-only mod packages in mods/ in the data root; an administrator uploads, stages and applies it from the launcher while nobody plays, and the launcher downloads it before a game starts. Off: no mod routes, and connect ignores a mod set id.")
            .Russian("Наборы модов сервера (визуальные)", "Только тестовый сервер; боевой сервер это не задаёт. 1: сервер хранит один активный набор визуальных пакетов модов в mods/ в папке данных; администратор загружает, сохраняет и применяет его из лаунчера, пока никто не играет, а лаунчер скачивает его перед запуском игры. Выключено: маршрутов модов нет, подключение не смотрит на идентификатор набора модов."),
        // Alarm mode, the commander rescue (server host and game data, NativeAlarmMode.Variable, docs/ALARM-MODE.md). On by default since 2026-12-22.
        Toggle("EDO_ALARM_MODE", true, OffWords, Diagnostics, "Alarm mode (commander rescue)", "The server counts failed game logins (no in-world journal event after the commander login) and the launcher may offer a rescue after 2 in a row; with the player's confirmation the rescue removes all missions without penalty, stores the stuck ship at the nearest reliable station and docks the commander there in a free Sidewinder (backup first). 0: no alarm route, nothing is counted.")
            .Russian("Аварийный режим (спасение командира)", "Сервер считает неудачные входы в игру (после входа командира нет события мира в журнале), и лаунчер может предложить спасение после 2 неудач подряд; с подтверждения игрока спасение снимает все миссии без штрафа, ставит застрявший корабль на хранение на ближайшей надёжной станции и сажает командира туда в бесплатный Sidewinder (сначала резервная копия). 0: маршрута нет, ничего не считается."),
        Toggle("EDO_BLACKMARKET_EVERYWHERE", true, OffWords, Economy, "Black market everywhere", "Every commodity market has a black market.")
            .Russian("Чёрный рынок везде", "Чёрный рынок есть на каждом товарном рынке."),
        Toggle("EDO_BLACKMARKET_BUY", true, OffWords, Economy, "Contraband sales", "Black markets sell contraband to the commander.")
            .Russian("Продажа контрабанды", "Чёрные рынки продают контрабанду командиру."),
        Toggle("EDO_ROUTE_INDEX", true, OffWords, Economy, "Trade route index", "Market index file for route search (about 460 MB, built once per pack). 0 does not build it: route search answers that it is unavailable.")
            .Russian("Индекс торговых маршрутов", "Файл-индекс рынков для поиска маршрутов (около 460 МБ, строится один раз на пакет). 0 не строит его: поиск маршрутов отвечает, что недоступен."),
        Number("EDO_TECHBROKER_PRICE_CREDITS", null, 1, 1_000_000_000, Engineering, "Tech broker price in credits", "A tech broker unlock costs this many credits instead of materials.")
            .Russian("Цена техброкера в кредитах", "Разблокировка у техброкера стоит столько кредитов вместо материалов."),
        new GameSetting("EDO_LOCKED_MODULES", GameSettingLocation.SettingsJson, GameSettingKind.List, null, Store, "Locked modules", "Sell Mk II modules and Powerplay rewards everywhere, without rank or pledge. \"variants\" (test server) adds the hidden Enhanced Performance Thrusters; \"all\" does not include it.") { Values = ["all", "mk2", "powerplay", "variants"] }
            .Russian("Закрытые модули", "Продавать модули Mk II и награды Powerplay везде, без ранга и присяги. \"variants\" (тестовый сервер) добавляет скрытые Enhanced Performance Thrusters; в \"all\" не входит."),
        // Powerplay S1 (docs/powerplay/POWERPLAY-COMPLETION-SPEC.md §0 D8; NativePowerplayPolicy). A lock is stored as its end time at the leave or defect,
        // so a later change of these values never shortens or lengthens a running lock.
        Number("EDO_POWERPLAY_LEAVE_COOLDOWN_HOURS", 24, 0, 720, Powerplay, "Powerplay leave pause", "Hours after leaving a Power before you can pledge again. 0: at once (test server).")
            .Russian("Пауза после выхода из Powerplay", "Сколько часов после выхода из силы нельзя присягнуть снова. 0: сразу (тестовый сервер)."),
        Number("EDO_POWERPLAY_DEFECT_LOCK_DAYS", 7, 0, 60, Powerplay, "Powerplay defect lock", "Days after defecting to another Power during which you cannot pledge or defect again. 0: none (test server).")
            .Russian("Блокировка после перехода", "Сколько дней после перехода к другой силе нельзя присягнуть или перейти снова. 0: без блокировки (тестовый сервер)."),
        Number("EDO_POWERPLAY_PROBATION_ASSIGNMENTS", 2, 0, 10, Powerplay, "Powerplay probation", "Assignments a new member completes before rank progress counts (rank 0 until then). 0: no probation (test server).")
            .Russian("Испытательный срок Powerplay", "Сколько заданий новый участник выполняет, прежде чем засчитывается ранг (до этого ранг 0). 0: без испытательного срока (тестовый сервер)."),
        Toggle("EDO_POWERPLAY_TEST_ASSIGNMENTS", false, OneOnly, Powerplay, "Short Powerplay assignments", "TEST only. Complete five weekly objectives in a single friendly Stronghold. Each needs one qualifying action.")
            .Russian("Короткие задания Powerplay", "Только для TEST. Все пять заданий можно выполнить в одной опорной системе своей державы. Для каждого достаточно одного подходящего действия."),
        Number("EDO_POWERPLAY_DEFECT_CARRY_PERCENT", 50, 0, 100, Powerplay, "Merits kept on defect", "Percent of merits carried over when defecting to another Power.")
            .Russian("Заслуги при переходе", "Какой процент заслуг сохраняется при переходе к другой силе."),
        Choice("EDO_POWERPLAY_MERIT_RATE", "1", Powerplay, "Powerplay merit rate", "Multiplier of every Powerplay merit award. 1 is the official pace (first Power module after about 10-16 hours of focused play).", "0.25", "0.5", "1", "1.5", "2", "3", "4")
            .Russian("Скорость заслуг Powerplay", "Множитель каждой награды заслугами Powerplay. 1 — официальный темп (первый модуль силы примерно за 10–16 часов активной игры)."),
        Choice("EDO_POWERPLAY_CONTACT", "on", Powerplay, "Power Contact actions", "on: collect and hand in at the Power Contact. probe: the contact routes only log the request and change nothing.", "on", "probe")
            .Russian("Действия у контакта силы", "on: получать и сдавать грузы у контакта силы. probe: маршруты контакта только записывают запрос и ничего не меняют."),
        // Permit shop (docs/PERMITS.md, decision D60; NativePermitShop): one scale over the price table, read once.
        Number("EDO_PERMIT_PRICE_PERCENT", 100, 10, 1000, Store, "Permit prices", "Percent of the base price of the system permits sold in the commander terminal (10 M, 25 M or 50 M credits at 100).")
            .Russian("Цены пропусков", "Процент от базовой цены пропусков в системы, которые продаёт терминал командира (10, 25 или 50 млн кредитов при 100)."),
        Toggle("EDO_TECHBROKER_STORE_MODULES", false, OneOnly, Engineering, "Tech broker modules to storage", "Unlocked modules go straight to station storage.")
            .Russian("Модули техброкера на склад", "Разблокированные модули сразу попадают на склад станции.") with { Needs = [new("EDO_TECHBROKER_PRICE_CREDITS")] },
        Toggle("EDO_STORE_IMPORTED_COSMETICS", false, OneOnly, Store, "Imported cosmetics", "Cosmetics from an imported profile count as purchased.")
            .Russian("Импортированная косметика", "Косметика из импортированного профиля считается купленной."),
        Number("EDO_MERC_COINS_PER_PIRATE_MISSION", 3, 0, 1000, Economy, "Coins for pirates", "Mercenary coins for a completed pirate mission.")
            .Russian("Монеты за пиратов", "Монеты наёмников за сданную миссию на пиратов."),
        Choice("EDO_ENGINEER_PRICING", "coins", Engineering, "Engineer payment", "coins deducts coins, credits converts the price to credits.", "coins", "credits")
            .Russian("Оплата инженеров", "coins списывает монеты, credits переводит цену в кредиты."),
        List("EDO_MISSION_OPTIN", Missions, "Extra mission families", "Comma-separated family keys that are offered without a green replay.")
            .Russian("Дополнительные семейства миссий", "Ключи семейств через запятую, которые предлагаются без зелёного воспроизведения."),
        Choice("EDO_MISSION_WOUNDED_WORDING", "wounded", Missions, "Wounded evacuation wording", "wounded: the mission with escape pods (titled after the wounded); refugee: refugee passenger evacuation only, if the client shows the Thargoid line.", "wounded", "refugee")
            .Russian("Формулировка эвакуации раненых", "wounded: миссия с капсулами (название про раненых); refugee: только пассажирская эвакуация беженцев, если клиент покажет строку о таргоидах."),
        Text("EDO_SHADOW_BROKER", null, Missions, "Broker contract tuning", "Live test of the shadow broker contract: u70=<0-4> for a hand-in with material (default 3), records=1 adds material records to the offer and the panel (default off).")
            .Russian("Настройка контракта брокера", "Живая проверка контракта теневого брокера: u70=<0-4> для сдачи с материалом (по умолчанию 3), records=1 добавляет записи материала в предложение и панель (по умолчанию нет)."),
        Toggle("EDO_SHADOW_IDENTITY", false, OneOnly, Missions, "Shadow identity", "Broker contract for a temporary ship identity, a suspicion meter, debts on the identity. Also needs the ShadowBroker key in EDO_MISSION_OPTIN.")
            .Russian("Теневая личность", "Контракт брокера на временную личность корабля, шкала подозрения, долги на личности. Нужен также ключ ShadowBroker в EDO_MISSION_OPTIN.") with { Needs = [new("EDO_MISSION_OPTIN")] },
        Toggle("EDO_ONFOOT_INFERRED", false, OneOnly, Store, "Inferred suits", "Allows buying suits with an inferred, not recorded, id.")
            .Russian("Предполагаемые костюмы", "Разрешает покупку костюмов с выведенным, не записанным id."),
        Number("EDO_MASSACRE_KILLS", null, 1, 100, Missions, "Kills in massacre missions", "Number of targets in new massacre missions.")
            .Russian("Убийств в миссии резни", "Число целей в новых миссиях резни."),
        Text("EDO_MISSION_TESTMODE", "0", Missions, "Mission test mode", "on: nearby targets, small amounts; expiry: also short deadlines; here: targets in the current system; also the ax-* presets.")
            .Russian("Тестовый режим миссий", "on: близкие цели, малые объёмы; expiry: ещё и короткие сроки; here: цели в текущей системе; также пресеты ax-*."),
        // NativeMissionCatalogue.Variable: owner test aid (maintainer 2026-11-22), one offer per enabled mission family at one market; off by default.
        Text("EDO_MISSION_CATALOGUE", null, Missions, "Mission catalogue station", "Test server only. Market id (e.g. 128666762, Jameson Memorial): its mission board, passenger lounge and concourse terminal offer one mission of every mechanic group; <id>:all offers one of every family instead. Empty: off.")
            .Russian("Станция-каталог миссий", "Только тестовый сервер. Id рынка (например 128666762, Jameson Memorial): его доска миссий, зал ожидания и терминал в зале предлагают по одной миссии каждой механики; <id>:all по одной каждого семейства. Пусто: выключено."),
        List("EDO_MISSION_CATALOGUE_SKIP", Missions, "Catalogue: verified mechanics", "Test server only. Comma-separated mechanic group names or family keys the catalogue station leaves out (already verified). Unknown names are logged and ignored.")
            .Russian("Каталог: проверенные механики", "Только тестовый сервер. Имена групп механик или ключи семейств через запятую, которые станция-каталог не предлагает (уже проверены). Неизвестные имена пишутся в лог и пропускаются.") with { Needs = [new("EDO_MISSION_CATALOGUE")] },
        Pack("EDO_MISSION_TEXT_PROBE", Missions, "Mission text probe", "File of text edits for new missions.")
            .Russian("Проба текстов миссий", "Файл правок текста новых миссий.") with { Needs = [new("EDO_MISSION_TESTMODE")] },
        // NativeMissionNoRepRequirement.Variable: owner test aid (maintainer 2026-11-18), the boards serve no reputation requirement record; off by default.
        Toggle("EDO_MISSION_NO_REP_REQUIREMENT", false, OneOnly, Missions, "No reputation requirement", "Test server only. Missions are never locked by reputation: offers carry no reputation requirement. Reputation rewards and penalties stay as they are.")
            .Russian("Без требований к репутации", "Только тестовый сервер. Миссии никогда не блокируются репутацией: в предложениях нет требования к репутации. Награды и штрафы репутации остаются как есть."),
        Text("EDO_THARGOID_ENCOUNTER_TEST", null, Thargoid, "Thargoid encounter test", "Which group answers the Megaship_Damaged_Thargoid scenario. Without a value, with TWMassacre and EDO_TW_WAR the scenario follows the accepted TW mission.")
            .Russian("Тест встречи с таргоидами", "Какая группа отвечает на сценарий Megaship_Damaged_Thargoid. Без значения при TWMassacre и EDO_TW_WAR сценарий следует за принятой TW-миссией."),
        Text("EDO_THARGOID_SIGNAL_TEST", null, Thargoid, "Thargoid signal test", "The event that new rescue missions name.")
            .Russian("Тест сигнала таргоидов", "Событие, которое называют новые миссии спасения."),
        Text("EDO_NHSS_TEST", null, Thargoid, "NHSS signal test", "Group for Thargoid signal sources.")
            .Russian("Тест сигналов NHSS", "Группа для таргоидских источников сигнала."),
        Text("EDO_THARGOID_SCENARIO_TEST", null, Thargoid, "Thargoids in a scenario test", "<scene>:<group>, for example installation:scouts2. One group per session in a scenario the client opened itself.")
            .Russian("Тест таргоидов в сценарии", "<scene>:<group>, например installation:scouts2. Одна группа за сессию в сценарий, который клиент открыл сам."),
        Text("EDO_AX_ZONE_TEST", null, Thargoid, "Thargoid conflict zone test", "<system id64> or <id64>:<Tier>, Tier: Low, Med, High, VeryHigh (default Low). One AX zone in that system; the axzone scene in EDO_THARGOID_SCENARIO_TEST answers its request with one group.")
            .Russian("Тест зоны конфликта с таргоидами", "<id64 системы> или <id64>:<Tier>, Tier: Low, Med, High, VeryHigh (по умолчанию Low). Одна AX-зона в этой системе; сцена axzone в EDO_THARGOID_SCENARIO_TEST отвечает на её запрос одной группой."),
        Choice("EDO_AX_ZONE_MODE", "tiers", Thargoid, "AX conflict zones", "tiers: each tier's own level and the server script (stages, interceptors, score bar, end, sometimes a boss); prototype: the old level with the script; off: the old zone without the script.", "tiers", "prototype", "off")
            .Russian("AX-зоны конфликта", "tiers: свой уровень на каждую интенсивность и серверный сценарий (стадии, перехватчики, полоса счёта, конец, иногда босс); prototype: старый уровень со сценарием; off: старая зона без сценария."),
        PathOr("EDO_RANK_POLICY", Missions, "Rank policy", "Rank progression settings file; off disables progression.", "off", "0", "false")
            .Russian("Политика рангов", "Файл настройки роста рангов; off отключает рост."),
        PathOr("EDO_COMMUNITY_GOALS", Missions, "Community goals", "Weekly goals file; off disables the goals.", "off", "0", "false", "disabled")
            .Russian("Цели сообщества", "Файл недельных целей; off отключает цели."),
        Choice("EDO_ENGINEER_EASY_QUEST", "credits", Engineering, "Easy mode task", "credits asks for 100 credits, commodity asks for 1 food cartridge.", "credits", "commodity")
            .Russian("Задание лёгкого режима", "credits просит 100 кредитов, commodity просит 1 пищевой картридж.") with { Needs = [new("EDO_ENGINEER_ACCESS")] },
        Text("EDO_CARRIER_NPC_TRADE", "on", Carrier, "NPC trade with the carrier", "0/off disables it; a string like buy=75,sell=125,visitors=4,services=480,vouchers=35 tunes it.")
            .Russian("Торговля NPC с носителем", "0/off отключает; строка buy=75,sell=125,visitors=4,services=480,vouchers=35 настраивает."),
        Toggle("EDO_CARRIER_UPKEEP", false, OnWords, Carrier, "Carrier upkeep", "Deducts the carrier's weekly upkeep from its bank.")
            .Russian("Содержание носителя", "Списывает недельное содержание носителя из его банка."),
        PathOr("EDO_GALAXY_PACK", Galaxy, "Galaxy pack", "Directory of galaxy packs; off disables the store.", "off", "0", "false")
            .Russian("Пакет галактики", "Каталог пакетов галактики; off отключает хранилище."),
        Choice("EDO_DISCOVERY_MODE", "fresh", Galaxy, "Discovery mode", "known treats all known bodies as discovered.", "fresh", "known")
            .Russian("Режим открытий", "known считает все известные тела открытыми."),
        // SightsBeacons.Variable (owner request 2026-11-18, docs/SIGHTS-SPAWN.md): the registry's authored tourist beacons; off by default, on for the TEST server.
        Toggle("EDO_SIGHTS_BEACONS", false, OnWords, Galaxy, "Sights beacons", "Test server first. Serves the economy pack's sights-beacons.json: authored tourist beacons in orbit of a planet for the famous sights the official game places but we never captured, so sightseeing tours can visit them (docs/SIGHTS-SPAWN.md). Off: the file is not read and nothing changes.")
            .Russian("Маяки достопримечательностей", "Сначала тестовый сервер. Подаёт sights-beacons.json из экономического пакета: авторские туристические маяки на орбите планеты для известных мест, которые официальная игра ставит, но мы не записали, чтобы туры их посещали (docs/SIGHTS-SPAWN.md). Выключено: файл не читается, ничего не меняется."),
        Choice("EDO_HONK_REVEAL", "off", Galaxy, "Honk reveal", "dss: the FSS discovery scan credits every provable body of the system to the commander when the ship's Detailed Surface Scanner carries the Expanded Probe Scanning Radius blueprint; signals stay hidden (docs/HONK-REVEAL.md).", "off", "dss")
            .Russian("Открытие системы по скану", "dss: скан FSS записывает на командира все доказуемые тела системы, если на детальном сканере поверхности стоит модификация «расширенный радиус зондов»; сигналы остаются скрытыми (docs/HONK-REVEAL.md)."),
        Choice("EDO_UNKEYED_SURFACE", "off", Galaxy, "Surface sites without a system key", "Test server first. In systems served without an official system key the game builds its own bodies, so planet-surface sites stand on wrong or missing bodies. hide: no surface settlement, crater port or surface POI is served there (orbital stations, space POIs and markets stay). remap: as hide until a commander's journal holds the complete body list of the system (FSS finished), then its surface sites are served on similar landable bodies of the game's own system, at least 100 km apart, frozen once and shared (galaxy-discoveries/unkeyed-surface.json). A commander docked at a hidden site keeps it until undocked. off: as before.", "off", "hide", "remap")
            .Russian("Наземные объекты без ключа системы", "Сначала тестовый сервер. В системах без официального ключа игра строит свои тела, и наземные объекты стоят на чужих или несуществующих телах. hide: там не подаются поселения, наземные порты и наземные точки интереса (орбитальные станции, космические объекты и рынки остаются). remap: как hide, пока журнал командира не даст полный список тел системы (FSS завершён); затем наземные объекты подаются на похожих посадочных телах игровой системы, не ближе 100 км друг к другу, один раз и для всех (galaxy-discoveries/unkeyed-surface.json). Командир, стоящий на скрытом объекте, сохраняет его до вылета. off: как раньше."),
        // UnkeyedStationPlanets.Variable (owner 2026-11-29): where the orbital stations of a system without a system key orbit; only with EDO_UNKEYED_SURFACE hide/remap.
        Choice("EDO_UNKEYED_STATIONS", "star", Galaxy, "Orbital stations without a system key", "Test server first. Only with EDO_UNKEYED_SURFACE hide or remap. In systems served without an official system key the game builds its own planets. star: every orbital station orbits the arrival star. planet: once a commander's journal holds the complete body list of the system (nav beacon scan or FSS finished), each station orbits one of the game's own planets, spread over the planets, safely outside the planet, its rings and inside its moons, frozen once and shared (galaxy-discoveries/unkeyed-stations.json); takes effect at the next system load. Without a suitable planet: the star orbit.", "star", "planet")
            .Russian("Орбитальные станции без ключа системы", "Сначала тестовый сервер. Только вместе с EDO_UNKEYED_SURFACE hide или remap. В системах без официального ключа игра строит свои планеты. star: все орбитальные станции на орбите звезды прибытия. planet: когда журнал командира даст полный список тел системы (скан навигационного маяка или завершённый FSS), каждая станция встаёт на орбиту одной из планет игры, по разным планетам, безопасно вне планеты и её колец и внутри орбит её спутников, один раз и для всех (galaxy-discoveries/unkeyed-stations.json); действует со следующей загрузки системы. Нет подходящей планеты: орбита звезды."),
        Pack("EDO_SURFACE_KEEP", Galaxy, "Surface keep-list", "Test server first. A keep-list file (edo-surface-keep/1) turns the surface cut on: in a system without a system key that is not on the list, surface settlements, crater ports and surface POIs do not exist (no market, no missions, no economy or faction share through them); orbital stations stay. A commander docked at a cut site is moved into space next to it at login. Absent or unreadable file: off, as before.")
            .Russian("Список сохраняемых наземных систем", "Сначала тестовый сервер. Файл списка (edo-surface-keep/1) включает отсечение: в системе без ключа, которой нет в списке, наземных поселений, наземных портов и наземных точек интереса нет (ни рынка, ни миссий, ни вклада в экономику и фракции); орбитальные станции остаются. Командира, стоящего на отсечённом объекте, при входе выводят в космос рядом. Нет файла или он нечитаем: выключено, как раньше."),
        Pack("EDO_ENTITLEMENTS", Store, "Entitlements", "The owner's store entitlements file.")
            .Russian("Товарные права", "Файл товарных прав владельца."),
        Pack("EDO_NEWS_FEED", Data, "News feed", "Local News and GalNet news file.")
            .Russian("Лента новостей", "Файл новостей Local News и GalNet."),
        PathOr("EDO_NPC_CARRIERS", Carrier, "NPC carrier routes", "on builds routes from the pack; a file may be given instead; off disables them.", "on", "off", "1", "true", "0", "false")
            .Russian("Маршруты NPC-носителей", "on строит маршруты из пакета; можно указать файл; off отключает."),
        Toggle("EDO_CLIENTTREE_GATE_AUTHORED", false, OneOnly, Galaxy, "Old authored-system filter", "Restores the previous body tree filter for a client without Odyssey.")
            .Russian("Старый фильтр авторских систем", "Возвращает прежний фильтр дерева тел для клиента без Odyssey."),
        List("EDO_ENGINEER_PREFABS", Engineering, "Engineer base prefabs", "Extra comma-separated tokens, or inferred (every base prefab the client carries). An unknown prefab crashes the client.")
            .Russian("Префабы баз инженеров", "Дополнительные токены через запятую или inferred (все префабы баз, которые есть в клиенте). Неизвестный префаб роняет клиент."),
        List("EDO_ONFOOT_ENGINEER_BASES", Engineering, "On-foot engineer base models", "The bases of the 13 on-foot engineers get the engineer port model with the engineer inside. all: every base. off: ordinary ports without the engineer. Or comma-separated market ids.")
            .Russian("Модели баз пеших инженеров", "Базы 13 пеших инженеров получают инженерную модель порта, внутри стоит сам инженер. all: все базы. off: обычные порты без инженера. Можно указать номера рынков через запятую.") with { DefaultValue = "all" },
        Pack("EDO_ENGINEERING_PACK", Engineering, "Custom engineering pack", "File of custom recipes for existing engineers. Several files may be separated by semicolons: they load together or not at all.")
            .Russian("Пакет своего инжиниринга", "Файл своих рецептов у существующих инженеров. Можно несколько файлов через точку с запятой: загружаются вместе или не загружаются вообще."),
        Pack("EDO_ENGINEERING_PACK_NAMES", Engineering, "Engineering pack names", "File of client names the pack may use (one file for the whole list).")
            .Russian("Имена пакета инжиниринга", "Файл клиентских имён, которые может использовать пакет (один файл на весь список).") with { Needs = [new("EDO_ENGINEERING_PACK")] },
        Pack("EDO_SYSTEM_KEYS", Galaxy, "System keys", "File of official system keys.")
            .Russian("Ключи систем", "Файл официальных ключей систем."),
        // NativeSystemKeys.PackTrustedVariable: client-pack keys are always sent; 1 also lets them prove the body tree (honk reveal, entry placements).
        Toggle("EDO_SYSTEM_KEYS_PACK_TRUSTED", false, OneOnly, Galaxy, "Trust client-pack system keys", "1: keys taken from the client's star catalogue count like captured keys (the body tree matches the pack). Off: they are sent, but sites wait for confirmed bodies and the honk reveal does not credit the pack.")
            .Russian("Доверять ключам из клиента", "1: ключи из звёздного каталога клиента считаются как снятые (дерево тел совпадает с пакетом). Выкл.: ключи отправляются, но объекты ждут подтверждённых тел, а открытие по скану не засчитывает пакет.") with { Needs = [new("EDO_SYSTEM_KEYS")] },
        Text("EDO_TW_WAR", null, Thargoid, "Thargoid war on the board", "An edo-tw-war/1 file or here:<Phase>[/<StationState>]. Mission board; EDO_TW_WORLD also reads the file.")
            .Russian("Война с таргоидами на доске", "Файл edo-tw-war/1 или here:<Phase>[/<StationState>]. Доска миссий; файл также читает EDO_TW_WORLD."),
        Toggle("EDO_TW_WORLD", false, OneOnly, Thargoid, "Thargoid war in the world", "Systems from the EDO_TW_WAR file look attacked to the client: system state, stations and the galaxy map.")
            .Russian("Война с таргоидами в мире", "Системы из файла EDO_TW_WAR выглядят для клиента атакованными: состояние системы, станции и карта галактики.") with { Needs = [new("EDO_TW_WAR")] },
        // NativeHuntingGrounds.Variable (docs/TW-WAR-BOARDS-SPEC.md section 14): extra non-human signal region rows; off by default.
        Text("EDO_TW_HUNTING", null, Thargoid, "Thargoid hunting grounds", "1, or up to 8 system names separated by commas or semicolons. Non-human signals appear around those systems (and, with EDO_TW_WORLD, around the war file's Alert and Invasion systems), not on every day. A client sees a change from its next start.")
            .Russian("Охотничьи угодья таргоидов", "1 или до 8 названий систем через запятую или точку с запятой. Вокруг этих систем (а с EDO_TW_WORLD и вокруг систем Alert и Invasion из файла войны) появляются нечеловеческие сигналы, не каждый день. Клиент видит изменение со следующего запуска."),
        // NativeThargoidEscalation.Variable (docs/TW-WAR-BOARDS-SPEC.md section 15): the war escalation lifecycle; off by default.
        Text("EDO_TW_ESCALATION", null, Thargoid, "Thargoid war escalation", "With the stock war file, campaign starts an invasion in Deciat, an alert in Asterope and an incursion in the Coalsack. Defend each region to repel the attack. Use 1 for fronts near a custom war list, or enter up to 8 system names separated by commas. Use off for the static war file only.")
            .Russian("Эскалация войны с таргоидами", "Со штатным файлом войны режим campaign запускает вторжение в Deciat, тревогу в Asterope и появление сигналов в Угольном Мешке. Фронты можно отбить. Для новых фронтов рядом с системами из своего файла укажите 1 или задайте до 8 названий систем через запятую. При off останется только статический список.")
            with { Needs = [new("EDO_TW_WORLD"), new("EDO_TW_HUNTING"), new("EDO_NEWS_WORLD")] },
        // NativeWarAdaptPolicy.CargoVariable (docs/TW-WAR-BOARDS-SPEC.md section 16.4): the share of war-hit deliveries whose customer sends a new drop-off.
        Number("EDO_WAR_CARGO_REDIRECT", 25, 0, 100, Thargoid, "War: delivery redirects", "Percent of accepted deliveries whose destination becomes a Thargoid war system and whose customer then sends a new drop-off nearby. The others complete as agreed. 0 = never, 100 = always (a test aid).")
            .Russian("Война: перенаправление доставок", "Процент принятых доставок, у которых пункт назначения стал системой войны с таргоидами и заказчик присылает новый пункт сдачи рядом. Остальные завершаются как договорено. 0 = никогда, 100 = всегда (для теста).")
            with { Needs = [new("EDO_TW_WAR")] },
        // NativeEscalationPolicy.DayVariable: the escalation's day length, a TEST aid.
        Number("EDO_TW_ESCALATION_DAY_MINUTES", 1440, 1, 1440, Thargoid, "Escalation day length", "Test server only. Real minutes in one escalation day. 1440 is a normal day; 10 makes a day ten minutes long.")
            .Russian("Длина дня эскалации", "Только тестовый сервер. Сколько реальных минут длится один день эскалации. 1440 означает обычный день; 10 означает день длиной десять минут.")
            with { Needs = [new("EDO_TW_ESCALATION")] },
        // NativeStationStateTest.Variable (docs/STATION-STATES.md): one station shows one look; off by default, independent of EDO_TW_WAR/EDO_TW_WORLD.
        Text("EDO_STATION_STATE_TEST", null, Diagnostics, "Station look test", "Test server only. <system id64>:<market id>:<State>, State: UnderAttack, Burning, Repairing, Abandoned, Offline or BurningHuman. That one station shows the look. Abandoned and Offline only on Coriolis, Orbis, outposts and planetary ports, never on Ocellus, and never on the station you are at.")
            .Russian("Тест вида станции", "Только тестовый сервер. <id64 системы>:<id рынка>:<State>, State: UnderAttack, Burning, Repairing, Abandoned, Offline или BurningHuman. Эта одна станция показывает выбранный вид. Abandoned и Offline только на Coriolis, Orbis, аванпостах и планетарных портах, никогда на Ocellus и никогда на станции, где вы находитесь."),
        Toggle("EDO_COLONISATION", false, OnWords, Galaxy, "Colonisation", "Enables playable colonisation.")
            .Russian("Колонизация", "Включает играбельную колонизацию."),
        // NativeColonisationServices.HubVariable: read at serve time by every hub, so switching back to the depot also changes hubs that already exist.
        Choice("EDO_COLONISATION_HUB", "megaship", Galaxy, "Colonisation hub", "megaship: the beacon brings the colonisation megaship and the beacon object, as on the official servers; depot: the earlier orbital construction depot, a fallback if the game misbehaves at the megaship.", "megaship", "depot")
            .Russian("Узел колонизации", "megaship: маяк приводит корабль колонизации и объект маяка, как на официальных серверах; depot: прежнее орбитальное строительное депо, запасной вариант, если игра ведёт себя неправильно у корабля.") with { Needs = [new("EDO_COLONISATION")] },
        // NativeColonisationServices.TestAidVariable: the chat test aids /colony fill, /colony expire and /colony stock. The live server never sets it.
        Toggle("EDO_COLONISATION_TESTAID", false, OneOnly, Diagnostics, "Colonisation test aids", "Test server only: 1 enables /colony fill (finishes the current construction without hauling), /colony expire (its deadline passes now) and /colony stock (puts the goods the construction still needs into your fleet carrier, sold to you in its market for 1 Cr/t).")
            .Russian("Тестовые команды колонизации", "Только тестовый сервер: 1 включает /colony fill (завершает текущее строительство без доставки), /colony expire (его срок истекает сейчас) и /colony stock (кладёт недостающие строительству товары на ваш флотоносец; его рынок продаёт их вам по 1 кр/т).") with { Needs = [new("EDO_COLONISATION")] },
        Toggle("EDO_NEWS_WORLD", false, OneOnly, Galaxy, "War and colonisation news", "The Thargoid war and colonisation stages appear in Local News and GalNet.")
            .Russian("Новости войны и колонизации", "Война с таргоидами и этапы колонизации выходят в Local News и GalNet.") with { Needs = [new("EDO_TW_WAR"), new("EDO_COLONISATION")] },
        // NativeNewsHooks.Variable (docs/news/NEWS-HOOKS.md): contract momentum, notable mission outcomes and faction states in the news; off by default.
        Toggle("EDO_NEWS_HOOKS", false, OneOnly, Galaxy, "Contract and faction news", "Faction momentum from completed contracts, notable mission outcomes and faction states such as Boom or Lockdown appear in Local News and GalNet.")
            .Russian("Новости контрактов и фракций", "Рост и падение фракций от выполненных контрактов, заметные итоги миссий и состояния фракций (бум, изоляция и другие) выходят в Local News и GalNet."),
        // NativeBgsServices.InterventionVariable (docs/factions/INTERVENTION-SPEC.md, slice S1): commander interventions on the plain BGS; off by default.
        Toggle("EDO_INTERVENTION", false, OneOnly, Galaxy, "Faction interventions", "A commander Allied with a faction can send it into a chosen system within 20 ly (/intervene); the faction's boards then offer missions there, and enough completed missions bring the faction into that system.")
            .Russian("Интервенции фракций", "Командир со статусом «Союзник» может отправить фракцию в выбранную систему в пределах 20 св. лет (/intervene); доски фракции предлагают туда миссии, и при достаточном числе выполненных миссий фракция приходит в эту систему."),
        Text("EDO_OPERATIONS", null, Missions, "Operations", "1/on/true enables the lobby; a pack path adds the catalogue and the recorded starts.")
            .Russian("Операции", "1/on/true включает лобби; путь к пакету добавляет каталог и записанные старты."),
        // Client hook (also in OfflineLaunchEnvironment.RemoteClientSetting) AND server switch: the guard-mode probe (NativeGuardProbe, spec
        // 2026-11-12-edo-guard-probe-design.md). In the game: phase-0 thread observers plus the phase-1 machine. On the server: "/guard" and the
        // poll route GuardProtocol.Route answer only with 1 (NativeGuardProbeServices); the live server leaves it off, so its clients never arm.
        Toggle("EDO_GUARD_PROBE", false, OneOnly, Diagnostics, "Guard mode probe", "Test server only: 1 enables /guard on|off|status and the poll route; the AI takes the helm of the player's ship in the probe client.")
            .Russian("Проба режима охраны", "Только тестовый сервер: 1 включает /guard on|off|status и маршрут опроса; ИИ берёт штурвал корабля игрока в клиенте пробы."),
        // Client hook (also in RemoteClientSetting) AND server switch: the autopilot probe (NativeAutopilotProbe, EDO-autopilot-scratch/REPORT.md). In the
        // game it needs the guard probe armed; on the server "/autopilot" and the poll route answer only with 1. The live server leaves it off.
        Toggle("EDO_AUTOPILOT_PROBE", false, OneOnly, Diagnostics, "Autopilot probe", "Test server only: 1 enables /autopilot target|fly|stop|status and the poll route; the game's own cruise duty flies the player's ship in supercruise to the locked destination (probe client with the guard probe).")
            .Russian("Проба автопилота", "Только тестовый сервер: 1 включает /autopilot target|fly|stop|status и маршрут опроса; собственная задача круиза игры ведёт корабль игрока в суперкруизе к выбранной цели (клиент пробы вместе с пробой охраны)."),
        // Client hook only (also in RemoteClientSetting): the guard probe's pinned seat lookup, "0x<rva>:<64 hex prologue>" (NativeGuardProbe.LookupVariable).
        // A registry row so the bootstrapper hands it to the game; the server never reads it.
        Text("EDO_GUARD_LOOKUP_RVA", null, Diagnostics, "Guard probe: seat lookup address", "Test client profile only: 0x<rva>:<64 hex> pins the seat lookup function; without it the probe refuses (lookup-unpinned).")
            .Russian("Проба охраны: адрес поиска кресла", "Только профиль тестового клиента: 0x<rva>:<64 hex> закрепляет функцию поиска кресла; без него проба отказывает (lookup-unpinned)."),
        // Client hook only (also in RemoteClientSetting): the honk tree (NativeHonkTree, docs/HONK-REVEAL.md). A registry row so the bootstrapper hands
        // it to the game; the server never reads it (its route answers only with EDO_HONK_REVEAL on).
        Choice("EDO_HONK_TREE", "off", Diagnostics, "Honk reveal: client body tree", "Test client profile only: report sends the client's generated body tree of each system to the honk reveal; refresh also makes the game re-read the system's discoveries after the honk, without a relog.", "off", "report", "refresh")
            .Russian("Раскрытие по хонку: дерево тел клиента", "Только профиль тестового клиента: report отправляет серверу сгенерированное клиентом дерево тел каждой системы для раскрытия по хонку; refresh также заставляет игру перечитать открытия системы после хонка, без перезахода."),
        // NativeBgsServices.FactionWarsVariable (docs/faction-wars/SPEC-2026-11-20.md 4.3, 10.2): staged faction wars with treasuries; TEST only, the live server never sets it.
        Choice("EDO_FACTION_WARS", "0", Economy, "Faction wars", "Test server only. 1: wars between minor factions run in stages (preparation, opening, escalation, wind-down), cost the factions money from their real assets and tell their story in the news, in the systems the background simulation runs. 2: also wars in systems nobody visits. 0 or anything else: off, as before.", "0", "1", "2")
            .Russian("Войны фракций", "Только тестовый сервер. 1: войны малых фракций идут по стадиям (подготовка, начало, эскалация, затухание), стоят фракциям денег из их реальных активов и рассказываются в новостях, в системах, которые моделирует фоновая симуляция. 2: также войны в системах, где никто не бывает. 0 или любое другое значение: выключено, как раньше."),
        // NativeFactionWars.NamedVariable (owner FW-D40): the server switch for naming a decisive commander in war news; each commander can still opt out with /news name off.
        Toggle("EDO_FACTION_WARS_NAMED", true, OffWords, Economy, "Faction wars: named commanders", "With faction wars on, the news may name a commander who decided a war, as the game shows the name (a shadow identity shows its ship instead); a commander can refuse with /news name off. 0: never name anyone.")
            .Russian("Войны фракций: имена командиров", "При включённых войнах фракций новости могут назвать командира, решившего исход войны, так, как имя показывает игра (теневая личность показывает вместо него корабль); командир может отказаться командой /news name off. 0: никого не называть.") with { Needs = [new("EDO_FACTION_WARS")] },

        // Fresh Windows packages opt into these gameplay features explicitly. Missing switches stay off for existing hosts.
        Toggle("EDO_ZONE_FLOW_45", false, OneOnly, Missions, "4.5 conflict zones", "Enable scored space battles, capital ship arrivals and tiered AX reinforcements. This does not force a conflict or change ground scores.")
            .Russian("Зоны конфликта 4.5", "Включает подсчёт очков в космических боях, прибытие крупных кораблей и подкрепления в AX-зонах по сложности. Не создаёт конфликтов и не меняет наземный счёт."),
        Toggle("EDO_COLONISATION_CARRIER", false, OnWords, Galaxy, "Colonisation from a carrier", "Claim a surveyed system from your own carrier through F10. Distance affects delivery cost and travel time. Normal construction requirements apply.")
            .Russian("Колонизация с носителя", "Заявка на исследованную систему через F10 на своём носителе. Цена и срок доставки зависят от расстояния. Требования к строительству остаются обычными.") with { Needs = [new("EDO_COLONISATION")] },
        Toggle("EDO_CARRIER_CONTRACTS", false, OnWords, Carrier, "Carrier contracts", "Order ships and modules for your carrier through the terminal. The order is charged at the main menu before delivery.")
            .Russian("Контракты носителя", "Заказ кораблей и модулей на свой носитель через терминал. Оплата списывается в главном меню перед доставкой."),

        Switch("online.economy.stateMarketEffects", Economy, "State effects on markets", "Layer of faction state consequences on markets.")
            .Russian("Влияние состояний на рынок", "Слой последствий состояний фракций на рынке."),
        Whole("online.economy.opportunisticSellPercent", DangerouslyOffline.Core.Economy.EconomySettings.DefaultOpportunisticSellPercent, 0, 100, Economy, "Opportunistic buyer price",
                "Percent of the galactic average a large station pays for a legal good it does not trade, and the price a buy-only good sells back at. The player can always sell, without profit. 0 turns it off.")
            .Russian("Цена случайного покупателя", "Процент средней галактической цены, который крупная станция платит за законный товар, которым не торгует, и цена обратной продажи товара, который станция только продаёт. Продать можно всегда, но без выгоды. 0 выключает."),
        Switch("online.economy.liveStates", Economy, "Live states", "Faction state schedule.")
            .Russian("Живые состояния", "Расписание состояний фракций."),
        Switch("online.economy.liveBoard", Economy, "Live board", "Missions read the station's supply and demand.")
            .Russian("Живая доска", "Миссии читают спрос и предложение станции."),
        Switch("online.economy.passengerRoutes", Economy, "Passenger routes", "Network of passenger routes between hubs.")
            .Russian("Пассажирские маршруты", "Сеть пассажирских маршрутов между хабами."),
        Switch("online.economy.passengerLongRange", Economy, "Long-range expeditions", "Long-range expedition template in passenger lounges.")
            .Russian("Дальние экспедиции", "Шаблон дальних экспедиций в залах ожидания.") with { Needs = [new("EDO_MISSION_OPTIN")] },
        Switch("online.economy.liveImpact", Economy, "Mission impact on the economy", "Completed missions move faction economy and security.")
            .Russian("Влияние миссий на экономику", "Завершённые миссии двигают экономику и безопасность фракций.") with { Needs = [new("online.economy.liveStates", Enforced: true)] },
        Switch("online.economy.neighbourField", Economy, "Shortages at neighbours", "Shortages and surpluses spread to neighbouring systems.")
            .Russian("Дефициты у соседей", "Дефициты и избытки расходятся на соседние системы.") with { Needs = [new("online.economy.liveStates", Enforced: true)] },
        Switch("online.economy.colonyLevels", Economy, "Colony levels", "Test server only: a colony's security, wealth, standard of living, development, tech level, population and links follow its finished facilities.")
            .Russian("Уровни колоний", "Только тестовый сервер: безопасность, богатство, уровень жизни, развитие, технологии, население и связи колонии следуют её достроенным объектам.") with { Needs = [new("EDO_COLONISATION")] },
        Switch("online.economy.colonyPiracy", Economy, "Pirate colonies", "Test server only: Pirate Base installations pay the architect 25 % of the simulated goods losses within 20 ly (at most 2,000,000 Cr a day per base) and show Pirate Attack.")
            .Russian("Пиратские колонии", "Только тестовый сервер: пиратские базы платят архитектору 25 % симулированных потерь товаров в радиусе 20 св. лет (не больше 2 000 000 кр в день на базу) и включают Pirate Attack.") with { Needs = [new("online.economy.colonyLevels", Enforced: true)] },
        Switch("online.economy.colonyPiracyAnarchy", Economy, "Pirate colonies turn Anarchy", "Test server only: a colony whose facilities sum to security -8 or less for 7 days turns Anarchy, and back after 7 days at 0 or more.")
            .Russian("Пиратские колонии уходят в анархию", "Только тестовый сервер: колония, чьи объекты дают безопасность -8 и ниже 7 дней, становится анархией и возвращается после 7 дней на 0 и выше.") with { Needs = [new("online.economy.colonyPiracy", Enforced: true)] },

        // MissionSettings.Logic (docs/MISSION-LOGIC-SPEC.md 13.4): off until the owner signs off; the TEST server sets diversity (slice 1). The planner value comes with slice 3.
        new GameSetting("online.missions.logic", GameSettingLocation.ServerJson, GameSettingKind.Enum, "off", Missions, "Mission board logic",
            "off: the boards as before. diversity: the board diversity shaper (no clones, at most two look-alikes to one system, caps per mission name, destination system, cargo and faction, at most two black boxes per board; wing mining, supply and delivery offers of several factions for one commodity always stay, capped per faction).")
            { Values = MissionSettings.LogicValues }
            .Russian("Логика доски миссий", "off: доски как раньше. diversity: выравнивание разнообразия доски (без клонов, не больше двух похожих миссий в одну систему, пределы на название, систему назначения, груз и фракцию, не больше двух чёрных ящиков на доску; крыловые миссии на добычу, поставку и доставку от разных фракций на один товар всегда остаются, предел на фракцию)."),
        new GameSetting("online.missions.payout", GameSettingLocation.ServerJson, GameSettingKind.Enum, "balanced", Missions,
            "Mission payouts", "Balanced uses EDO bonuses. Vanilla-like uses estimates from recorded offers without extra board, distance or rank bonuses. Accepted missions keep their quoted pay.")
            { Values = MissionSettings.PayoutValues }
            .Russian("Оплата миссий", "Balanced сохраняет баланс EDO. Vanilla-like использует оценки по записям игры без дополнительных надбавок доски, расстояния и ранга. Оплата принятых миссий сохраняется."),
        // MissionSettings.Premiums (docs/MISSION-LOGIC-SPEC.md 11.2, owner 2026-11-21): the far-star premium on the board-priced families and the time-limit tiers.
        Switch("online.missions.premiums", Missions, "Mission premiums (Balanced)", "Only in Balanced mode. Far-from-star premium for ground, settlement and NPC jobs (up to x3 at 300,000 ls) and time-limit tiers for every offer (6 h or less x1.5, 24 h or less x1.25, 7 days or more x0.75).")
            .Russian("Надбавки миссий (баланс EDO)", "Только для баланса EDO. Надбавка за удалённость от звезды для наземных, поселенческих и NPC-заданий (до x3 на 300 000 св. с) и множители за срок (6 ч и меньше x1.5, до 24 ч x1.25, 7 дней и больше x0.75)."),
        // MissionSettings.SmuggleEvasion (owner 2026-11-23, NativeSmuggleEvasion, docs/missions/SMUGGLE-SCAN.md 5): the base chance a ship scan misses mission cargo.
        Whole("online.missions.smuggleEvasion", 30, 0, 60, Missions, "Smuggling scan evasion", "Base chance in percent that a ship scan misses the cargo of a smuggling mission, so it does not fail: plus 20 in anarchy, plus 10 at low security, minus 15 at high security, kept between 5 and 60. 0 turns it off.")
            .Russian("Уклонение от сканирования", "Базовый шанс в процентах, что сканирование корабля не найдёт груз контрабандного задания и задание не провалится: плюс 20 в анархии, плюс 10 при низкой безопасности, минус 15 при высокой, в пределах от 5 до 60. 0 отключает."),
        // MissionSettings.ScanDefenders (owner 2026-11-23, docs/missions/SCAN-DEFENDERS.md): tier 7-8 planetary scans guarded by skimmers, opt-in.
        Switch("online.missions.scanDefenders", Missions, "Defended planetary scans", "Planetary scan offers of tier 7-8 are guarded by skimmers at the scan site and pay 20% more; pirates may chase you on the way back. Fighting at the site of such a scan is not a crime.")
            .Russian("Охраняемые сканирования", "Задания планетарного сканирования уровня 7-8 охраняются скиммерами на точке сканирования и платят на 20% больше; на обратном пути могут напасть пираты. Бой на месте такого сканирования не считается преступлением."),
        // MissionSettings.InSystemShare (owner 2026-11-28, NativeMissionDiversity rule D12): in-system offers per board surface with logic diversity.
        Whole("online.missions.inSystemShare", 30, 0, 100, Missions, "In-system mission share", "With the diversity board logic: at most this percent of each board's offers (mission board, passenger lounge, on-foot terminal, each on its own) sends the commander to a place in the giver's own system, when a populated system is in reach; the rest go to other systems. A system with no populated neighbour, or a kind of job with no candidate there, fills the board in-system. Wing delivery and mining offers, home hand-ins and war zone jobs are not counted. 100 turns it off.")
            .Russian("Доля миссий внутри системы", "При логике доски diversity: не больше этого процента предложений каждой доски (доска миссий, зал пассажиров, наземный терминал, каждая отдельно) ведут в собственную систему выдающего, если рядом есть населённая система; остальные ведут в другие системы. Система без населённых соседей или вид работы без кандидатов там заполняет доску миссиями внутри системы. Крыловые доставки и добыча, сдача у выдающего и задания зоны войны не считаются. 100 выключает правило."),

        Switch("online.director.enabled", Director, "Event director", "Generates events.")
            .Russian("Режиссёр событий", "Генерирует события."),
        Switch("online.director.markets", Director, "Market shocks", "Events change markets.")
            .Russian("Рыночные шоки", "События меняют рынки.") with { Needs = [new("online.director.enabled")] },
        Switch("online.director.states", Director, "States from events", "Events set faction states.")
            .Russian("Состояния от событий", "События задают состояния фракций.") with { Needs = [new("online.director.enabled"), new("online.director.markets"), new("online.economy.liveStates")] },
        Switch("online.director.news", Director, "Event news", "Local News, GalNet and /events.")
            .Russian("Новости событий", "Local News, GalNet и /events.") with { Needs = [new("online.director.enabled")] },
        Switch("online.director.devCommands", Director, "Director commands", "/director for administrators.")
            .Russian("Команды режиссёра", "/director для администраторов.") with { Needs = [new("online.director.enabled")] },
        Switch("online.director.realised", Director, "Events near the commander", "Events near active commanders, relief by players, twists.")
            .Russian("События рядом с командиром", "События около активных командиров, облегчение игроками, повороты.") with { Needs = [new("online.director.enabled"), new("online.director.markets")] },
        Switch("online.director.missions", Director, "Event missions", "Extra contracts at events near the commander; handing in a mission eases the event.")
            .Russian("Миссии событий", "Дополнительные контракты на событиях рядом с командиром; сдача миссии облегчает событие.") with { Needs = [new("online.director.enabled"), new("online.director.markets"), new("online.director.realised")] },
        new GameSetting("online.director.seed", GameSettingLocation.ServerJson, GameSettingKind.Number, "0", Director, "Director seed", "A new seed gives a new event history.") { Minimum = 0, Maximum = ulong.MaxValue }
            .Russian("Зерно режиссёра", "Новое зерно даёт новую историю событий."),

        Switch("online.carrierSupport.enabled", Carrier, "Carrier support", "The /carrier support command.")
            .Russian("Поддержка носителем", "Команда /carrier support."),
        Switch("online.carrierSupport.combatCover", Carrier, "Carrier cover", "Request one allied NPC wing near the owner's carrier in a human space conflict.")
            .Russian("Прикрытие носителя", "Вызов союзного звена NPC у личного носителя в космическом конфликте между людьми."),
        Whole("online.carrierSupport.tritiumTonnes", CarrierSupportSettings.DefaultTritium, CarrierSupportSettings.MinimumTritium, CarrierSupportSettings.MaximumTritium, Carrier, "Tritium per call", "Tonnes of tritium per call.")
            .Russian("Тритий за вызов", "Тонн трития за один вызов."),
        Whole("online.carrierSupport.cooldownSeconds", CarrierSupportSettings.DefaultCooldown, CarrierSupportSettings.MinimumCooldown, CarrierSupportSettings.MaximumCooldown, Carrier, "Pause between calls", "Seconds until the next call.")
            .Russian("Пауза между вызовами", "Секунд до следующего вызова."),
        Whole("online.carrierSupport.maxPositionAgeSeconds", CarrierSupportSettings.DefaultMaxPositionAge, CarrierSupportSettings.MinimumPositionAge, CarrierSupportSettings.MaximumPositionAge, Carrier, "Position age", "Maximum age of the commander's position, in seconds.")
            .Russian("Возраст позиции", "Максимальный возраст позиции командира в секундах."),
        new GameSetting("online.carrierSupport.sameSystemJump", GameSettingLocation.ServerJson, GameSettingKind.Bool, "true", Carrier, "Jump within the system on a call",
            "A carrier call inside its own system plays the normal jump. Off: the countdown runs on the server only and the carrier then moves without the jump sequence.")
            .Russian("Прыжок внутри системы по вызову", "Вызов носителя в его же системе идёт обычным прыжком. Выкл.: отсчёт идёт только на сервере, затем носитель переносится без сцены прыжка."),

        Switch("online.justice.misfireZeroFine", Justice, "Zero fine for accidental fire", "A civil offence gets a fine of 0 instead of an empty reply.")
            .Russian("Штраф 0 за случайный огонь", "Гражданское нарушение получает штраф 0 вместо пустого ответа."),
        new GameSetting("online.justice.harassmentEnabled", GameSettingLocation.ServerJson, GameSettingKind.Bool, "true", Justice, "Harassment rule", "Repeated attacks on the same victim become an assault.")
            .Russian("Правило преследования", "Повторные нападения на одну жертву становятся атакой."),
        Switch("online.justice.summons", Justice, "Summons", "An overdue lawsuit summons the commander to the plaintiff's station.")
            .Russian("Повестки", "Просроченный иск вызывает командира на станцию истца."),
        new GameSetting("online.justice.crime2Prison", GameSettingLocation.ServerJson, GameSettingKind.Bool, "true", Justice, "Prison after death (4.5)",
            "A 4.5 commander destroyed with a confirmed fine or bounty in that system is sent to the detention berth and pays the rebuy plus the crime debt. Off: the normal rebuy.")
            .Russian("Тюрьма после гибели (4.5)", "Командир 4.5, погибший с подтверждённым штрафом или наградой за голову в этой системе, попадает в место заключения и платит выкуп корабля и долг перед законом. Выкл.: обычный выкуп."),
        new GameSetting("online.justice.crime2PrisonLoan", GameSettingLocation.ServerJson, GameSettingKind.Bool, "true", Justice, "Prison loan (4.5)",
            "When the prison (rebuy plus crime debt) cannot be paid, a loan of up to 10,000,000 cr covers the shortfall (a bank loan, repaid weekly). Off: the normal rebuy and the crime record stays.")
            .Russian("Кредит в тюрьме (4.5)", "Если тюрьму (выкуп корабля и долг перед законом) нечем оплатить, недостающее покрывает кредит до 10 000 000 cr (банковский кредит, погашается еженедельно). Выкл.: обычный выкуп, долг остаётся."),
    });

    /// <summary>
    /// Every other EDO_* variable the code reads: developer, research and diagnostic switches, and two variables set for a child process. Together with the server
    /// settings (<see cref="EnvironmentNames"/>) and the frozen client list (<see cref="OfflineLaunchEnvironment.Approved"/>) this is the complete list of EDO_*
    /// variables (docs/REMOTE-SOLO-CUTOVER.md "Hidden EDO_* switches"). Documentation only: nothing reads this list at run time, it is not in the contract, so
    /// verify_staged_server.py refuses these names in settings.json, the bootstrapper strips them from a local game (<see cref="RemoveUnknownFromLocalProcess"/>)
    /// and a server logs them as environment.unknown. They take effect only in tests or a host started by hand with the variable set.
    /// SettingsContractTests fails when code reads an EDO_* name in none of the three lists, and when a row here is read by nothing.
    /// To promote one to a real setting: move it to <see cref="All"/> and delete its row here.
    /// </summary>
    public static IReadOnlyList<InternalSwitch> Internal { get; } = Array.AsReadOnly(new InternalSwitch[]
    {
        new("EDO_GROUND_CZ_POOL_FILE", "LocalReplicationApplication", "TEST host file with starting points per ground team, 100 to 1000 in steps of five. Read at battle start. The default is 1000."),
        new("EDO_BGS", "NativeBgsServices", "0/off/false disables the background simulation; a research off-switch, the simulation is always on in play."),
        new("EDO_BGS_TICK", "NativeBgsServices", "Tick window HH:MM-HH:MM of the background simulation; for tests that need a tick now."),
        new("EDO_BGS_RETAIN_OWNERS", "NativeBgsServices", "Opt-in simulation experiment. Preserve control and ownership changes outside the active system cache. Measure eviction costs before enabling on a live save."),
        new("EDO_BGS_BACKGROUND", "NativeBgsBackground", "TEST only: id64:radius anchors (e.g. 3238296097059:100, the Colonia region) whose systems the background simulation ticks without a visit; a living-universe experiment (docs/universe-sim/REPORT-2026-11-20.md)."),
        new("EDO_MISSION_CONTEXT", "MissionContextHost", "0/off/false keeps the mission context index (docs/MISSION-LOGIC-SPEC.md slice 0, ~40 MB, read-only, no board reads it yet) from being built; a rollout off-switch until the planner uses it."),
        new("EDO_BOARD_WARMUP", "NativeMissionBoardWarmer", "0/off/false turns the mission board warm-up off (on by default for the solo host); a performance experiment."),
        new("EDO_BODYSITES", "BodySiteCatalog", "Another body-sites directory instead of the economy pack's bodysites; research overlays."),
        new("EDO_CONTROLLER_CAPABILITY_RESEND", "LocalReplicationApplication", "0/off/false disables the capability-key update after a purchase; a protocol experiment."),
        new("EDO_ENGINEERING_PROGRESSION", "NativeEngineeringServices", "Path of an engineering progression seed document; research and capture replays."),
        new("EDO_ENGINEERING_RESKIN", "NativeEngineeringServices", "Path of an engineering reskin document (edo-engineering-reskin/1); research."),
        new("EDO_REPUTATION_EXPLORATION_PER_MCR", "NativeReputationServices", "Tuning of exploration reputation per million credits; balance experiments."),
        new("EDO_REPUTATION_EXPLORATION_SUPERPOWER_PER_MCR", "NativeReputationServices", "Tuning of superpower reputation from exploration; balance experiments."),
        new("EDO_RPC46_VALUES", "LocalReplicationApplication", "RPC46 answer policy for RPC45 keys; the system-key harvest research."),
        new("EDO_SETTLEMENT_SIREN_RULE", "OfflineGameData (NativeSettlementAlarms.SirenRuleFromEnvironment), NativeCombatServices", "Owner siren rule (2026-11-29, docs/justice/SETTLEMENT-ALARM.md): on by default; an on-foot crime at a settlement (locationType bodysite) is booked on the pilot only while the settlement alarm is on (building/room AnyAlarmActivated or Settlement_Alert reported on the scenario channel this visit, not yet ended by AllAlarmsDeactivated, plus a 3 s grace after the end); otherwise it gets the excused reply and nothing is recorded on the pilot. 0/off/false: the earlier behaviour (every recorded on-foot crime booked). Read at each crime/commit; on TEST set it in server.env."),
        new("EDO_TERRAIN_TEST", "OfflineGameData (TerrainTestPass.FromEnvironment)", "TEST server only: path of an edo-terrain-test/1 file (testing_tools/terrain-test): extra surface sites at given latitude, longitude and height on bodies of systems with an official key, to test the terrain stamp under served sites; read once at start. Unset: off, documents unchanged."),
        new("EDO_SPACE_SITES", "SpaceSites", "Another space-sites file instead of the economy pack's space-sites.json; research overlays."),
        new("EDO_STARSYSTEM_OVERLAY", "StarsystemOverlay", "Another starsystem overlay directory, empty disables it; research overlays."),
        new("EDO_TAXI_MOVES_SHIP", "OfflineGameData (NativeTaxiServices.MovesShipFromEnvironment)", "1/on/true: a taxi or dropship ride to a padded market of the current system also moves the current ship there, free and instant (B0, TAXI.md); a test-server aid, off by default."),
        new("EDO_TAXI_LONG_RANGE", "OfflineGameData (NativeTaxiServices.LongRangeFromEnvironment)", "Inter-system Apex taxi rides require official keys and pack coordinates (up to 200 ly). Defaults on for faithful engineer access only. Set 0 to disable or 1 to enable."),
        new("EDO_SYNTHETIC_PLAYERS", "NativeSyntheticPlayers", "0 hides the synthetic players of the galaxy pack (colonisation digests, carrier markers); a research off-switch, they are on whenever the pack has them."),
        new("EDO_TOURIST_BEACONS", "NativeScannableServices", "Path of a private tourist beacon text table (edo-tourist-beacons/1, kept outside Git); unset gives every beacon the generic text."),
        new("EDO_ORGANICS_TABLE", "NativeOrganicServices (NativeOrganicsTable)", "Path of the exobiology species table (edo-organics/1, built from the player's client by testing_tools/organics-extractor, kept outside Git); unset: {workspace}/native-resources/organics-334925.json; missing: organic values 0."),
        new("EDO_UNIMPLEMENTED_CALLS", "LocalReplicationApplication", "reject = refuse controller calls without an implementation, as the harnesses do; a debugging aid that stalls the client."),
        new("EDO_OVERLAY_BRIDGE", "OwnedOfflineGame (set), testing_tools/ReShadeUI (read)", "Set by the bootstrapper for the game process: the overlay add-on's bridge directory. Not a switch."),
        new("EDO_COLONISATION_RADIUS", "OfflineGameData (NativeAuxiliaryServices.ServedClaimRadius)", "1..200: the colonisation_radius in light years advertised by colonisation/claim/candidate_filters instead of the captured 15 (owner request 2026-11-14); absent or invalid: 15. Whether the client honours a larger value is a live test."),
        new("EDO_COLONISATION_TESTSCALE", "OfflineGameData (NativeColonisationServices.TestScaleFromEnvironment)", "A decimal in (0, 1], e.g. 0.01: while EDO_COLONISATION_TESTAID=1 every colonisation construction's required tonnage (the already deployed hub included, applied when read) is multiplied by it and rounded up to at least 1 t per commodity, so hauling is testable in a few trips (owner request 2026-11-16, docs/COLONISATION-PLAYABLE-SPEC.md 10.1); absent, invalid or without the test aids: 1. A TEST-server aid; the live server never sets it."),
        new("EDO_COLONISATION_SECONDARY", "OfflineGameData (NativeColonisationServices.SecondaryFromEnvironment)", "TEST server only, 1/on/true (needs EDO_COLONISATION): an established colony of the commander offers secondary constructions (orbital installations, Odyssey surface settlements and Horizons surface hubs with a known finished form: captured, or named by the staged catalogue and present in the client) in the system map's architect view, and constructioneffort/space/create and planetary/create are served: a construction depot appears, takes deliveries (/colony fill, /colony stock and EDO_COLONISATION_TESTSCALE apply) and the finished facility replaces it at the next game start (docs/COLONISATION-SECONDARY-TEST-MATRIX.md). Absent or anything else: nothing is offered and the create routes stay unserved, as before; facilities that already exist stay served."),
        new("EDO_COLONISATION_PORT_MISSIONS", "OfflineGameData (ColonyPortMissions)", "TEST server only, 1/on/true (needs EDO_COLONISATION): a colony's primary port lists the mission board services (missions, missionsgenerated; official colony ports have them). Off by default because a board at a one-faction generated system was never flown (docs/COLONISATION-PORT-FEATURES.md section 1.4). Absent or anything else: the port has no mission board, as before."),
        new("EDO_ENGINEER_STAT_INVITES", "NativeEngineerAccess (OfflineStatInvites), NativeEngineeringServices.Observe", "Faithful engineer access only (docs/engineers/ENGINEERS-UNLOCK-SPEC.md D3): official reproduces the observed official server, which unlocked two known stat-invite engineers at the next jump without the stat; absent or enforce: a stat invitation needs its counter. A test of the official behaviour, not a player setting."),
        new("EDO_COLONISATION_PORT_LIVERY", "OfflineGameData (ColonyPortLivery), ColonyDepots.LiveryFor", "TEST server only (needs EDO_COLONISATION): CoriolisStationLivery_Contrast_03 or DodecStationLivery_Contrast_03, the two station liveries seen fitted on official colony ports. A colony primary port of the same model (a Coriolis or Dodec template) serves it in livery_modules.stationlivery, and its document stamp moves to the host's start so the client refetches it; every other port keeps none. The smallest visual test of station customisation (docs/ENGINEERS-CLIENT-LIBRARY.md). A port whose architect fitted or removed a livery in the facility customisation panel (starport/owner/livery, docs/COLONISATION-PORT-FEATURES.md section 3) keeps that choice. Absent or anything else: no livery, as before."),
        new("EDO_COLONISATION_STEWARD", "OfflineGameData (ColonySteward), NativeColonyStewardFamily", "TEST server only, 1/on/true (needs EDO_COLONISATION): every finished colony Odyssey settlement of the commander gets a server-assigned 'colony steward' mission that carries the settlement's access grant (GrantAuthorisationLevel, level 3, 4000 m; the objective an official on-foot mission sends), so its doors should open without a card (owner request 2026-11-17, docs/COLONISATION-SECONDARY-TEST-MATRIX.md 12.4.3). The mission cannot be handed in or abandoned and needs a free slot of the 20. Never native-tested. Absent or anything else: no steward missions; existing ones are removed at the next data call."),
        new("EDO_COLONISATION_BUILD_DELAY", "OfflineGameData (NativeColonisationServices.BuildDelayFromEnvironment)", "How long a finished colony port stays under construction before it is operational and the colonisation megaship jumps out: <n>s, <n>m, <n>h or <n>d (a bare number is seconds), at most 30 days; absent or invalid: 7 days (owner, 2026-11-16, docs/COLONISATION-PUBLISH-CRASH.md). Read at publication; a TEST server sets minutes, e.g. 20m."),
        new("EDO_NAVIGATOR","OfflineGameData (NativeNavigatorServices), DangerouslyOffline.Bootstrapper (NavigatorHost)", "1: the Navigator (spec 2026-11-13-edo-navigation-design.md) on a TEST host: the server answers the executor's poll route and the terminal's nav endpoints; a TEST launch profile with the same name starts the key-macro executor in the bootstrapper. Off by default; the live server never sets it."),
        new("EDO_CARRIER_BLIND_ABOARD", "OfflineGameData (NativeCarrierManagement.BlindAboardFromEnvironment)", "TEST server only, 1/on/true: the owner may ride his carrier's blind jump (a system without any local anchor, pose source blind, not proven live); the position before the jump is kept as a rescue point for /carrier rescue and the management op carrier/blind-rescue. Off by default: a blind jump is refused while the owner is aboard and cancelled if he boards later. The live server never sets it."),
        new("EDO_HONK_REVEAL_UNGATED", "OfflineGameData (NativeHonkReveal.FromEnvironment)", "1: with EDO_HONK_REVEAL=dss, the honk reveal skips the engineered Detailed Surface Scanner gate (docs/HONK-REVEAL.md); a TEST-server aid so the owner can test without engineering first, off by default; the live server never sets it."),
        new("EDO_LAUNCHER_HOST", "launcher-ui/src-tauri lib.rs", "Debug builds of the launcher only: path of a development sidecar host."),
        new("EDO_CLIENT_VALUES", "OfflineRuntime (NativeClientValueHooks)", "Experiment: checked numbers changed in the memory of the offline game process at start (docs/CLIENT-VALUES.md); off by default, set in the launch profile, refused in a shared session. Not a server setting: it acts inside the game."),
#if DEV_BUILD
        // Developer builds only (Directory.Build.props EdoDeveloperBuild): a release build carries neither the switch nor its name.
        new("EDO_DEV_SKIP_PILOT_SAVE", "Launcher.Core (PilotSaves, LaunchBuild)", "1 in the launcher sidecar environment only: a developer override that skips the P0 pilot save gate (docs/release/RELEASE-ONBOARDING-SPEC.md); off by default, never settable through a profile or the host API, and stripped from the game process with every other EDO_* entry."),
#endif
    });

    /// <summary>Blocks of server.json that the deployment gate validates. online.justice and online.registration are not validated by these rules.</summary>
    private static readonly string[] GatedBlocks = ["online.economy.", "online.missions.", "online.director.", "online.carrierSupport."];

    public static IReadOnlyList<string> EnvironmentNames { get; } = Array.AsReadOnly(All.Where(s => s.Location == GameSettingLocation.SettingsJson).Select(s => s.Name).ToArray());

    /// <summary>Everything a local game process may receive: the frozen client list plus every registered setting.</summary>
    public static IReadOnlyList<string> LocalGameEnvironmentNames { get; } = Array.AsReadOnly(OfflineLaunchEnvironment.Approved.Union(EnvironmentNames, StringComparer.Ordinal)
        .Union(OfflineLaunchEnvironment.GameOnly, StringComparer.Ordinal).ToArray());

    private static readonly HashSet<string> ServerNames = new(EnvironmentNames, StringComparer.Ordinal), LocalNames = new(LocalGameEnvironmentNames, StringComparer.Ordinal);

    /// <summary>EDO_* names of this process the server does not own. Names only: a value may be private.</summary>
    public static IReadOnlyList<string> UnknownOnServer(IEnumerable<string> names) =>
        names.Where(n => n.StartsWith("EDO_", StringComparison.OrdinalIgnoreCase) && !ServerNames.Contains(n)).Order(StringComparer.Ordinal).ToArray();

    /// <summary>The launcher passes any well-formed EDO_* name. Removes from this process those this build does not know, so they cannot reach code reading the environment.</summary>
    public static IReadOnlyList<string> RemoveUnknownFromLocalProcess()
    {
        var unknown = Environment.GetEnvironmentVariables().Keys.Cast<string>()
            .Where(n => n.StartsWith("EDO_", StringComparison.OrdinalIgnoreCase) && !LocalNames.Contains(n)).Order(StringComparer.Ordinal).ToArray();
        foreach (var name in unknown) Environment.SetEnvironmentVariable(name, null);
        return unknown;
    }

    /// <summary>The text of server-settings-contract.json: deterministic and free of build hashes, so the contract changes only when a rule changes.</summary>
    public static string RenderContract()
    {
        var rules = Json(WriteRules);
        return Json(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("format", ContractFormat);
            writer.WriteStartArray("approved");
            foreach (var name in EnvironmentNames) writer.WriteStringValue(name);
            writer.WriteEndArray();
            writer.WriteStartArray("localOnlyExcluded");
            foreach (var name in LocalOnlyExcluded) writer.WriteStringValue(name);
            writer.WriteEndArray();
            writer.WritePropertyName("rules");
            WriteRules(writer);
            writer.WriteString("rulesSha256", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(rules))));
            writer.WriteEndObject();
        }) + "\n";
    }

    private static void WriteRules(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteStartArray("serverJson");
        foreach (var setting in All.Where(s => s.Location == GameSettingLocation.ServerJson && GatedBlocks.Any(s.Name.StartsWith))) WriteRule(writer, setting);
        writer.WriteEndArray();
        writer.WriteStartArray("settingsJson");
        foreach (var setting in All.Where(s => s.Location == GameSettingLocation.SettingsJson
            && (s.Kind is GameSettingKind.Bool or GameSettingKind.Enum or GameSettingKind.Number || s.Kind == GameSettingKind.List && s.Values.Count > 0))) WriteRule(writer, setting);
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteRule(Utf8JsonWriter writer, GameSetting setting)
    {
        writer.WriteStartObject();
        writer.WriteString("name", setting.Name);
        writer.WriteString("type", setting.Kind.ToString().ToLowerInvariant());
        if (setting.Location == GameSettingLocation.SettingsJson && setting.DefaultValue is { } defaultValue) writer.WriteString("default", defaultValue);
        if (setting.Values.Count > 0)
        {
            writer.WriteStartArray("values");
            foreach (var value in setting.Values) writer.WriteStringValue(value);
            writer.WriteEndArray();
        }
        if (setting.Minimum is { } minimum) writer.WriteNumber("min", minimum);
        if (setting.Maximum is { } maximum) writer.WriteNumber("max", maximum);
        var enforced = setting.Needs.Where(need => need.Enforced).Select(need => need.Setting).ToArray();
        if (enforced.Length > 0)
        {
            writer.WriteStartArray("requires");
            foreach (var need in enforced) writer.WriteStringValue(need);
            writer.WriteEndArray();
        }
        writer.WriteEndObject();
    }

    private static string Json(Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, NewLine = "\n" })) write(writer);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string Invariant(long value) => value.ToString(CultureInfo.InvariantCulture);
    private static GameSetting Pack(string name, string group, string title, string description) => new(name, GameSettingLocation.SettingsJson, GameSettingKind.Path, null, group, title, description);
    private static GameSetting PathOr(string name, string group, string title, string description, params string[] literals) => Pack(name, group, title, description) with { Values = literals };
    private static GameSetting Choice(string name, string? defaultValue, string group, string title, string description, params string[] values) =>
        new(name, GameSettingLocation.SettingsJson, GameSettingKind.Enum, defaultValue, group, title, description) { Values = values };
    private static GameSetting Number(string name, long? defaultValue, long minimum, long maximum, string group, string title, string description) =>
        new(name, GameSettingLocation.SettingsJson, GameSettingKind.Number, defaultValue is { } value ? Invariant(value) : null, group, title, description) { Minimum = minimum, Maximum = maximum };
    private static GameSetting Toggle(string name, bool defaultOn, string[] literals, string group, string title, string description) =>
        new(name, GameSettingLocation.SettingsJson, GameSettingKind.Bool, defaultOn ? "true" : "false", group, title, description) { Values = literals };
    private static GameSetting List(string name, string group, string title, string description) => new(name, GameSettingLocation.SettingsJson, GameSettingKind.List, null, group, title, description);
    private static GameSetting Text(string name, string? defaultValue, string group, string title, string description) => new(name, GameSettingLocation.SettingsJson, GameSettingKind.Text, defaultValue, group, title, description);
    private static GameSetting Switch(string name, string group, string title, string description) => new(name, GameSettingLocation.ServerJson, GameSettingKind.Bool, "false", group, title, description);
    private static GameSetting Whole(string name, long defaultValue, long minimum, long maximum, string group, string title, string description) =>
        new(name, GameSettingLocation.ServerJson, GameSettingKind.Number, Invariant(defaultValue), group, title, description) { Minimum = minimum, Maximum = maximum };
}
