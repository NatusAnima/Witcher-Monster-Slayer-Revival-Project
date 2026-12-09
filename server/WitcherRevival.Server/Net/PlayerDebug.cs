using WitcherRevival.Server.Protocol;

namespace WitcherRevival.Server.Net;

/// <summary>
/// The dashboard's debug tools for one player (Admin:DebugTools, on the Players tab): set orens, level and skill points, learn
/// every skill, give or take items, switch invincibility and one-hit kills, bring the quests next to the player, set the time
/// of day and moon the quests see, and run the quests step by step (QuestRunner.cs). Changes are saved by
/// LocalProfileStore.DebugUpdate, which no task or trinket counts (a quest step goes through the game's own handler instead,
/// so it counts as play).
///
/// A running game learns of them through server pushes of replies it already reads: the client turns every message into a
/// MethodMessage signal, and the subscribers of GetPlayerInfo (3: experience, so the level, and orens), GetInventory (5),
/// GetKnownRecipes (6), GetEquipment (9), GetSkills (63), GetBrewers (69) and GetPlayerModifiers (91) replace their state.
/// Pushes wait in a queue until a session of the player has finished booting (ResolveRewards 119, the post-sync gate) and
/// go out after its next reply; a boot (GetInitialPlayerData 115) reads everything afresh, so it drops them. Quest places
/// reach the game when it next loads its map (a restart): the client keeps the places it has.
/// </summary>
public sealed partial class PlayerService
{
    // Debug player modifiers (Reconstruction's player_modifiers and player_modifier_to_effect rows). Gameplay can never add
    // them: AddPlayerModifier (90) takes only the story's ids. ImproveHealth (40) and ImproveAttackPower (41) at OnStart (1)
    // multiply health and attack by 1 + power/100 when a fight starts (HealthModule.IncreaseHealth), and the client applies
    // player modifiers to world, story and nest fights (PlayerModifiersModule.GetActiveEffects). The slugs are two of the
    // client's own modifier names that nothing else uses, so its effects panel has a name and an icon for them.
    public const int InvincibleModifier = 901, OneHitModifier = 902;

    public static readonly IReadOnlyList<(int Id, string Slug, int Effect)> DebugModifiers =
        [(InvincibleModifier, "modifier_maidens_skin", 40), (OneHitModifier, "modifier_dead_honey", 41)];

    public const int DebugModifierPower = 100_000;

    // Time for quests: one bit per AstroConditionNode.condition (+0x44: full moon 0, sunrise 1, sunset 2, day 3) the game's
    // quests see as true, or -1 for the phone's own sky. Kept until the server restarts; sent with the weather (hook.js).
    private int sky = -1;
    private static readonly string[] SkyParts = ["a full moon", "dawn", "dusk", "daylight"];

    /// <summary>The time for quests the debug tools set (-1: the phone's own sky).</summary>
    public int Sky => Volatile.Read(ref sky);

    private static string SkyName(int mask) => mask < 0 ? "the phone's own sky"
        : string.Join(" and ", SkyParts.Where((_, bit) => (mask >> bit & 1) == 1)) is { Length: > 0 } parts ? parts : "night";

    public sealed record DebugRequest(string Action, int? Value = null, string? Kind = null, int? Item = null, int? Amount = null,
        bool? On = null);

    /// <summary>What a debug action did: the saved revision, the pushes queued and whether a running game takes them now.</summary>
    public sealed record DebugOutcome(long Revision, int[] Pushes, bool Live, string Effect);

    /// <summary>A debug action the player's state cannot take; the dashboard shows the message.</summary>
    public sealed class DebugRefusal(string message) : Exception(message);

    private readonly object pushGate = new();
    private readonly SortedSet<int> pendingPushes = [];
    private readonly HashSet<Guid> bootedSessions = [];
    private readonly HashSet<Guid> hookedSessions = [];   // sessions whose hook sent its own requests (2001, 2002)

