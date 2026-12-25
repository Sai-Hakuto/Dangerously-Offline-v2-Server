using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DangerouslyOffline.Core;

public sealed partial class OfflineWorkspace
{
    // Server-side data operations only. The caller owns authentication, the same-PC gate, backup, revision and transaction.
    /// <param name="blocked">Receives the locker rows and categories that cannot be edited (PilotView).</param>
    internal static JsonObject TestResources(AccountState account, JsonArray? blocked = null)
    {
        var save = ResourceSave(account);
        var locker = EditableLocker(account, out var unreadable);
        var materials = new JsonArray();
        foreach (var item in EditableResources(save, locker))
        {
            materials.Add(new JsonObject
            {
                ["id"] = item.Key, ["name"] = item.Name, ["group"] = item.Group, ["count"] = item.Count, ["max"] = item.Max
            });
            if (item.Duplicate && !unreadable.Contains(item.List!)) Block(blocked, "resources." + item.Group, "locker_duplicate", DuplicateText(item), item.Key, item.Name);
        }
        foreach (var list in LockerGroups.Keys.Where(unreadable.Contains)) Block(blocked, "resources." + LockerGroups[list], "locker_unreadable", LockerText);
        return new JsonObject
        {
            ["credits"] = save.Snapshot.Credits, ["arx"] = (long)account.NativeArx.TotalBalance,
            ["mercCoins"] = save.MercCoins, ["materials"] = materials
        };
    }

    private const string LockerText = "This part of the ship locker holds rows the server cannot read, so it cannot be edited. Everything else can.";
    private static string DuplicateText(EditableResource item) => item.Name + " is stored in more than one stack and cannot be edited.";
    /// <summary>The ship locker's lists and the editor's groups.</summary>
    private static readonly Dictionary<string, string> LockerGroups = new(StringComparer.Ordinal) { ["items"] = "goods", ["components"] = "assets", ["datas"] = "data" };

