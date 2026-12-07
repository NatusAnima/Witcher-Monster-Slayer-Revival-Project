namespace WitcherRevival.Server.Net;

/// <summary>
/// Nemeta (monster nests) on the world map and their baits, for reconstructed profiles.
///
/// Client: GetLocationsByCell (40) carries nests as Placement&lt;Nest&gt; ([byte Type][string PlaceId][long InstanceId]
/// [int BossType][int NestState], Nest.Deserialize 0x19349BC; NestInstance.ToString prints "nest - boss:{0},
/// state:{1}, ..."). NestOnMapController shows a nest as active only from GameConfigData.NestPlayerMinimalLevel on
/// and in the Default or Lured state. Tapping it sends EncounterNest (52); NestWindow (LoadData 0x17D98FC) then
/// shows the monsters to fight (Default, Lured), the bait panel (DefaultClear, LuredClear, the latter locked) or
/// the level lock (NotAllowed). A fight runs the standardnestmechanic graph (common_story_assets_all): three fights
/// against Monster_1..3 with no server call in between, then EndNestCombat (53). After a win the client itself
/// turns Default into DefaultClear and Lured into LuredClear (GetNestRewardsNode.OnEndNestCombatResponse). The
/// bait panel counts down to ISyncedTimeSource.TimeToNewDay for new monsters (NestLureController.Update), and the
/// bonus panel shows "Daily limit: won/NestDailyLimit" and "New bonus in" the same countdown
/// (NestMonstersPanel.SetupMonsters). GameConfigData defaults (ctor 0x1950694): NestXP 500, NestDailyLimit 3,
/// NestPlayerMinimalLevel 10. Baits: lures table (id, slug, priority), ITEMS/NAMES/LURES/LURE_* and
/// icon_lure_* (alchemy_atlas); one bait per clearing ("a specific monster group can only be lured once").
///
/// Community: level 10 (Gamepressure; DualShockers 20 Jul 2021; TheGamer 4 Aug 2021; Digital Trends 5 Aug 2021),
/// three monsters in a row, two easy ones and a medium one (Digital Trends: two Endrega Workers and an Endrega
/// Drone in an insectoid nemeton), 50 gold for each of the first three clears of a day (TheGamer, Digital Trends),
/// "close to 600" XP (DualShockers) or 500 to 700+ XP (Digital Trends), each nemeton once a day unless baited
/// (DualShockers), a bait costs 200 gold (Digital Trends).
///
/// Authored: at most one nemeton per level-14 cell, selected by the placement service with neighbor spacing;
/// older services without placement metadata retain the independent per-cell draw. The monster classes and their make-up from
/// the monsters this server has rows for, the rarity experience (so that a plain clear gives 575 XP), the loot.
///
/// Revival (Tuning nests.varied, Vanilla off; 2026-11-05): any monster of the bestiary can stand in a nemeton, by line-up
/// templates (Templates) whose weights and rewards are on the Rewards page (RewardTables.NestReward). Still three monsters,
/// boss last: the standardnestmechanic graph has three fights.
/// </summary>
public static class WorldNests
{
    // NestState (Client WitcherWorld.WebstuffClient.Core.Socket.Api.Response.Map.NestState).
    public const int Default = 1, DefaultClear = 2, Lured = 3, LuredClear = 4, NotAllowed = 5;

    // Client GameConfigData defaults 10 and 3; Tuning nests.minLevel and nests.perDay, sent as game_configuration rows too.
    public static int PlayerMinimalLevel => (int)WorldTuning.Started[WorldTuning.NestMinLevel];
    public static int DailyLimit => (int)WorldTuning.Started[WorldTuning.NestsPerDay];

    // The original game (DualShockers, 20 Jul 2021): "50 coins and up to 580 XP (300 XP for beating the monsters, 250 XP
    // for clearing the Nemeton and 30 XP for a perfect parry and perfect critical)": each monster pays a won fight's base
    // experience (Reconstruction.FightExp) and clearing 250; all of it scaled by Tuning nests.expPercent (Revival 200)
    // and exp.percent. The nest window and the nestClearingExp row show the same scaled clearing value.
    public const int VanillaClearingExp = 250;
    public static int ClearingExp => Exp(VanillaClearingExp);