    /// <summary>Applies one debug action (see the class summary); <paramref name="backup"/> receives the profile before it.
    /// Throws ArgumentException for a malformed request and DebugRefusal for one the player's state cannot take.</summary>
    public DebugOutcome Debug(DebugRequest r, Action<LocalProfileStore.Profile> backup)
    {
        if (profiles.Snapshot().Player is null) throw new DebugRefusal("This profile uses the legacy format, which the debug tools cannot change.");
        int now = UnixSeconds();
        Func<LocalProfileStore.PlayerState, LocalProfileStore.PlayerState?> change;
        int[] pushes;
        string effect;
        switch (r.Action)
        {
            case "gold":
                int gold = Within(r.Value, 0, 100_000_000, "Orens");
                (change, pushes, effect) = (p => p with { Gold = gold }, [M_GetPlayerInfo], $"Orens set to {gold}.");
                break;
            case "level":
                int level = Within(r.Value, 1, Reconstruction.MaxLevel, "Level");
                // The levels' skill points up or down; no LevelUp push or level rewards for levels set here. The level
                // counts as shown, so the next level reached in play gets its window (and a lowered one is not skipped).
                change = p => p with
                {
                    Exp = Reconstruction.ExpThreshold(level), LevelAnnounced = level, LevelShown = level, PointsLevel = level,
                    SkillPoints = Math.Max(0, p.SkillPoints + Reconstruction.SkillPointsBetween(Reconstruction.LevelForExp(p.Exp), level)),
                };
                (pushes, effect) = ([M_GetPlayerInfo, 63], $"Level set to {level}, with skill points to match.");
                break;
            case "skillPoints":
                int points = Within(r.Value, 0, 100_000, "Skill points");
                (change, pushes, effect) = (p => p with { SkillPoints = points }, [63], $"Skill points set to {points}.");
                break;
            case "allSkills":
                (change, pushes, effect) = (p => p with { Skills = p.Skills.Union(Reconstruction.Skills.Select(s => s.Id)).ToList() },
                    [63, 6], "Every skill learned.");
                break;
            case "item":
                (change, pushes, effect) = ItemChange(r);
                break;
            case "invincible" or "oneHit":
                int id = r.Action == "invincible" ? InvincibleModifier : OneHitModifier;
                bool on = r.On ?? throw new ArgumentException("Say on or off.");
                change = p =>
                {
                    var kept = LiveModifiers(p, now).Where(m => m.Id != id).ToList();
                    if (on) kept.Add(new LocalProfileStore.ModifierState(id, now, 0));
                    return p with { Modifiers = kept };
                };
                (pushes, effect) = ([M_GetPlayerModifiers],
                    $"{(r.Action == "invincible" ? "Invincibility" : "One-hit kills")} {(on ? "on" : "off")} from the next fight.");
                break;
            case "questsHere":
                (change, effect) = QuestsHere();
                pushes = [];
                break;
            case "questStep":   // the quest runner (QuestRunner.cs)
                return CompleteQuestStep(r.Value ?? throw new ArgumentException("Choose a quest."), backup);
            case "sky":
                int mask = Within(r.Value, -1, 15, "Time for quests");
                var marked = profiles.DebugUpdate(p => p, backup);
                Volatile.Write(ref sky, mask);
                log.LogInformation("Debug action=sky mask={Mask}", mask);
                return new DebugOutcome(marked.Revision, [], Live, $"Quests see {SkyName(mask)} from the game's next weather " +
                    "update (about every 5 minutes) or its next start, until the server restarts. The game needs this version's hook.");
            default:
                throw new ArgumentException("Unknown debug action.");
        }
        var saved = profiles.DebugUpdate(change, backup);
        lock (pushGate) pendingPushes.UnionWith(pushes);
        log.LogInformation("Debug action={Action} revision={Revision} pushes={Pushes}", r.Action, saved.Revision, pushes.Length);
        return new DebugOutcome(saved.Revision, pushes, Live, effect);
    }

    /// <summary>The character's model, chosen on the dashboard (not a debug tool: the profile is not marked Debug): gender
    /// (the client's Gender, 0 male, 1 female; SetGender 46 only comes from character creation) and head (customization_heads
    /// 1-3). GetPlayerInfo (3) sends them at the game's next start; nothing is pushed, as the game builds the figure once.
    /// <paramref name="backup"/> receives the profile before it, so History can restore it.</summary>
    public DebugOutcome Character(int gender, int head, Action<LocalProfileStore.Profile> backup)
    {
        if (profiles.Snapshot().Player is null) throw new DebugRefusal("This profile uses the legacy format, which has no character.");
        if (gender is not (0 or 1)) throw new ArgumentException("Gender is 0 (male) or 1 (female).");
        if (!PreloaderStaticData.HeadIds.Contains(head)) throw new ArgumentException($"Head is one of {string.Join(", ", PreloaderStaticData.HeadIds.Order())}.");
        var saved = profiles.DebugUpdate(p => p.Gender == gender && (p.Head ?? 1) == head ? null : p with { Gender = (byte)gender, Head = head },
            backup, markDebug: false);
        log.LogInformation("Character gender={Gender} head={Head} revision={Revision}", gender, head, saved.Revision);
        return new DebugOutcome(saved.Revision, [], Live,
            $"The character is now {(gender == 0 ? "male" : "female")} with head {head}. The game shows it at its next start.");
    }

