namespace WitcherRevival.Server.Net;

/// <summary>
/// Alchemy (ingredients, formulae, crafting stations) and Thorstein's shop for reconstructed profiles.
/// Sources: Client (1.1.116 Container schema and DataMember names, ItemTypeIds, I2 names, the alchemy and shop
/// sprite atlases, shop tabs and groups); Community (TheGamer "Every Available Potion/Oil/Bomb", 2021:
/// formulae, crafting times and shop prices per stack of 3; Gamepressure crafting guide: a basic station from
/// the start, a 20-use and a 100-use faster station). Everything else is Authored and says so.
/// </summary>
public static class Economy
{
    // Client ItemTypeIds.
    public const int TypeIngredient = 1, TypeBomb = 2, TypePotion = 3, TypeOil = 4, TypeLure = 5, TypeSensesPotion = 6,
        TypeArmor = 8, TypeSword = 9, TypeBag = 11, TypeBrewer = 12, TypeFriendPack = 15;

    public static string? KindOf(int itemType) => itemType switch
    {
        TypeIngredient => ItemKinds.Ingredients,
        TypeBomb => ItemKinds.Bombs,
        TypePotion => ItemKinds.Potions,
        TypeOil => ItemKinds.Oils,
        TypeLure => ItemKinds.Lures,
        TypeSensesPotion => ItemKinds.SensesPotions,
        TypeFriendPack => SocialService.PackItems,
        SummonScrolls.ItemType => ItemKinds.SummoningScrolls,
        Consumables.ItemType => ItemKinds.Consumables,
        _ => null,
    };

    /// <summary>The client item type of an inventory kind (the inverse of KindOf), null for kinds that are not inventory items.</summary>
    public static int? TypeOf(string kind) => new[]
    {
        TypeIngredient, TypeBomb, TypePotion, TypeOil, TypeLure, TypeSensesPotion, TypeFriendPack, SummonScrolls.ItemType, Consumables.ItemType,
    }.Cast<int?>().FirstOrDefault(type => KindOf(type!.Value) == kind);

    // ── Ingredients ─────────────────────────────────────────────────────────────────────────
    // Client: ITEMS/NAMES/INGREDIENTS/<SLUG> and icon_ingredient_<slug> (alchemy_atlas). Ids take the first
    // hundred (item ids share one client storage across kinds). Remains follow monster_families ids.
    public const int Herba = 101, Radix = 102, Tissue = 103;

    public static readonly IReadOnlyList<(int Id, string Slug, int? Family)> Ingredients = new (int, string, int?)[]
    {
        (Herba, "ingredient_herba", null), (Radix, "ingredient_radix", null),
        (Tissue, "ingredient_powdered_monster_tissue", null),
        (104, "ingredient_necrophage_remains", 1), (105, "ingredient_draconid_remains", 2),
        (106, "ingredient_ogroid_remains", 3), (107, "ingredient_hybrid_remains", 4),
        (108, "ingredient_elemental_remains", 5), (109, "ingredient_relict_remains", 6),
        (110, "ingredient_specter_remains", 7), (111, "ingredient_insectoid_remains", 8),
        (112, "ingredient_vampire_remains", 10), (113, "ingredient_cursed_remains", 11),
    };

    public static int? RemainsOfFamily(int family) => Ingredients.FirstOrDefault(i => i.Family == family).Id is var id && id != 0 ? id : null;

    /// <summary>Loot of a won fight, one item id per unit (CombatEnd Loot is a list of item ids the client adds
    /// to the inventory). Community: remains and powdered tissue come from slain monsters. Amounts Authored:
    /// two powdered tissue plus remains of the monster's family, one more of each above difficulty 1.</summary>
    public static List<int> FightLoot(int monsterId, int difficulty)
    {
        var loot = new List<int> { Tissue, Tissue };
        if (difficulty > 1) loot.Add(Tissue);
        // Families of the world bestiary (the client's bestiary texts); story actors leave no remains.
        if (WorldBestiary.FamilyOf(monsterId) is int family && RemainsOfFamily(family) is int remains)
        {
            loot.Add(remains);
            if (difficulty > 1) loot.Add(remains);
        }
        return loot;
    }

    // ── Senses potion ───────────────────────────────────────────────────────────────────────
    public const int Falcon = 601;