    /// <summary>
    /// A mutable copy of the locker. <paramref name="unreadable"/>: the lists that must stay as they are, because a row has no readable id or quantity
    /// (its room is not known), or all of them when the locker as a whole does not pass the ordinary locker check.
    /// </summary>
    private static JsonObject EditableLocker(AccountState account, out HashSet<string> unreadable)
    {
        unreadable = new(StringComparer.Ordinal);
        try
        {
            // Locker() reads a list of the wrong shape as an empty one; storing that would drop it.
            if (account.NativeProfile.OnFoot?.ShipLocker is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } stored
                && (stored.ValueKind != JsonValueKind.Object || stored.EnumerateObject().Any(list => list.Value.ValueKind != JsonValueKind.Array)))
                throw new InvalidDataException("The ship locker has an unknown shape.");
            var locker = NativeOnFootLocker.Locker(account);
            _ = NativeOnFootLocker.Validate(account, locker);
            foreach (var list in LockerGroups.Keys)
                if (locker[list]!.AsArray().Any(row => row is not JsonObject item || NativeOnFootLocker.Id(item) == 0
                        || item["quantity"] is not JsonValue count || !count.TryGetValue<int>(out var held) || held < 0)) unreadable.Add(list);
            return locker;
        }
        catch (Exception error) when (error is InvalidDataException or ArgumentException or InvalidOperationException or JsonException or FormatException or OverflowException)
        {
            unreadable.UnionWith(LockerGroups.Keys);
            return NativeOnFootLocker.Empty();
        }
    }
    internal static void ApplyTestResources(AccountState account, JsonObject patch)
    {
        try
        {
            if (patch is null || patch.Any(field => field.Key is not ("credits" or "arx" or "mercCoins" or "materials")))
                throw new InvalidDataException("Unknown resource field.");
            var save = EditBase(account);
            // A stored value above a limit (an older rule) may be sent back unchanged; it is never raised.
            var credits = Amount("credits", save.Snapshot.Credits, NativeStationModel.MaximumCredits);
            var arx = Amount("arx", account.NativeArx.TotalBalance, NativeArxLedger.MaximumBalance);
            var coins = Amount("mercCoins", save.MercCoins, NativeMercCoinPolicy.MaximumBalance);
            long Amount(string key, long current, long max) => patch.ContainsKey(key) ? IntegerArgument(patch, key, 0, Math.Max(current, max)) : current;

            // Work on copies. Check shared capacity after the entire batch, allowing a full locker to exchange two stacks.
            var locker = EditableLocker(account, out var unreadable);
            var changedLists = new HashSet<string>(StringComparer.Ordinal);
            var limits = new Dictionary<string, long>(StringComparer.Ordinal);
            List<NativeMaterialStack>? ship = null;
            if (patch.TryGetPropertyValue("materials", out var edits))
            {
                var available = EditableResources(save, locker).ToDictionary(row => row.Key, StringComparer.Ordinal);
                if (edits is not JsonArray changes || changes.Count > available.Count)
                    throw new InvalidDataException("Expected a bounded list of material edits.");
                foreach (var change in changes)
                {
                    if (change is not JsonObject { Count: 2 } row || row["id"] is not JsonValue key
                        || !key.TryGetValue<string>(out var id) || !available.Remove(id, out var item))
                        throw new InvalidDataException("Expected a unique, known material id and a count.");
                    var count = (int)IntegerArgument(row, "count", 0, item.Max);
                    if (count == item.Count) continue;
                    if (item.Ship is { } stack)
                    {
                        ship ??= save.Materials.ToList();
                        var index = ship.FindIndex(held => held.Id == stack.Id);
                        var next = stack with { Quantity = count };
                        if (index < 0) ship.Add(next); else ship[index] = next;
                        continue;
                    }
                    var list = item.List!;
                    if (unreadable.Contains(list)) throw new PilotEditorException(400, "locker_unreadable", LockerText);
                    if (item.Duplicate) throw new PilotEditorException(400, "locker_duplicate", DuplicateText(item));
                    var rows = locker[list]!.AsArray();
                    // A locker already above the shared limit may shrink or be exchanged, never grow.
                    if (changedLists.Add(list)) limits[list] = Math.Max(NativeOnFootVendorServices.LockerCapacity[list], Held(rows));
                    if (count == 0) rows.Remove(item.Held);
                    else if (item.Held is { } existing) existing["quantity"] = count;
                    // Upgrade deductions look for the first row with this id. Keep the new plain stack ahead of mission rows.
                    else rows.Insert(0, NativeOnFootLocker.NewRow(item.Id, count));
                }
            }
            foreach (var list in changedLists)
                if (Held(locker[list]!.AsArray()) > limits[list])
                    throw new InvalidDataException($"The shared locker capacity for {LockerGroups[list]} would be exceeded.");
            static long Held(JsonArray rows) => rows.OfType<JsonObject>().Sum(row => (long)NativeOnFootLocker.Quantity(row));
            var validatedLocker = changedLists.Count == 0 ? (JsonElement?)null : NativeOnFootLocker.Validate(account, locker);
            var changedCredits = credits != save.Snapshot.Credits;
            if (changedCredits || coins != save.MercCoins || ship is not null)
                AssignEdited(account, save with { Snapshot = save.Snapshot with { Credits = credits }, MercCoins = coins, Materials = ship ?? save.Materials });
            if (validatedLocker is { } contents) NativeOnFootLocker.Assign(account, contents);
            account.NativeArx.TotalBalance = (int)arx;
            // The wallet row says where the money came from: a test grant for the installer's test pilot, the editor for everyone else.
            if (changedCredits && (account.NativeSave!.LocalTestStarter || IsTestPilotEmail(account.Email))) NativeWallet.Attribute(account, NativeWallet.Other, "test.grant", "Тестовое начисление"); // lang-ok: stored wallet label
            else if (changedCredits) NativeWallet.Attribute(account, NativeWallet.Other, EditorWalletSource, "Изменено в редакторе пилота"); // lang-ok: stored wallet label (NativeWallet.RowLabel renders English)
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or JsonException or OverflowException)
        {
            throw new InvalidDataException("Invalid pilot resources: " + error.Message, error);
        }
    }

    /// <summary>Wallet source of a credit change made in the pilot editor.</summary>
    internal const string EditorWalletSource = "pilot.editor";

    private static NativeCommanderSave ResourceSave(AccountState account) =>
        account.NativeSave?.ExportCurrent(account) ?? throw new InvalidDataException("The pilot has no native save.");

    private sealed record EditableResource(uint Id, string Name, string Group, int Count, int Max,
        NativeMaterialStack? Ship = null, string? List = null, JsonObject? Held = null, bool Duplicate = false)
    {
        internal string Key => Id.ToString(CultureInfo.InvariantCulture);
    }

    private static IEnumerable<EditableResource> EditableResources(NativeCommanderSave save, JsonObject locker)
    {
        // Like microresources/inventory, expose missing definitions at zero. Extra non-catalogue stacks stay in the save.
        var heldShip = save.Materials.ToDictionary(row => row.Id);
        foreach (var definition in BundledData.NativeMaterials)
        {
            var material = heldShip.GetValueOrDefault(definition.Id, definition);
            yield return new(material.Id, TestMaterialNames.Names[definition.Name], material.Type.ToLowerInvariant(),
                material.Quantity, material.Capacity, Ship: material);
        }
        foreach (var category in NativeOnFootVendorServices.BartenderRows.GroupBy(row => row.Locker))
        {
            var ids = category.Select(row => row.Id).ToHashSet();
            var plain = new Dictionary<uint, (JsonObject Row, long Count, bool Duplicate)>();
            long capacity = NativeOnFootVendorServices.LockerCapacity[category.Key];
            foreach (var row in locker[category.Key]!.AsArray().OfType<JsonObject>())
            {
                var id = NativeOnFootLocker.Id(row);
                var quantity = NativeOnFootLocker.Quantity(row);
                if (!ids.Contains(id) || row["missionId"] is not null || row["ownerId"] is not null || row["powerplayOrigin"] is not null)
                    capacity -= quantity;
                // Two plain stacks of one id: shown as one sum, never edited (which of them the game would use is not known).
                else plain[id] = plain.TryGetValue(id, out var first) ? (first.Row, first.Count + quantity, true) : (row, quantity, false);
            }
            // For Odyssey the same max applies to the SUM of all editable rows in this category; what is held already is always allowed.
            var max = (int)Math.Min(int.MaxValue, Math.Max(Math.Max(0, capacity), plain.Values.Sum(value => value.Count)));
            foreach (var item in category)
            {
                var name = TestMaterialNames.Names[TestMaterialNames.LockerSymbols[item.Id]];
                yield return plain.TryGetValue(item.Id, out var held)
                    ? new(item.Id, name, LockerGroups[category.Key], (int)Math.Min(int.MaxValue, held.Count), max, List: category.Key, Held: held.Row, Duplicate: held.Duplicate)
                    : new(item.Id, name, LockerGroups[category.Key], 0, max, List: category.Key);
            }
        }
    }
    private static class TestMaterialNames
    {
        internal static readonly Dictionary<string, string> Names = BundledData.Catalog
            .Where(row => row.Category is "Raw" or "Manufactured" or "Encoded" or "ShipLocker.Items" or "ShipLocker.Components" or "ShipLocker.Data")
            .ToDictionary(row => row.Id, row => row.Name, StringComparer.OrdinalIgnoreCase);

        // Join the bartender's numeric ids to Local/data/catalog.json symbols via resources/microresources (141504dcc771).
        // Only these common identifiers are needed. Labels, allowed rows, categories and prices come from the existing catalogues.
        internal static readonly Dictionary<uint, string> LockerSymbols = new()
        {
            [128064021] = "graphene", [128672130] = "internalcorrespondence", [128959449] = "chemicalsample",
            [128961524] = "aerogel", [128961526] = "carbonfibreplating", [128961527] = "chemicalcatalyst",
            [128961528] = "chemicalsuperbase", [128961529] = "circuitboard", [128961530] = "circuitswitch",
            [128961531] = "electricalfuse", [128961532] = "electricalwiring", [128961533] = "encryptedmemorychip",
            [128961534] = "epoxyadhesive", [128961537] = "memorychip", [128961538] = "metalcoil",
            [128961539] = "microhydraulics", [128961540] = "microsupercapacitor", [128961541] = "microthrusters",
            [128961542] = "microtransformer", [128961543] = "motor", [128961544] = "opticalfibre",
            [128961545] = "opticallens", [128961547] = "scrambler", [128961549] = "titaniumplating",
            [128961550] = "transmitter", [128961551] = "tungstencarbide", [128961552] = "viscoelasticpolymer",
            [128961556] = "californium", [128961557] = "castfossil", [128961564] = "geneticsample",
            [128961565] = "gmeds", [128961566] = "healthmonitor", [128961567] = "inertiacanister",
            [128961568] = "insight", [128961569] = "insightdatabank", [128961570] = "ionisedgas",
            [128961584] = "personalcomputer", [128961586] = "petrifiedfossil", [128961590] = "syntheticgenome",
            [128961591] = "trueformfossil", [128962315] = "geneticrepairmeds", [128962572] = "rdx",
            [128962573] = "electromagnet", [128962574] = "oxygenicbacteria", [128962575] = "epinephrine",
            [128962576] = "phneutraliser", [128962597] = "buildingschematic", [128962598] = "compactlibrary",
            [128962599] = "deepmantlesample", [128962601] = "infinity", [128962602] = "insightentertainmentsuite",
            [128962604] = "microbialinhibitor", [128962605] = "nutritionalconcentrate", [128962606] = "personaldocuments",
            [128962607] = "push", [128962608] = "shipschematic", [128962609] = "suitschematic", [128962610] = "surveillanceequipment",
            [128962612] = "universaltranslator", [128962613] = "vehicleschematic", [128962614] = "weaponschematic",
            [128964025] = "microelectrode", [128964034] = "biometricdata", [128965837] = "agriculturalprocesssample",
            [128965838] = "chemicalprocesssample", [128965839] = "refinementprocesssample", [128965840] = "compressionliquefiedgas",
            [128965841] = "degradedpowerregulator", [128965842] = "largecapacitypowerregulator", [128965844] = "ionbattery",
            [128965845] = "weaponcomponent", [128972280] = "nocdata", [128972281] = "axcombatlogs",
            [128972282] = "accidentlogs", [128972283] = "airqualityreports", [128972284] = "atmosphericdata",
            [128972285] = "audiologs", [128972286] = "ballisticsdata", [128972288] = "blacklistdata",
            [128972289] = "bloodtestresults", [128972290] = "campaignplans", [128972291] = "catmedia",
            [128972292] = "censusdata", [128972293] = "chemicalexperimentdata", [128972294] = "chemicalformulae",
            [128972295] = "chemicalinventory", [128972296] = "chemicalpatents", [128972298] = "classicentertainment",
            [128972299] = "cocktailrecipes", [128972300] = "combattrainingmaterial", [128972301] = "combatantperformance",
            [128972302] = "conflicthistory", [128972303] = "cropyieldanalysis", [128972304] = "culinaryrecipes",
            [128972305] = "digitaldesigns", [128972306] = "dutyrota", [128972307] = "employeedirectory",
            [128972308] = "employeeexpenses", [128972309] = "employeegeneticdata", [128972310] = "employmenthistory",
            [128972313] = "evacuationprotocols", [128972314] = "explorationjournals", [128972315] = "extractionyielddata",
            [128972316] = "factionassociates", [128972317] = "financialprojections", [128972318] = "factionnews",
            [128972319] = "fleetregistry", [128972320] = "genesequencingdata", [128972321] = "geneticresearch",
            [128972322] = "hydroponicdata", [128972323] = "incidentlogs", [128972324] = "influenceprojections",
            [128972325] = "interrogationrecordings", [128972326] = "interviewrecordings", [128972327] = "jobapplications",
            [128972329] = "literaryfiction", [128972330] = "maintenancelogs", [128972331] = "manufacturinginstructions",
            [128972332] = "medicalrecords", [128972333] = "medicaltrialrecords", [128972334] = "meetingminutes",
            [128972335] = "mineralsurvey", [128972336] = "mininganalytics", [128972337] = "multimediaentertainment",
            [128972338] = "networkaccesshistory", [128972339] = "networksecurityprotocols", [128972340] = "nextofkinrecords",
            [128972341] = "operationalmanual", [128972342] = "opinionpolls", [128972343] = "patienthistory",
            [128972344] = "patrolroutes", [128972345] = "personallogs", [128972346] = "photoalbums",
            [128972347] = "plantgrowthcharts", [128972348] = "politicalaffiliations", [128972349] = "prisonerlogs",
            [128972350] = "productionreports", [128972351] = "productionschedule", [128972352] = "propaganda",
            [128972353] = "purchaserecords", [128972354] = "purchaserequests", [128972355] = "radioactivitydata",
            [128972356] = "reactoroutputreview", [128972357] = "recyclinglogs", [128972358] = "residentialdirectory",
            [128972359] = "riskassessments", [128972360] = "salesrecords", [128972361] = "securityexpenses",
            [128972362] = "seedgeneaology", [128972363] = "settlementassaultplans", [128972364] = "settlementdefenceplans",
            [128972365] = "shareholderinformation", [128972367] = "smearcampaignplans", [128972368] = "spectralanalysisdata", [128972369] = "stellaractivitylogs",
            [128972370] = "surveilleancelogs", [128972371] = "tacticalplans", [128972372] = "taxrecords",
            [128972373] = "topographicalsurveys", [128972374] = "travelpermits", [128972375] = "troopdeploymentrecords",
            [128972376] = "unionmembership", [128972377] = "vaccinationrecords", [128972378] = "vaccineresearch",
            [128972379] = "vipsecuritydetail", [128972380] = "virologydata", [128972382] = "visitorregister",
            [128972383] = "weaponinventory", [128972384] = "weapontestdata", [128972385] = "xenodefenceprotocols",
            [128972386] = "payrollinformation", [128972387] = "geologicaldata", [128972388] = "criminalrecords",
            [128972389] = "factiondonatorlist", [128972390] = "pharmaceuticalpatents", [129028835] = "biomechanicalcomponent",
            [129028836] = "sabotagedcomponent", [129029259] = "powerfinancialrecords", [129029260] = "powerresearchdata",
            [129029517] = "powerpropagandadata", [129029518] = "poweremployeedata", [129029519] = "powerclassifieddata",
            [129029520] = "powerextraction", [129029521] = "powerindustrial", [129029522] = "poweragriculture",
            [129029523] = "powersecurity", [129029524] = "powermedical", [129029525] = "powerresearch",
            [129029526] = "powercomputer", [129029527] = "powerpower", [129029528] = "powermiscindust",
            [129029529] = "powermisccomputer", [129029530] = "powerinventory", [129029531] = "powerelectronics",
            [129029532] = "powerexperiment", [129029533] = "powerplaymilitary", [129029534] = "powerequipment",
            [129036476] = "nm_seed", [129041384] = "operationscounterattackdata", [129045427] = "operationsstrikedata",
        };
    }
}