    /// <summary>The clearing experience of a line-up (null: the classes, Tuning alone).</summary>
    public static int ClearingExpOf(string? template) => ClearingExp * (RewardOf(template)?.ExpPercent ?? 100) / 100;

    public static int Exp(int amount) => (int)Math.Min(int.MaxValue / 8, (long)amount *
        (long)WorldTuning.Current.Get(WorldTuning.NestExpPercent) / 100 * (long)WorldTuning.Current.Get(WorldTuning.ExpPercent) / 100);

    // Community: 50 gold per clear, the first three clears of a day (DailyLimit). The dashboard's Tuning page changes it (the nest
    // window shows the server's number, so the two never disagree).
    public const int BountyGold = 50;
    public static int Bounty => (int)WorldTuning.Current.Get(WorldTuning.NestGold);

    /// <summary>The bounty of a line-up (null: the classes, Tuning alone).</summary>
    public static int BountyOf(string? template) => Bounty * (RewardOf(template)?.GoldPercent ?? 100) / 100;

    public static RewardTables.NestReward? RewardOf(string? template) =>
        template is null ? null : WorldTuning.Current.Rewards.Nests?.GetValueOrDefault(template);

    public const int ItemTypeLure = 5;   // Client Lure.GetItemType.

    /// <summary>A monster the nests use: id, difficulty and rarity as in the monsters table.</summary>
    public sealed record Species(int MonsterId, int Difficulty, int Rarity);

    /// <summary>A monster class a nemeton can hold: its family (monster_families id), the easy monsters for the
    /// first two fights and the boss for the third, and the weight among nests without bait.</summary>
    public sealed record NestClass(int Family, string Slug, Species[] Easy, Species Boss, int Weight);

    private static readonly Species Ghoul = new(1, 1, 1), Alghoul = new(2, 2, 1), Drowner = new(3, 1, 1),
        Nekker = new(4, 1, 1), NekkerWarrior = new(5, 2, 1), SmallDraconid = new(7, 2, 1), Devourer = new(10, 1, 1),
        Wraith = new(11, 2, 1), WraithLvl2 = new(12, 2, 1);

    // Classes with a weaker and a stronger monster in the table, and the draconids, whose story nemeton
    // (s01mq05_nest) fights three small draconids. Cursed, elemental and hybrid have a single strong monster;
    // insectoids, relicts and vampires have no row yet.
    public static readonly IReadOnlyList<NestClass> Classes = new NestClass[]
    {
        new(1, "necrophage", new[] { Ghoul, Drowner, Devourer }, Alghoul, 3),
        new(3, "ogroid", new[] { Nekker }, NekkerWarrior, 3),
        new(7, "specter", new[] { Wraith }, WraithLvl2, 2),
        new(2, "draconid", new[] { SmallDraconid }, SmallDraconid, 2),
    };

    public static NestClass? ClassOf(int family) => Classes.FirstOrDefault(c => c.Family == family);

    public static Species? SpeciesOf(int monsterId) => Classes.SelectMany(c => c.Easy.Append(c.Boss))
        .FirstOrDefault(s => s.MonsterId == monsterId);

    // Line-ups (Tuning nests.varied), weakest first; the Rewards page has a row for each.
    public const string Pack = "pack", Hunter = "hunter", Rivals = "rivals", Twin = "twin", Den = "den";

    public static readonly IReadOnlyList<(string Slug, string Label, string Monsters)> Templates = new[]
    {
        (Pack, "Pack", "Three commons of one family"),
        (Hunter, "Hunter", "Two commons and a rare boss, one family"),
        (Rivals, "Rivals", "Two commons and a rare boss, three families"),
        (Twin, "Twin bosses", "A common and two rares, one family"),
        (Den, "Legendary den", "Two rares and a legendary, one family, once legendaries suit your level"),
    };

    /// <summary>The bestiary's families (monster_families ids).</summary>
    public static readonly IReadOnlyList<int> Families = WorldBestiary.All.Select(s => s.Family).Distinct().Order().ToList();

    public static bool Varied => WorldTuning.Current.On(WorldTuning.NestsVaried);

