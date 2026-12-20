namespace DangerouslyOffline.Core;

// Reusable dispatches. Save facts, never localized text. A chapter may affect supplies but cannot award a war.
internal static class DirectorDispatch
{
    private sealed record Scene(string Title,string Effect,string Legacy,string RuTitle,string RuEffect,string RuLegacy);
    private static readonly Dictionary<string,Scene> Scenes=new(StringComparer.Ordinal)
    {
        ["convoy.raided"]=new("Cargo missing after convoy raid",
            "Several freighters broke formation under attack. Dock crews are comparing manifests and requesting replacements for missing consignments.",
            "The convoy lost cargo before it could reach the docks.",
            "Караван потерял груз","После нападения транспорты рассеялись. В доках сверяют накладные и ищут замену пропавшим партиям.",
            "Часть груза из атакованного каравана так и не добралась до доков."),
        ["pirate.blockade"]=new("Pirates block freight lanes",
            "Pirates are intercepting inbound traffic. Hauliers are waiting for escorts before risking another run.",
            "Pirate interdictions forced hauliers to suspend regular runs.",
            "Пираты перекрыли грузовые маршруты","Пираты перехватывают корабли на подлёте. Перевозчики ждут сопровождения, прежде чем снова выйти на маршрут.",
            "Из-за пиратских перехватов перевозчики приостановили регулярные рейсы."),
        ["order.military"]=new("Military buyers book cargo space",
            "Quartermasters are bidding for priority freight slots. Civilian wholesalers have been asked to split their next consignments.",
            "Military orders tied up most of the available freight capacity.",
            "Военные резервируют грузовые места","Интенданты выкупают места на ближайших рейсах. Гражданских поставщиков просят разбить груз на несколько партий.",
            "Большая часть свободных трюмов была занята военными поставками."),
        ["mine.collapse"]=new("Tunnel collapse halts production",
            "Rescue crews are clearing a blocked shaft. The mine has stopped dispatching ore while engineers inspect the galleries.",
            "The collapse sent injured miners to the surface and halted ore shipments.",
            "Обвал остановил добычу","Спасатели расчищают завал в шахте. Отгрузку руды остановили до окончания проверки выработок.",
            "После обвала раненых подняли на поверхность, а отгрузку руды остановили."),
        ["refinery.fire"]=new("Fire closes refinery lines",
            "Crews have isolated the damaged lines. Inspectors are checking the remaining tanks before clearing them for use.",
            "The refinery fire put crews and loading equipment out of service.",
            "Пожар на перерабатывающем заводе","Повреждённые линии отключены. Инспекторы проверяют оставшиеся резервуары перед возобновлением работы.",
            "После пожара на заводе часть смены и погрузочной техники выбыла из строя."),
        ["labour.strike"]=new("Shift crews walk out",
            "Shift crews have refused overtime until managers agree to safer rosters. Warehouses are releasing only part of each order.",
            "The walkout left a backlog of shipments at the loading bays.",
            "Забастовка сменных бригад","Бригады отказываются от сверхурочных до пересмотра графика. Склады отпускают заказы по частям.",
            "Из-за забастовки у шлюзов скопились неотправленные грузы."),
        ["fuel.shortage"]=new("Freighters face fuel rationing",
            "Tankers cannot keep up with the diversion traffic. Depots are limiting each uplift and requesting additional fuel.",
            "Fuel rationing left supply ships waiting for departure clearance.",
            "Топливо отпускают по норме","Из-за обходных рейсов танкеры не успевают пополнять запасы. Заправщики ограничили выдачу и запрашивают дополнительные поставки топлива.",
            "Из-за лимитов на заправку суда снабжения задержались в порту."),
        ["medical.emergency"]=new("Clinics request emergency supplies",
            "Clinics are sharing their remaining pharmacy stocks. Dispatchers are giving medicine shipments priority over routine freight.",
            "Emergency medical shipments displaced routine freight.",
            "Клиники запрашивают медикаменты","Клиники делятся остатками лекарств. Диспетчеры пропускают суда с медикаментами вне очереди.",
            "Срочные поставки медикаментов потеснили обычные грузы."),
        ["famine.relief"]=new("Food reserves run low",
            "Distributors have opened reserve stores. Canteens are reducing portions while buyers seek fresh food shipments.",
            "Food rationing put extra pressure on the relief network.",
            "Заканчиваются запасы продовольствия","Открыты резервные склады. Столовые сократили порции, пока снабженцы ищут новые партии продовольствия.",
            "Нормирование продовольствия увеличило нагрузку на службы помощи.")
    };