    // ── Crafting stations ───────────────────────────────────────────────────────────────────
    // Client: brewers table (id, slug, uses, time_coefficient), icon_brewer_<slug>; BrewerSlot shows no use
    // counter for a negative UsesLeft; time_coefficient is an int percentage of the formula's time
    // (AlchemyRecipeSlot.GetCraftingTimeText: crafting_time / 60 * coefficient / 100 minutes). Community: a basic
    // station from the start, a faster 20-use and 100-use station. Uses 0 marks the unlimited basic station;
    // half the time on the faster stations is Authored. The ids are the client's own (AlchemyBrewingPanel:
    // INFINITE_BREWER 1, SMALL_BREWER 2, BIG_BREWER 3): its "Add Station" list asks the table for ids 2 and 3 only.
    // Saves from before used 1201-1203 (PlayerService.EnsureBrewers moves them).
    public sealed record Brewer(int Id, string Slug, int Uses, int TimeCoefficient);

    public static readonly Brewer BasicBrewer = new(1, "brewer_basic", 0, 100);
    public static readonly IReadOnlyList<Brewer> Brewers = new[]
    {
        BasicBrewer, new Brewer(2, "brewer_small", 20, 50), new Brewer(3, "brewer_big", 100, 50),
    };

    public const long BasicBrewerInstance = 1;

    // ── Bags ────────────────────────────────────────────────────────────────────────────────
    // Client: ITEMS/NAMES/BUNDLES/BUNDLE_95..99 (Bag, Small pouch, Medium-sized pouch, Spacious pouch, Set of
    // saddlebags) with descriptions "Adds 50/50/100/200/400 inventory slots. One-time purchase."; a bag item adds
    // its amount to the inventory size (PlayerInventory.TryAddItem), and the shop sells bags only below 1000
    // (CanExpandInventory 0x1A0E05C: cmp w8, #1000; hook.js raises it to 4095, so the dashboard's largest bag decides).
    // Community (wiki, v1.1): 200 slots at the start, the five bags sold once each in the Equipment tab for
    // 500/500/1000/2000/4000 orens. The client has no bag group (GroupType), so they sit in Items.
    public static readonly IReadOnlyList<(int Bundle, int Slots, int Price)> Bags =
        new[] { (95, 50, 500), (96, 50, 500), (97, 100, 1000), (98, 200, 2000), (99, 400, 4000) };

    /// <summary>How many items the player's inventory holds: the dashboard's starting size, the bags bought and the
    /// slots of the quest endings reached (the Rewards page), up to the dashboard's largest bag.</summary>
    public static int BagSize(LocalProfileStore.PlayerState? player) => Math.Min((int)WorldTuning.Current.Get(WorldTuning.MaxBag),
        (int)WorldTuning.Current.Get(WorldTuning.StartingBag) +
        Bags.Where(bag => player?.OneTimeBundles?.Contains(bag.Bundle) == true).Sum(bag => bag.Slots) + QuestSlots(player) +
        TrinketBuffs.Amount(player, TrinketBuffs.Kind.Slots));

    /// <summary>Extra slots of the quest endings reached (Revival: the Great Mushrooming's set of saddlebags), counted from
    /// the endings, so a changed table applies to endings reached before.</summary>
    public static int QuestSlots(LocalProfileStore.PlayerState? player)
    {
        if (player is null) return 0;
        var rewards = WorldTuning.Current.Rewards;
        int slots = player.Granted.Distinct().Sum(key => rewards.For(RewardTables.PrologueKey + key)?.Slots ?? 0);
        foreach (int id in player.Story?.Outputs ?? [])
            if (StoryEngine.Outputs.FirstOrDefault(o => o.Id == id) is { } output) slots += rewards.For(RewardTables.KeyOf(output))?.Slots ?? 0;
        return slots;
    }

    // ── Formulae ────────────────────────────────────────────────────────────────────────────
    // Community (TheGamer 2021): times and ingredients. Family oils take other families' remains as listed;
    // The pinned pre-1.2 Wiki potion and skill tables additionally describe skill-unlocked formulae.
    // Squall's elemental-remains quantity is absent there: one is an authored reconstruction value.
    // Recipe IDs are authored, stable identities; the snowball bomb has no recovered formula.
    public sealed record Recipe(int Id, int ItemType, int Output, string Slug, int Minutes,
        (int Ingredient, int Amount)[] Ingredients, int? RequiredSkill = null);