    /// <summary>A template by its Rewards page weight among [allowed].</summary>
    private static string DrawTemplate(Random rng, IEnumerable<string> allowed)
    {
        var rows = allowed.Select(slug => (Slug: slug, Weight: RewardOf(slug)?.Weight ?? 0)).Where(r => r.Weight > 0).ToList();
        if (rows.Count == 0) return Hunter;
        int roll = rng.Next(rows.Sum(r => r.Weight));
        return rows.First(r => (roll -= r.Weight) < 0).Slug;
    }

    /// <summary>A template's three monsters, boss last, different ones while the family has enough. A rarity the level gate
    /// leaves out of the family gives way to what it does allow ([level] null: no gate, as for a bought bait).</summary>
    public static int[] Lineup(string template, int family, long seed, int? level)
    {
        var rng = new Random((int)(seed ^ (seed >> 32)) ^ family);
        var chosen = new HashSet<int>();
        int Pick(int from, int rarity)
        {
            var kin = WorldBestiary.All.Where(s => s.Family == from).ToList();
            var allowed = kin.Where(s => WorldSpawns.Allowed(s, level)).ToList();
            var pool = allowed.Where(s => s.Rarity == rarity).ToList();
            if (pool.Count == 0) pool = allowed.Count > 0 ? allowed : kin;
            var fresh = pool.Where(s => !chosen.Contains(s.MonsterId)).ToList();
            if (fresh.Count > 0) pool = fresh;
            int monster = pool[rng.Next(pool.Count)].MonsterId;
            chosen.Add(monster);
            return monster;
        }
        if (template == Rivals)
        {
            var others = Families.Where(f => f != family).OrderBy(_ => rng.Next()).ToList();
            return [Pick(others[0], 1), Pick(others[1], 1), Pick(family, 2)];
        }
        var (first, second, boss) = template switch
        {
            Pack => (1, 1, 1),
            Twin => (1, 2, 2),
            Den => (2, 2, 3),
            _ => (1, 1, 2),
        };
        return [Pick(family, first), Pick(family, second), Pick(family, boss)];
    }

    /// <summary>What a bait brings to a cleared nest.</summary>
    public sealed record LuredGroup(int[] Monsters, string? Template);

    /// <summary>The monsters a bait brings: with nests.varied a family bait a line-up of its family, the basic bait one of
    /// another family, and the rare and legendary baits their own template of any family; else the bait's class.</summary>
    public static LuredGroup? LuredBy(Lure lure, int currentFamily, long classSeed, long seed, int? level)
    {
        if (!Varied)
            return LuredClass(lure, currentFamily, classSeed) is { } lured ? new(Monsters(lured, seed), null) : null;
        var rng = new Random((int)(seed ^ (seed >> 32)));
        if (lure.Template is { } own)
            return new(Lineup(own, Families[rng.Next(Families.Count)], seed, null), own);
        if (lure.Family is { } family)
        {
            string kin = DrawTemplate(rng, [Pack, Hunter, Twin]);
            return new(Lineup(kin, family, seed, level), kin);
        }
        var others = Families.Where(f => f != currentFamily).ToList();
        string template = DrawTemplate(rng, [Pack, Hunter, Rivals, Twin]);
        return new(Lineup(template, others[rng.Next(others.Count)], seed, level), template);
    }

    /// <summary>The experience tier of a nest's monster: its row in the classes, else the bestiary's.</summary>
    public static int DifficultyOf(int monster) => SpeciesOf(monster)?.Difficulty ?? WorldBestiary.Of(monster)?.Difficulty ?? 1;

    /// <summary>A bait: lures row id and slug, the class it lures (null: a random one), whether the shop sells it without
    /// nests.varied, and the line-up it forces (the weekly baits). Ids Authored (item type 5, the five hundreds); slugs from
    /// the client names and icons, the two weekly baits' this project's own (their names: GameTexts, their icons: hook.js).</summary>
    public sealed record Lure(int Id, string Slug, int? Family, bool Sold, string? Template = null);

    public static readonly IReadOnlyList<Lure> Lures = new Lure[]
    {
        new(501, "lure_basic", null, true), new(502, "lure_cursed", 11, false), new(503, "lure_draconid", 2, true),
        new(504, "lure_elemental", 5, false), new(505, "lure_hybrid", 4, false), new(506, "lure_insectoid", 8, false),
        new(507, "lure_necrophage", 1, true), new(508, "lure_ogroid", 3, true), new(509, "lure_relict", 6, false),
        new(510, "lure_specter", 7, true), new(511, "lure_vampire", 10, false),
        new(RareBait, "lure_rare", null, false, Twin), new(LegendaryBait, "lure_legendary", null, false, Den),
    };