    /// <summary>The blacksmith's place from the dashboard: a new place id, as the game skips ids it knows.</summary>
    public DebugOutcome MoveBlacksmith(double lat, double lng, ulong cell, int[] biomes, Action<LocalProfileStore.Profile> backup) =>
        MoveQuestPlace(BlacksmithKey, lat, lng, cell, biomes, backup);

    /// <summary>A quest marker's place from the dashboard (one of QuestPlaces, or the blacksmith): a new place id, as the
    /// game skips ids it knows.</summary>
    public DebugOutcome MoveQuestPlace(string key, double lat, double lng, ulong cell, int[] biomes, Action<LocalProfileStore.Profile> backup)
    {
        var snapshot = profiles.Snapshot();
        if (snapshot.Player is null) throw new DebugRefusal("This profile uses the legacy format, which has no quests.");
        bool smith = key == BlacksmithKey;
        if (!smith && !QuestPlaceKeys(snapshot).Any(q => q.Key == key))
            throw new DebugRefusal("That quest step is not on the map now. Reload the list.");
        var place = new LocalProfileStore.StoryPlace($"lab-story-{key}-{Guid.NewGuid():N}", lat, lng, biomes, cell);
        var saved = profiles.DebugUpdate(p =>
        {
            var all = new Dictionary<string, LocalProfileStore.StoryPlace>(p.StoryPlaces ?? new()) { [key] = place };
            if (smith) all[BlacksmithDiscoveredKey] = place;
            return p with { StoryPlaces = all };
        }, backup, markDebug: false);
        log.LogInformation("Quest place moved key={Key} revision={Revision}", key, saved.Revision);
        return new DebugOutcome(saved.Revision, [], Live, smith ? "The blacksmith stands here now. The game shows it at its next start."
            : "The quest marker stands here now. The game shows it at its next start.");
    }

    /// <summary>The quest markers the dashboard can move, with their quest's name and saved place.</summary>
    public object QuestPlaces()
    {
        var snapshot = profiles.Snapshot();
        var saved = snapshot.Player?.StoryPlaces;
        return QuestPlaceKeys(snapshot).Select(q => new
        {
            key = q.Key, quest = q.Quest,
            place = saved?.GetValueOrDefault(q.Key) is { } at ? new { lat = at.Lat, lng = at.Lng } : null,
        }).ToList();
    }

    // How long a placed monster or herb waits to be beaten or picked.
    private const long PlacedSeconds = 30 * 86_400;

    /// <summary>A monster (What: a world species) or herb (What: WorldHerbs.Types) at an exact spot for this player, until
    /// beaten or picked (or PlacedSeconds). The map's answer serves it on a place of its own (PlacedOn).</summary>
    public DebugOutcome Place(string kind, int what, double lat, double lng, ulong cell, int[] biomes, Action<LocalProfileStore.Profile> backup)
    {
        var snapshot = profiles.Snapshot();
        if (snapshot.Player is null) throw new DebugRefusal("This profile uses the legacy format, which has no map.");
        string name = kind switch
        {
            "monster" => WorldBestiary.Of(what)?.Name ?? throw new ArgumentException("Choose a monster of the world bestiary."),
            "herb" => WorldHerbs.Types.FirstOrDefault(t => t.Id == what).Slug ?? throw new ArgumentException("Choose a herb."),
            _ => throw new ArgumentException("Place a monster or a herb."),
        };
        long now = UnixSeconds();
        // Bit 57 keeps the ids apart from world monsters (61), herbs (60) and nemeta (59).
        var thing = new LocalProfileStore.PlacedThing(kind, what, Random.Shared.NextInt64(1L << 56) | 1L << 57,
            new LocalProfileStore.StoryPlace($"lab-placed-{Guid.NewGuid():N}", lat, lng, biomes, cell), now, now + PlacedSeconds);
        var saved = profiles.DebugUpdate(p => p with
        {
            Placed = Unbeaten(p, now).Append(thing).ToList(),
        }, backup);
        log.LogInformation("Placed kind={Kind} what={What} instance={Instance} revision={Revision}", kind, what, thing.InstanceId, saved.Revision);
        return new DebugOutcome(saved.Revision, [], Live, $"{(kind == "monster" ? "The monster" : "The herb")} ({name}) waits here until " +
            $"{(kind == "monster" ? "beaten" : "picked")}. The game shows it when it next loads this part of the map (restart it to be sure).");
    }