    private static (int, int)[] Need(int tissue, int herba, int radix = 0) =>
        new[] { (Tissue, tissue), (Herba, herba), (Radix, radix) }.Where(n => n.Item2 > 0).ToArray();

    private static (int, int)[] FamilyOil(int remains, int herba = 3) => new[] { (remains, 5), (Herba, herba), (Radix, 2) };

    public static readonly IReadOnlyList<Recipe> Recipes = new Recipe[]
    {
        new(2101, TypePotion, 201, "potion_thunderbolt", 10, Need(3, 2)),
        new(2102, TypePotion, 205, "potion_swallow", 30, Need(5, 3, 1)),
        new(2103, TypePotion, 202, "potion_swift", 30, Need(5, 3, 1)),
        new(2104, TypePotion, 203, "potion_blizzard", 30, Need(5, 3, 1)),
        new(2105, TypePotion, 204, "potion_tawnyowl", 30, Need(5, 3, 1), 50),
        new(2106, TypePotion, 206, "potion_cat", 30, Need(5, 3, 1), 52),
        new(2107, TypePotion, 207, "potion_squall", 30, new[] { (Tissue, 7), (Herba, 7), (108, 1) }, 56),
        new(2108, TypePotion, 208, "potion_wolverine", 30, Need(5, 3, 1), 61),
        new(2109, TypePotion, 209, "potion_mariborforest", 30, Need(5, 3, 1)),
        new(6101, TypeSensesPotion, Falcon, "senses_potion_falcon", 10, Need(3, 2)),
        new(3101, TypeOil, 301, "oil_basic", 20, Need(5, 3)),
        new(3102, TypeOil, 302, "oil_necrophage", 60, FamilyOil(113)),
        new(3103, TypeOil, 304, "oil_cursed", 60, FamilyOil(112)),
        new(3104, TypeOil, 303, "oil_ogroid", 60, FamilyOil(105)),
        new(3105, TypeOil, 305, "oil_relict", 60, FamilyOil(108)),
        new(3106, TypeOil, 306, "oil_hybrid", 60, FamilyOil(106)),
        new(3107, TypeOil, 307, "oil_insectoid", 60, FamilyOil(110)),
        new(3108, TypeOil, 308, "oil_draconid", 60, FamilyOil(104)),
        new(3109, TypeOil, 309, "oil_specter", 60, FamilyOil(109)),
        new(3110, TypeOil, 310, "oil_elemental", 60, FamilyOil(107)),
        new(3111, TypeOil, 311, "oil_vampire", 60, FamilyOil(111)),
        new(4101, TypeBomb, 401, "bomb_basic", 40, Need(5, 3, 1)),
        new(4102, TypeBomb, 402, "bomb_grapeshot", 120, Need(10, 7, 3)),
        new(4103, TypeBomb, 403, "bomb_moondust", 120, Need(10, 7, 3)),
        new(4104, TypeBomb, 404, "bomb_dancingstar", 120, Need(10, 7, 3)),
        new(4105, TypeBomb, 405, "bomb_dimeritium", 120, Need(10, 7, 3)),
    };

    public const int RecipeTier = 1;

    public static Recipe ApplyPolicy(Recipe recipe, SkillBalancePolicy policy) => recipe.Id == 2107
        ? recipe with { Ingredients = recipe.Ingredients.Select(ingredient => ingredient.Ingredient == 108
            ? (108, policy.SquallElementalRemains) : ingredient).ToArray() }
        : recipe;

    /// <summary>Shared catalogue, unlock and direct-crafting eligibility. Existing crafted items and work
    /// remain owned; this controls only knowledge responses and starting another craft.</summary>
    public static bool KnowsRecipe(LocalProfileStore.PlayerState player, Recipe recipe)
    {
        int baseSkill = recipe.ItemType switch
        {
            TypePotion or TypeSensesPotion => 47,
            TypeOil => 46,
            TypeBomb => 48,
            _ => 0,
        };
        return baseSkill != 0 && player.Skills.Contains(baseSkill) &&
            (recipe.RequiredSkill is null || player.Skills.Contains(recipe.RequiredSkill.Value));
    }

