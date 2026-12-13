using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MelvorCalc;

/// <summary>
/// Reads the game's own data (Data/Packages/MelvorBase.json) out of the Godot pack that is
/// embedded in Melvor2.exe, and turns the skilling recipes into a compact list of actions the
/// XP planner can rate. Reading from the installed game means a game patch updates the
/// calculator too.
///
/// The formulas the page applies to these numbers come from the game's code
/// (GamesByMalcs.Melvor2.dll): see the comments in the page's XP planner section.
/// </summary>
public static class GameData
{
    const string DataPath = "Data/Packages/MelvorBase.json";

    public static string? FindExe(string? given)
    {
        if (given != null) return File.Exists(given) ? given : null;
        foreach (var lib in SteamLibraries())
        {
            var exe = Path.Combine(lib, "steamapps", "common", "Melvor Idle 2", "Melvor2.exe");
            if (File.Exists(exe)) return exe;
        }
        return null;
    }

    static IEnumerable<string> SteamLibraries()
    {
        var roots = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
                if (key?.GetValue("SteamPath") is string p) roots.Add(p.Replace('/', '\\'));
            }
            catch { }
        }
        roots.Add(@"C:\Program Files (x86)\Steam");
        roots.Add(@"C:\Program Files\Steam");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots)
        {
            if (seen.Add(root)) yield return root;
            var vdf = Path.Combine(root, "steamapps", "libraryfolders.vdf");
            if (!File.Exists(vdf)) continue;
            string text;
            try { text = File.ReadAllText(vdf); } catch { continue; }
            foreach (Match m in Regex.Matches(text, "\"path\"\\s+\"([^\"]+)\""))
            {
                var lib = m.Groups[1].Value.Replace(@"\\", @"\");
                if (seen.Add(lib)) yield return lib;
            }
        }
    }

    /// <summary>Godot 4 appends the pack to the exe and ends it with: u64 pack size, "GDPC".
    /// A code signature may follow, so look for that trailer near the end of the file.</summary>
    public static byte[] ReadPackedFile(string exe, string wanted)
    {
        using var fs = new FileStream(exe, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var br = new BinaryReader(fs);
        long tailLen = Math.Min(fs.Length, 4 * 1024 * 1024);
        fs.Position = fs.Length - tailLen;
        var tail = br.ReadBytes((int)tailLen);
        long pckStart = -1;
        for (int i = tail.Length - 4; i >= 8 && pckStart < 0; i--)
        {
            if (tail[i] != 'G' || tail[i + 1] != 'D' || tail[i + 2] != 'P' || tail[i + 3] != 'C') continue;
            long size = BitConverter.ToInt64(tail, i - 8);
            long start = fs.Length - tailLen + i - 8 - size;
            if (size <= 0 || start < 0) continue;
            fs.Position = start;
            if (Encoding.ASCII.GetString(br.ReadBytes(4)) == "GDPC") pckStart = start;
        }
        if (pckStart < 0) throw new InvalidDataException("No Godot pack found in the game exe.");

        fs.Position = pckStart + 4;
        uint format = br.ReadUInt32();
        if (format < 3) throw new InvalidDataException($"Unsupported pack format {format}.");
        br.ReadUInt32(); br.ReadUInt32(); br.ReadUInt32(); // Godot version
        uint flags = br.ReadUInt32();
        if ((flags & 1) != 0) throw new InvalidDataException("The game's pack directory is encrypted.");
        long fileBase = br.ReadInt64();
        long dirOffset = br.ReadInt64();
        fs.Position = pckStart + dirOffset;
        uint count = br.ReadUInt32();
        for (int i = 0; i < count; i++)
        {
            int len = br.ReadInt32();
            if (len <= 0 || len > 4096) throw new InvalidDataException("Bad path in the game's pack.");
            string path = Encoding.UTF8.GetString(br.ReadBytes(len)).TrimEnd('\0');
            long off = br.ReadInt64(), size = br.ReadInt64();
            br.ReadBytes(16);
            uint fileFlags = br.ReadUInt32();
            if (path.Replace("res://", "") != wanted) continue;
            if ((fileFlags & 1) != 0) throw new InvalidDataException($"{wanted} is encrypted.");
            if (size > 256L * 1024 * 1024) throw new InvalidDataException($"{wanted} is unexpectedly large.");
            fs.Position = pckStart + fileBase + off;
            return br.ReadBytes((int)size);
        }
        throw new FileNotFoundException($"{wanted} is not in the game's pack.");
    }

    // ---------------------------------------------------------------------------------------

    public static Dictionary<string, object?> Load(string exe)
    {
        var root = JsonNode.Parse(ReadPackedFile(exe, DataPath))!;
        var objects = root["Objects"]!.AsObject();
        var config = root["EntityConfig"]!.AsObject();

        JsonArray Arr(string type) => objects[type] as JsonArray ?? [];
        Dictionary<string, JsonObject> ById(string type) =>
            Arr(type).OfType<JsonObject>().Where(o => o["Id"] != null).GroupBy(o => (string)o["Id"]!).ToDictionary(g => g.Key, g => g.First());

        var itemNames = new Dictionary<string, string>();
        var prices = new Dictionary<string, double>();
        var opens = new Dictionary<string, object>();
        // weighted table: one roll picks an entry by weight, quantity uniform in [min, max]
        static List<object> Table(JsonNode? n) => (n as JsonArray ?? []).Select(x => (object)new
        {
            item = Short((string?)x?["Item"]),
            qty = (((double?)x?["MinQuantity"] ?? 1) + ((double?)x?["MaxQuantity"] ?? 1)) / 2,
            w = (double?)x?["Weight"] ?? 0,
        }).ToList();
        // independent chances: each entry drops its quantity with its chance
        static List<object> Chances(JsonNode? n) => (n as JsonArray ?? []).Select(x => (object)new
        {
            item = Short((string?)x?["Item"]), qty = (double?)x?["Quantity"] ?? 1, chance = (double?)x?["Chance"] ?? 1,
        }).ToList();
        static double Gold(JsonNode? cr) => cr is JsonObject o && Short((string?)o["Currency"]) == "GoldPieces" ? (double?)o["Quantity"] ?? 0 : 0;
        foreach (var it in Arr("Item").OfType<JsonObject>())
        {
            var dn = it["DisplayName"];
            string name = dn is JsonObject d ? (string?)d["Singular"] ?? "" : (string?)dn ?? "";
            itemNames[(string)it["Id"]!] = name;
            // sell price in gold; openable items (bird nests, chests) list what they give
            if (it["SellsFor"] is JsonObject sf && Short((string?)sf["Currency"]) == "GoldPieces") prices[(string)it["Id"]!] = (double?)sf["Quantity"] ?? 0;
            if (it["Capabilities"]?["MelvorBase:Openable"] is JsonObject op)
                opens[(string)it["Id"]!] = new
                {
                    always = (op["AlwaysDrops"] as JsonArray ?? []).Select(x => new { item = Short((string?)x?["Item"]), qty = (double?)x?["Quantity"] ?? 1 }).ToList(),
                    table = Table(op["DropTable"]),
                };
        }
        var usedItems = new HashSet<string>();
        string Item(JsonNode? n) { var id = Short((string?)n); usedItems.Add(id); return id; }

        // recipe id -> skill, from each skill's entity config
        var skillOf = new Dictionary<string, string>();
        foreach (var (entity, cfg) in config)
            if (cfg?["Recipes"] is JsonArray recs)
                foreach (var r in recs) if (r?["Id"] is JsonNode id) skillOf.TryAdd(Short((string?)id) + "|" + Short(entity), Short(entity));

        var actions = new List<Dictionary<string, object?>>();

        Dictionary<string, object?> Base(JsonObject r, string skill, string kind)
        {
            var reqs = new List<object>();
            var other = new List<string>();
            var stats = new List<object>();
            int level = 1;
            foreach (var req in r["Requirements"] as JsonArray ?? [])
            {
                string type = Short((string?)req?["Type"]);
                if (type == "Level")
                {
                    string ent = Short((string?)req!["Data"]?["Component"]?["Entity"]);
                    int lv = (int?)req["Data"]?["Level"] ?? 1;
                    if (ent == skill) level = Math.Max(level, lv);
                    else reqs.Add(new { skill = ent, level = lv });
                }
                else if (type == "ItemStatistic")
                    // "have gained this item N times": the save's statistics hold these counts
                    stats.Add(new { stat = Short((string?)req!["Data"]?["Statistic"]), item = Short((string?)req["Data"]?["Item"]), value = (double?)req["Data"]?["Value"] ?? 1 });
                else other.Add(type);
            }
            return new()
            {
                ["skill"] = skill, ["kind"] = kind, ["id"] = (string?)r["Id"],
                ["name"] = (string?)r["DisplayName"], ["level"] = level,
                ["category"] = Short((string?)r["Category"]),
                ["subcategory"] = Short((string?)r["Subcategory"]),
                ["reqs"] = reqs, ["statReqs"] = stats, ["otherReqs"] = other.Distinct().ToList(),
            };
        }
        List<object> Ingredients(JsonNode? n, double mult = 1) =>
            (n?["Items"] as JsonArray ?? []).Select(x => (object)new { item = Item(x?["Item"]), qty = ((double?)x?["Quantity"] ?? 1) * mult }).ToList();
        List<object> Products(JsonNode? n, double mult = 1) =>
            (n as JsonArray ?? []).Select(x => (object)new { item = Item(x?["Item"]), qty = ((double?)x?["Quantity"] ?? 1) * ((double?)x?["Chance"] ?? 1) * mult }).ToList();
        bool InSkill(JsonObject r, string skill) => skillOf.ContainsKey((string)r["Id"]! + "|" + skill);

        // Woodcutting: one hit per interval, a tree has MaxHealth HP, XP and log when it is cut down.
        foreach (var r in Arr("WoodcuttingRecipe").OfType<JsonObject>())
        {
            var a = Base(r, "Woodcutting", "woodcutting");
            a["interval"] = (double?)r["BaseInterval"]; a["hits"] = (double?)r["BaseMaxHealth"] ?? 1;
            a["xp"] = (double?)r["BaseExperience"];
            a["outputs"] = new List<object> { new { item = Item(r["Product"]?["Item"]), qty = (double?)r["Product"]?["Quantity"] ?? 1 } };
            a["perHit"] = Chances(r["RandomProductsPerHit"]); a["perCut"] = Chances(r["RandomProductsPerCut"]);
            actions.Add(a);
        }
        // Mining: each hit breaks the rock with chance p, else adds p to its progress (breaks at 1).
        foreach (var r in Arr("MiningRecipe").OfType<JsonObject>())
        {
            var a = Base(r, "Mining", "mining");
            a["interval"] = (double?)r["BaseInterval"]; a["chance"] = (double?)r["BaseProductChance"] ?? 1;
            a["xp"] = (double?)r["BaseExperience"];
            a["outputs"] = new List<object> { new { item = Item(r["Product"]?["Item"]), qty = (double?)r["Product"]?["Quantity"] ?? 1 } };
            a["perHit"] = Chances(r["RandomProductsPerHit"]);
            actions.Add(a);
        }
        // Fishing: a random interval between min and max; XP every catch attempt, fish with FishChance.
        foreach (var r in Arr("FishingRecipe").OfType<JsonObject>())
        {
            var a = Base(r, "Fishing", "fishing");
            a["interval"] = (((double?)r["BaseMinInterval"] ?? 0) + ((double?)r["BaseMaxInterval"] ?? 0)) / 2;
            a["xp"] = (double?)r["BaseExperience"];
            a["category"] = Short((string?)r["Location"]);
            double fish = (double?)r["FishChance"] ?? 1;
            a["minInterval"] = (double?)r["BaseMinInterval"] ?? 0; a["maxInterval"] = (double?)r["BaseMaxInterval"] ?? 0; a["fishChance"] = fish;
            a["junk"] = Short((string?)r["JunkItem"]);
            a["special"] = Chances(r["SpecialProducts"]); // rolled rarest first; the first that hits is the one you get
            var rp = r["RandomProducts"] as JsonArray ?? [];
            double tw = rp.Sum(x => (double?)x?["Weight"] ?? 0);
            a["outputs"] = rp.Select(x => (object)new { item = Item(x?["Item"]), qty = fish * ((double?)x?["Weight"] ?? 0) / (tw > 0 ? tw : 1) * (((double?)x?["MinQuantity"] ?? 1) + ((double?)x?["MaxQuantity"] ?? 1)) / 2 }).ToList();
            actions.Add(a);
        }
        // Firemaking: one log per interval.
        foreach (var r in Arr("FiremakingRecipe").OfType<JsonObject>())
        {
            var a = Base(r, "Firemaking", "craft");
            a["interval"] = (double?)r["BaseInterval"]; a["xp"] = (double?)r["BaseExperience"];
            a["inputs"] = Ingredients(r["Ingredients"]); a["outputs"] = Products(r["Products"]);
            a["gold"] = Gold(r["CurrencyReward"]);
            actions.Add(a);
        }
        // Cooking: success chance (69 + level) / (69 + difficulty); XP and food only on success.
        foreach (var r in Arr("CookingRecipe").OfType<JsonObject>())
        {
            var a = Base(r, "Cooking", "craft");
            a["interval"] = (double?)r["BaseInterval"]; a["xp"] = (double?)r["BaseExperience"];
            a["difficulty"] = (double?)r["Difficulty"] ?? 0;
            a["inputs"] = Ingredients(r["Ingredients"]);
            // the game gives the product with the lowest chance first in its roll; chances sum to 1
            a["outputs"] = Products(r["Products"]);
            actions.Add(a);
        }
        // Artisan skills: Steps steps of Interval each make one item.
        foreach (var r in Arr("ArtisanRecipe").OfType<JsonObject>())
        {
            string? skill = new[] { "Smithing", "Crafting", "Fletching", "Runecrafting", "Beastcrafting" }.FirstOrDefault(s => InSkill(r, s));
            if (skill == null) continue;
            var a = Base(r, skill, "craft");
            double steps = Math.Max(1, (double?)r["Steps"] ?? 1);
            a["interval"] = (double?)r["BaseInterval"] * steps; a["steps"] = steps; a["xp"] = (double?)r["BaseExperience"];
            a["inputs"] = Ingredients(r["Ingredients"]); a["outputs"] = Products(r["Products"]);
            actions.Add(a);
        }
        // Herblore: prepare, heat and stir once, then bottle 10 times; each bottle uses the
        // ingredients and gives XP and the products.
        foreach (var r in Arr("HerbloreRecipe").OfType<JsonObject>())
        {
            var a = Base(r, "Herblore", "craft");
            double prep = (double?)r["BasePreparingInterval"] ?? 0, heat = (double?)r["BaseHeatingInterval"] ?? 0,
                   stir = (double?)r["BaseStirringInterval"] ?? 0, bottle = (double?)r["BaseBottlingInterval"] ?? 0;
            a["interval"] = (prep + heat + stir) / 10 + bottle; // per bottle
            a["stages"] = new[] { prep, heat, stir, bottle };
            a["xp"] = (double?)r["BaseExperience"];
            a["inputs"] = Ingredients(r["Ingredients"]); a["outputs"] = Products(r["Products"]);
            actions.Add(a);
        }
        // Thieving: success (100 + level) / (100 + perception); a failure stuns for 2 s.
        // XP when all stages of the target are done.
        foreach (var r in Arr("ThievingRecipe").OfType<JsonObject>())
        {
            var a = Base(r, "Thieving", "thieving");
            a["interval"] = (double?)r["BaseInterval"]; a["xp"] = (double?)r["BaseExperience"];
            a["perception"] = (double?)r["Perception"] ?? 0; a["stages"] = Math.Max(1, (double?)r["Stages"] ?? 1);
            a["type"] = Short((string?)r["RecipeType"]);
            // every successful pickpocket rolls gold, the common table and the rare table separately;
            // finishing every stage also rolls the completion table
            var cr = r["CurrencyReward"] as JsonObject;
            a["loot"] = new
            {
                goldChance = (double?)r["BaseCurrencyLootChance"] ?? 0,
                goldMin = cr != null && Short((string?)cr["Currency"]) == "GoldPieces" ? (double?)cr["MinQuantity"] ?? 0 : 0,
                goldMax = cr != null && Short((string?)cr["Currency"]) == "GoldPieces" ? (double?)cr["MaxQuantity"] ?? 0 : 0,
                commonChance = (double?)r["BaseCommonLootChance"] ?? 0, common = Table(r["CommonDropTable"]),
                rareChance = (double?)r["BaseRareLootChance"] ?? 0, rare = Table(r["RareDropTable"]),
                completion = Table(r["CompletionDropTable"]),
            };
            if (r["AccessRequirements"] is JsonArray acc && acc.Count > 0) ((List<string>)a["otherReqs"]!).Add("Access");
            actions.Add(a);
        }
        // Agility: run a path's obstacles in order. Each succeeds with 0.95^(max(0, difficulty - technique level + 1) / 2);
        // a failure sends you back to the first obstacle. XP when the path is done.
        var obstacles = ById("AgilityObstacle");
        var paths = ById("AgilityCoursePath");
        foreach (var c in Arr("AgilityCourse").OfType<JsonObject>())
        {
            var ps = (c["Paths"] as JsonArray ?? []).Select(p => paths.GetValueOrDefault(Short((string?)p))).Where(p => p != null).ToList();
            foreach (var p in ps)
            {
                var a = Base(c, "Agility", "agility");
                a["id"] = (string?)c["Id"] + ":" + (string?)p!["Id"];
                if (ps.Count > 1) a["name"] = (string?)c["DisplayName"] + " · " + (string?)p["DisplayName"];
                a["category"] = Short((string?)c["Location"]);
                a["xp"] = (double?)p["BaseExperience"];
                a["obstacles"] = (p["Obstacles"] as JsonArray ?? []).Select(o => obstacles.GetValueOrDefault(Short((string?)o))).Where(o => o != null)
                    .Select(o => (object)new
                    {
                        interval = (double?)o!["BaseInterval"] ?? 0,
                        difficulty = (double?)o["Difficulty"] ?? 0,
                        technique = Short((string?)o["Technique"]),
                        trap = (bool?)o["IsTrap"] ?? false,
                    }).ToList();
                if (c["EntryCost"] is JsonObject ec) a["inputs"] = Ingredients(ec);
                a["perObstacle"] = Chances(p["RandomObstacleProducts"]); // on every obstacle you get past
                actions.Add(a);
            }
        }
        // Astrology: studying a constellation, one action per interval.
        foreach (var r in Arr("AstrologyConstellation").OfType<JsonObject>())
        {
            var a = Base(r, "Astrology", "simple");
            a["name"] = "Study " + (string?)r["DisplayName"];
            a["interval"] = (double?)r["BaseInterval"]; a["xp"] = (double?)r["BaseExperience"];
            actions.Add(a);
        }

        return new()
        {
            ["bonuses"] = ExportBonuses(objects, config),
            ["exe"] = exe,
            ["exeModified"] = File.GetLastWriteTimeUtc(exe).ToString("o"),
            ["tickMs"] = 1000.0 / 60,
            ["thievingStunMs"] = 2000,
            ["actions"] = actions,
            ["items"] = itemNames, // all names: recipes, tools and gear
            ["prices"] = prices,
            ["opens"] = opens,
            ["db"] = ExportDatabase(objects),
            ["techniques"] = Arr("AgilityTechnique").OfType<JsonObject>().ToDictionary(t => (string)t["Id"]!, t => new { name = (string?)t["DisplayName"], cap = (int?)t["LevelCap"] }),
        };
    }

    // ---------- Database tab: items, enemies, where enemies are, shop items, bank upgrades ----------
    static Dictionary<string, object?> ExportDatabase(JsonObject objects)
    {
        static string? Txt(JsonNode? n) => n is JsonValue v ? v.ToString() : n is JsonObject o ? Txt(o["Singular"]) ?? Txt(o.FirstOrDefault().Value) : null;
        JsonArray Arr(string type) => objects[type] as JsonArray ?? [];
        static string Name(JsonNode? dn) => dn is JsonObject d ? Txt(d["Singular"]) ?? "" : (string?)dn ?? "";
        static Dictionary<string, double> StatMap(JsonNode? st)
        {
            var m = new Dictionary<string, double>();
            foreach (var x in st?["Stats"] as JsonArray ?? []) m[Short(Txt(x?["Stat"]))] = (double?)x?["Value"] ?? 0;
            foreach (var x in st?["PowerRatings"] as JsonArray ?? []) m["Power" + (Short(Txt(x?["DamageType"])) is var t && t != "Normal" ? " " + t : "")] = (double?)x?["Value"] ?? 0;
            foreach (var x in st?["ProtectionRatings"] as JsonArray ?? []) m["Protection" + (Short(Txt(x?["DamageType"])) is var t && t != "Normal" ? " " + t : "")] = (double?)x?["Value"] ?? 0;
            return m;
        }
        static List<object> Levels(JsonNode? reqs) => (reqs as JsonArray ?? []).Where(q => Short(Txt(q?["Type"])) == "Level")
            .Select(q => (object)new { skill = Short(Txt(q!["Data"]?["Component"]?["Entity"])), level = (int?)q["Data"]?["Level"] ?? 1 }).ToList();
        static List<object> Qty(JsonNode? n) => (n as JsonArray ?? []).Select(x => (object)new { item = Short(Txt(x?["Item"]) ?? Txt(x?["Currency"])), qty = (double?)x?["Quantity"] ?? 1 }).ToList();
        static List<object> Tbl(JsonNode? n) => (n as JsonArray ?? []).Select(x => (object)new
        {
            item = Short(Txt(x?["Item"])), min = (double?)x?["MinQuantity"] ?? 1, max = (double?)x?["MaxQuantity"] ?? 1, w = (double?)x?["Weight"] ?? 0,
        }).ToList();

        var items = new Dictionary<string, object>();
        foreach (var it in Arr("Item").OfType<JsonObject>())
        {
            var caps = it["Capabilities"] as JsonObject;
            var eq = caps?["MelvorBase:Equipment"] as JsonObject;
            var wp = caps?["MelvorBase:Weapon"] as JsonObject;
            items[(string)it["Id"]!] = new
            {
                desc = Txt(it["Description"]),
                kinds = caps == null ? new List<string>() : caps.Select(c => Short(c.Key)).ToList(),
                eq = eq == null ? null : new
                {
                    type = Short(Txt(eq["Type"])), reqs = Levels(eq["Requirements"]), stats = StatMap(eq["Stats"]),
                    style = wp == null ? null : Short(Txt(wp["Type"])), damageType = wp == null ? null : Short(Txt(wp["DamageType"])), ammo = Short(Txt(eq["AmmoType"])),
                },
                heal = (double?)caps?["MelvorBase:Food"]?["BaseHealing"],
            };
        }
        var enemies = Arr("Enemy").OfType<JsonObject>().Select(e => (object)new
        {
            id = Txt(e["Id"]), name = Txt(e["DisplayName"]),
            levels = (e["Levels"] as JsonArray ?? []).ToDictionary(l => Short(Txt(l?["Key"])), l => (double?)l?["Value"] ?? 1),
            stats = StatMap(e["Stats"]),
            element = Short(Txt(e["Element"])),
            stances = (e["Stances"] as JsonArray ?? []).Select(x => Short(Txt(x?["Stance"]))).ToList(),
            passives = (e["Passives"] as JsonArray ?? []).Select(x => Short(Txt(x))).ToList(),
            fixedItems = Tbl(e["Drops"]?["FixedItems"]),
            tables = (e["Drops"]?["ItemTables"] as JsonArray ?? []).Select(t => (object)new { chance = (double?)t?["Chance"] ?? 1, table = Tbl(t?["Table"]) }).ToList(),
            gold = (e["Drops"]?["FixedCurrencies"] as JsonArray ?? []).Where(c => Short(Txt(c?["Currency"])) == "GoldPieces")
                .Select(c => new[] { (double?)c?["MinQuantity"] ?? 0, (double?)c?["MaxQuantity"] ?? 0 }).FirstOrDefault(),
        }).ToList();
        var areas = Arr("CombatArea").OfType<JsonObject>().Select(a => new { a, dungeon = false })
            .Concat(Arr("Dungeon").OfType<JsonObject>().Select(a => new { a, dungeon = true }))
            .Select(x => (object)new
            {
                id = (string?)x.a["Id"], name = Txt(x.a["DisplayName"]), dungeon = x.dungeon,
                category = Short((string?)x.a["Category"]), darkness = (double?)x.a["Darkness"] ?? 0, difficulty = Short((string?)x.a["Difficulty"]),
                enemies = (x.a["Enemies"] as JsonArray ?? []).Select(n => Short(Txt(n))).ToList(),
                rewards = Qty(x.a["Rewards"]?["Items"]).Concat(Qty(x.a["Rewards"]?["Currencies"])).ToList(),
            }).ToList();
        var shop = Arr("ShopPurchase").OfType<JsonObject>().Where(p => (p["Provides"]?["Items"] as JsonArray)?.Count > 0).Select(p => (object)new
        {
            id = Txt(p["Id"]), name = Txt(p["DisplayName"]),
            gives = Qty(p["Provides"]?["Items"]), costs = Qty(p["Costs"]?["Items"]).Concat(Qty(p["Costs"]?["Currencies"])).ToList(),
        }).ToList();
        var upgrades = Arr("ItemUpgrade").OfType<JsonObject>().Select(u => (object)new
        {
            item = Short(Txt(u["UpgradedItem"])), qty = (double?)u["QuantityPerUpgrade"] ?? 1,
            costs = Qty(u["Costs"]?["Items"]).Concat(Qty(u["Costs"]?["Currencies"])).ToList(),
        }).ToList();
        // ---- combat rules data: styles (formulas' inputs), stances, triangle, spells ----
        static List<object> Ratios(JsonNode? n) => (n as JsonArray ?? []).Select(r => (object)new { level = Short(Txt(r?["Level"])), ratio = (double?)r?["Ratio"] ?? 1 }).ToList();
        var styles = Arr("CombatStyle").OfType<JsonObject>().Select(c => (object)new
        {
            id = Txt(c["Id"]), acc = Ratios(c["AccuracyRatingLevels"]), eva = Ratios(c["EvasionLevels"]),
            maxHit = new
            {
                type = Short(Txt(c["MaxHitFormula"]?["Type"])),
                str = Short(Txt(c["MaxHitFormula"]?["Data"]?["StrengthBonusStat"])),
                hit = Short(Txt(c["MaxHitFormula"]?["Data"]?["MaxHitStat"])),
                dmg = Short(Txt(c["MaxHitFormula"]?["Data"]?["DamageBonusStat"])),
                levels = Ratios(c["MaxHitFormula"]?["Data"]?["Levels"]),
            },
            spells = (bool?)c["UsesSpells"] ?? false,
        }).ToList();
        // stance bonuses we use: FlatCombatLevel (e.g. Block: +3 Defence)
        var stances = Arr("AttackStance").OfType<JsonObject>().Select(st => (object)new
        {
            id = Txt(st["Id"]), name = Txt(st["DisplayName"]), style = Short(Txt(st["CombatStyle"])),
            acc = Short(Txt(st["AccuracyStat"])), eva = Short(Txt(st["EvasionStat"])),
            xp = (st["ExperienceGain"] as JsonArray ?? []).Select(x => (object)new { skill = Short(Txt(x?["Component"]?["Entity"])), per = (double?)x?["ExperiencePerDamage"] ?? 0 }).ToList(),
            levels = (st["Bonuses"]?["Component"] as JsonArray ?? []).Where(b => Txt(b?["Stat"]?["Name"]) == "FlatCombatLevel")
                .Select(b => (object)new { level = Short(Txt(b?["LocalContext"]?["CombatLevel"])), v = (double?)b?["Value"] ?? 0 }).ToList(),
        }).ToList();
        var triangle = Arr("CombatTriangleBonus").OfType<JsonObject>().Select(t => (object)new
        {
            player = Short(Txt(t["PlayerStyle"])), enemy = Short(Txt(t["EnemyStyle"])),
            maxHit = (t["Bonuses"]?["Component"] as JsonArray ?? []).Where(b => Txt(b?["Stat"]?["Name"]) == "MaxHitCombatTriangle").Sum(b => (double?)b?["Value"] ?? 0),
            resist = (t["Bonuses"]?["Component"] as JsonArray ?? []).Where(b => Txt(b?["Stat"]?["Name"]) == "ResistanceCombatTriangle").Sum(b => (double?)b?["Value"] ?? 0),
        }).ToList();
        var spells = Arr("MagicSpell").OfType<JsonObject>().Select(sp => (object)new
        {
            id = Txt(sp["Id"]), name = Txt(sp["DisplayName"]), book = Short(Txt(sp["Book"])), element = Short(Txt(sp["Element"])),
            stats = StatMap(sp["Stats"]), level = (sp["UnlockRequirements"] as JsonArray ?? []).Where(q => Short(Txt(q?["Type"])) == "Level").Select(q => (int?)q?["Data"]?["Level"] ?? 1).DefaultIfEmpty(1).Max(),
            runes = Qty(sp["RuneCosts"]),
        }).ToList();
        var weaponTypes = Arr("WeaponType").OfType<JsonObject>().ToDictionary(w => Txt(w["Id"]) ?? "", w => (w["Stances"] as JsonArray ?? []).Select(x => Short(Txt(x))).ToList());
        return new() { ["weaponTypes"] = weaponTypes, ["styles"] = styles, ["stances"] = stances, ["triangle"] = triangle, ["spells"] = spells, ["items"] = items, ["enemies"] = enemies, ["areas"] = areas, ["shop"] = shop, ["upgrades"] = upgrades };
    }

    static string Short(string? id) => id == null ? "" : id.StartsWith("MelvorBase:") ? id[11..] : id;

    // ---------------------------------------------------------------------------------------
    // Bonuses. In the game a bonus ("modifier") names a stat (StatsType.Name), a value, and a
    // LocalContext: the objects it is limited to (a skill's component, a category, a recipe...).
    // It applies to a stat whose context contains every one of those objects, and the values
    // of all matching bonuses add up (ModifierQuery). Only skilling stats are exported, and
    // bonuses with a condition or scaling (nearly all combat) are left out.

    static readonly string[] SkillStatTypes = ["Experience", "Agility", "WoodcuttingAction", "MiningAction", "FishingAction",
        "CookingAction", "ArtisanAction", "FiremakingAction", "HerbloreAction", "ThievingAction", "AstrologyAction"];
    // Bonuses whose stat is not one of these (combat, bank, farming...) don't change skilling rates and are dropped.

    static List<object> Bonuses(JsonNode? bonuses)
    {
        var list = new List<object>();
        if (bonuses is not JsonObject b) return list;
        foreach (var g in b["Global"] as JsonArray ?? [])
            if (g?["Condition"] == null && g?["Scaling"] == null)
                list.Add(new { g = (string?)g!["StatGroup"], v = (double?)g["Value"] ?? 0 });
        foreach (var c in b["Component"] as JsonArray ?? [])
        {
            if (c == null || c["Condition"] != null || c["Scaling"] != null || c["FromContext"] != null) continue;
            string type = Short((string?)c["Stat"]?["StatsType"]);
            if (!SkillStatTypes.Contains(type)) continue;
            var ctx = new Dictionary<string, string>();
            foreach (var (k, v) in c["LocalContext"] as JsonObject ?? [])
            {
                if (v == null) continue;
                ctx[k] = v is JsonObject comp ? Short((string?)comp["Entity"]) + "." + (string?)comp["Component"] : Short(v.ToString());
            }
            list.Add(new { s = type + "." + (string?)c["Stat"]?["Name"], v = (double?)c["Value"] ?? 0, c = ctx });
        }
        return list;
    }

    // every "Bonuses" object anywhere inside a node
    static List<object> AllBonuses(JsonNode? n)
    {
        var list = new List<object>();
        void Walk(JsonNode? x)
        {
            if (x is JsonObject o) { foreach (var (k, v) in o) { if (k == "Bonuses") list.AddRange(Bonuses(v)); else Walk(v); } }
            else if (x is JsonArray a) foreach (var y in a) Walk(y);
        }
        Walk(n);
        return list;
    }

    static Dictionary<string, object?> ExportBonuses(JsonObject objects, JsonObject config)
    {
        JsonArray Arr(string type) => objects[type] as JsonArray ?? [];
        Dictionary<string, List<object>> BySource(string type) =>
            Arr(type).OfType<JsonObject>().Select(o => (id: (string)o["Id"]!, b: AllBonuses(o))).Where(x => x.b.Count > 0).ToDictionary(x => x.id, x => x.b);

        var tool = new Dictionary<string, List<object>>();
        var equip = new Dictionary<string, List<object>>();
        foreach (var it in Arr("Item").OfType<JsonObject>())
        {
            var caps = it["Capabilities"];
            var t = Bonuses(caps?["MelvorBase:Toolbelt"]?["Bonuses"]);
            var e = Bonuses(caps?["MelvorBase:Equipment"]?["Bonuses"]);
            if (t.Count > 0) tool[(string)it["Id"]!] = t;
            if (e.Count > 0) equip[(string)it["Id"]!] = e;
        }

        // Mastery guild: completed tasks give their category's points; a rank needs
        // ceil(total points * PointPercentRequired); rank bonuses need a rank.
        var categoryPoints = Arr("MasteryGuildCategory").OfType<JsonObject>().ToDictionary(c => (string)c["Id"]!, c => (double?)c["BasePoints"] ?? 0);
        var tasks = Arr("MasteryGuildTask").OfType<JsonObject>().ToDictionary(t => (string)t["Id"]!);
        var ranks = Arr("MasteryGuildRank").OfType<JsonObject>().ToDictionary(r => (string)r["Id"]!);
        var mbonus = Arr("MasteryGuildBonus").OfType<JsonObject>().ToDictionary(b => (string)b["Id"]!);
        var mastery = new Dictionary<string, object>();
        foreach (var (entity, cfg) in config)
        {
            if (cfg?["MasteryGuildTasks"] is not JsonArray ts || ts.Count == 0) continue;
            List<string> Ids(string key) => (cfg[key] as JsonArray ?? []).Select(x => Short((string?)x?["Id"])).ToList();
            mastery[Short(entity)] = new
            {
                tasks = Ids("MasteryGuildTasks").Where(tasks.ContainsKey).Select(id => new
                {
                    id,
                    points = categoryPoints.GetValueOrDefault(Short((string?)tasks[id]["Category"])),
                    trigger = tasks[id]["TriggerGoal"] != null,
                    max = (double?)tasks[id]["Goal"]?["Data"]?["MaxProgress"],
                    // a few tasks are a condition instead of a goal: an item count or a pet
                    cond = tasks[id]["ConditionGoal"] is JsonObject cg ? new
                    {
                        type = Short((string?)cg["Type"]),
                        stat = Short((string?)cg["Data"]?["Statistic"]),
                        item = Short((string?)cg["Data"]?["Item"]),
                        value = (double?)cg["Data"]?["Value"],
                        pet = Short((string?)cg["Data"]?["Pet"]),
                    } : null,
                }).ToList(),
                ranks = Ids("MasteryGuildRanks").Where(ranks.ContainsKey).Select(id => new { id, name = (string?)ranks[id]["DisplayName"], pct = (double?)ranks[id]["PointPercentRequired"] ?? 0 })
                    .OrderBy(r => r.pct).ToList(),
                bonuses = Ids("MasteryGuildBonuses").Where(mbonus.ContainsKey).Select(id => new
                {
                    id,
                    rank = (mbonus[id]["Requirements"] as JsonArray ?? []).Select(r => Short((string?)r?["Data"]?["Rank"])).FirstOrDefault(r => r != ""),
                    bonuses = Bonuses(mbonus[id]["Rewards"]?["Bonuses"]),
                }).Where(b => b.bonuses.Count > 0).ToList(),
            };
        }

        var nodes = BySource("AstrologyNode");
        foreach (var (k, v) in BySource("AstrologyStarNode")) nodes.TryAdd(k, v);
        return new()
        {
            // a set's bonus tiers apply when that many of its items are worn in one toolbelt or in your gear
            ["sets"] = Arr("EquipmentSetBonus").OfType<JsonObject>().Select(s => new
            {
                id = (string?)s["Id"],
                name = (string?)s["DisplayName"],
                items = (s["Items"] as JsonArray ?? []).Select(i => Short((string?)i)).ToList(),
                tiers = (s["Bonuses"] as JsonArray ?? []).Select(t => new { count = (int?)t?["ItemCount"] ?? 99, bonuses = Bonuses(t?["Modifiers"]) }).Where(t => t.bonuses.Count > 0).ToList(),
            }).Where(s => s.tiers.Count > 0).ToList(),
            // each constellation's bonus, times the number of its minor nodes you have unlocked
            ["constellations"] = Arr("AstrologyConstellation").OfType<JsonObject>().Where(c => c["PerMinorNodeBonuses"] != null).ToDictionary(
                c => (string)c["Id"]!,
                c => new { minor = (c["MinorNodes"] as JsonArray ?? []).Select(n => Short((string?)n)).ToList(), per = Bonuses(c["PerMinorNodeBonuses"]) }),
            ["tool"] = tool,
            ["equip"] = equip,
            ["pets"] = BySource("Pet"),
            ["shop"] = BySource("ShopPurchase"),
            ["astrology"] = nodes,
            ["bonfires"] = BySource("FiremakingBonfire"),
            ["mastery"] = mastery,
            ["names"] = new Dictionary<string, object?>
            {
                ["pets"] = Arr("Pet").OfType<JsonObject>().ToDictionary(p => (string)p["Id"]!, p => (string?)p["DisplayName"]),
                ["shop"] = Arr("ShopPurchase").OfType<JsonObject>().ToDictionary(p => (string)p["Id"]!, p => (string?)p["DisplayName"]),
            },
        };
    }
}