    /// <summary>The player's placed monsters and herbs still waiting: not beaten, picked or past their time.</summary>
    private static IEnumerable<LocalProfileStore.PlacedThing> Unbeaten(LocalProfileStore.PlayerState player, long now) =>
        (player.Placed ?? []).Where(x => x.Until > now && player.KilledInstances?.ContainsKey(x.InstanceId) != true);

    /// <summary>The placed monsters and herbs of the given cells, remembered for encounters and GatherHerb.</summary>
    private (List<LocalProfileStore.PlacedThing> All, List<WorldSpawns.Spawn> Monsters, List<WorldHerbs.Herb> Herbs) PlacedOn(
        LocalProfileStore.Profile snapshot, IReadOnlyCollection<PlayableLocations.Cell> cells, long now)
    {
        if (snapshot.Player is not { Placed.Count: > 0 } player) return ([], [], []);
        var all = Unbeaten(player, now).Where(x => cells.Any(c => c.Id == x.Place.CellId)).ToList();
        var monsters = all.Where(x => x.Kind == "monster").Select(x => new WorldSpawns.Spawn(x.InstanceId, x.What,
            WorldBestiary.Of(x.What)?.Difficulty ?? 1, x.Place.Id, x.Place.CellId!.Value, x.At * 1000, (int)(x.Until - x.At))).ToList();
        var herbs = all.Where(x => x.Kind == "herb").Select(x => new WorldHerbs.Herb(x.InstanceId, x.What, x.Place.Id, x.Place.CellId!.Value)).ToList();
        lock (worldGate)
        {
            foreach (var monster in monsters) worldSpawns[monster.InstanceId] = monster;
            foreach (var herb in herbs) worldHerbs[herb.InstanceId] = herb;
        }
        return (all, monsters, herbs);
    }

    /// <summary>The blacksmith's saved place for the dashboard, and the node his marker carries.</summary>
    public object BlacksmithPlace()
    {
        var places = profiles.Snapshot().Player?.StoryPlaces;
        var place = places?.GetValueOrDefault(BlacksmithKey);
        return new { place = place is null ? null : new { lat = place.Lat, lng = place.Lng }, discovered = places?.ContainsKey(BlacksmithDiscoveredKey) == true,
            node = StoryEngine.NodeByKey(BlacksmithKey)?.Id };
    }

    /// <summary>Whether a session of this player has finished booting, so queued pushes reach the game after its next reply.</summary>
    public bool Live { get { lock (pushGate) return bootedSessions.Count > 0; } }

    private static int Within(int? value, int low, int high, string what) =>
        value is int v && v >= low && v <= high ? v : throw new ArgumentException($"{what} must be a whole number from {low} to {high}.");