    /// <summary>The orens a won fight against a monster pays (Tuning rewards.fightGold*; the original game paid none): a random
    /// amount in its rarity's range, rewards.fightGoldPerTier % more for each difficulty tier above the first.</summary>
    public static int FightGold(int monsterId, int difficulty)
    {
        var tuning = WorldTuning.Current;
        var (least, most) = WorldBestiary.Of(monsterId)?.Rarity switch
        {
            3 => (WorldTuning.FightGoldLegendaryMin, WorldTuning.FightGoldLegendaryMax),
            2 => (WorldTuning.FightGoldRareMin, WorldTuning.FightGoldRareMax),
            _ => (WorldTuning.FightGoldCommonMin, WorldTuning.FightGoldCommonMax),
        };
        int low = (int)tuning.Get(least), amount = Random.Shared.Next(low, Math.Max(low, (int)tuning.Get(most)) + 1);
        return (int)Math.Round(amount * (100 + tuning.Get(WorldTuning.FightGoldPerTier) * Math.Max(0, difficulty - 1)) / 100);
    }

    // Client GrantAdditionalPotion (effect45) adds one for each of these distinct owned utility skills.
    public static int PotionCapacity(LocalProfileStore.PlayerState player) =>
        1 + (player.Skills.Contains(54) ? 1 : 0) + (player.Skills.Contains(58) ? 1 : 0);

    public static bool ValidPotionSelection(LocalProfileStore.PlayerState player, IReadOnlyList<int> potions) =>
        potions.Count <= PotionCapacity(player) && potions.Distinct().Count() == potions.Count &&
        potions.All(id => Reconstruction.KnownItem(ItemKinds.Potions, id));

    /// <summary>Crafting seconds on a station (at least one second).</summary>
    public static int CraftingSeconds(Recipe recipe, Brewer brewer) =>
        Math.Max(1, RecipeSeconds(recipe) * brewer.TimeCoefficient / 100);

    /// <summary>A recipe's own time (the crafting_time row) scaled by Tuning alchemy.brewTimePercent, as at the server's start.</summary>
    public static int RecipeSeconds(Recipe recipe) =>
        Math.Max(1, recipe.Minutes * 60 * (int)WorldTuning.Started[WorldTuning.BrewTimePercent] / 100);

    // ── Shop ────────────────────────────────────────────────────────────────────────────────
    // Client: shop_bundles (gold_price, discount, daily_discount, one_time, layout_*), shop_bundle_items and
    // shop_bundles_layout_group_name_categories; ShopTab (Basic, Alchemy, Equipment) and GroupType names
    // (Potions, Oils, Bombs, Items, Packs, Daily ...) are parsed from the categories; a one-element bundle
    // shows its item's name and icon, a larger one ITEMS/NAMES/BUNDLES/BUNDLE_<id> and icon_bundle_<id>, so
    // multi-item bundles keep client bundle ids; GroupType also has Baits. Community (TheGamer): stacks of 3 cost Thunderbolt/Falcon 30,
    // other potions 60, basic oil 75, family oils 150, basic bomb 150, other bombs 300. Other prices, the
    // contents of packs and the discounts are Authored. GoldPrice is the Vanilla price: the active preset's (Rewards page)
    // is the one charged (Price). A nonzero DailyDiscount marks a bundle that can be a daily deal; the dashboard's
    // shop.dailyDiscount is the discount.
    public sealed record Bundle(int Id, int GoldPrice, string Tab, string Group, string Layout,
        (int Type, int Item, int Amount)[] Items, int Priority, bool OneTime = false, int DailyDiscount = 25,
        int? InAppPrice = null, bool Weekly = false);

    /// <summary>The week of a weekly offer, Monday to Sunday UTC. To the game it is a one-time offer (one_time), off the shop
    /// while GetOneTimeShopBundles lists it, so it comes back with the first game start of the next week.</summary>
    public static long WeekOf(long unixSeconds) => (unixSeconds / 86_400 + 3) / 7;

    /// <summary>The bundles the game should treat as already bought now.</summary>
    public static List<int> BoughtBundles(LocalProfileStore.PlayerState? player, long unixSeconds) =>
        [.. player?.OneTimeBundles ?? [], .. (player?.WeeklyBundles ?? []).Where(b => b.Value == WeekOf(unixSeconds)).Select(b => b.Key)];