    public const int RareBait = 512, LegendaryBait = 513;

    public const int BaitPrice = 200;   // Community (Digital Trends): a bait costs 200 gold.

    public static Lure? LureById(int id) => Lures.FirstOrDefault(l => l.Id == id);

    /// <summary>A nemeton of the day: instance id, place, cell, class, its three monsters (boss last) and its line-up
    /// template (null: a class, Tuning nests.varied off).</summary>
    public sealed record Nest(long InstanceId, string PlaceId, ulong CellId, int Family, int[] Monsters, string? Template = null)
    {
        public int Boss => Monsters[^1];
    }

    /// <summary>The cell's nemeton for the day's places, the same for every player and request (each player's
    /// fights and clears are theirs, NestDay of their profile). New sidecars designate an anchor or explicitly
    /// suppress the cell; herbs reserve that anchor. Legacy responses retain their original selection. [level] keeps the
    /// legendary den and monsters beyond the level gate out of a varied nemeton (its place and id never depend on it).</summary>
    public static Nest? ForCell(PlayableLocations.Cell cell, long epoch, int? level = null)
    {
        var herbs = WorldHerbs.ForCell(cell).Select(h => h.PlaceId).ToHashSet();
        long seed = WorldSpawns.StableHash($"{cell.Id}:{epoch}:nest");
        var rng = new Random((int)(seed ^ (seed >> 32)));
        var places = cell.Places.OrderBy(_ => rng.Next()).ToList();
        var place = cell.HasNestPlacement ? places.FirstOrDefault(p => p.Id == cell.NestPlaceId)
            : places.FirstOrDefault(p => !herbs.Contains(p.Id)) ?? places.FirstOrDefault();
        if (place is null) return null;
        long id = WorldSpawns.StableHash($"{cell.Id}:{epoch}:nest:{place.Id}") & long.MaxValue;
        // A dashboard pin may choose the family and line-up (PlayableLocations.Cell); the draws stay, so others are unchanged.
        int? pinnedFamily = cell.NestFamily is int f && Families.Contains(f) ? f : null;
        if (Varied)
        {
            int family = Families[rng.Next(Families.Count)];
            bool legendaries = WorldBestiary.All.Any(s => s.Rarity == 3 && WorldSpawns.Allowed(s, level));
            string template = DrawTemplate(rng, Templates.Select(t => t.Slug).Where(t => t != Den || legendaries));
            family = pinnedFamily ?? family;
            if (Templates.Any(t => t.Slug == cell.NestTemplate)) template = cell.NestTemplate!;
            return new Nest(id | 1L << 59, place.Id, cell.Id, family, Lineup(template, family, seed, level), template);
        }
        int roll = rng.Next(Classes.Sum(c => c.Weight));
        var nestClass = (pinnedFamily is int pinned ? ClassOf(pinned) : null) ?? Classes.First(c => (roll -= c.Weight) < 0);
        return new Nest(id | 1L << 59, place.Id, cell.Id, nestClass.Family, Monsters(nestClass, seed));
    }

    /// <summary>Two easy monsters of the class and its boss.</summary>
    public static int[] Monsters(NestClass nestClass, long seed)
    {
        var rng = new Random((int)(seed ^ (seed >> 32)) ^ nestClass.Family);
        return new[]
        {
            nestClass.Easy[rng.Next(nestClass.Easy.Length)].MonsterId,
            nestClass.Easy[rng.Next(nestClass.Easy.Length)].MonsterId,
            nestClass.Boss.MonsterId,
        };
    }

    /// <summary>The class a bait brings to a nest: its own, or for the basic bait one of the others at random.</summary>
    public static NestClass? LuredClass(Lure lure, int currentFamily, long seed)
    {
        if (lure.Family is int family) return ClassOf(family);
        var others = Classes.Where(c => c.Family != currentFamily).ToList();
        var rng = new Random((int)(seed ^ (seed >> 32)));
        return others[rng.Next(others.Count)];
    }

    /// <summary>The UTC day of a Unix time; nests, their bonus count and the client's countdown turn with it.</summary>
    public static long Day(long unixSeconds) => unixSeconds / 86_400;
}