    // Give (amount > 0) or take an item: stacks by kind, swords and armours (owned once; one taken off is replaced by the
    // starting one), and crafting stations (each a new instance; the unlimited basic one stays).
    private (Func<LocalProfileStore.PlayerState, LocalProfileStore.PlayerState?>, int[], string) ItemChange(DebugRequest r)
    {
        int amount = Within(r.Amount, -100_000, 100_000, "Amount");
        if (amount == 0) throw new ArgumentException("Amount must not be 0.");
        int id = r.Item ?? throw new ArgumentException("Choose an item.");
        string kind = r.Kind ?? throw new ArgumentException("Choose a kind of item.");
        string verb = amount > 0 ? "Gave" : "Took";
        switch (kind)
        {
            case "swords" or "armors":
                bool sword = kind == "swords";
                if ((sword ? Reconstruction.SwordById(id) : Reconstruction.ArmorById(id)) is null) throw new ArgumentException("Unknown item.");
                int starting = sword ? Reconstruction.StartingGear.Sword : Reconstruction.StartingGear.Armor;
                if (amount < 0 && id == starting) throw new DebugRefusal("The starting sword and armour stay.");
                return (p =>
                {
                    var gear = EquipmentOf(p);
                    var owned = (sword ? gear.Swords : gear.Armors).Where(x => x != id).ToList();
                    if (amount > 0) owned.Add(id);
                    gear = sword ? gear with { Swords = owned, Sword = owned.Contains(gear.Sword) ? gear.Sword : starting }
                        : gear with { Armors = owned, Armor = owned.Contains(gear.Armor) ? gear.Armor : starting };
                    return p with { Equipment = gear };
                }, [M_GetEquipment], $"{verb} {(sword ? "sword" : "armour")} {id}.");
            case "brewers":
                if (Economy.Brewers.FirstOrDefault(b => b.Id == id && b != Economy.BasicBrewer) is not { } station)
                    throw new ArgumentException("Choose station 2 or 3.");
                return (p =>
                {
                    var brewers = EnsureBrewers(p);
                    for (int n = 0; n < amount; n++)
                        brewers.Add(new LocalProfileStore.BrewerState(brewers.Max(b => b.InstanceId) + 1, station.Id, station.Uses, Idle, 0));
                    // idle stations go first when taking
                    foreach (var gone in brewers.Where(b => b.Type == station.Id).OrderBy(b => b.WorkingRecipe != Idle).Take(-amount).ToList())
                        brewers.Remove(gone);
                    return p with { Brewers = brewers };
                }, [69], $"{verb} {Math.Abs(amount)} of station {id}.");
            case "trinkets":   // earned at once (or forgotten), with its bonus (TrinketBuffs); its task may earn it again
                if (tasks.Catalog is not { } catalog || catalog.Trinkets.Trinkets.All(t => t.Id != id))
                    throw new ArgumentException("Unknown trinket (the tasks are off or it does not exist).");
                return (p =>
                {
                    var state = p.Tasks is null ? tasks.Refresh(p, catalog, tasks.Now) : TaskEngine.Copy(p.Tasks);
                    if (amount > 0) state.Achievements.TryAdd(id, (int)tasks.Now); else state.Achievements.Remove(id);
                    return p with { Tasks = state };
                }, [24, M_GetPlayerModifiers, 69, M_GetInventory], $"{verb} trinket {id}.");
            default:
                bool known = kind switch
                {
                    ItemKinds.Lures => WorldNests.Lures.Any(l => l.Id == id),
                    SocialService.PackItems => id == SocialService.PackId,
                    ItemKinds.SummoningScrolls => SummonScrolls.ById(id) is not null && TasksEnabled,
                    ItemKinds.Consumables => Consumables.ById(id) is not null,
                    _ => Reconstruction.KnownItem(kind, id),
                };
                if (!known) throw new ArgumentException("Unknown item.");
                return (p =>
                {
                    if (!p.Items.TryGetValue(kind, out var owned)) p.Items[kind] = owned = new Dictionary<int, int>();
                    int count = (int)Math.Clamp((long)owned.GetValueOrDefault(id) + amount, 0, int.MaxValue);
                    if (count == 0) owned.Remove(id); else owned[id] = count;
                    return p;
                }, [M_GetInventory], $"{verb} {Math.Abs(amount)} × {kind} {id}.");
        }
    }

    // New places for the quests in progress and the givers of the quests on offer: the playable places nearest the player's GPS
    // fix (else the loaded area's centre), each place once while there are enough, with new ids so the game's map takes them.
    /// <summary>The places on the map of the quests in progress or on offer (the tutorial's stay beside the player), with
    /// their quest's name.</summary>
    private static List<(string Key, string Quest)> QuestPlaceKeys(LocalProfileStore.Profile snapshot)
    {
        var keys = new List<(string Key, string Quest)>();
        string Name(int quest) => AllQuests.FirstOrDefault(q => q.Id == quest).Name ?? $"Quest {quest}";
        if (SeasonOne(snapshot) is { } story)
        {
            foreach (var node in StoryEngine.Active(story, snapshot.Facts, StoryNow(story)).Where(n => !n.BesidePlayer))
                for (int copy = 0; copy < Math.Max(1, node.Copies); copy++)
                    keys.Add((node.PlaceOf ?? StoryPlaceKey(node, copy), Name(node.Quest)));
            foreach (var q in StoryEngine.Available(story, snapshot.Facts))
                if (StoryEngine.RootOf(q.Id)?.Key is { } key) keys.Add((key, Name(q.Id)));
        }
        else if (snapshot.Player is not null && Reconstruction.JointVentureNodes(snapshot.QuestStage, snapshot.Player.StoryDone) is { } nodes)
            keys.AddRange(nodes.Select(n => (n.Key, "A Joint Venture")));
        else if (snapshot.QuestStage is { } stage && Reconstruction.StoryDistance(stage) is not null)
            keys.Add((stage, "Prologue"));
        return keys.DistinctBy(k => k.Key).ToList();
    }