    // ── Oren packs ──────────────────────────────────────────────────────────────────────────
    // Client: the shop's GroupType has Gold (4) and ItemTypeIds.GOLD is 10. When the wallet cannot pay a bundle,
    // ShopPurchaseWindow.TryPurchase (0x181A1A0) and the fight's quick buy (RecommendedPreparationWindow.TryPurchase)
    // open GoldOfferWindow, which lists the shop items whose first element is gold (OnInitialized 0x17D0404) and reads
    // the last of them when none covers the deficit (LoadData 0x17CFF58): with no gold item it throws and leaves the shop
    // dimmed. hook.js ("no gold offer") makes both return instead, so the packs can leave the shop (Tuning shop.orenPacks). The client names bundles 77-82 "#0 gold
    // coins" (ITEMS/NAMES/BUNDLES/BUNDLE_77..82: a handful, a pouch, a chest, a small barrel, a fat sack, piles):
    // the original oren packs. They are priced in real money (shop_bundles.inapp_price_id -> inapp_prices,
    // inapp_price_shops by StoreType name, parsed in DataManager.LoadShop 0x17C2078). A client whose application id
    // is not com.spokko.witchermonsterslayer binds FakeInAppPurchasingSystem (TransactionModuleInstaller.BindStore
    // 0x18A5A6C), whose purchase costs nothing and sends BuyShopInAppBundle (76) with a fake receipt; this server
    // grants the pack for it, once per transaction. Pack sizes are Authored and kept small, as the purchase is free;
    // the price rows and product ids are Authored too.
    public const int TypeGold = 10;

    public sealed record OrenPack(int Bundle, int PriceId, int Orens, int PriceCents, string ProductId);

    public static readonly IReadOnlyList<OrenPack> OrenPacks = new OrenPack[]
    {
        new(77, 1, 50, 99, "orens_handful"), new(78, 2, 100, 199, "orens_pouch"), new(79, 3, 250, 499, "orens_chest"),
        new(80, 4, 500, 999, "orens_barrel"), new(81, 5, 1000, 1999, "orens_sack"), new(82, 6, 2000, 3999, "orens_piles"),
    };

    public static OrenPack? OrenPackOf(int bundleId) => OrenPacks.FirstOrDefault(p => p.Bundle == bundleId);

    private static Bundle Single(int id, int price, string tab, string group, int type, int item, int amount, int priority) =>
        new(id, price, tab, group, "OneByOne", new[] { (type, item, amount) }, priority);

    public static readonly IReadOnlyList<Bundle> Bundles = BuildBundles();