    internal static (string Title,string Text)? Write(WorldEvent item,bool ru,IReadOnlyDictionary<string,string> values)
    {
        if(!Scenes.TryGetValue(item.Value("kd"),out var scene))return null;
        string Pick(string en,string russian)=>ru?russian:en;
        var title=Pick(scene.Title,scene.RuTitle);
        var a=values.GetValueOrDefault("a");var b=values.GetValueOrDefault("b");
        var war=!string.IsNullOrWhiteSpace(a)&&!string.IsNullOrWhiteSpace(b);
        string context=war?Pick($"Fighting between {a} and {b} disrupted civilian supply routes. ",$"Бои между фракциями {a} и {b} нарушили гражданское снабжение. "):"";
        if(int.TryParse(item.Value("priorPct"),out var before)&&before is >0 and <=100)
            context+=Pick($"The previous appeal reached {before}% of its target. ",$"Предыдущую заявку выполнили на {before}%. ");
        var status=int.TryParse(item.Value("progress"),out var percent)&&percent is >0 and <100
            ?Pick($" Pilots have covered {percent}% of this appeal.",$" Пилоты выполнили эту заявку на {percent}%."):"";
        if(item.Value("finish") is {Length:>0} finish)
        {
            var previous=Pick(scene.Legacy,scene.RuLegacy);
            var (headline,ending)=finish switch
            {
                "supplied"=>(Pick("Relief target met","Помощь поступила в нужном объёме"),
                    Pick("Pilot contributions met the relief target ahead of schedule. Dispatchers have closed this appeal.",
                        "Благодаря помощи пилотов план выполнен досрочно. Диспетчеры закрыли заявку.")),
                "stoodDown"=>(Pick("Wartime dispatch suspended","Военное снабжение приостановлено"),
                    Pick("The conflict is no longer listed as active. Dispatchers have withdrawn the emergency request.",
                        "Конфликт больше не числится активным. Диспетчеры отозвали экстренную заявку.")),
                "contained"=>(Pick("Partial relief delivered","Помощь поступила частично"),
                    Pick("Pilots covered part of the shortfall before the emergency request expired.",
                        "До истечения заявки пилоты успели покрыть часть дефицита.")),
                _=>(Pick("Emergency request expires","Срок экстренной заявки истёк"),
                    Pick("The emergency purchasing window closed before the relief target was met.",
                        "Срок экстренных закупок истёк. Полностью покрыть потребность не удалось."))
            };
            return (headline,context+previous+" "+ending+status);
        }
        if(Scenes.TryGetValue(item.Value("previous"),out var earlier))
        {
            context+=Pick(earlier.Legacy,earlier.RuLegacy)+" ";
            context+=item.Value("cause") switch
            {
                "relief"=>Pick("Pilots covered part of the deficit. Coordinators have redirected the remaining effort. ",
                    "Пилоты частично покрыли дефицит. Координаторы сменили приоритет поставок. "),
                "stalemate"=>Pick("With neither faction ahead, the strain on civilian reserves is growing. ",
                    "Ни одна из сторон не получила перевеса. Нагрузка на гражданские резервы растёт. "),
                "mobilisation"=>Pick("The same ships needed for recovery have now been diverted to the front. ",
                    "Транспорты, на которые рассчитывали аварийные службы, теперь отвлекают на снабжение фронта. "),
                _=>item.Value("kd") switch
                {
                    "pirate.blockade"=>Pick("Raiders have begun patrolling the approaches used by replacement ships. ",
                        "Налётчики теперь дежурят на подходах, которыми пользуются суда с заменой груза. "),
                    "labour.strike"=>Pick("Managers tried to clear the backlog by extending shifts. ",
                        "Чтобы наверстать отставание, руководство попыталось продлить смены. "),
                    "medical.emergency"=>Pick("Local clinics have exhausted their contingency stocks. ",
                        "Местные клиники исчерпали неприкосновенный запас. "),
                    "famine.relief"=>Pick("The next food shipment missed its unloading slot. ",
                        "Очередной транспорт с продовольствием пропустил своё окно разгрузки. "),
                    "convoy.raided"=>Pick("Hauliers pooled their remaining cargo into one convoy. ",
                        "Перевозчики собрали оставшиеся грузы в один караван. "),
                    _=>Pick("Longer detours are consuming the reserves set aside for local traffic. ",
                        "На обходные рейсы уходит топливо, предназначенное для местных перевозок. ")
                }
            };
        }
        return (title,context+Pick(scene.Effect,scene.RuEffect)+status);
    }
}
