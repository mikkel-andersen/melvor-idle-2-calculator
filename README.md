# Melvor Idle 2 Calculator

## Download

Get `MelvorCalc.exe` from the [latest release](https://github.com/mikkel-andersen/melvor-idle-2-calculator/releases/latest).
It runs on 64-bit Windows 10/11 and needs no .NET install. The exe isn't signed, so Windows SmartScreen
may warn the first time: click **More info → Run anyway**.

To build it yourself (needs the .NET 10 SDK):
`dotnet publish -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o app`

## Usage

Double-click `MelvorCalc.exe`. It finds your newest save under
`%APPDATA%\Games By Malcs\Melvor Idle 2\steam\<id>\saves\*.sav`, then opens
http://localhost:5178/ in your browser. The page re-reads the save every 30 seconds,
so it keeps up while the game is running. Close the console window to stop it.

It only reads the save. It never writes to it.

Options: `MelvorCalc.exe --port 5179`, `--no-browser`, `--game "<path to Melvor2.exe>"` (if the game
is not in a Steam library), or pass a path to a specific `.sav` file.

Tabs: Overview, Skills (sortable), XP planner (best method per skill and a plan to any level),
Money (gold per hour for every skilling method, or for processing what's in your bank),
Database (every item and monster: where items come from, what uses them, monster stats and drops),
Combat sim (kills, XP, gold and food per hour against every monster with your gear), Calculator (time and actions to a target level),
What to prioritise, Combat (accuracy, enemies, weapons, food) and Statistics (every stat in the save).

## How the save is read
- The `.sav` file is one Brotli stream. Inside is .NET BinaryWriter data: a header
  (version, guid, name, save time, current activity and location, total level, gold, slayer coins),
  then a list of components (`MelvorBase:Woodcutting`, ...), each made of named, sized fields.
- Skill XP is the `Experience` field (a double). Level uses the game's own curve:
  `xp(L) = floor(0.25 * sum_{i=1}^{L-1} floor(i + 300 * 2^(i/7)))`. This curve reproduces
  the total level stored in the save header.
- `Statistics` fields hold named numbers (times are in ms) plus maps of value→item/enemy.
- Average XP/h = lifetime XP ÷ time spent in the skill. Combat skills share combat time.
- Agility technique XP is the Agility component's `Techniques` field: i32 count, then (id, u32 size, double xp).
  Techniques use their own XP curve (`AgilityTechniqueExperienceTable`).

## XP planner and the game data
- On start the app reads the game's own data, `Data/Packages/MelvorBase.json`, out of the Godot pack
  embedded in `Melvor2.exe` (found through Steam's library folders). It never writes to the game.
  After a game patch the planner picks up the new recipes the next time the app starts.
- Rates use the game's formulas, read from `GamesByMalcs.Melvor2.dll`. Intervals snap to 1/60 s ticks.
  - Woodcutting: interval × hits to fell the tree (HP, with instant cut, weak spot and double damage chances).
  - Mining: a hit breaks the rock with chance p, otherwise it adds p to the rock's progress.
  - Fishing: the average of the min and max interval.
  - Cooking: success chance (69 + level) / (69 + difficulty).
  - Artisan skills: steps × interval.
  - Herblore: prepare, heat and stir, then 10 bottles.
  - Thieving: success chance (100 + level) / (100 + perception), with a 2 s stun on failure.
  - Agility: each obstacle succeeds with 0.95^(max(0, difficulty − technique level + 1) / 2), and a fall restarts the course.
- With bonuses switched off these are base rates, and at level 1 they match mi2.ziboune.com exactly.
- "Use my bonuses" adds what your save gives you. A bonus names a stat, a value and the objects it is limited to
  (skill, category, recipe, item...). As in the game's `ModifierQuery`, it applies when all of those are part of
  the action, and matching values add up. Sources:
  - toolbelt tools and worn gear, plus set bonuses (pieces counted per toolbelt or in your gear);
  - mastery guild ranks: completed tasks give their category's points, and a rank needs ceil(total × its %);
  - unlocked pets, shop upgrades (times the number bought), Astrology nodes and per-minor-node bonuses, a lit bonfire.
  Bonuses with a condition or scaling (nearly all combat), potions and timed events are left out.
- Save fields used for this: each skill's `Toolbelt`, `MasteryGuild` and `Pets`, `Combat.Equipment`, `Shop.Shop`,
  `Astrology.Action` (unlocked node ids) and `Firemaking.Bonfire`.
- Not covered yet: combat skills, Hunting, Farming and Ranching. Ingredients from the shop, Hunting or Farming
  count as "no source" in "I gather and make them myself" mode.

## Money tab
- Gold/h uses the same rates and bonuses as the XP planner, and sells everything an action gives at the item's
  sell price, random drops included:
  - Woodcutting and Mining: per-hit (and per-cut) random items such as bird nests and geodes.
  - Fishing: junk when no fish bites, and at most one special item per catch, rolled rarest first.
  - Thieving: each successful pickpocket rolls gold, the common table and the rare table on its own.
  - Agility: a finished lap may put a reward on a random obstacle, collected next lap unless you fall first.
    The game always picks the likeliest reward, with every reward's chance added up.
  - Firemaking: its gold reward, where there is one.
- Items worth more opened than sold (bird nests, chests) are valued at what they give when opened.
- "Gather and make everything myself" includes the time to gather and make the ingredients, and sells what that
  gathering gives on the side. "Process what's in my bank" is product value minus ingredient value, with how long
  your stock lasts and what using all of it earns.
- At level 1 with bonuses off, 10 methods match mi2.ziboune.com exactly (Citizen, Normal Tree, Stone Sword,
  Stone Arrowtips, Shallow Pools, Shrimp, Stone, Normal Log, Arrow Shaft, Climb 1).
- The bank is the `Bank.Inventory` field: a header, then (item id, i32 quantity, 2 flag bytes) per stack, then the
  bank tabs. Thieving food and agility entry costs are not subtracted.

Rebuild after editing: `dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o app`
(needs the .NET 10 SDK, which is already installed; the app runs on the .NET 10 runtime).

## Database tab
- Items: name, kind (equipment slot, food, openable, toolbelt...), sell price, how many you have, equipment
  stats and level requirements, healing, and what opening it gives.
- "Where it comes from" lists every source in the game data: skilling products, random drops (with the chance
  per hit, catch, lap or pickpocket), chests, monster drops (chance per kill), dungeon rewards, the shop and bank
  upgrades. "Used in" lists recipes, shop purchases and upgrades. Items from Farming, Hunting, Ranching or quests
  show no source yet.
- Monsters: levels, combat stats, element, passives, where they appear, and their drop table with the chance per
  kill and the average sell value of a kill.

## Combat sim tab
- Uses your equipped gear (`Combat.Equipment`), combat levels, food (`Combat.Food`) and the stance the game remembers
  for your weapon type (`Combat.Player`); stance, spell and food can be changed on the page.
- Formulas from the game code:
  - accuracy and evasion rating = floor((level + 9) × (bonus + 64)), with the style's level weights
    (magic evasion: 0.3 Defence + 0.7 Magic); area darkness takes 5% per point off both;
  - hit chance = 1 − eva / (2 × acc) when acc ≥ eva, otherwise acc / (2 × eva);
  - melee and ranged max hit = floor(22 + L + (L + 17) × strength bonus / 64); magic = floor(spell max hit ×
    (1 + magic damage bonus) × (1 + (L + 1) / 200)); the combat triangle changes your max hit and your resistance;
  - a hit rolls 1..max, times (1 − resistance), resistance = protection / (power + protection), at most 70%,
    minus armour until a hit at least as big as the armour breaks it; at least 1 damage;
  - hitpoints = Hitpoints level × 10; enemies respawn after 3 s;
  - XP = XP per damage for the stance × damage to health, plus XP per damage × 4 × armour per kill.
- Expected attacks to kill are worked out exactly over the enemy's hitpoints (with armour breaking).
- Not included yet: prayers, potions, combat bonuses from gear, Astrology and the like (only XP bonuses count),
  enemy special attacks and passives (counted as normal hits), and deaths.