    private static List<Bundle> BuildBundles()
    {
        var bundles = new List<Bundle>();
        int priority = 0;
        foreach (var (id, _) in Reconstruction.Potions)
            bundles.Add(Single(1000 + id, id == 201 ? 30 : 60, "Alchemy", "Potions", TypePotion, id, 3, priority++));
        bundles.Add(Single(1000 + Falcon, 30, "Alchemy", "Potions", TypeSensesPotion, Falcon, 3, priority++));
        foreach (var oil in Reconstruction.Oils)
            bundles.Add(Single(1000 + oil.Id, oil.FamilyOil ? 150 : 75, "Alchemy", "Oils", TypeOil, oil.Id, 3, priority++));
        foreach (int bomb in new[] { 401 }.Concat(Reconstruction.ExtraBombs.Select(b => b.Id)))
            bundles.Add(Single(1000 + bomb, bomb == 401 ? 150 : 300, "Alchemy", "Bombs", TypeBomb, bomb, 3, priority++));
        // Baits one at a time (Community, Digital Trends 2021: a bait costs 200 gold), those a nemeton can answer (Offered);
        // the two that force a line-up once a week each (their prices: RewardTables.RevivalPrices).
        foreach (var lure in WorldNests.Lures)
            bundles.Add(Single(1000 + lure.Id, WorldNests.BaitPrice, "Alchemy", "Baits", TypeLure, lure.Id, 1, priority++)
                with { DailyDiscount = 0, OneTime = lure.Template is not null, Weekly = lure.Template is not null });
        // Ingredients and stations (Authored prices); remains come in fives.
        bundles.Add(Single(1000 + Tissue, 50, "Alchemy", "Items", TypeIngredient, Tissue, 10, priority++));
        foreach (var remains in Ingredients.Where(i => i.Family is not null))
            bundles.Add(Single(1000 + remains.Id, 60, "Alchemy", "Items", TypeIngredient, remains.Id, 5, priority++));
        bundles.Add(new Bundle(129, 80, "Alchemy", "Items", "TwoByOne",
            new[] { (TypeIngredient, Herba, 10), (TypeIngredient, Radix, 5) }, priority++));
        // bundle ids stay 2202/2203 (one-time purchases already recorded under them)
        bundles.Add(Single(2202, 300, "Alchemy", "Items", TypeBrewer, 2, 1, priority++) with { DailyDiscount = 0 });
        bundles.Add(Single(2203, 1000, "Alchemy", "Items", TypeBrewer, 3, 1, priority++) with { DailyDiscount = 0 });
        // Equipment, bought once (Community prices, see Reconstruction.Swords and Armors).
        foreach (var armor in Reconstruction.Armors.Where(a => a.Price is not null))
            bundles.Add(Single(3000 + armor.Id, armor.Price!.Value, "Equipment", "Armors", TypeArmor, armor.Id, 1, priority++)
                with { OneTime = true, DailyDiscount = 0 });
        foreach (var sword in Reconstruction.Swords.Where(s => s.Price is not null))
            bundles.Add(Single(4000 + sword.Id, sword.Price!.Value, "Equipment",
                sword.SwordType == Reconstruction.SteelSword ? "Steel_Swords" : "Silver_Swords", TypeSword, sword.Id, 1, priority++)
                with { OneTime = true, DailyDiscount = 0 });
        foreach (var bag in Bags)
            bundles.Add(Single(bag.Bundle, bag.Price, "Equipment", "Items", TypeBag, 1, bag.Slots, priority++)
                with { OneTime = true, DailyDiscount = 0 });
        foreach (var pack in OrenPacks)
            bundles.Add(new Bundle(pack.Bundle, 0, "Basic", "Gold", "OneByOne", new[] { (TypeGold, 1, pack.Orens) }, priority++,
                DailyDiscount: 0, InAppPrice: pack.PriceId));
        // Summoning scrolls beside the baits (Tuning shop.scrolls) and the weather items (shop.weatherItems), one at a time.
        foreach (var scroll in SummonScrolls.All)
            bundles.Add(Single(ScrollBundle + scroll.Id, scroll.Price, "Alchemy", "Baits", SummonScrolls.ItemType, scroll.Id, 1, priority++)
                with { DailyDiscount = 0 });
        foreach (var item in Consumables.All.Where(c => c.Price is not null))
            bundles.Add(Single(ConsumableBundle + item.Id, item.Price!.Value, "Alchemy", "Items", Consumables.ItemType, item.Id, 1, priority++)
                with { DailyDiscount = 0 });
        // Chests (client bundles 64-67: ITEMS/NAMES/BUNDLES/BUNDLE_<id>, its description and icon_bundle_<id>), a quarter
        // below their parts (Authored; 64 and 65 cost more than their parts before 0.4.0). "Scrolls and bombs" holds
        // scrolls, so it sells only with them (Offered).
        bundles.Add(new Bundle(LittleSomething, 160, "Basic", "Packs", "TwoByOne", new[]
        {
            (TypePotion, 205, 2), (TypePotion, 201, 2), (TypeOil, 301, 2), (TypeBomb, 401, 2),
        }, priority++, DailyDiscount: 0));
        bundles.Add(new Bundle(ForProfessionals, 490, "Basic", "Packs", "TwoByOne", new[]
        {
            (TypePotion, 205, 3), (TypePotion, 201, 3), (TypePotion, 203, 3), (TypeOil, 301, 3), (TypeBomb, 402, 3),
            (TypeIngredient, Tissue, 10), (TypeIngredient, Herba, 10), (TypeIngredient, Radix, 5),
        }, priority++, DailyDiscount: 0));
        bundles.Add(new Bundle(ScrollsAndBombs, 675, "Basic", "Packs", "TwoByOne", new[]
        {
            (SummonScrolls.ItemType, SummonScrolls.Lesser, 2), (TypeBomb, 402, 3), (TypeBomb, 404, 3),
        }, priority++, DailyDiscount: 0));
        bundles.Add(new Bundle(SetOfBait, 750, "Basic", "Packs", "TwoByOne",
            WorldNests.Lures.Where(l => l.Sold).Select(l => (TypeLure, l.Id, 1)).ToArray(), priority++, DailyDiscount: 0));
        return bundles;
    }