    private (Func<LocalProfileStore.PlayerState, LocalProfileStore.PlayerState?>, string) QuestsHere()
    {
        var snapshot = profiles.Snapshot();
        var keys = QuestPlaceKeys(snapshot).Select(k => k.Key).ToList();
        if (keys.Count == 0) throw new DebugRefusal("No quest in progress or on offer has a place on the map (the tutorial's stay beside the player).");
        var area = playable.Area;
        var cells = area.Count == 0 ? null : playable.Cells(area, 0);
        if (cells is not { Count: > 0 }) throw new DebugRefusal("Open the game first: the server needs the map around the player.");
        var position = PlayerPositionIn(cells);
        double lat = position?.Lat ?? cells.Average(c => c.Lat), lng = position?.Lng ?? cells.Average(c => c.Lng);
        var nearest = cells.SelectMany(c => c.Places.Select(p => (Cell: c.Id, Place: p)))
            .OrderBy(x => PlayableLocations.Distance(lat, lng, x.Place.Lat, x.Place.Lng)).Take(keys.Count).ToList();
        if (nearest.Count == 0) throw new DebugRefusal("The map around the player has no playable places.");
        var places = keys.Select((key, n) => (Key: key, Spot: nearest[n % nearest.Count])).ToDictionary(x => x.Key, x =>
            new LocalProfileStore.StoryPlace($"lab-story-{x.Key}-{Guid.NewGuid():N}", x.Spot.Place.Lat, x.Spot.Place.Lng,
                x.Spot.Place.Biomes, x.Spot.Cell));
        int farthest = (int)nearest.Max(x => PlayableLocations.Distance(lat, lng, x.Place.Lat, x.Place.Lng));
        return (p =>
            {
                var all = new Dictionary<string, LocalProfileStore.StoryPlace>(p.StoryPlaces ?? new());
                foreach (var (key, place) in places) all[key] = place;
                return p with { StoryPlaces = all };
            },
            $"Moved {keys.Count} quest place(s) within {farthest} m of {(position is null ? "the map's centre" : "you")}. " +
            "Restart the game to see them.");
    }

    // After each reply: a boot drops queued pushes, the post-sync gate marks the session booted, and a booted session gets them.
    private async Task DrainPushesAsync(Stream stream, int method, Guid session, CancellationToken ct)
    {
        int[] methods;
        lock (pushGate)
        {
            if (method == M_GetInitialPlayerData) { pendingPushes.Clear(); bootedSessions.Remove(session); return; }
            if (method == M_ResolveRewards) bootedSessions.Add(session);
            if (pendingPushes.Count == 0 || !bootedSessions.Contains(session)) return;
            methods = pendingPushes.ToArray();
            pendingPushes.Clear();
        }
        foreach (int pushed in methods)
        {
            byte[] payload = pushed switch
            {
                M_GetPlayerInfo => BuildGetPlayerInfoPayload(),
                M_GetInventory => BuildGetInventoryPayload(),
                M_GetPlayerModifiers => BuildGetPlayerModifiersResponse(),
                M_GetWeather => WeatherPayload(Volatile.Read(ref weatherSpot) is { } spot ? weather.Code(spot.Lat, spot.Lng) : WorldWeather.Clear),
                _ => InitialPlayerDataPart(pushed),
            };
            var push = ApiProtocol.BuildPush(pushed, payload);
            await FrameCodec.WriteAsync(stream, Ch_Api, push, ct);
            log.LogInformation("  TX  Api push Method={Method} debug ({Len}B)", pushed, push.Length);
        }
    }

    private void ForgetBootedSession(Guid session)
    {
        lock (pushGate) { bootedSessions.Remove(session); hookedSessions.Remove(session); }
    }
}