    public const int LittleSomething = 64, ForProfessionals = 65, ScrollsAndBombs = 66, SetOfBait = 67;

    public static Bundle? BundleById(int id) => Bundles.FirstOrDefault(b => b.Id == id);

    public const int ScrollBundle = 5000, ConsumableBundle = 6000;

    /// <summary>Whether the shop offers a bundle: summoning scrolls, weather items, the Experience and Ingredients Scrolls and
    /// oren packs only while the dashboard sells them, and baits a nemeton can answer (with nests.varied, all of them).</summary>
    public static bool Offered(Bundle bundle) =>
        (WorldNests.Varied || !bundle.Items.Any(i => i.Type == TypeLure && WorldNests.LureById(i.Item) is { Sold: false })) &&
        (OrenPackOf(bundle.Id) is null || WorldTuning.Current.On(WorldTuning.ShopOrenPacks)) &&
        (!bundle.Items.Any(i => i.Type == SummonScrolls.ItemType) || WorldTuning.Current.On(WorldTuning.ShopScrolls)) &&
        bundle.Items.Where(i => i.Type == Consumables.ItemType).All(i => WorldTuning.Current.On(
            Consumables.ById(i.Item) is { Weather: null } ? WorldTuning.ShopBoostScrolls : WorldTuning.ShopWeatherItems));

    /// <summary>Today's daily deals (GetDailyShopBundles 79): three potion, oil or bomb stacks, the same for a
    /// UTC day (Authored rotation).</summary>
    public static List<int> DailyDeals(long unixSeconds)
    {
        var pool = Bundles.Where(b => b.Group is "Potions" or "Oils" or "Bombs").Select(b => b.Id).ToList();
        long day = unixSeconds / 86_400;
        var rng = new Random((int)(day % int.MaxValue));
        return pool.OrderBy(_ => rng.Next()).Take(3).OrderBy(id => id).ToList();
    }

    // The prices and the daily discount the game was given at this server's start (StaticDataSnapshot): the game shows them
    // until its next start, so a purchase is charged the same. Without a snapshot (tests building rows) the preset's own.
    private static (IReadOnlyDictionary<int, int> Prices, int Discount)? frozen;

    public static void FreezePrices() => frozen = (new Dictionary<int, int>(WorldTuning.Current.Rewards.Prices ?? []),
        (int)WorldTuning.Current.Get(WorldTuning.ShopDailyDiscount));

    /// <summary>A bundle's price in orens: the active preset's (the Rewards page), else its Vanilla price.</summary>
    public static int Price(Bundle bundle) =>
        (frozen?.Prices ?? WorldTuning.Current.Rewards.Prices)?.GetValueOrDefault(bundle.Id) is int price and > 0 ? price : bundle.GoldPrice;

    /// <summary>The discount of a bundle that is today's daily deal, in percent.</summary>
    public static int DealDiscount(Bundle bundle) =>
        bundle.DailyDiscount > 0 ? frozen?.Discount ?? (int)WorldTuning.Current.Get(WorldTuning.ShopDailyDiscount) : 0;

    /// <summary>Gold price of a bundle now: the daily discount applies to today's daily deals.</summary>
    public static int PriceOf(Bundle bundle, long unixSeconds) =>
        DailyDeals(unixSeconds).Contains(bundle.Id)
            ? Price(bundle) * (100 - DealDiscount(bundle)) / 100
            : Price(bundle);

    /// <summary>Unit prices of the combat preparation's recommended purchase (auto_equip_items_prices):
    /// a third of the shop stack price, rounded up.</summary>
    public static IEnumerable<(int Type, int Item, int Price)> UnitPrices() => Bundles
        .Where(b => b.Items.Length == 1 && b.Items[0].Type is TypePotion or TypeOil or TypeBomb)
        .Select(b => (b.Items[0].Type, b.Items[0].Item, (Price(b) + b.Items[0].Amount - 1) / b.Items[0].Amount));

    // ── Static data rows ────────────────────────────────────────────────────────────────────
    private static string J(object value) => System.Text.Json.JsonSerializer.Serialize(value);

    public static void AddRows(Dictionary<string, string[]> rows, SkillBalancePolicy? policy = null)
    {
        rows["ingredients"] = Ingredients.Select(i => J(new Dictionary<string, object>
            { ["id"] = i.Id, ["slug"] = i.Slug, ["priority"] = i.Id })).ToArray();
        rows["senses_potions"] = new[] { J(new Dictionary<string, object>
            { ["id"] = Falcon, ["slug"] = "senses_potion_falcon", ["priority"] = 0 }) };
        rows["brewers"] = Brewers.Select(b => J(new Dictionary<string, object>
            { ["id"] = b.Id, ["slug"] = b.Slug, ["uses"] = b.Uses, ["time_coefficient"] = b.TimeCoefficient })).ToArray();
        rows["recipe_tiers"] = new[] { J(new Dictionary<string, object> { ["id"] = RecipeTier, ["name"] = "", ["sprite"] = "" }) };
        foreach (var (type, table) in new[] { (TypePotion, "potion"), (TypeOil, "oil"), (TypeBomb, "bomb"), (TypeSensesPotion, "senses_potion") })
        {
            var recipes = Recipes.Where(r => r.ItemType == type).Select(r => ApplyPolicy(r, policy ?? SkillBalancePolicy.Default)).ToList();
            rows[$"{table}_recipes"] = recipes.Select(r => J(new Dictionary<string, object>
            {
                ["id"] = r.Id, ["slug"] = r.Slug, ["output"] = r.Output, ["tier_id"] = RecipeTier,
                ["crafting_time"] = RecipeSeconds(r), ["priority"] = r.Id,
            })).ToArray();
            rows[$"{table}_recipe_ingredients"] = recipes.SelectMany(r => r.Ingredients.Select(n => J(new Dictionary<string, object>
                { ["recipe_id"] = r.Id, ["ingredient_id"] = n.Ingredient, ["amount"] = n.Amount }))).ToArray();
        }
        var offered = Bundles.Where(Offered).ToList();
        rows["shop_bundles"] = offered.Select(b => J(new Dictionary<string, object?>
        {
            ["id"] = b.Id, ["gold_price"] = Price(b), ["discount"] = 0, ["daily_discount"] = DealDiscount(b),
            ["permanent"] = 1, ["layout_priority"] = b.Priority, ["one_time"] = b.OneTime ? 1 : 0, ["dev"] = 0,
            ["inapp_price_id"] = b.InAppPrice, ["name"] = "", ["icon"] = "", ["description"] = "",
            ["layout_type"] = b.Layout, ["layout_underlay"] = "None",
        })).ToArray();
        rows["inapp_prices"] = OrenPacks.Select(pack => J(new Dictionary<string, object>
            { ["id"] = pack.PriceId, ["amount"] = pack.PriceCents, ["name"] = pack.ProductId, ["product_type"] = "Consumable" })).ToArray();
        rows["inapp_price_shops"] = OrenPacks.SelectMany(pack => new[] { "GooglePlay", "AppStore" }.Select(store => J(new Dictionary<string, object>
            { ["inapp_price_id"] = pack.PriceId, ["name"] = pack.ProductId, ["shop_name"] = store, ["shop_price_id"] = pack.ProductId }))).ToArray();
        rows["shop_bundle_items"] = offered.SelectMany(b => b.Items.Select(item => J(new Dictionary<string, object>
            { ["shop_bundle_id"] = b.Id, ["item_type_id"] = item.Type, ["item_id"] = item.Item, ["amount"] = item.Amount }))).ToArray();
        rows["shop_bundles_layout_group_name_categories"] = offered.Select(b => J(new Dictionary<string, object>
            { ["shop_bundle_id"] = b.Id, ["layout_group_name_main_category"] = b.Tab, ["layout_group_name_sub_category"] = b.Group })).ToArray();
        rows["auto_equip_items_prices"] = UnitPrices().Select((p, n) => J(new Dictionary<string, object>
            { ["id"] = n + 1, ["item_type_id"] = p.Type, ["item_id"] = p.Item, ["gold_price"] = p.Price })).ToArray();
    }
}
