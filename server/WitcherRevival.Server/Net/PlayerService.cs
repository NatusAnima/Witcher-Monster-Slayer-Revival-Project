using System.Net;
using System.Net.Sockets;
using WitcherRevival.Server.Protocol;

namespace WitcherRevival.Server.Net;

/// <summary>
/// One player's game: answers the API requests of that player's sessions (GameSocketService) from their profile, and
/// keeps the player's live state (served monsters, herbs and nests, encounters, summons, the area, settled requests).
/// ProfileRegistry creates one per profile; the weather cache is shared by all players. Wire layouts follow the pinned
/// upstream layouts checked against 1.1.116 where noted; see CONTRACT.md. Graph names are bounded and sanitized for
/// diagnostics.
/// </summary>
public sealed partial class PlayerService(ILogger<PlayerService> log, IConfiguration cfg, LocalProfileStore profiles,
    WorldWeather weather, TaskEngine tasks, WorldPolicy world, SocialService? social = null)
{
    private const byte Ch_Api = 1;   // outer channel type of API frames (GameSocketService)
    private const string UnnamedPlayer = "Unnamed";
    private readonly SkillBalancePolicy skillBalance = SkillBalancePolicy.FromTuning();

    // Api Method ids (from Api.Method enum). Boot-time + post-boot.
    private const int M_GetPlayerInfo = 3, M_GetInventory = 5, M_GetEquipment = 9;
    private const int M_GetDailyContracts = 20, M_GetLocationsByCell = 40;
    private const int M_GetSensedMonsters = 43, M_GetCurrentObjective = 61;
    private const int M_GetWeather = 67, M_GetDailyShopBundles = 79, M_UseConsumable = 99;
    private const int M_GetOneTimeShopBundles = 83, M_GetExpiringEffects = 85;
    private const int M_LoadCells = 88, M_GetPlayerModifiers = 91, M_AddPlayerModifier = 90, M_RemovePlayerModifier = 92;
    private const int M_LevelUp = 31, M_CheckInApp = 101, M_GatherHerb = 19;
    private const int M_UseLure = 18, M_EncounterNest = 52, M_EndNestCombat = 53;
    private const int M_GetWeeklyContractProgress = 94, M_GetFriends = 102;
    private const int M_GetFriendsNotifications = 110, M_GetInitialPlayerData = 115;
    private const int M_GetMonsterEventProgress = 122;
    private const int M_ResetSkills = 2002;          // this project's own (hook.js, the skill details' button)
    private const int M_FightOrens = 2003;           // this project's own push: a won fight's orens, for hook.js

    // Post-boot player-action Method ids (Api.Method enum) — handled explicitly below so their
    // IntResponse readers don't under-run on the 1-byte BooleanResponse catch-all.
    private const int M_EquipArmor = 11, M_EquipSteelSword = 12, M_EquipSilverSword = 13;
    private const int M_DistanceTraveled = 27, M_SetCustomizationHead = 28;
    private const int M_SetTutorialFinished = 30, M_EquipSword = 55, M_EndBehaviourGraph = 57;
    private const int M_GetFacts = 58, M_GetAllFacts = 59, M_AcquireSkill = 64, M_TrackQuest = 72, M_RelocateQuest = 77;
    private const int M_PrepareToCombat = 10, M_ClaimMonsterKnowledgeReward = 65, M_BuyAutoEquipItems = 98;
    private const int M_CraftItem = 4, M_UseSenses = 42, M_GetCraftingQueue = 44, M_CancelCrafting = 45,
        M_ClaimRecipe = 68, M_BuyShopBundle = 75, M_FinishCrafting = 97, M_GetTransactionStatus = 80, M_BuyShopInAppBundle = 76;
    private const int M_SetFacts = 78, M_UseOilPotions = 89, M_AddSkillPoints = 93, M_ResolveRewards = 119;
    private const int M_SetName = 29, M_ThrowBomb = 39, M_SetGender = 46, M_SetCurrentObjective = 62;

    // ItemManagementWindow.OnRemovePressed: one drop method per item storage (null = not kept by this server).
    private static readonly Dictionary<int, string?> DropMethods = new()
    {
        [47] = ItemKinds.Potions, [48] = ItemKinds.Bombs, [49] = ItemKinds.Oils, [50] = ItemKinds.Lures,
        [51] = ItemKinds.SensesPotions, [71] = ItemKinds.Ingredients, [100] = ItemKinds.Consumables, [109] = SocialService.PackItems,
        [118] = null,
    };
    private const int M_SummonLocalMonsters = 111, M_GetSummonedMonsters = 112;
    private const int M_EncounterSummonedMonster = 113, M_CombatEndSummonedMonster = 114;

    private const int M_GetLastSummoningSkillUsageTime = 117;
    private const int M_CombatEnd = 8, M_EncounterMonster = 41, M_GetMonsterInstances = 87;

    // World monsters generated for the current windows (WorldSpawns), by instance id, and the one being fought (kept
    // itself: a map request during the fight drops a spawn whose window has ended from worldSpawns).
    private readonly object worldGate = new();
    private readonly Dictionary<long, WorldSpawns.Spawn> worldSpawns = new();
    private WorldSpawns.Spawn? worldEncountered;

    // Reconstructed profiles keep summoned groups, with their point, across server restarts.
    private readonly PlayableLocations playable = new(cfg["Playable:Url"]);

    private readonly SummonedMonsters summons = new(profiles.Snapshot().Player?.Summons, groups =>
    {
        if (profiles.Snapshot().Player is not null)
            profiles.UpdatePlayer(new Dictionary<int, int>(), null, player => player with { Summons = groups.ToList() });
    });

    // Demonstration values inherited from upstream. Only local profile facts are persisted here.
    private const int LegacyDistanceTraveled = 15000; // Unchanged schema-1 demonstration fixture only.
    private const int InitialSkillPoints = 10;        // GetSkills(63) SkillPoints; AddSkillPoints(93) base

    // Synthetic fixture place: (0,0) by default. Reconstructed story nodes use a place chosen around the
    // LoadCells area instead (StoryPlaceFor); no GPS or account location is read.
    private const string TutPlaceId = "tut_thorstein";
    // Griffin graph identity is recovered from the 1.3.102 donor; its POI setting is present in the original 1.1.116 APK.
    private const long GriffinInstanceId = 5124757777905877227L;
    private const string GriffinSettingsPath = "assets/_bundledassets/story/poi_settings/s00/prolog/gryphon_lq.asset";
    private const string GriffinGraphPath = "s00/prolog/prolog_01_griffin";
    private float TutLat => cfg.GetValue("Tutorial:Latitude", 0f);
    private float TutLng => cfg.GetValue("Tutorial:Longitude", 0f);

    private void StoreFacts(Dictionary<int, int> facts) => profiles.MergeFacts(facts);

    /// <summary>The profile, with a missed "A Joint Venture" stage caught up from the saved facts.</summary>
    private LocalProfileStore.Profile CaughtUp(LocalProfileStore.Profile snapshot)
    {
        if (snapshot.Player is null || Reconstruction.StageFromFacts(snapshot.QuestStage, snapshot.Facts) is not { } stage)
            return snapshot;
        log.LogInformation("  Story stage caught up from facts: {From} -> {To}", snapshot.QuestStage, stage);
        return profiles.UpdatePlayer(new Dictionary<int, int>(), stage, _ => null);
    }

    private static string SafeGraphOutputForLog(string value)
    {
        const int maxChars = 96;
        string safe = new(value.Take(maxChars).Select(c => char.IsControl(c) || c is '\u2028' or '\u2029' ? '?' : c).ToArray());
        return value.Length > maxChars ? safe + "…" : safe;
    }

    private void WriteFactsDict(ByteBuffer b, LocalProfileStore.Profile? snapshot = null)
    {
        snapshot ??= profiles.Snapshot();
        b.WriteInt(snapshot.Facts.Count);
        foreach (var (key, value) in snapshot.Facts.OrderBy(pair => pair.Key)) { b.WriteInt(key); b.WriteInt(value); }
    }

    public async Task HandleApiAsync(Stream stream, Frame f, CancellationToken ct, Guid movementSession = default)
    {
        ApiProtocol.ApiRequest req;
        req = ApiProtocol.Parse(f.Data);

        log.LogInformation("  Api request: Id={Id} Method={Method} dataLen={Len}", req.Id, req.Method, req.Data.Length);

        // Client: ClientWorker.HandleRetries (0x1931EE8) re-sends every unanswered request with the same bytes and
        // request id every ClientSettings.RetryIntervalSeconds (7 s). A request that changes the profile is answered
        // once; its repeat gets the same response without being settled again, also while the first is still running.
        if (await ReplayedResponseAsync(req) is { } replay)
        {
            await FrameCodec.WriteAsync(stream, Ch_Api, ApiProtocol.BuildResponse(req.Id, req.Method, replay), ct);
            log.LogInformation("  TX  Api response Method={Method} Id={Id} replayed", req.Method, req.Id);
            // A retry means the game lost the first answer, and with it the LevelUp pushes written behind it.
            int[] again;
            lock (settled) again = announcedLevels.GetValueOrDefault((req.Method, req.Id)) ?? [];
            await afterReply.WaitAsync(ct);
            try { foreach (int level in again) await PushLevelUpAsync(stream, level, ct); }
            finally { afterReply.Release(); }
            return;
        }

        // A request that fails is answered with its method's verified refusal and the session goes on; a method
        // without a verified refusal body stays unanswered rather than getting an invented one (the client asks
        // again after ClientSettings.RetryIntervalSeconds). Frame, envelope and write errors still end the session.
        var achievementsBefore = profiles.Snapshot().Player?.Tasks?.Achievements.Keys.ToHashSet() ?? [];
        int? expBefore = profiles.Snapshot().Player?.Exp;
        if (req.Method == M_GetInitialPlayerData)
        {
            ConvertExpCurve();
            SettleSkillPoints();
        }
        byte[] methodPayload;
        Admin.MapObservation.Snapshot? observedMap = null;
        try
        {
            using var lookups = PlayableLocations.Lookups();   // one placement lookup per area for this reply
            methodPayload = req.Method switch
            {
                M_LoadCells => HandleLoadCells(req),           // LoadCellsResponse : BooleanResponse -> 1 byte
                M_GetInitialPlayerData => BuildInitialPlayerData(),
                60 => BuildActiveQuestNodeInstances(),
                // GetPlayerInfo(3) + GetInventory(5) are re-requested STANDALONE post-boot (PlayerData re-sync),
                // not just inside the 115 batch — answer them with the same payloads or the client under-runs.
                M_GetPlayerInfo => BuildGetPlayerInfoPayload(),
                M_GetInventory => BuildGetInventoryPayload(),
                M_GetWeather => BuildGetWeatherResponse(req),
                M_UseConsumable => HandleUseConsumable(req),
                M_GetLocationsByCell => BuildGetLocationsByCellResponse(req, out observedMap),
                M_GetMonsterInstances => BuildGetMonsterInstancesResponse(req),
                M_EncounterMonster => HandleEncounterMonster(req),
                M_CombatEnd => HandleCombatEnd(req),
                M_GetExpiringEffects => BuildGetExpiringEffectsResponse(),
                M_GetFriends => BuildGetFriendsResponse(),
                M_GetFriendsNotifications => BuildGetFriendsNotificationsResponse(),
                M_GetDailyContracts => DailyTasksResponse(),
                M_GetWeeklyContractProgress => HuntResponse(),
                M_GetMonsterEventProgress => TimedTasksResponse(),
                21 or 22 or 23 or 81 or 86 or 95 or 123 or 125 => HandleTaskRequest(req),
                M_GetSensedMonsters => BuildGetSensedMonstersResponse(),
                M_GetCurrentObjective => BuildGetCurrentObjectiveResponse(),
                M_SetCurrentObjective => HandleSetCurrentObjective(req),
                M_GetDailyShopBundles => BuildGetDailyShopBundlesResponse(),
                M_GetOneTimeShopBundles => BuildGetOneTimeShopBundlesResponse(),
                M_GetPlayerModifiers => BuildGetPlayerModifiersResponse(),
                M_CheckInApp => HandleCheckInApp(req),
                M_GatherHerb => HandleGatherHerb(req),
                M_EncounterNest => HandleEncounterNest(req),
                M_UseLure => HandleUseLure(req),
                M_EndNestCombat => HandleEndNestCombat(req),
                M_AddPlayerModifier => HandleAddPlayerModifier(req),
                M_RemovePlayerModifier => HandleRemovePlayerModifier(req),
                >= 103 and <= 108 => HandleFriendAction(req),
                M_GetEquipment or 6 or 7 or 24 or 56 or 63 or 69 or 70 => InitialPlayerDataPart(req.Method),
                // Post-boot player actions (request layouts decoded from dump.cs — see each builder/helper):
                M_DistanceTraveled => HandleDistanceTraveled(req),
                2001 => HandleMovement(req, movementSession, f.Data),
                M_EquipArmor or M_EquipSword or M_EquipSteelSword or M_EquipSilverSword => HandleEquip(req),
                M_SetCustomizationHead => HandleSetCustomizationHead(req),
                M_SetTutorialFinished => BuildIntResponse(true, 1),  // request has NO payload (dump.cs 602627)
                M_AcquireSkill => HandleAcquireSkill(req),
                M_ResetSkills => HandleResetSkills(req),
                M_TrackQuest => HandleTrackQuest(req),
                M_RelocateQuest => HandleRelocateQuest(req),
                M_AddSkillPoints => HandleAddSkillPoints(req),
                M_UseOilPotions => BuildUseOilPotionsResponse(req),
                M_PrepareToCombat => HandlePrepareToCombat(req),
                M_BuyAutoEquipItems => HandleBuyAutoEquipItems(req),
                M_BuyShopBundle => HandleBuyShopBundle(req),
                M_GetTransactionStatus => HandleGetTransactionStatus(req),
                M_BuyShopInAppBundle => HandleBuyShopInAppBundle(req),
                M_CraftItem => HandleCraftItem(req),
                M_ClaimRecipe => HandleClaimRecipe(req),
                M_CancelCrafting => HandleCancelCrafting(req),
                M_FinishCrafting => ApiProtocol.Boolean(false),
                M_GetCraftingQueue => BuildGetCraftingQueue(),
                M_UseSenses => HandleUseSenses(req),
                M_ClaimMonsterKnowledgeReward => HandleClaimMonsterKnowledgeReward(req),
                M_SetName => HandleSetName(req),
                M_SetGender => HandleSetGender(req),
                M_ThrowBomb => HandleThrowBomb(req),
                M_SummonLocalMonsters => HandleSummonLocalMonsters(req),
                M_GetSummonedMonsters => BuildGetSummonedMonstersResponse(),
                M_EncounterSummonedMonster => HandleEncounterSummonedMonster(req),
                M_CombatEndSummonedMonster => HandleCombatEndSummonedMonster(req),
                // GetLastSummoningSkillUsageTime (117): no request fields; IntResponse [byte Result][int Param]
                // (Factory 0x1E79FE4) with the last successful use in Unix seconds; 0 = never.
                M_GetLastSummoningSkillUsageTime => GetLastAuraUsage(req),
                M_ResolveRewards => BuildResolveRewardsResponse(),  // post-sync reward gate — see builder
                M_EndBehaviourGraph => BuildEndBehaviourGraphResponse(req),
                M_SetFacts => HandleSetFacts(req),
                _ when DropMethods.TryGetValue(req.Method, out var dropKind) => HandleDropItems(req, dropKind),
                M_GetFacts or M_GetAllFacts => BuildGetFactsResponse(),
                _ => BuildCatchAllResponse(req.Method),
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if ((TaskMutations.Contains(req.Method) || req.Method == 125 ? TaskRefusal(req) : RefusalFor(req)) is not { } refusal)
            {
                log.LogWarning("  Api request unanswered Method={Method} Id={Id} reason={Reason}", req.Method, req.Id, ex.GetType().Name);
                Abandon(req);
                return;
            }
            log.LogWarning("  Api request refused Method={Method} Id={Id} reason={Reason}", req.Method, req.Id, ex.GetType().Name);
            methodPayload = refusal;
        }

        RememberResponse(req, methodPayload);
        var payload = ApiProtocol.BuildResponse(req.Id, req.Method, methodPayload);
        // before the answer: the map is answered beside the queue, and the dashboard must see what the game was given
        if (observedMap is not null) Admin.MapObservation.Record(profiles.ProfileId, observedMap);
        await PushFightOrensAsync(stream, req, movementSession, ct);
        await FrameCodec.WriteAsync(stream, Ch_Api, payload, ct);
        log.LogInformation("  TX  Api response Method={Method} Id={Id} ({Len}B)", req.Method, req.Id, payload.Length);
        // What follows a reply (LevelUp windows, trophies, queued pushes) goes out for one reply at a time: the map's
        // requests are answered beside the queue (GameSocketService), and a window must not be pushed twice.
        await afterReply.WaitAsync(ct);
        try { await AfterReplyAsync(stream, req, movementSession, expBefore, achievementsBefore, ct); }
        finally { afterReply.Release(); }
    }

    private readonly SemaphoreSlim afterReply = new(1, 1);

    private async Task AfterReplyAsync(Stream stream, ApiProtocol.ApiRequest req, Guid movementSession, int? expBefore,
        HashSet<int> achievementsBefore, CancellationToken ct)
    {
        bool booted;
        lock (pushGate) booted = bootedSessions.Contains(movementSession) && req.Method != M_ResolveRewards;
        var levels = LevelsToAnnounce(push: ExpMethods.Contains(req.Method) || booted);
        if (levels.Count > 0 && SettledMethods.Contains(req.Method)) lock (settled) announcedLevels[(req.Method, req.Id)] = [.. levels];
        foreach (int level in levels) await PushLevelUpAsync(stream, level, ct);
        // The game adds a reply's experience itself, and one quest reply can reach two waiting quest nodes
        // (QuestEndRequestNode takes any EndBehaviourGraph reply), so the total it shows is set from the saved one.
        if (ExpMethods.Contains(req.Method) && profiles.Snapshot().Player?.Exp != expBefore)
            lock (pushGate) pendingPushes.Add(M_GetPlayerInfo);
        // The fight that took a potion or oil is over, or never came (its preparation was left): the game is given each one as it
        // is given an effect a quest adds (AddPlayerModifier's reply), which also puts it in the map's effects panel, and has
        // them from the next fight on (LastingEffects).
        long nowSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (Volatile.Read(ref takenForFight) is { } taken &&
            (req.Method is M_CombatEnd or M_CombatEndSummonedMonster or M_EndNestCombat or M_EndBehaviourGraph ||
             nowSeconds - taken.At >= TakenWindowSeconds) &&
            Interlocked.CompareExchange(ref takenForFight, null, taken) == taken)
            foreach (var m in LiveModifiers(profiles.Snapshot().Player, nowSeconds).Where(m => taken.Ids.Contains(m.Id)))
            {
                int armor = EquipmentOf(profiles.Snapshot().Player!).Armor;
                var added = ApiProtocol.BuildPush(M_AddPlayerModifier, AddPlayerModifierPayload(0, m with { Id = LastingEffects.Sent(m.Id, armor) }));
                await FrameCodec.WriteAsync(stream, Ch_Api, added, ct);
                log.LogInformation("  TX  Api push Method={Method} lasting effect ({Len}B)", M_AddPlayerModifier, added.Length);
            }
        // RPC25 carries only the trophy ID. Bootstrap/reconciliation uses the timestamped RPC24 map.
        if (req.Method is 8 or 114 or 53 or 57 or 78 or 19 or 27 or 64 or 68 or 2001)
            foreach (int id in (profiles.Snapshot().Player?.Tasks?.Achievements.Keys.AsEnumerable() ?? []).Except(achievementsBefore))
            {
                var trophy = new ByteBuffer(); trophy.WriteInt(id);
                await FrameCodec.WriteAsync(stream, Ch_Api, ApiProtocol.BuildPush(25, trophy.ToArray()), ct);
                // Its bonus: an attack modifier, the permanent station or bag slots show without a restart (TrinketBuffs).
                if (TrinketBuffs.All.Any(b => b.Trinket == id))
                    lock (pushGate) pendingPushes.UnionWith([M_GetPlayerModifiers, 69, M_GetInventory]);
            }
        await DrainPushesAsync(stream, req.Method, movementSession, ct);   // the dashboard's debug tools (PlayerDebug)
    }

    /// <summary>A won fight's orens (Economy.FightGold) for hook.js, which shows them in the fight's summary (the reply has no
    /// gold). Sent just before the reply, so the hook has them when the game opens the summary; only to a game whose hook has
    /// sent its own requests (2001, 2002), since the game itself knows no method 2003.</summary>
    private async Task PushFightOrensAsync(Stream stream, ApiProtocol.ApiRequest req, Guid session, CancellationToken ct)
    {
        if (req.Method is 2001 or M_ResetSkills) lock (pushGate) hookedSessions.Add(session);
        int orens = req.Method is M_CombatEnd or M_CombatEndSummonedMonster ? Interlocked.Exchange(ref fightOrens, 0) : 0;
        if (orens <= 0) return;
        bool hooked;
        lock (pushGate) hooked = hookedSessions.Contains(session);
        if (hooked)
        {
            var b = new ByteBuffer();
            b.WriteInt(orens);
            await FrameCodec.WriteAsync(stream, Ch_Api, ApiProtocol.BuildPush(M_FightOrens, b.ToArray()), ct);
        }
        log.LogInformation("  Fight orens {Orens}: {Told}", orens, hooked ? "pushed to the hook" : "no hook heard on this session");
    }

    // Requests that change the profile (rewards, purchases, spending, crafting, skills, modifiers, drops).
    private static readonly HashSet<int> SettledMethods =
    [
        M_CombatEnd, M_CombatEndSummonedMonster, M_EndBehaviourGraph, M_EndNestCombat, M_EncounterNest,
        M_PrepareToCombat, M_UseOilPotions, M_ClaimMonsterKnowledgeReward, M_UseLure, M_GatherHerb, M_ThrowBomb,
        M_CraftItem, M_CancelCrafting, M_ClaimRecipe, M_BuyShopBundle, M_BuyShopInAppBundle, M_FinishCrafting, M_BuyAutoEquipItems,
        M_AcquireSkill, M_AddSkillPoints, M_ResolveRewards, M_AddPlayerModifier, M_SummonLocalMonsters, M_ResetSkills,
        47, 48, 49, 50, 51, 71, 100, 109, M_RelocateQuest, M_UseConsumable,
    ];
    private static readonly TimeSpan ReplayWindow = TimeSpan.FromMinutes(15);
    private readonly Dictionary<(int Method, long Id), (DateTime At, byte[] Payload)> settled = new();

    private readonly Dictionary<(int Method, long Id), TaskCompletionSource<byte[]?>> inflight = new();
    // The LevelUp windows a settled request's answer was followed by, sent again with its replay (kept as long as it).
    private readonly Dictionary<(int Method, long Id), int[]> announcedLevels = new();

    private async Task PushLevelUpAsync(Stream stream, int level, CancellationToken ct)
    {
        var push = ApiProtocol.BuildPush(M_LevelUp, BuildLevelUpPush(level));
        await FrameCodec.WriteAsync(stream, Ch_Api, push, ct);
        LevelShown(level);   // only once the window is on its way: a lost one goes out again after the next boot
        int exp = profiles.Snapshot().Player?.Exp ?? 0;   // a window for a level the saved experience lacks was reported (D1)
        log.LogInformation("  TX  Api push LevelUp level={Level} exp={Exp} expLevel={ExpLevel} ({Len}B)", level, exp,
            Reconstruction.LevelForExp(exp), push.Length);
    }

    // A retry can arrive on a reconnected socket while the first request is still running; it waits for that answer
    // instead of running the handler again (which would find the encounter or reward used up and answer nothing paid).
    private async Task<byte[]?> ReplayedResponseAsync(ApiProtocol.ApiRequest req)
    {
        if (IsAuraRequest(req)) return null; // Aura validates its persisted nonce and payload together.
        if (!SettledMethods.Contains(req.Method)) return null;
        Task<byte[]?> first;
        lock (settled)
        {
            if (settled.TryGetValue((req.Method, req.Id), out var hit) && DateTime.UtcNow - hit.At < ReplayWindow) return hit.Payload;
            if (!inflight.TryGetValue((req.Method, req.Id), out var running))
            {
                inflight[(req.Method, req.Id)] = new(TaskCreationOptions.RunContinuationsAsynchronously);
                return null;
            }
            first = running.Task;
        }
        try { return await first.WaitAsync(TimeSpan.FromSeconds(30)); }
        catch (TimeoutException) { return null; }
    }

    private void RememberResponse(ApiProtocol.ApiRequest req, byte[] payload)
    {
        if (IsAuraRequest(req)) return;
        if (!SettledMethods.Contains(req.Method)) return;
        lock (settled)
        {
            var now = DateTime.UtcNow;
            foreach (var key in settled.Where(e => now - e.Value.At >= ReplayWindow).Select(e => e.Key).ToList())
            {
                settled.Remove(key);
                announcedLevels.Remove(key);
            }
            settled[(req.Method, req.Id)] = (now, payload);
            if (inflight.Remove((req.Method, req.Id), out var waiting)) waiting.TrySetResult(payload);
        }
    }

    /// <summary>A request that got no answer: a retry waiting for it runs the handler itself.</summary>
    private void Abandon(ApiProtocol.ApiRequest req)
    {
        lock (settled)
            if (inflight.Remove((req.Method, req.Id), out var waiting)) waiting.TrySetResult(null);
    }

    // Level-ups are pushed only after the requests that grant experience (CombatEnd 8, CombatEndSummonedMonster
    // 114, EndBehaviourGraph 57, EndNestCombat 53). A push during boot reaches PlayerData.OnLevelUp before the level table is
    // loaded: its GetPlayerInfo answer throws in CharacterProgression.GetLevel and the level-up window never
    // opens (seen on LAB 16 when a push followed LoadCells).
    private static readonly HashSet<int> ExpMethods = [M_CombatEnd, M_CombatEndSummonedMonster, M_EndBehaviourGraph, M_EndNestCombat];

    /// <summary>The levels whose LevelUp window the game has not had yet, in order; empty unless <paramref name="push"/>.
    /// Each level's rewards (items and orens, the Rewards page) are added once, when it is reached (LevelAnnounced); its
    /// window is marked shown only once the push is written (LevelShown), so a window lost with a dying connection
    /// goes out again after the next boot. A profile without the marks (new or older files) gets its current level on
    /// its first request, so levels gained before these pushes existed are not replayed.</summary>
    private List<int> LevelsToAnnounce(bool push)
    {
        if (profiles.Snapshot().Player is not { } current) return [];
        int level = Reconstruction.LevelForExp(current.Exp);
        if (current.LevelAnnounced is int known && (!push || known >= level && (current.LevelShown ?? known) >= known)) return [];
        var snapshot = profiles.UpdatePlayer(new Dictionary<int, int>(), null, player =>
        {
            int reached = Reconstruction.LevelForExp(player.Exp);
            if (player.LevelAnnounced is not int from) return player with { LevelAnnounced = reached, LevelShown = reached };
            int gold = 0;
            for (int next = from + 1; next <= reached; next++)
            {
                AddItems(player, Reconstruction.LevelRewards(next));
                gold += Reconstruction.LevelGold(next);
            }
            return player with { LevelAnnounced = Math.Max(from, reached), LevelShown = player.LevelShown ?? from, Gold = player.Gold + gold };
        });
        if (!push || snapshot.Player is not { LevelAnnounced: int announced } after) return [];
        return Enumerable.Range((after.LevelShown ?? announced) + 1, Math.Max(0, announced - (after.LevelShown ?? announced))).ToList();
    }

    private void LevelShown(int level) => profiles.UpdatePlayer(new Dictionary<int, int>(), null, player =>
        player.LevelShown is int shown && shown >= level ? null : player with { LevelShown = level });

    /// <summary>Experience earned under the other table (Tuning xp.vanillaCurve changed) moves to this one at boot, keeping
    /// the level and the progress to the next level.</summary>
    private void ConvertExpCurve()
    {
        int curve = Reconstruction.CurveNow;
        if (profiles.Snapshot().Player is not { } current || (current.Curve ?? Reconstruction.OldRevivalCurve) == curve) return;
        profiles.UpdatePlayer(new Dictionary<int, int>(), null, player => player with
        {
            Exp = Reconstruction.ConvertExp(player.Exp, player.Curve ?? Reconstruction.OldRevivalCurve, curve), Curve = curve,
        });
        log.LogInformation("  Experience moved to the {Curve} level table: {Before} -> {After} (level {Level})",
            curve == Reconstruction.OriginalCurve ? "original" : "Revival", current.Exp, profiles.Snapshot().Player!.Exp,
            Reconstruction.LevelForExp(profiles.Snapshot().Player!.Exp));
    }

    /// <summary>Levels reached without new experience (a higher Tuning xp.maxLevel lets experience saved past the old cap
    /// count) give their skill points at boot, once; older files count as paid up to their level within the original cap.
    /// Their windows and rewards follow as for any level (LevelsToAnnounce).</summary>
    private void SettleSkillPoints()
    {
        if (profiles.Snapshot().Player is not { } current) return;
        int level = Reconstruction.LevelForExp(current.Exp);
        int paid = current.PointsLevel ?? Math.Min(level, Reconstruction.OriginalMaxLevel);
        if (level <= paid) return;
        int points = Reconstruction.SkillPointsBetween(paid, level);
        profiles.UpdatePlayer(new Dictionary<int, int>(), null, player => player with
        {
            SkillPoints = player.SkillPoints + points, PointsLevel = level,
        });
        log.LogInformation("  Levels {From}-{To} reached with saved experience: +{Points} skill points", paid + 1, level, points);
    }

    // LevelUpResponse list order (Factory.Deserialize 0x1E78330), by the item kinds this server keeps.
    private static readonly string?[] LevelUpLists =
    [
        ItemKinds.Potions, ItemKinds.Bombs, ItemKinds.Oils, ItemKinds.Lures, null, null, null, null, ItemKinds.SensesPotions,
        ItemKinds.Consumables, ItemKinds.Ingredients, null, ItemKinds.SummoningScrolls,
    ];

    /// <summary>The item kinds a LevelUp push can carry (RewardTables.Validate keeps level rewards to them).</summary>
    public static readonly IReadOnlySet<string> LevelUpKinds = LevelUpLists.OfType<string>().ToHashSet();

    /// <summary>LevelUp (31) is a server push: an Api RESPONSE message with TypeMessage [long 0][int 31] and no
    /// acknowledged request. LevelUpResponse.Factory.Deserialize (0x1E78330): [int Level] then 13 lists, each
    /// ByteBuffer.ReadList (0x19308EC) [int n][int × n], in field order: potions, bombs, oils, lures, potion,
    /// bomb, oil and lure recipes, senses potions, consumables, ingredients, brewers and summoning scrolls; an id
    /// is repeated once per unit. PlayerData.OnLevelUp (0x1A09568) runs the level-up events (ShowWindowsEvent: the
    /// level-up window, then CheckInApp 101) and asks for GetPlayerInfo (3); PlayerInventory.OnLevelUp
    /// (0x1A0AB68) marks the listed items as new; PlayerSkills.OnLevelUp (0x1A14664) announces skills whose
    /// required level is reached. The lists carry the level's rewards (Reconstruction.LevelRewards).</summary>
    private static byte[] BuildLevelUpPush(int level)
    {
        var rewards = Reconstruction.LevelRewards(level);
        var b = new ByteBuffer();
        b.WriteInt(level);
        foreach (var kind in LevelUpLists)
        {
            var ids = kind is null ? [] : rewards.Where(r => r.Kind == kind).SelectMany(r => Enumerable.Repeat(r.Id, r.Count)).ToList();
            b.WriteInt(ids.Count);
            foreach (int id in ids) b.WriteInt(id);
        }
        return b.ToArray();
    }

    /// <summary>CheckInApp (101), sent by ShowWindowsEvent.ResolveWindows after the level-up windows; the
    /// coroutine waits for the answer. CheckInAppStatusRequest has no fields; the response is a BooleanResponse
    /// [byte Success] (Factory 0x247CD58). OnCheckInAppStatusResponse (0x1A05E84) finishes on true and, on false, opens the
    /// recommended purchase window with an in-app bundle. The LAB server sells no in-app bundles, so it answers
    /// true.</summary>
    private static byte[] HandleCheckInApp(ApiProtocol.ApiRequest req)
    {
        if (req.Data.Length != 0) throw new InvalidDataException("Unexpected CheckInApp payload.");
        return ApiProtocol.Boolean(true);
    }

    /// <summary>
    /// The inherited 19-item demonstration batch plus one explicit unavailable response for method122.
    /// Each sub-response is inline, with no length prefix.
    /// The facts and active node use one immutable profile snapshot; all other data remain fixtures.
    /// Field layouts must still be compared with the 1.1.116 serializers.
    /// </summary>
    private byte[] BuildInitialPlayerData() => BuildInitialPlayerData(out _);

    /// <summary>Serves a method of the 115 batch requested on its own with the same bytes as in the batch
    /// (the reconstructed tutorial profile re-requests recipes and brewers after boot).</summary>
    private byte[] InitialPlayerDataPart(int method)
    {
        BuildInitialPlayerData(out var parts);
        return parts.TryGetValue(method, out var part) ? part : throw new NotSupportedException("Not a batch method.");
    }

    private byte[] BuildInitialPlayerData(out Dictionary<int, byte[]> parts)
    {
        parts = new Dictionary<int, byte[]>();
        RefreshTasks(issue: true);
        var snapshot = CaughtUp(profiles.Snapshot());
        var b = new ByteBuffer();
        var marks = new List<(int Method, int Start)>();
        void Part(int method) { b.WriteInt(method); marks.Add((method, b.Length)); }
        if (!cfg.GetValue("Player:SendInitialData", true))
        {
            b.WriteInt(0);   // empty batch — nothing to deserialize (debug only; re-bypass PlayerData too)
            return b.ToArray();
        }

        const int equippedId = 1;   // MUST match the ids in PreloaderStaticData.LoadoutOverrides
  
        bool reconstructed = snapshot.Player is not null;
        // 19 inherited responses, Aura timestamp and unavailable seasonal event progress; reconstructed profiles add 112.
        b.WriteInt(reconstructed ? 22 : 21);
  
        // Method 3 — GetPlayerInfo (shared builder — also served standalone post-boot)
        Part(M_GetPlayerInfo);
        b.WriteBytes(BuildGetPlayerInfoPayload(boot: true));

        // Method 9 — GetEquipment
        // Constructor: SwordsCount (int), [int*SwordsCount], ArmorsCount (int), [int*ArmorsCount], EquippedArmor (int), EquippedSword (int)
        // Owned ids per the ID contract — every id here MUST exist in PreloaderStaticData (Track A: swords 1..6, armors 1..6).
        Part(M_GetEquipment);
        if (snapshot.Player is { } owner)
        {
            // Reconstructed profiles: the owned and equipped swords and armours (starting gear for older files).
            var gear = EquipmentOf(owner);
            b.WriteInt(gear.Swords.Count);
            foreach (int sword in gear.Swords) b.WriteInt(sword);
            b.WriteInt(gear.Armors.Count);
            foreach (int armor in gear.Armors) b.WriteInt(armor);
            b.WriteInt(gear.Armor);
            b.WriteInt(gear.Sword);
        }
        else
        {
            b.WriteInt(3);                     // SwordsCount
            b.WriteInt(1);                     // owned sword ids
            b.WriteInt(2);
            b.WriteInt(3);
            b.WriteInt(2);                     // ArmorsCount
            b.WriteInt(1);                     // owned armor ids
            b.WriteInt(2);
            b.WriteInt(equippedId);            // EquippedArmor
            b.WriteInt(equippedId);            // EquippedSword
        }

        // Method 5 — GetInventory (shared builder — also served standalone post-boot)
        Part(M_GetInventory);
        b.WriteBytes(BuildGetInventoryPayload());

        // Method 6 — GetKnownRecipes  (empty Dictionary<int, HashSet<int>>)
        // PlayerInventory.Initialize (0x1747F04) synchronizes this key DIRECTLY (not via SignalBus) and
        // invokes OnGetKnownRecipesResponse even when the key is missing -> null Data -> NRE that froze the
        // boot at 68% (runtime 2026-07-04). Wire format verified via GetKnownRecipesResponse.Factory.ReadHashSet
        // (0x1F7DCB8): [int outerCount] then per entry [int key][int innerCount][int*innerCount]. Empty = [int 0].
        Part(6);
        if (snapshot.Player is not null) b.WriteBytes(BuildKnownRecipes(snapshot.Player));
        else b.WriteInt(0);  // KnownRecipes (0 entries)

        // Method 7 — GetKilledMonsters
        // [int KilledMonsters count][(int monsterId,int count)…] then [int ClaimedTiers count][(int,int)…]
        // Bestiary content: kill counts for monster ids 1..3 (Track A defines monsters 1..8 in static data).
        Part(7);
        if (snapshot.Player is not null)
        {
            // Reconstructed profiles: won fights per monster id, and 0 for a monster fought but never beaten
            // (BestiaryKnowledge.FillInitialData 0x183F02C makes an entry of each pair).
            WriteItemMap(b, Reconstruction.AllKills(snapshot.Player, snapshot.Facts), zeros: true);
        }
        else
        {
            b.WriteInt(3);                  // KilledMonsters (3 entries)
            b.WriteInt(1); b.WriteInt(5);   // monster 1 killed 5×
            b.WriteInt(2); b.WriteInt(2);   // monster 2 killed 2×
            b.WriteInt(3); b.WriteInt(1);   // monster 3 killed 1×
        }
        // ClaimedMonsterKnowledgeTiers: reconstructed profiles' claimed tiers; legacy profiles none.
        WriteItemMap(b, snapshot.Player?.KnowledgeClaimed);

        // Method 24 — GetAchievements  (bool Success, Dictionary<int,int> achievementId -> value)
        // CRITICAL: the client deserializer (0x1F736E4) reads [byte Success][int N][N ints] where the loop
        // counter increments by 2 (add w24,w24,#2) — so N is the number of INTS (2 × entries), NOT the pair
        // count. Writing N=2 for 2 entries made the client read only 1 pair and leave 8 bytes, which drifted
        // the whole batch and DROPPED the last two methods (43, 56) — the exact cause of the PoiModule NRE.
        Part(24);
        b.WriteByte(1);                 // Success = true
        if (snapshot.Player is not null)
        {
            var earned = TasksEnabled ? snapshot.Player.Tasks?.Achievements ?? [] : new Dictionary<int, int>();
            b.WriteInt(earned.Count * 2); // Factory 0x2483D40 counts integers, not pairs.
            foreach (var (id, at) in earned.OrderBy(p => p.Key)) { b.WriteInt(id); b.WriteInt(at); }
        }
        else
        {
            b.WriteInt(4);                  // N = 4 ints = 2 achievement entries (Track A defines achievements 1..6)
            b.WriteInt(1); b.WriteInt(1);   // achievement 1 -> 1
            b.WriteInt(2); b.WriteInt(1);   // achievement 2 -> 1
        }

        // Method 63 — GetSkills
        // Constructor order: Skills (List<int> of skill ids, NO DTO), SkillPoints (int)
        Part(63);
        if (snapshot.Player is { } owned)
        {
            b.WriteInt(owned.Skills.Count);
            foreach (int skill in owned.Skills) b.WriteInt(skill);
            b.WriteInt(owned.SkillPoints);
        }
        else
        {
            b.WriteInt(3);  // Skills list count (Track A defines skills 1..8)
            b.WriteInt(1);  // owned skill ids
            b.WriteInt(2);
            b.WriteInt(3);
            b.WriteInt(InitialSkillPoints);  // SkillPoints = 10
        }

        // Method 27 — DistanceTraveled (IntResponse: bool Result, int Param = total distance)
        Part(M_DistanceTraveled);
        b.WriteByte(1);                    // Result
        b.WriteInt(snapshot.Player is { } distancePlayer ? distancePlayer.Distance?.Metres ?? 0 : LegacyDistanceTraveled);

        // Method 69 — GetBrewers
        // Constructor order: Success (bool), Brewers (List)
        Part(69);
        if (snapshot.Player is not null) b.WriteBytes(BuildGetBrewers());
        else
        {
            b.WriteByte(1); // Success
            b.WriteInt(0);  // Brewers list count
        }

        // Method 59 — GetAllFacts  (Dictionary<int, int> Facts — NO leading Success byte)
        // ServerFactDatabaseModule.InitializeModule (0x178A3D0, now un-bypassed in hook.js) synchronizes this
        // key; HandleGetAllFactsResponse (0x178A4E8) builds _factDatabase from it AND sets Initialized=true.
        // Without it: _factDatabase stays null -> PlayerModule.GetFact(4) NREs (froze boot at 76%), and SFDB
        // never flips Initialized -> boot hangs. Wire format verified via GetAllFactsResponse.Factory.Deserialize
        // (0x1F74664): just [int count] then [int key][int value] pairs. GetFact returns 0 for a missing key
        // (ContainsKey guard, no throw). Serves the persisted fact store (seeded {2:1} on fresh state — see
        // LoadFacts) so tutorial progress survives a client reboot.
        Part(M_GetAllFacts);
        WriteFactsDict(b, snapshot);

        // Method 83 — GetDailyShopBundles
        // Deserializer (0x1F75C80): [byte Success] [int count] [items...]
        Part(83);
        if (snapshot.Player is not null) b.WriteBytes(BuildGetOneTimeShopBundlesResponse());
        else
        {
            b.WriteByte(1);
            b.WriteInt(0);
        }

        // Method 79 — GetOneTimeShopBundles
        // Deserializer (0x1F7AFF8): [byte Success] [int count] [items...]
        Part(79);
        if (snapshot.Player is not null) b.WriteBytes(BuildGetDailyShopBundlesResponse());
        else
        {
            b.WriteByte(1);
            b.WriteInt(0);
        }

        // Method 91 — GetPlayerModifiers
        // Deserializer (0x1F7B160): [int Result] [int count] [ExpiringPlayerModifier...]
        Part(91);
        WritePlayerModifiers(b, snapshot);

        // Method 70 — GetFinishedSeasonQuests
        // [int Season][int setN][set][int TrackedQuestId][int listN][list]
        // The single authored prologue uses quest145 and static node IDs1/2.
        // Old StoryModule copies this field directly; ActiveQuestIdList does not select it.
        Part(70);
        b.WriteInt(0);  // CurrentSeason
        // After the griffin (reconstructed profiles) the tutorial 144 and the prologue 145 are finished and
        // "A Joint Venture" 146 is the active quest; the client shows only nodes of active quests (node 287
        // belongs to quest 146). StoryGraph.FillAvailableNodes descends from the season root (144) only through
        // finished quests, so 144 must be finished for 146's root node to become available, and the journal
        // lists the logs of finished and active children of the root (145 finished, 146 active).
        // Once its gargoyle is beaten "A Joint Venture" is finished too and no quest is tracked (-1).
        bool jointVentureDone = snapshot.QuestStage == LocalProfileStore.JvDoneStage;
        bool jointVenture = QueuedStoryNode(snapshot) is not null || snapshot.QuestStage is LocalProfileStore.JointVentureStage
            or LocalProfileStore.JvObeliskStage or LocalProfileStore.JvGiftsStage;
        // Season 1 (StoryEngine) follows with its finished and started quests and the tracked one.
        var season1 = SeasonOne(snapshot);
        if (jointVentureDone)
        {
            var finished = new List<int> { 144, 145, 146 };
            finished.AddRange(season1!.Finished);
            b.WriteInt(finished.Count);
            foreach (int quest in finished) b.WriteInt(quest);
        }
        else if (jointVenture) { b.WriteInt(2); b.WriteInt(144); b.WriteInt(145); }
        else b.WriteInt(0);
        int trackedQuest = CurrentTrackedQuest(snapshot);
        b.WriteInt(trackedQuest);  // TrackedQuestId: tutorial 144, the prologue 145, "A Joint Venture" 146, then season 1.

        if (jointVentureDone)  // ActiveQuestIdList: the started season 1 quests.
        {
            b.WriteInt(season1!.Started.Count);
            foreach (int quest in season1.Started) b.WriteInt(quest);
        }
        else { b.WriteInt(1); b.WriteInt(trackedQuest); }  // ActiveQuestIdList: the single tracked quest.

        // Same node snapshot as standalone RPC 60, consistent with the facts in this batch.
        Part(60);
        b.WriteBytes(BuildActiveQuestNodeInstances(snapshot));

        // Method 20 — the same persisted tasks as the standalone response.
        Part(M_GetDailyContracts);
        b.WriteBytes(DailyTasksResponse());

        // Method 94 — GetWeeklyContractProgress
        // Share the 1.1.116-aligned writer with standalone RPC 94.
        Part(M_GetWeeklyContractProgress);
        b.WriteBytes(HuntResponse());

        // Method 43 — GetSensedMonsters
        // [byte Success][int count][long*sensedMonsters]
        Part(M_GetSensedMonsters);
        WriteSensedMonsters(b, snapshot);

        // Method 56 — GetKilledMonsterInstances  (empty List<long>)
        // PoiModule.InitializeModule's final Subscribe fires OnGetKilledMonstersResponse, which
        // synchronizes THIS key; missing -> null Data -> NRE aborted PoiModule init (stuck at "Loading
        // Points of Interest", runtime 2026-07-05). Wire format verified via Factory.Deserialize
        // (0x1F7A7CC): just [int count] then [long*count]. Empty = [int 0].
        Part(56);
        if (snapshot.Player is { } killer)
        {
            // Reconstructed profiles: defeated world monsters whose window has not ended yet.
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var killed = (killer.KilledInstances ?? new Dictionary<long, long>()).Where(k => k.Value > now).Select(k => k.Key).ToList();
            b.WriteInt(killed.Count);
            foreach (long id in killed) b.WriteLong(id);
        }
        else
        {
            b.WriteInt(0);  // KilledMonsterInstances list count
        }

        // Method 112 — GetSummonedMonsters: PoiModule.OnGetSummonedMonstersResponse places the living
        // summoned monsters around their saved point again after the client restarts.
        if (reconstructed)
        {
            Part(M_GetSummonedMonsters);
            b.WriteBytes(BuildGetSummonedMonstersResponse());
        }

        // OnGameStarted (0x1A2A8C0) synchronizes Aura from this cache. A missing 117 invokes its
        // callback with null; use the same IntResponse body as standalone GetLastAuraUsage.
        Part(M_GetLastSummoningSkillUsageTime);
        b.WriteBytes(BuildIntResponse(true, snapshot.Player?.Aura?.At ?? 0));

        // Method122 is required by SeasonContractsModule initialization. Failure is explicit;
        // this prototype does not claim to provide a historical no-active-event state.
        Part(M_GetMonsterEventProgress);
        b.WriteBytes(TimedTasksResponse());

        log.LogInformation("  BuildInitialPlayerData: {Count} sub-responses, equipped id={Id}, mode={Mode}", marks.Count, equippedId,
            snapshot.Player is null ? "legacy" : "reconstructed");
        // A quest report can only be read with these, and the report zip has no saved profile.
        log.LogInformation("  Story state: facts {Facts} outputs {Outputs}",
            string.Join(',', snapshot.Facts.Where(f => f.Value != 0).OrderBy(f => f.Key).Select(f => $"{f.Key}={f.Value}")),
            string.Join(',', (snapshot.Player?.Story?.Outputs ?? []).Order()));
        var bytes = b.ToArray();
        for (int i = 0; i < marks.Count; i++)
        {
            int partEnd = i + 1 < marks.Count ? marks[i + 1].Start - 4 : bytes.Length;
            parts[marks[i].Method] = bytes[marks[i].Start..partEnd];
        }
        return bytes;
    }

    // ── Post-boot Api response builders ─────────────────────────────────────────
    // Wire formats decoded from the dump.cs *Response classes (ctor field order = Serialize write order).
    // All return empty/default data so the client's response handler doesn't NRE and the response
    // timeout overlay ("Ожидание ответа сервера…") never fires.

    /// <summary>GetWeather (67): GetWeatherRequest [float lat][float lng] (0x2476E24); GetWeatherResponse
    /// [int WeatherCode] (0x247A5F4). The weather of the position's 0.1° cell (WorldWeather); Clear when no
    /// weather source is configured or the request carries no position. The debug tools' time for quests (<see cref="sky"/>)
    /// rides on the code as 16 × (1 + mask); hook.js takes it off before the game reads the code.</summary>
    private byte[] BuildGetWeatherResponse(ApiProtocol.ApiRequest req)
    {
        int code = WorldWeather.Clear;
        if (req.Data.Length == 8)
        {
            var r = new ByteBuffer(req.Data);
            float lat = r.ReadFloat(), lng = r.ReadFloat();
            code = weather.Code(lat, lng);
            if (float.IsFinite(lat) && float.IsFinite(lng)) Volatile.Write(ref weatherSpot, new Spot(lat, lng));
        }
        return WeatherPayload(code);
    }

    /// <summary>The weather reply for a code: a weather item's while it lasts, and the quest sky's mask on top (hook.js).</summary>
    private byte[] WeatherPayload(int code)
    {
        if (ForcedWeather(profiles.Snapshot().Player) is { } forced) code = forced.Code;
        int mask = Volatile.Read(ref sky);
        // where the answer came from: observed now, cached, an older value kept after a failed look, or the Clear fallback
        var answered = weather.LastAnswered;
        log.LogInformation("  GetWeather code={Code} source={Source} value={Value} sky={Sky}", code, answered?.Source ?? "none",
            answered?.ValueStatus ?? "none", mask);
        var b = new ByteBuffer();
        b.WriteInt(mask < 0 ? code : code + 16 * (1 + mask));
        return b.ToArray();
    }

    /// GetLocationsByCellResponse: [byte Success][int locationMapCount][...][int monsterCount][...]
    /// [int herbCount][...][int questNodeCount][...][int nestCount][...].
    /// Empty = Success + five zero counts (the Deserialize reads Success then 5 list/dict counts).
    /// <summary>GetLocationsByCell (40), Factory 0x2479934: [byte Success][int cellCount] then per cell
    /// [ulong cellId][int n][Location × n], then the Monster, Herb, QuestNodeInstance and Nest placement
    /// lists, each [int n][Placement × n] with Placement = [byte Type][string PlaceId][entity]; the client
    /// drops placements whose place is not in the response. Reconstructed profiles get the day's safe places
    /// of each requested cell and the monsters of the current window (WorldSpawns); others stay empty.</summary>
    private byte[] BuildGetLocationsByCellResponse(ApiProtocol.ApiRequest req, out Admin.MapObservation.Snapshot? observation)
    {
        observation = null;
        var snapshot = profiles.Snapshot();
        if (snapshot.Player is null || !playable.Enabled) return BuildGetLocationsByCellResponse();
        var ids = PlayableLocations.ReadCellIds(req.Data);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var cells = ids.Length == 0 ? new List<PlayableLocations.Cell>()
            : playable.Cells(ids, WorldSpawns.PlacesEpoch(now))?.ToList();
        if (cells is null) return BuildGetLocationsByCellResponse();
        playable.ObserveCells(cells);
        // The dashboard's placed monsters and herbs stand on places of their own, so the quest clearance never hides them.
        var placed = PlacedOn(snapshot, cells, now);
        var monsters = CurrentSpawns(snapshot, cells, now).Concat(placed.Monsters).ToList();
        // A started quest's hidden relocation giver stays Normal: a Collecting one would come up beside the walking player.
        var givers = StoryGivers(snapshot).Select(g => (g.Node, g.Place, Instance: g.Node.Instance, Display: g.Node.Display))
            .Concat(RelocationGivers(snapshot, cells).Select(g => (g.Node, g.Place, g.Instance, Display: Reconstruction.DisplayNormal)))
            .Where(g => cells.Any(c => c.Id == g.Place.CellId)).ToList();
        var (Clear, nests, allNests) = MapClearance(snapshot, cells, givers.Select(g => g.Place), now);
        int dealt = monsters.Count;
        monsters = monsters.Where(m => Clear(m.PlaceId)).ToList();
        var b = new ByteBuffer();
        b.WriteByte(1);
        b.WriteInt(cells.Count);
        foreach (var cell in cells)
        {
            var extra = givers.Where(g => g.Place.CellId == cell.Id).Select(g => g.Place)
                .Concat(placed.All.Where(x => x.Place.CellId == cell.Id).Select(x => x.Place)).DistinctBy(p => p.Id).ToList();
            b.WriteULong(cell.Id);
            b.WriteInt(cell.Places.Count + extra.Count);
            foreach (var place in cell.Places)
            {
                b.WriteString(place.Id); b.WriteFloat((float)place.Lat); b.WriteFloat((float)place.Lng);
                b.WriteInt(place.Biomes.Length);
                foreach (int biome in place.Biomes) b.WriteInt(biome);
            }
            foreach (var place in extra)
            {
                b.WriteString(place.Id); b.WriteFloat((float)place.Lat); b.WriteFloat((float)place.Lng);
                b.WriteInt(place.Biomes.Length);
                foreach (int biome in place.Biomes) b.WriteInt(biome);
            }
        }
        WriteMonsterPlacements(b, monsters);
        var grown = CurrentHerbs(snapshot, cells).Concat(placed.Herbs).ToList();
        var herbs = grown.Where(h => Clear(h.PlaceId)).ToList();
        b.WriteInt(herbs.Count);  // HerbPlacements
        long now2 = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var respawns = snapshot.Player?.HerbRespawns ?? new Dictionary<long, long>();
        foreach (var herb in herbs)
        {
            b.WriteByte(0);
            b.WriteString(herb.PlaceId);
            b.WriteLong(herb.InstanceId);
            b.WriteInt(herb.Type);
            b.WriteInt((int)(respawns.GetValueOrDefault(herb.InstanceId) is var at && at > now2 ? at : 0));
        }
        // QuestNodeInstancePlacements: the season 1 quest givers (Placement<QuestNodeInstance>: [byte Type][string
        // PlaceId] then QuestNodeInstance.Deserialize 0x1934B40 [long InstanceId][int QuestNodeId][string PlaceId]
        // [string SettingsPath][string BehaviourGraphName][int DisplayMode]); the client marks them IsQuestGiver and
        // shows those whose quest it offers (a Collecting one beside the player after 200 m of walking). Other story
        // nodes come with RPC 60 and 57.
        b.WriteInt(givers.Count);
        foreach (var (node, place, instance, display) in givers)
        {
            b.WriteByte(0);
            b.WriteString(place.Id);
            b.WriteLong(instance);
            b.WriteInt(node.Id);
            b.WriteString(place.Id);
            b.WriteString(node.Poi);
            b.WriteString(node.Graph);
            b.WriteInt(display);
        }
        var today = TodaysNests(snapshot.Player, now);
        b.WriteInt(nests.Count);  // NestPlacements: [byte Type][string PlaceId][long InstanceId][int BossType][int NestState]
        foreach (var nest in nests)
        {
            b.WriteByte(0);
            b.WriteString(nest.PlaceId);
            b.WriteLong(nest.InstanceId);
            b.WriteInt(nest.Boss);
            b.WriteInt(today.Nests.TryGetValue(nest.InstanceId, out var progress) ? progress.State : WorldNests.Default);
        }
        // How many of each rarity the map really shows, and which line-ups, so a report can answer "too many rares?".
        int OfRarity(int rarity) => monsters.Count(m => (WorldBestiary.Of(m.MonsterId)?.Rarity ?? 1) == rarity);
        log.LogInformation("  GetLocationsByCell cells={Cells} places={Places} monsters={Monsters} (common {Common}, rare {Rare}, legendary " +
            "{Legendary}) herbs={Herbs} nests={Nests} ({Templates}) givers={Givers} cleared for quests={Cleared}", cells.Count,
            cells.Sum(c => c.Places.Count), monsters.Count, OfRarity(1), OfRarity(2), OfRarity(3), herbs.Count, nests.Count,
            string.Join(',', nests.Select(n => n.Template ?? "class")), givers.Count,
            dealt - monsters.Count + grown.Count - herbs.Count + allNests - nests.Count);
        if (placed.All.Count > 0)
            log.LogInformation("  GetLocationsByCell placed by the dashboard: monsters={Monsters} herbs={Herbs}", placed.Monsters.Count, placed.Herbs.Count);
        RememberRelocationOffers(givers.Select(g => g.Instance));
        RememberAuraPlaces(cells, now);
        if (cfg.GetValue("Admin:Port", 0) > 0 && cells.Count > 0)
            observation = Admin.MapObservation.Create(cells, monsters, herbs, nests, givers.Select(g =>
                new Admin.MapObservation.Point(g.Instance.ToString(), "quest", (float)g.Place.Lat, (float)g.Place.Lng,
                    g.Place.Id, $"Quest {g.Node.Id}")));
        return b.ToArray();
    }

    /// <summary>Quest places come from a fixed layout and monsters, herbs and nemeta from the day's places, so one could
    /// stand on a quest marker: the map leaves out those within QuestClearanceMetres of one it shows (they stay known for
    /// fights, herbs and nemeta, and a nemeton shows again once the marker goes). Clear: whether a place may show a
    /// monster or herb; the nemeta shown, and how many the cells have.</summary>
    private (Func<string, bool> Clear, List<WorldNests.Nest> Nests, int AllNests) MapClearance(LocalProfileStore.Profile snapshot,
        List<PlayableLocations.Cell> cells, IEnumerable<LocalProfileStore.StoryPlace> givers, long now)
    {
        var placeById = cells.SelectMany(c => c.Places).DistinctBy(p => p.Id).ToDictionary(p => p.Id);
        bool Near(string placeId, List<(double Lat, double Lng)> spots, double metres) =>
            placeById.TryGetValue(placeId, out var at) &&
            spots.Any(q => PlayableLocations.Distance(q.Lat, q.Lng, at.Lat, at.Lng) < metres);
        var questPoints = QuestSpots(snapshot).Concat(givers).Select(q => (q.Lat, q.Lng)).ToList();
        var allNests = CurrentNests(snapshot, cells, now);
        var nests = allNests.Where(n => !Near(n.PlaceId, questPoints, QuestClearanceMetres)).ToList();
        return (placeId => !Near(placeId, questPoints, QuestClearanceMetres), nests, allNests.Count);
    }

    // How far monsters and herbs keep from a quest marker on the map (the day's places are 50 m apart within a cell).
    private const double QuestClearanceMetres = 30;

    /// <summary>The saved places of the season 1 quest markers the map shows now (not those beside the player); none is
    /// chosen here.</summary>
    private static List<LocalProfileStore.StoryPlace> QuestSpots(LocalProfileStore.Profile snapshot)
    {
        if (SeasonOne(snapshot) is not { } story) return [];
        var saved = snapshot.Player?.StoryPlaces ?? new Dictionary<string, LocalProfileStore.StoryPlace>();
        return StoryEngine.Active(story, snapshot.Facts, StoryNow(story)).Where(n => !n.BesidePlayer)
            .SelectMany(n => Enumerable.Range(0, Math.Max(1, n.Copies)).Select(copy =>
                saved.GetValueOrDefault(n.PlaceOf is not null && StoryEngine.NodeByKey(n.PlaceOf) is { } owner
                    ? owner.Key : StoryPlaceKey(n, copy))))
            .OfType<LocalProfileStore.StoryPlace>().ToList();
    }

    /// <summary>The living world monsters of the given cells; remembered for encounters and the senses.</summary>
    private List<WorldSpawns.Spawn> CurrentSpawns(LocalProfileStore.Profile snapshot,
        IEnumerable<PlayableLocations.Cell> cells, long now)
    {
        // World monsters are shared by the players of one level band (Tuning spawns.levelGate); kills remain personal.
        var killed = snapshot.Player?.KilledInstances ?? new Dictionary<long, long>();
        int monsterSlots = world.Read().MonsterSlotsPerCell;
        var balance = world.Balance.Read();
        int? level = snapshot.Player is { } player ? Reconstruction.LevelForExp(player.Exp) : null;
        // A weather item's weather draws the generations that start while it lasts; those already out keep theirs.
        var forced = ForcedWeather(snapshot.Player);
        var spawns = cells.SelectMany(cell => WorldSpawns.ForCell(cell, now,
                generation => forced is { } f && generation * WorldSpawns.LifetimeSeconds >= f.Start - WorldSpawns.LifetimeSeconds &&
                              generation * WorldSpawns.LifetimeSeconds < f.Expire
                    ? f.Code : weather.ForGeneration(cell.Id, cell.Lat, cell.Lng, generation), monsterSlots,
                world.SpawnBalanceFromUnixSeconds, balance.At, level))
            .Where(spawn => !killed.ContainsKey(spawn.InstanceId)).ToList();
        lock (worldGate)
        {
            foreach (var old in worldSpawns.Where(pair => pair.Value.SpawnTimeMs / 1000 + pair.Value.Ttl <
                                                          DateTimeOffset.UtcNow.ToUnixTimeSeconds()).Select(p => p.Key).ToList())
                worldSpawns.Remove(old);
            foreach (var spawn in spawns) worldSpawns[spawn.InstanceId] = spawn;
        }
        return spawns;
    }

    // Herbs served to this session, by instance id, for GatherHerb.
    private readonly Dictionary<long, WorldHerbs.Herb> worldHerbs = new();

    private List<WorldHerbs.Herb> CurrentHerbs(LocalProfileStore.Profile snapshot, IEnumerable<PlayableLocations.Cell> cells)
    {
        var herbs = cells.SelectMany(cell => WorldHerbs.ForCell(cell)).ToList();
        lock (worldGate) foreach (var herb in herbs) worldHerbs[herb.InstanceId] = herb;
        return herbs;
    }

    /// <summary>GatherHerb (19): request [ulong InstanceId] (GatherHerbRequest.Serialize 0x1936184); response
    /// (Factory 0x24837C4) [byte Success][int n][int ingredient id × n][int RespawnTime][long HerbInstanceId].
    /// PoiModule.HandleGatherHerbResponse (0x1903BD8) adds the loot and hides the herb until RespawnTime (Unix
    /// seconds). A served herb that has grown back is gathered: its loot goes to the inventory and it grows back
    /// after WorldHerbs.Respawn; anything else is refused with no loot.</summary>
    private byte[] HandleGatherHerb(ApiProtocol.ApiRequest req)
    {
        if (req.Data.Length != 8) throw new InvalidDataException("Invalid GatherHerb payload.");
        long id = new ByteBuffer(req.Data).ReadLong();
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        bool known;
        lock (worldGate) known = worldHerbs.ContainsKey(id);
        var loot = new List<int>();
        long respawn = 0;
        if (known && profiles.Snapshot().Player is not null)
            profiles.UpdatePlayer(new Dictionary<int, int>(), null, player =>
            {
                var respawns = (player.HerbRespawns ?? new Dictionary<long, long>()).Where(r => r.Value > now)
                    .ToDictionary(r => r.Key, r => r.Value);
                if (respawns.ContainsKey(id)) return null;
                long period = WorldHerbs.Respawn;
                var gathered = Fit(player, Looted(WorldHerbs.Loot(id, (now + period) / period),
                    100 + TrinketBuffs.Amount(player, TrinketBuffs.Kind.Herbs) + Boost(player, Consumables.IngredientsScroll)));
                if (gathered.Count == 0) return null;   // a full bag leaves the herb for later, as the client does
                respawn = now + period;
                respawns[id] = respawn;
                loot = gathered;
                AddItems(player, loot.GroupBy(i => i).Select(g => (ItemKinds.Ingredients, g.Key, g.Count())));
                // A herb the dashboard placed is gone once picked.
                return player with { HerbRespawns = respawns, Placed = player.Placed?.Where(x => x.InstanceId != id).ToList() };
            }, new TaskEngine.Action(19));
        log.LogInformation("  GatherHerb known={Known} result={Result} loot={Loot}", known, loot.Count > 0 ? "gathered" : "refused", loot.Count);
        var b = new ByteBuffer();
        b.WriteByte(loot.Count > 0 ? (byte)1 : (byte)0);
        b.WriteInt(loot.Count);
        foreach (int item in loot) b.WriteInt(item);
        b.WriteInt((int)respawn);
        b.WriteLong(id);
        return b.ToArray();
    }

    // Nemeta served to this session, by instance id, and the one whose window is open (EncounterNest).
    private readonly Dictionary<long, WorldNests.Nest> worldNests = new();
    private long? nestEncountered;

    private List<WorldNests.Nest> CurrentNests(LocalProfileStore.Profile snapshot, IEnumerable<PlayableLocations.Cell> cells,
        long now)
    {
        long epoch = WorldSpawns.PlacesEpoch(now);
        int? level = snapshot.Player is { } player ? Reconstruction.LevelForExp(player.Exp) : null;
        var nests = cells.Select(cell => WorldNests.ForCell(cell, epoch, level)).OfType<WorldNests.Nest>().ToList();
        lock (worldGate) foreach (var nest in nests) worldNests[nest.InstanceId] = nest;
        return nests;
    }

    /// <summary>The profile's nemeta of the current UTC day (an older day counts as a fresh one).</summary>
    private static LocalProfileStore.NestDay TodaysNests(LocalProfileStore.PlayerState? player, long now)
    {
        long day = WorldNests.Day(now);
        return player?.Nests is { } nests && nests.Day == day ? nests
            : new LocalProfileStore.NestDay(day, 0, new Dictionary<long, LocalProfileStore.NestProgress>());
    }

    /// <summary>NestStateResponse (EncounterNest and UseLure, Deserialize 0x247B184): [byte Result]; on success
    /// [long NestInstanceId][int WonNestCombats][int DailyNestLimit][int n][int monster × n][byte State][int Gold]
    /// [int Exp][int Iteration]. NestWindow shows the monsters (SetupMonstersPanel with Gold, Exp and the won
    /// combats); Iteration is not read by the 1.1.116 paths seen and carries the nest's clears today.</summary>
    private static byte[] NestStateResponse(WorldNests.Nest? nest, LocalProfileStore.NestDay today, int state)
    {
        var b = new ByteBuffer();
        if (nest is null) { b.WriteByte(0); return b.ToArray(); }
        var progress = today.Nests.GetValueOrDefault(nest.InstanceId);
        var monsters = progress?.Monsters ?? nest.Monsters;
        string? template = progress?.Monsters is null ? nest.Template : progress.Template;
        b.WriteByte(1);
        b.WriteLong(nest.InstanceId);
        b.WriteInt(today.Wins);
        b.WriteInt(WorldNests.DailyLimit);
        b.WriteInt(monsters.Length);
        foreach (int monster in monsters) b.WriteInt(monster);
        b.WriteByte((byte)state);
        b.WriteInt(WorldNests.BountyOf(template));
        b.WriteInt(WorldNests.ClearingExpOf(template));
        b.WriteInt(progress?.Clears ?? 0);
        return b.ToArray();
    }

    /// <summary>EncounterNest (52), sent on a tap on the nest (NestOnMapController.OnClicked 0x18FA9E4): LongRequest
    /// [long nestId]; NestStateResponse. A served nest answers with today's state, NotAllowed below the minimal
    /// level; anything else is refused.</summary>
    private byte[] HandleEncounterNest(ApiProtocol.ApiRequest req)
    {
        if (req.Data.Length != 8) throw new InvalidDataException("Invalid EncounterNest payload.");
        long id = new ByteBuffer(req.Data).ReadLong();
        var player = profiles.Snapshot().Player;
        WorldNests.Nest? nest = null;
        lock (worldGate)
        {
            if (player is not null && worldNests.TryGetValue(id, out var found)) nest = found;
            nestEncountered = nest?.InstanceId;
        }
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (nest is not null) SaveFight(new("nest", nest.InstanceId, nest.Boss, 0, now + 86_400, nest));
        var today = TodaysNests(player, now);
        int state = nest is null ? 0
            : Reconstruction.LevelForExp(player!.Exp) < WorldNests.PlayerMinimalLevel ? WorldNests.NotAllowed
            : today.Nests.TryGetValue(id, out var progress) ? progress.State : WorldNests.Default;
        var shown = nest is null ? null : today.Nests.GetValueOrDefault(nest.InstanceId);
        log.LogInformation("  EncounterNest known={Known} state={State} wins={Wins} line-up={Template} monsters={Monsters}", nest is not null,
            state, today.Wins, shown?.Monsters is null ? nest?.Template : shown.Template, string.Join(',', shown?.Monsters ?? nest?.Monsters ?? []));
        return NestStateResponse(nest, today, state);
    }

    /// <summary>UseLure (18), from the bait panel of a cleared nest (NestWindow.OnAppliedLureToNest): request [long
    /// InstanceId][int LureId] (Serialize 0x24783F0); NestStateResponse (Factory 0x1E77D64). On success the client
    /// removes the bait itself (NestWindow.OnUseLureResponse, IPlayerInventory slot 47 with item type 5) and shows
    /// the lured monsters. A nest cleared of its own monsters today takes one owned bait whose class has monsters;
    /// the nest becomes Lured with that class's monsters.</summary>
    private byte[] HandleUseLure(ApiProtocol.ApiRequest req)
    {
        if (req.Data.Length != 12) throw new InvalidDataException("Invalid UseLure payload.");
        var r = new ByteBuffer(req.Data);
        long id = r.ReadLong();
        int lureId = r.ReadInt();
        WorldNests.Nest? nest;
        lock (worldGate) worldNests.TryGetValue(id, out nest);
        var lure = WorldNests.LureById(lureId);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        LocalProfileStore.NestDay? after = null;
        if (nest is not null && lure is not null && profiles.Snapshot().Player is not null)
            profiles.UpdatePlayer(new Dictionary<int, int>(), null, player =>
            {
                var today = TodaysNests(player, now);
                var progress = today.Nests.GetValueOrDefault(id);
                if (Reconstruction.LevelForExp(player.Exp) < WorldNests.PlayerMinimalLevel || progress?.State != WorldNests.DefaultClear ||
                    !player.Items.TryGetValue(ItemKinds.Lures, out var lures) || lures.GetValueOrDefault(lureId) < 1)
                    return null;
                var lured = WorldNests.LuredBy(lure, nest.Family, WorldSpawns.StableHash($"{id}:{today.Day}:{progress.Clears}:lure"),
                    WorldSpawns.StableHash($"{id}:{today.Day}:{progress.Clears}:{lureId}"), Reconstruction.LevelForExp(player.Exp));
                if (lured is null) return null;
                if (--lures[lureId] == 0) lures.Remove(lureId);
                var nests = new Dictionary<long, LocalProfileStore.NestProgress>(today.Nests)
                {
                    [id] = progress with { State = WorldNests.Lured, Monsters = lured.Monsters, Template = lured.Template },
                };
                after = today with { Nests = nests };
                return player with { Nests = after };
            });
        lock (worldGate) if (after is not null) nestEncountered = id;
        if (after is not null && nest is not null) SaveFight(new("nest", nest.InstanceId, nest.Boss, 0, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 86_400, nest));
        log.LogInformation("  UseLure lure={Lure} result={Result}", lureId, after is null ? "refused" : "lured");
        return after is null ? new byte[] { 0 } : NestStateResponse(nest, after, WorldNests.Lured);
    }

    /// <summary>EndNestCombat (53), after the third fight (GetNestRewardsNode.EnterNode 0x17EFF28), after a lost one
    /// (EndLostNestFightNode 0x17EBD34) or on surrender: request [byte Win][ulong InstanceId][uint BombId] and
    /// three [uint n][uint × n] CombatDetails lists (Serialize 0x1935F4C); response (Factory 0x2482AC4) [byte
    /// Success]; on success [int n][int loot × n][int Reward][int EntireRarityMonsterExp]
    /// [int EntireFirstTimeSlayedMonstersExp][int PerfectAttacksExp][int ProperOilUsageExp][int DurationExp]
    /// [int PerfectParriesExp][int NestClearingExp][int BoostedExp]. GetNestRewardsNode adds Reward as gold, the
    /// sum of the eight experience fields as experience (SummaryRewardInfo 0x17CDE14) and the loot. Bombs thrown
    /// (CombatDetails.BombsUsed) are spent on a win or a loss. A win over the encountered nest clears it, counts the
    /// kills, and pays the bounty for the first three clears of the day.</summary>
    private byte[] HandleEndNestCombat(ApiProtocol.ApiRequest req)
    {
        var r = new ByteBuffer(req.Data);
        bool win = r.ReadByte() != 0;
        long id = (long)r.ReadULong();
        int bombId = r.ReadInt();   // -1 without a bomb equipped (GetNestRewardsNode / EndLostNestFightNode.EnterNode)
        var details = new int[3][];
        for (int fight = 0; fight < 3; fight++)
        {
            uint count = r.ReadUInt();
            if (count > 64 || r.RemainingToRead < count * 4) throw new InvalidDataException("Invalid nest combat payload.");
            details[fight] = new int[count];
            for (int i = 0; i < count; i++) details[fight][i] = checked((int)r.ReadUInt());
        }
        if (r.RemainingToRead != 0) throw new InvalidDataException("Invalid nest combat payload.");
        int Sum(int index) => details.Sum(d => index < d.Length ? d[index] : 0);
        int Count(int index) => details.Count(d => index < d.Length && d[index] > 0);

        WorldNests.Nest? nest = null;
        lock (worldGate)
        {
            if (nestEncountered == id && worldNests.TryGetValue(id, out var found)) nest = found;
            nestEncountered = null;
        }
        nest ??= SavedFight("nest", id)?.Nest;   // after a server restart or a dashboard profile operation
        var facts = profiles.Snapshot().Facts;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        bool success = false;
        int gold = 0, rarityExp = 0, firstExp = 0, attackExp = 0, oilExp = 0, parryExp = 0, clearingExp = 0, boostedExp = 0,
            monsterGold = 0;
        var loot = new List<int>();
        bool extraItems = false;
        if (profiles.Snapshot().Player is not null)
            profiles.UpdatePlayer(new Dictionary<int, int>(), null, player =>
            {
                int bombs = Sum(Reconstruction.DetailBombsUsed);
                var owned = player.Items.GetValueOrDefault(ItemKinds.Bombs);
                bool spent = bombs > 0 && owned is not null && owned.GetValueOrDefault(bombId) > 0;
                if (spent && (owned![bombId] = Math.Max(0, owned[bombId] - bombs)) == 0) owned.Remove(bombId);
                var today = TodaysNests(player, now);
                var progress = nest is null ? null : today.Nests.GetValueOrDefault(nest.InstanceId);
                int state = progress?.State ?? WorldNests.Default;
                success = nest is not null && Reconstruction.LevelForExp(player.Exp) >= WorldNests.PlayerMinimalLevel &&
                          state is WorldNests.Default or WorldNests.Lured;
                if (!success || !win)
                {
                    // A lost run keeps the monsters of the fights it reached in the bestiary, as the game does (it sends an
                    // empty details array for a fight not reached, EndLostNestFightNode.EnterNode 0x17EBD34).
                    bool seen = false;
                    if (success)
                        foreach (var (monster, fight) in (progress?.Monsters ?? nest!.Monsters).Zip(details))
                            if (fight.Length > 0) seen |= player.Kills!.TryAdd(monster, 0);
                    return spent || seen || player.Fight is not null || success && TasksEnabled ? player with { Fight = null } : null;
                }
                var monsters = progress?.Monsters ?? nest!.Monsters;
                string? template = progress?.Monsters is null ? nest!.Template : progress.Template;
                var kills = player.Kills!;
                foreach (int monster in monsters)
                {
                    int difficulty = WorldNests.DifficultyOf(monster);
                    rarityExp += WorldNests.Exp(Reconstruction.FightExp(monster, difficulty));
                    monsterGold += Economy.FightGold(monster, difficulty);
                    if (Reconstruction.AllKills(player, facts).GetValueOrDefault(monster) == 0) firstExp += WorldNests.Exp(Reconstruction.FirstKillExp);
                    kills[monster] = kills.GetValueOrDefault(monster) + 1;
                    loot.AddRange(Economy.FightLoot(monster, difficulty));
                }
                var line = WorldNests.RewardOf(template);
                if (line?.Remains > 0 && WorldBestiary.FamilyOf(monsters[^1]) is int family && Economy.RemainsOfFamily(family) is int remains)
                    loot.AddRange(Enumerable.Repeat(remains, line.Remains));
                loot = Fit(player, Looted(loot, LootPercent(player)));
                attackExp = WorldNests.Exp(Reconstruction.CriticalHitExp * Sum(Reconstruction.DetailPerfectAttacks));
                parryExp = WorldNests.Exp(Reconstruction.PerfectParryExp * PerfectParries(Sum));
                oilExp = WorldNests.Exp(Reconstruction.ProperOilExp * Count(Reconstruction.DetailUsedProperOil));
                clearingExp = WorldNests.ClearingExpOf(template);
                boostedExp = rarityExp * ExpBonusPercent(player, monsters[^1]) / 100;   // equipment (effect 65) and boosts
                gold = monsterGold + (today.Wins < WorldNests.DailyLimit   // its monsters' orens, and the bounty
                    ? WorldNests.BountyOf(template) * (100 + TrinketBuffs.Amount(player, TrinketBuffs.Kind.NestGold)) / 100 : 0);
                AddItems(player, loot.Select(item => (ItemKinds.Ingredients, item, 1)));
                if (line?.Items is { Length: > 0 } items)
                {
                    AddItems(player, items.Select(item => (item.Kind, item.Id, item.Amount)));   // arrive silently, as a quest's scrolls do
                    extraItems = true;
                }
                var nests = new Dictionary<long, LocalProfileStore.NestProgress>(today.Nests)
                {
                    [nest!.InstanceId] = new(state == WorldNests.Default ? WorldNests.DefaultClear : WorldNests.LuredClear,
                        (progress?.Clears ?? 0) + 1, progress?.Monsters, progress?.Template),
                };
                return Reconstruction.WithExp(player with { Nests = today with { Wins = today.Wins + 1, Nests = nests }, Fight = null },
                    rarityExp + firstExp + attackExp + oilExp + parryExp + clearingExp + boostedExp, gold);
            }, taskActionFactory: () => success ? new TaskEngine.Action(53, details) : null);
        if (extraItems) lock (pushGate) pendingPushes.Add(M_GetInventory);
        for (int fight = 0; fight < 3; fight++)   // the fights a lost nest never reached send no details
            if (details[fight].Length > 0)
                LogFight("EndNestCombat", nest is not null && fight < nest.Monsters.Length ? nest.Monsters[fight] : null, win,
                    index => index < details[fight].Length ? details[fight][index] : 0);
        var after = profiles.Snapshot().Player;
        log.LogInformation("  EndNestCombat win={Win} known={Known} result={Result} gold={Gold} exp={Exp} (monsters {Monsters}, new {First}, " +
            "perfect hits {Attack}, oil {Oil}, parries {Parry}, clearing {Clearing}, bonus {Boosted}; nests at {Nests}%, fights at {Fights}%) " +
            "total={Total} level={Level}", win, nest is not null, success ? (win ? "cleared" : "lost") : "refused", gold,
            rarityExp + firstExp + attackExp + oilExp + parryExp + clearingExp + boostedExp, rarityExp, firstExp, attackExp, oilExp,
            parryExp, clearingExp, boostedExp, world.Tuning.Get(WorldTuning.NestExpPercent), world.Tuning.Get(WorldTuning.ExpPercent),
            after?.Exp, after is null ? null : Reconstruction.LevelForExp(after.Exp));
        var b = new ByteBuffer();
        b.WriteByte(success ? (byte)1 : (byte)0);
        if (!success) return b.ToArray();
        b.WriteInt(loot.Count);
        foreach (int item in loot) b.WriteInt(item);
        b.WriteInt(gold);          // Reward
        b.WriteInt(rarityExp);     // EntireRarityMonsterExp
        b.WriteInt(firstExp);      // EntireFirstTimeSlayedMonstersExp
        b.WriteInt(attackExp);     // PerfectAttacksExp
        b.WriteInt(oilExp);        // ProperOilUsageExp: 50 per fight with the proper oil (Details[10])
        b.WriteInt(0);             // DurationExp
        b.WriteInt(parryExp);      // PerfectParriesExp
        b.WriteInt(clearingExp);   // NestClearingExp
        b.WriteInt(boostedExp);    // BoostedExp: the worn equipment's experience bonus
        return b.ToArray();
    }

    /// <summary>Placement&lt;Monster&gt; list: [int n] then [byte Type 0][string PlaceId][long SpawnTime ms]
    /// [int Ttl s][int Type = monster id][int Level = difficulty id][long InstanceId] (Monster 0x19347A8).</summary>
    private static void WriteMonsterPlacements(ByteBuffer b, IReadOnlyCollection<WorldSpawns.Spawn> monsters)
    {
        b.WriteInt(monsters.Count);
        foreach (var monster in monsters)
        {
            b.WriteByte(0);
            b.WriteString(monster.PlaceId);
            b.WriteLong(monster.SpawnTimeMs);
            b.WriteInt(monster.Ttl);
            b.WriteInt(monster.MonsterId);
            b.WriteInt(monster.Difficulty);
            b.WriteLong(monster.InstanceId);
        }
    }

    /// <summary>GetMonsterInstances (87): request [int n][string PlaceId × n] (Serialize 0x2476818), sent when
    /// monsters on those places expire; response (Factory 0x247A390) [byte ErrorCode, 0 = success]
    /// [int n][Placement&lt;Monster&gt; × n]. Answers the current window's monsters of the cells of those
    /// places, on places of the same day's set the client already knows.</summary>
    private byte[] BuildGetMonsterInstancesResponse(ApiProtocol.ApiRequest req)
    {
        var r = new ByteBuffer(req.Data);
        int count = r.ReadInt();
        // Far above any session (field reports: 290-365): a refused request is never answered, so the game resends it for ever.
        if (count < 0 || count > 8192) throw new InvalidDataException("Invalid place id list.");
        var placeIds = new List<string>();
        for (int i = 0; i < count; i++) placeIds.Add(r.ReadString());
        var snapshot = profiles.Snapshot();
        var monsters = new List<WorldSpawns.Spawn>();
        var byEpoch = placeIds.Select(id => (Cell: WorldSpawns.CellOf(id), Epoch: WorldSpawns.EpochOf(id)))
            .Where(x => x.Cell is not null && x.Epoch is not null).Distinct().GroupBy(x => x.Epoch!.Value);
        if (snapshot.Player is not null && playable.Enabled)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var givers = StoryGivers(snapshot).Select(g => g.Place).ToList();
            var seen = new List<PlayableLocations.Cell>();
            foreach (var group in byEpoch)
                if (playable.Cells(group.Select(x => x.Cell!.Value).ToList(), group.Key)?.ToList() is { } cells)
                {
                    var clear = MapClearance(snapshot, cells, givers, now).Clear;   // as the map's answer keeps them
                    monsters.AddRange(CurrentSpawns(snapshot, cells, now).Where(m => clear(m.PlaceId)));
                    seen.AddRange(cells);
                }
            monsters.AddRange(PlacedOn(snapshot, seen, now).Monsters);   // once, whatever days the places are of
        }
        log.LogInformation("  GetMonsterInstances places={Places} monsters={Monsters}", count, monsters.Count);
        var b = new ByteBuffer();
        b.WriteByte(0);
        WriteMonsterPlacements(b, monsters);
        return b.ToArray();
    }

    /// <summary>EncounterMonster (41): LongRequest [long InstanceId]; BooleanResponse. True for a living
    /// monster of the current windows, which becomes the one being fought.</summary>
    private byte[] HandleEncounterMonster(ApiProtocol.ApiRequest req)
    {
        if (req.Data.Length != 8) throw new InvalidDataException("Invalid EncounterMonster payload.");
        long id = new ByteBuffer(req.Data).ReadLong();
        var killed = profiles.Snapshot().Player?.KilledInstances;
        bool alive;
        lock (worldGate)
        {
            alive = worldSpawns.TryGetValue(id, out var spawn) && killed?.ContainsKey(id) != true &&
                    spawn.SpawnTimeMs / 1000 + spawn.Ttl > DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            worldEncountered = alive ? spawn : null;
        }
        var fought = worldEncountered;
        SaveFight(fought is null ? null
            : new("world", fought.InstanceId, fought.MonsterId, fought.Difficulty, fought.SpawnTimeMs / 1000 + fought.Ttl));
        log.LogInformation("  EncounterMonster alive={Alive}", alive);
        return ApiProtocol.Boolean(alive);
    }

    /// <summary>CombatEnd (8): the fight with the encountered world monster. A win records the instance as
    /// defeated until its window ends, so GetKilledMonsterInstances (56) and new cell answers leave it out.</summary>
    private byte[] HandleCombatEnd(ApiProtocol.ApiRequest req)
    {
        var end = ReadCombatEnd(req);
        WorldSpawns.Spawn? spawn;
        lock (worldGate)
        {
            spawn = worldEncountered;
            worldEncountered = null;
        }
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        // After a server restart (or a dashboard profile operation) the encounter comes back from the profile.
        var fight = spawn is null ? SavedFight("world") : null;
        long? id = spawn?.InstanceId ?? fight?.InstanceId, ends = spawn is null ? fight?.Ends : spawn.SpawnTimeMs / 1000 + spawn.Ttl;
        (int, int)? monster = spawn is not null ? (spawn.MonsterId, spawn.Difficulty) : fight is not null ? (fight.MonsterId, fight.Difficulty) : null;
        return CombatEndPayload("CombatEnd", end, monster, player =>
        {
            var killed = player.KilledInstances!;
            foreach (long expired in killed.Where(k => k.Value <= now).Select(k => k.Key).ToList()) killed.Remove(expired);
            killed[id!.Value] = ends!.Value;
        });
    }

    private static byte[] BuildGetLocationsByCellResponse()
    {
        var b = new ByteBuffer();
        b.WriteByte(1); // Success
        b.WriteInt(0);  // LocationMap (dict count)
        b.WriteInt(0);  // MonsterPlacements (list count)
        b.WriteInt(0);  // HerbPlacements (list count)
        b.WriteInt(0);  // QuestNodeInstancePlacements (list count)
        b.WriteInt(0);  // NestPlacements (list count)
        return b.ToArray();
    }

    /// GetExpiringEffectsResponse: [int count][items...]. Empty = [int 0].
    private static byte[] BuildGetExpiringEffectsResponse()
    {
        var b = new ByteBuffer();
        b.WriteInt(0);  // ExpiringEffects list count
        return b.ToArray();
    }

    /// GetFriendsResponse: [long CurrentPlayerId][int friendsCount][...][int stateChangesCount][...].
    private byte[] BuildGetFriendsResponse()
    {
        if (social is not null && profiles.Snapshot().Player is not null) return social.Friends(profiles.ProfileId);
        var b = new ByteBuffer();
        b.WriteLong(1L);  // CurrentPlayerId
        b.WriteInt(0);    // Friends list count
        b.WriteInt(0);    // PlayerStateChanges list count
        return b.ToArray();
    }

    /// GetFriendsNotificationsResponse: [byte Result][int receivedInvitesN][...][int sentAcceptedN][...]
    /// [int receivedPacksN][...][int stateChangesN][...].
    private byte[] BuildGetFriendsNotificationsResponse()
    {
        if (social is not null && profiles.Snapshot().Player is not null) return social.Notifications(profiles.ProfileId);
        var b = new ByteBuffer();
        b.WriteByte(1); // Result = true
        b.WriteInt(0);  // ReceivedInvites list count
        b.WriteInt(0);  // SentInvitesAccepted list count
        b.WriteInt(0);  // ReceivedPacks list count
        b.WriteInt(0);  // PlayerStateChanges list count
        return b.ToArray();
    }

    /// GetDailyContractsResponse: [byte Success][int ignored][int CanAdd][int CanReshuffle][int count].
    private static byte[] BuildGetDailyContractsResponse()
    {
        var b = new ByteBuffer();
        b.WriteByte(1); // Success
        b.WriteInt(0);  // ignored
        b.WriteInt(0);  // CanAdd = false
        b.WriteInt(0);  // CanReshuffle = false
        b.WriteInt(0);  // count
        return b.ToArray();
    }

    /// 1.1.116 Factory.Deserialize (own ELF RVA 0x1e794a4):
    /// [byte Success][int LastStampAcquiredDate][int RewardId][int stampsCount][int×count].
    /// See connection/weekly-progress-review/. Zero values remain demonstration data.
    private static byte[] BuildGetWeeklyContractProgressResponse()
    {
        var b = new ByteBuffer();
        b.WriteByte(1); // Success
        b.WriteInt(0);  // LastStampAcquiredDate
        b.WriteInt(0);  // RewardId — required field; historical reward data not reconstructed
        b.WriteInt(0);  // Stamps list count
        return b.ToArray();
    }

    /// 1.1.116 Factory.Deserialize RVA0x1e7a09c returns immediately after a non-success byte.
    /// Callback122 accepts the non-null failed response and completes module initialization.
    /// Explicitly unavailable seasonal events, not fabricated success or recovered no-event semantics.
    /// See connection/monster-event-review/. Do not append success-path fields or padding.
    private static byte[] BuildMonsterEventUnavailableResponse() => new byte[] { 0 };

    /// GetSensedMonstersResponse (Method 43): [byte Success][int count][long×count]. WitcherSensesModule
    /// .OnGetSensedMonsters puts the senses plates back on these monsters after a restart; reconstructed
    /// profiles list the revealed monsters that are still on the map, legacy profiles none.
    private byte[] BuildGetSensedMonstersResponse()
    {
        var b = new ByteBuffer();
        WriteSensedMonsters(b, profiles.Snapshot());
        return b.ToArray();
    }

    private static void WriteSensedMonsters(ByteBuffer b, LocalProfileStore.Profile snapshot)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var sensed = (snapshot.Player?.Sensed ?? new Dictionary<long, long>()).Where(s => s.Value > now)
            .Select(s => s.Key).OrderBy(id => id).ToList();
        b.WriteByte(1); // Success
        b.WriteInt(sensed.Count);
        foreach (long id in sensed) b.WriteLong(id);
    }

    /// GetCurrentObjectiveResponse (Method 61): [byte Success][string CurrentObjective].
    /// Ctor: (bool success, string currentObjective). Empty objective = success + empty string.
    private byte[] BuildGetCurrentObjectiveResponse()
    {
        var b = new ByteBuffer();
        b.WriteByte(1);         // Success
        b.WriteString(profiles.Snapshot().Player?.CurrentObjective ?? "");
        return b.ToArray();
    }

    /// <summary>SetCurrentObjective (62), sent by the SetQuestObjective graph action: request [string]
    /// (SetCurrentObjectiveRequest.Serialize 0x2477BFC); response [byte Success][string CurrentObjective]
    /// (Factory 0x1E78A50). Reconstructed profiles keep it for GetCurrentObjective (61).</summary>
    private byte[] HandleSetCurrentObjective(ApiProtocol.ApiRequest req)
    {
        var r = new ByteBuffer(req.Data);
        string objective = r.ReadString();
        bool ok = r.RemainingToRead == 0 && objective.Length <= 256 && !objective.Any(char.IsControl);
        if (ok && profiles.Snapshot().Player is not null)
            profiles.UpdatePlayer(new Dictionary<int, int>(), null, player => player with { CurrentObjective = objective });
        log.LogInformation("  SetCurrentObjective result={Result} length={Length}", ok, objective.Length);
        var b = new ByteBuffer();
        b.WriteByte(ok ? (byte)1 : (byte)0);
        b.WriteString(ok ? objective : "");
        return b.ToArray();
    }

    /// <summary>Drop* (47-51, 71, 100, 109, 118) from the item window's remove button: IntIntRequest
    /// [int itemId][int amount]; IntIntResponse [byte Result][int itemId][int amount], on which the client calls
    /// PlayerStorage.Remove(itemId, amount) (OnDropItemsResponse 0x1876F78). A reconstructed profile drops owned
    /// items of the kinds it keeps; anything else is refused and nothing changes. Opened packs add what they held:
    /// [int n][int itemType][int item][int amount] × n after the usual fields, which the game's reader leaves unread
    /// (DropFriendPackResponse.Factory.Deserialize 0x247F888 reads a byte and two ints) and hook.js shows.</summary>
    private byte[] HandleDropItems(ApiProtocol.ApiRequest req, string? kind)
    {
        var r = new ByteBuffer(req.Data);
        int id = r.ReadInt(), amount = r.ReadInt();
        if (r.RemainingToRead != 0) throw new InvalidDataException("Unsupported drop payload shape.");
        bool dropped = false;
        // Tuning inventory.openPacks: a pack "dropped" from the inventory is opened (hook.js names the button Open): what the
        // packs hold (the preset's pack table, the Rewards page), if the bag holds it. The game takes the packs off itself;
        // the contents come with an inventory push.
        bool open = kind == SocialService.PackItems && WorldTuning.Current.On(WorldTuning.OpenPacks);
        List<RewardTables.Item> found = [];
        if (kind is not null && amount > 0 && profiles.Snapshot().Player is not null)
            profiles.UpdatePlayer(new Dictionary<int, int>(), null, player =>
            {
                if (!player.Items.TryGetValue(kind, out var owned) || owned.GetValueOrDefault(id) < amount) return null;
                found = open ? WorldTuning.Current.Rewards.DrawPacks(amount, Random.Shared) : [];
                if (open && SocialPolicy.Occupied(player) - amount + found.Sum(i => (long)i.Amount) > Economy.BagSize(player)) return null;
                owned[id] -= amount;
                if (owned[id] == 0) owned.Remove(id);
                AddItems(player, found.Select(i => (i.Kind, i.Id, i.Amount)));
                dropped = true;
                return player;
            });
        if (open && dropped) lock (pushGate) pendingPushes.Add(M_GetInventory);
        log.LogInformation("  Drop method={Method} result={Result} amount={Amount}{Opened}", req.Method, dropped, amount,
            open && dropped ? " opened: " + string.Join(", ", found.Select(i => $"{i.Kind} {i.Id} x{i.Amount}")) : "");
        var b = new ByteBuffer();
        b.WriteByte(dropped ? (byte)1 : (byte)0);
        b.WriteInt(id);
        b.WriteInt(dropped ? amount : 0);
        if (open && dropped)
        {
            b.WriteInt(found.Count);
            foreach (var item in found) { b.WriteInt(Economy.TypeOf(item.Kind)!.Value); b.WriteInt(item.Id); b.WriteInt(item.Amount); }
        }
        return b.ToArray();
    }

    /// GetDailyShopBundlesResponse (79): [byte Success][int count][int bundleId...]; reconstructed profiles get
    /// the day's deals (Economy.DailyDeals).
    private byte[] BuildGetDailyShopBundlesResponse()
    {
        var b = new ByteBuffer();
        b.WriteByte(1); // Success = true
        var deals = profiles.Snapshot().Player is null ? new List<int>() : Economy.DailyDeals(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        b.WriteInt(deals.Count);
        foreach (int id in deals) b.WriteInt(id);
        return b.ToArray();
    }

    /// GetOneTimeShopBundlesResponse (83): [byte Success][int count][int bundleId...], the one-time bundles
    /// already bought.
    private byte[] BuildGetOneTimeShopBundlesResponse()
    {
        var b = new ByteBuffer();
        b.WriteByte(1); // Success = true
        var bought = Economy.BoughtBundles(profiles.Snapshot().Player, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        b.WriteInt(bought.Count);
        foreach (int id in bought) b.WriteInt(id);
        return b.ToArray();
    }

    /// GetPlayerModifiersResponse: [int Result/Success][int count][items...].
    /// <summary>GetPlayerModifiersResponse (91): [int Result, 0 = success][int n][ExpiringPlayerModifier × n] with
    /// ExpiringPlayerModifier.Deserialize (0x1933F8C) reading [int Id][int StartTimestamp][int ExpireTimestamp].
    /// Reconstructed profiles list their modifiers that have not expired.</summary>
    private byte[] BuildGetPlayerModifiersResponse()
    {
        var b = new ByteBuffer();
        WritePlayerModifiers(b, profiles.Snapshot());
        return b.ToArray();
    }

    private static List<LocalProfileStore.ModifierState> LiveModifiers(LocalProfileStore.PlayerState? player, long now) =>
        (player?.Modifiers ?? new List<LocalProfileStore.ModifierState>()).Where(m => m.Expire < 1 || m.Expire > now).ToList();

    private void WritePlayerModifiers(ByteBuffer b, LocalProfileStore.Profile snapshot)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var fight = Volatile.Read(ref takenForFight) is { } taken && now - taken.At < TakenWindowSeconds ? taken.Ids : null;
        var live = LiveModifiers(snapshot.Player, now)
            .Where(m => m.Id != 13 || tasks.Catalog is not null).Where(m => fight?.Contains(m.Id) != true)
            .Concat(TrinketBuffs.Modifiers(snapshot.Player)).ToList();
        b.WriteInt(0);
        b.WriteInt(live.Count);
        int armor = snapshot.Player is null ? 0 : EquipmentOf(snapshot.Player).Armor;
        foreach (var m in live) { b.WriteInt(LastingEffects.Sent(m.Id, armor)); b.WriteInt(m.Start); b.WriteInt(Expiry(m)); }
    }

    /// <summary>The expiry the client reads: a permanent modifier (saved below 1, older saves have 0) is sent as -1, which the
    /// effects panel shows without a timer (PlayerModifierGUISlot.Initialize 0x18224B8 hides it for a negative expiry; at 0
    /// Update 0x1822240 shows the time left until 1970, a negative countdown).</summary>
    private static int Expiry(LocalProfileStore.ModifierState m) => m.Expire < 1 ? -1 : m.Expire;

    /// <summary>Friend actions from FriendsModule (103 AddFriend, 104 AcceptFriendInvitation, 105
    /// RejectFriendInvitation, 106 SendPack, 107 OpenPack, 108 DeleteFriend). Requests: LongRequest [long playerId],
    /// 106 IntLongRequest [int packType][long playerId]. Responses (Factory.Deserialize): 103/104/105/108
    /// BooleanLongResponse [byte Result][long friendId] (0x247C020, 0x247B370, 0x1E79D44, 0x247F3AC), 106
    /// IntLongResponse [byte Result][int packType][long friendId] (0x1E79DFC), 107 LongIntIntIntResponse
    /// [byte Result][long][int][int][int] (0x1E79ED0). Reconstructed profiles use durable social state;
    /// legacy fixtures retain the original typed refusals.</summary>
    private byte[] HandleFriendAction(ApiProtocol.ApiRequest req)
    {
        if (social is not null && profiles.Snapshot().Player is not null)
        {
            byte[] reply = social.Action(profiles.ProfileId, req);
            // An opened pack's reply names one stack (the rarest); the rest come with the inventory.
            if (req.Method == 107 && reply[0] == 1) lock (pushGate) pendingPushes.Add(M_GetInventory);
            return reply;
        }
        var r = new ByteBuffer(req.Data);
        int packType = req.Method == 106 ? r.ReadInt() : 0;
        long playerId = r.ReadLong();
        if (r.RemainingToRead != 0) throw new InvalidDataException("Invalid friend action payload.");
        log.LogInformation("  Friend action method={Method} refused (single-player server)", req.Method);
        var b = new ByteBuffer();
        b.WriteByte(0);
        if (req.Method == 106) b.WriteInt(packType);
        b.WriteLong(playerId);
        if (req.Method == 107) { b.WriteInt(0); b.WriteInt(0); b.WriteInt(0); }
        return b.ToArray();
    }

    /// <summary>AddPlayerModifier (90), sent by the AddExpiringEffect graph action (TriggerAction 0x17E1C3C):
    /// IntIntRequest [int modifierId][int seconds, -1 = until removed, 0 = ends now: Will o' the Wisp's treasure graph ends
    /// the wisp's 15-minute timer (effect 8) that way]. Response (Factory 0x247C338, matching the
    /// client's own Serialize 0x247C244): [int 4][int Result, 0 = success][int Id][int StartTimestamp]
    /// [int ExpireTimestamp]; the factory returns null unless the first int is at least 4.
    /// PlayerModifiersModule.Tick and GetActiveEffects treat an expiry below 1 as permanent. Reconstructed
    /// profiles keep a known modifier (Reconstruction.PlayerModifiers), replacing one with the same id;
    /// anything else is refused with Result 1.</summary>
    private byte[] HandleAddPlayerModifier(ApiProtocol.ApiRequest req)
    {
        var r = new ByteBuffer(req.Data);
        int id = r.ReadInt(), seconds = r.ReadInt();
        if (r.RemainingToRead != 0) throw new InvalidDataException("Invalid AddPlayerModifier payload.");
        int now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var added = new LocalProfileStore.ModifierState(id, now, seconds < 0 ? -1 : now + seconds);
        bool ok = false;
        if (Reconstruction.PlayerModifiers.Any(m => m.Id == id) && profiles.Snapshot().Player is not null)
            profiles.UpdatePlayer(new Dictionary<int, int>(), null, player =>
            {
                var kept = LiveModifiers(player, now).Where(m => m.Id != id).ToList();
                if (seconds != 0) kept.Add(added);
                ok = true;
                return player with { Modifiers = kept };
            });
        log.LogInformation("  AddPlayerModifier result={Result} seconds={Seconds}", ok ? "added" : "refused", seconds);
        return AddPlayerModifierPayload(ok ? 0 : 1, ok ? added : added with { Start = 0, Expire = 0 });
    }

    /// <summary>AddPlayerModifierResponse: [int 4][int Result, 0 = success][int Id][int StartTimestamp][int ExpireTimestamp].</summary>
    private static byte[] AddPlayerModifierPayload(int result, LocalProfileStore.ModifierState m)
    {
        var b = new ByteBuffer();
        b.WriteInt(4);
        b.WriteInt(result);
        b.WriteInt(m.Id);
        b.WriteInt(m.Start);
        b.WriteInt(result == 0 ? Expiry(m) : 0);
        return b.ToArray();
    }

    /// <summary>RemovePlayerModifier (92), sent by the RemoveExpiringEffect graph action: IntRequest
    /// [int modifierId]; response (Factory 0x1E793F8) [int Result, 0 = success][int ModifierId]. Removing a
    /// modifier that is not held (it may have expired) succeeds; legacy profiles are refused.</summary>
    private byte[] HandleRemovePlayerModifier(ApiProtocol.ApiRequest req)
    {
        if (req.Data.Length != 4) throw new InvalidDataException("Invalid RemovePlayerModifier payload.");
        int id = new ByteBuffer(req.Data).ReadInt();
        bool ok = profiles.Snapshot().Player is not null;
        if (ok)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            profiles.UpdatePlayer(new Dictionary<int, int>(), null, player =>
                player with { Modifiers = LiveModifiers(player, now).Where(m => m.Id != LastingEffects.Saved(id)).ToList() });
        }
        log.LogInformation("  RemovePlayerModifier result={Result}", ok ? "removed" : "refused");
        var b = new ByteBuffer();
        b.WriteInt(ok ? 0 : 1);
        b.WriteInt(id);
        return b.ToArray();
    }

    // ── Post-boot ACTION response builders ──────────────────────────────────────
    // These methods used to fall through to the 1-byte BooleanResponse catch-all, which UNDER-RUNS
    // every IntResponse reader (client expects [byte][int] = 5 bytes, got 1). Request payloads are
    // parsed from req.Data (the TypeMessage method payload — ApiProtocol.Parse already stripped Id+Method).

    /// IntResponse: [byte Result][int Param]. Reply shape for DistanceTraveled(27), EquipArmor(11),
    /// EquipSteelSword(12), EquipSilverSword(13), SetCustomizationHead(28), SetTutorialFinished(30),
    /// EquipSword(55) and AddSkillPoints(93).
    private static byte[] BuildIntResponse(bool result, int param)
    {
        var b = new ByteBuffer();
        b.WriteByte((byte)(result ? 1 : 0));
        b.WriteInt(param);
        return b.ToArray();
    }

    /// Reads the [int Param] request payload shared by every IntRequest subclass (dump.cs 601068,
    /// TypeDefIndex 11706: single int field, so Serialize can only be the 4-byte BE int) — covers
    /// EquipArmorRequest (601935), EquipSwordRequest (601947), SetCustomizationHeadRequest (602559),
    /// AddSkillPointsRequest (601371), DistanceTraveledRequest (601702) — and AcquireSkillRequest
    /// (601302, [int Skill]: same shape). NOTE: methods 12/13 (EquipSteel/SilverSword) have NO request
    /// class in the client dump, so their payload shape is unverified — hence the fallback instead of
    /// letting a short read throw.
    private int ReadIntParam(ApiProtocol.ApiRequest req, int fallback)
    {
        if (req.Data.Length < 4)
        {
            log.LogWarning("  Method {Method}: expected [int] request payload, got {Len}B — replying fallback id {Fallback}",
                req.Method, req.Data.Length, fallback);
            return fallback;
        }
        return new ByteBuffer(req.Data).ReadInt();
    }

    /// AcquireSkillResponse (Method 64): [byte Success][int Skill] — echoes the acquired skill id
    /// from AcquireSkillRequest ([int Skill], dump.cs 601302).
    private byte[] BuildAcquireSkillResponse(ApiProtocol.ApiRequest req)
    {
        int skill = ReadIntParam(req, fallback: 1);
        var b = new ByteBuffer();
        b.WriteByte(1);     // Success
        b.WriteInt(skill);  // Skill
        return b.ToArray();
    }

    /// GetPlayerInfoResponse (Method 3): [byte Success][string Name][int Gold][int Exp][int Head]
    /// [byte TutorialFinished][byte Gender]. Shared by the 115 batch and the standalone re-sync.
    /// TutorialFinished: default 0 -> tutorial ENABLED (the goal). Set Player:TutorialFinished=true to
    /// force-skip it — used to STAGE the phone bring-up without recompiling.
    /// <paramref name="boot"/>: the 115 batch, whose experience sets the level the game compares a LevelUp push with
    /// (LevelUpEventsManager.OnResponsesReceived 0x1A07740; ShowWindowsEvent.Decide 0x1A05540 shows a window only for a
    /// higher level, and nothing else moves that level but a shown window). While a level's window was never shown (a lost
    /// push, a crash), the batch stops the experience just below that level, so the windows pushed after the boot show; the
    /// game asks for GetPlayerInfo after each one (PlayerData.OnLevelUp 0x1A096E4) and gets the whole amount.
    private byte[] BuildGetPlayerInfoPayload(bool boot = false)
    {
        var snapshot = profiles.Snapshot();
        var player = snapshot.Player;
        var b = new ByteBuffer();
        b.WriteByte(1);                    // Success
        // Name: the player's own, chosen at character creation (SetName 29) and kept in their profile. Before that,
        // "Unnamed", the client's own mark of a player without a name (NameCustomizationController.OnShow 0x1848894
        // offers a random name for it).
        b.WriteString(player?.Name ?? UnnamedPlayer);
        b.WriteInt(player?.Gold ?? 5000);  // Gold (legacy: ID contract)
        int exp = player?.Exp ?? 4500;     // Exp (legacy: demonstration value)
        if (boot && player?.LevelShown is int shown && Reconstruction.LevelForExp(exp) > shown)
            exp = Math.Min(exp, Reconstruction.ExpThreshold(shown + 1) - 1);
        log.LogInformation("  PlayerInfo exp={Exp} level={Level}{Capped}", exp, Reconstruction.LevelForExp(exp),
            exp != (player?.Exp ?? 4500) ? $" (boot cap, saved {player?.Exp})" : "");
        b.WriteInt(exp);
        b.WriteInt(player?.Head ?? 1);     // Head (customization_heads; 1 = head_caucasian_1), its model by the gender
        // Reconstructed profiles report the tutorial as finished once its fact 3 is set (tut_gravehag/tut_exit).
        bool tutorialFinished = player is null
            ? cfg.GetValue("Player:TutorialFinished", false)
            : snapshot.Facts.GetValueOrDefault(3) != 0;
        b.WriteByte((byte)(tutorialFinished ? 1 : 0));
        b.WriteByte(player?.Gender ?? 0);  // Gender
        return b.ToArray();
    }

    /// <summary>SetName (29): SetNameRequest [string Name]; IntResponse [byte Result][int Param].
    /// Reconstructed profiles store a bounded name (character creation in tut_gravehag).</summary>
    private byte[] HandleSetName(ApiProtocol.ApiRequest req)
    {
        var r = new ByteBuffer(req.Data);
        string name = r.ReadString();
        if (r.RemainingToRead != 0 || name.Length is < 1 or > 32 || name.Any(char.IsControl))
            return BuildIntResponse(false, 0);
        if (profiles.Snapshot().Player is not null)
            profiles.UpdatePlayer(new Dictionary<int, int>(), null, player => player with { Name = name });
        log.LogInformation("  SetName accepted length={Length}", name.Length);
        return BuildIntResponse(true, 0);
    }

    /// <summary>SetCustomizationHead (28): IntRequest [int Head]; IntResponse echoing it. Reconstructed profiles keep a
    /// head of the customization_heads rows: GetPlayerInfo (3) sends it back at every start (it reverted to head 1).</summary>
    private byte[] HandleSetCustomizationHead(ApiProtocol.ApiRequest req)
    {
        int head = ReadIntParam(req, fallback: 1);
        var player = profiles.Snapshot().Player;
        if (player is null) return BuildIntResponse(true, head);
        if (!PreloaderStaticData.HeadIds.Contains(head)) return BuildIntResponse(false, player.Head ?? 1);
        profiles.UpdatePlayer(new Dictionary<int, int>(), null, p => p with { Head = head });
        return BuildIntResponse(true, head);
    }

    /// <summary>SetGender (46): ByteRequest [byte]; IntResponse echoing the gender.</summary>
    private byte[] HandleSetGender(ApiProtocol.ApiRequest req)
    {
        if (req.Data.Length != 1 || req.Data[0] > 1) return BuildIntResponse(false, 0);
        byte gender = req.Data[0];
        if (profiles.Snapshot().Player is not null)
            profiles.UpdatePlayer(new Dictionary<int, int>(), null, player => player with { Gender = gender });
        return BuildIntResponse(true, gender);
    }

    /// <summary>ThrowBomb (39): IntRequest [int bombId]; IntResponse [byte Result][int remaining].
    /// Reconstructed profiles consume an owned bomb; graph-supplied tutorial bombs are not owned and
    /// are acknowledged without a change.</summary>
    private byte[] HandleThrowBomb(ApiProtocol.ApiRequest req)
    {
        int bomb = ReadIntParam(req, fallback: 0);
        int remaining = 0;
        if (profiles.Snapshot().Player is not null)
        {
            profiles.UpdatePlayer(new Dictionary<int, int>(), null, player =>
            {
                if (!player.Items.TryGetValue(ItemKinds.Bombs, out var bombs) || bombs.GetValueOrDefault(bomb) < 1)
                    return null;
                remaining = --bombs[bomb];
                if (remaining == 0) bombs.Remove(bomb);
                return player;
            }, new TaskEngine.Action(39));
        }
        return BuildIntResponse(true, remaining);
    }

    private static int UnixSeconds() => checked((int)DateTimeOffset.UtcNow.ToUnixTimeSeconds());

    /// <summary>SummonLocalMonsters (111): request [int ItemTypeId][int ItemId][int Longitude][int Latitude]
    /// (Serialize 0x2478180); response [byte Result][int groupCount] then groups (Factory 0x1E796D8).
    /// Supports the free post-tutorial scroll and, with Tasks enabled, the owned basic scroll.
    /// Witcher Aura uses its verified skill request and persistent cooldown; other scrolls are refused.
    /// The position is echoed to the client and never logged.</summary>
    private byte[] HandleSummonLocalMonsters(ApiProtocol.ApiRequest req)
    {
        if (req.Data.Length != 16) throw new InvalidDataException("Invalid SummonLocalMonsters payload.");
        var r = new ByteBuffer(req.Data);
        int itemType = r.ReadInt(), itemId = r.ReadInt(), longitude = r.ReadInt(), latitude = r.ReadInt();
        if (itemType == 13) return SummonWitcherAura(req.Id, itemId, longitude, latitude);
        if (TasksEnabled && itemType == SummonScrolls.ItemType && SummonScrolls.ById(itemId) is { } scroll)
            return SummonOwnedScroll(scroll, longitude, latitude);
        var b = new ByteBuffer();
        if (itemType != Reconstruction.SummoningScrollItemType || itemId != Reconstruction.TutorialSummoningScrollId)
        {
            log.LogInformation("  SummonLocalMonsters itemType={Type} itemId={Id} refused", itemType, itemId);
            b.WriteByte(0);
            b.WriteInt(0);
            return b.ToArray();
        }
        var group = summons.Summon(itemType, itemId, UnixSeconds(), Reconstruction.TutorialSummonTtlSeconds,
            longitude, latitude, Reconstruction.TutorialSummonMonsters);
        log.LogInformation("  SummonLocalMonsters tutorial scroll monsters={Count}", group.Monsters.Count);
        b.WriteByte(1);
        b.WriteInt(1);
        WriteSummonedGroup(b, group);
        return b.ToArray();
    }

    /// <summary>GetSummonedMonstersResponse (112): [int groupCount] then groups, no Result byte
    /// (Factory 0x1E79A34). The request has no fields.</summary>
    private byte[] BuildGetSummonedMonstersResponse()
    {
        var groups = summons.Active(UnixSeconds())
            .Where(g => TasksEnabled || g.ItemType != SummonScrolls.ItemType || SummonScrolls.ById(g.ItemId) is null).ToList();
        var b = new ByteBuffer();
        b.WriteInt(groups.Count);
        foreach (var group in groups) WriteSummonedGroup(b, group);
        return b.ToArray();
    }

    /// <summary>LocalMonstersEntity: [int SummoningItemType][int SummoningItemId][int StartTime]
    /// [int DespawnTime][int Longitude][int Latitude][int count] then SummonedMonsterEntity
    /// [int MonsterId][long InstanceId][byte Alive].</summary>
    private static void WriteSummonedGroup(ByteBuffer b, SummonedMonsters.Group group)
    {
        b.WriteInt(group.ItemType);
        b.WriteInt(group.ItemId);
        b.WriteInt(group.StartTime);
        b.WriteInt(group.DespawnTime);
        b.WriteInt(group.Longitude ?? throw new InvalidOperationException("Summoned group without position."));
        b.WriteInt(group.Latitude ?? throw new InvalidOperationException("Summoned group without position."));
        b.WriteInt(group.Monsters.Count);
        foreach (var monster in group.Monsters)
        {
            b.WriteInt(monster.MonsterId);
            b.WriteLong(monster.InstanceId);
            b.WriteByte((byte)(monster.Alive ? 1 : 0));
        }
    }

    /// <summary>EncounterSummonedMonster (113): LongRequest [long InstanceId]; BooleanResponse.</summary>
    private byte[] HandleEncounterSummonedMonster(ApiProtocol.ApiRequest req)
    {
        if (req.Data.Length != 8) throw new InvalidDataException("Invalid EncounterSummonedMonster payload.");
        bool alive = summons.Encounter(new ByteBuffer(req.Data).ReadLong(), UnixSeconds());
        var fought = summons.Encountered;
        SaveFight(fought is null ? null : new("summoned", fought.InstanceId, fought.MonsterId, fought.Difficulty, UnixSeconds() + 3600));
        log.LogInformation("  EncounterSummonedMonster alive={Alive}", alive);
        return ApiProtocol.Boolean(alive);
    }

    /// <summary>CombatEndSummonedMonster (114): request [byte Win][uint count][uint×count Details]
    /// [byte PlayerSurrendered] (Serialize 0x19359FC, Details indexed by CombatDetails.Index); response
    /// [int lootCount][int×loot][int BaseExp][int ComboExp][int OilExp][int TimeExp][int PerfectParryExp]
    /// [int FirstTimeExp][int BoostedExp][int PackType] (Factory 0x247EC60). FightNode.OnCombatEnd adds the
    /// experience on the client, so the server adds the same sum. Loot is not reconstructed yet.</summary>
    private byte[] HandleCombatEndSummonedMonster(ApiProtocol.ApiRequest req)
    {
        var end = ReadCombatEnd(req);
        if (summons.Encountered is null && SavedFight("summoned") is { } saved) summons.Encounter(saved.InstanceId, UnixSeconds());
        var monster = summons.EndEncounter(end.Won);
        return CombatEndPayload("CombatEndSummonedMonster", end, monster is null ? null : (monster.MonsterId, monster.Difficulty));
    }

    /// <summary>The fight log, for reports and balance: one line per fight with the client's CombatDetails (Details[0-12]:
    /// duration, finishers, parries, deflects, Aard, Igni, Quen, strong and fast hits, -, proper oil, perfect parries,
    /// bombs), the monster's tier, HP and hit, and the effects running.</summary>
    private void LogFight(string label, int? monsterId, bool won, Func<int, int> detail)
    {
        var tier = monsterId is { } id ? Reconstruction.TierOf(id) : null;
        var effects = LiveModifiers(profiles.Snapshot().Player, DateTimeOffset.UtcNow.ToUnixTimeSeconds()).Select(m => m.Id);
        log.LogInformation("  Fight {Label} monster={Monster} tier={Tier} hp={Hp} hit={Hit} won={Won} duration={Duration} strong={Strong} " +
            "fast={Fast} finishers={Finishers} parries={Parries} perfectParries={PerfectParries} deflects={Deflects} aard={Aard} " +
            "igni={Igni} quen={Quen} bombs={Bombs} properOil={Oil} effects=[{Effects}]", label, monsterId, tier?.Id, tier?.Hp,
            tier?.Hit, won, detail(0), detail(7), detail(8), detail(1), detail(2), detail(11), detail(3), detail(4), detail(5),
            detail(6), detail(12), detail(10), string.Join(",", effects));
    }

    private readonly record struct CombatEndRequest(bool Win, bool Surrendered, int[] Details)
    {
        public bool Won => Win && !Surrendered;
        public int Detail(int index) => index < Details.Length ? Details[index] : 0;
    }

    /// <summary>CombatEnd (8) and CombatEndSummonedMonster (114) request: [byte Win][uint count]
    /// [uint × count Details][byte PlayerSurrendered] (Serialize 0x193588C / 0x19359FC).</summary>
    private static CombatEndRequest ReadCombatEnd(ApiProtocol.ApiRequest req)
    {
        var r = new ByteBuffer(req.Data);
        bool win = r.ReadByte() != 0;
        uint count = r.ReadUInt();
        if (count > 64 || r.RemainingToRead != count * 4 + 1)
            throw new InvalidDataException("Invalid combat end payload.");
        var details = new int[count];
        for (int i = 0; i < count; i++) details[i] = checked((int)r.ReadUInt());
        return new CombatEndRequest(win, r.ReadByte() != 0, details);
    }

    /// <summary>Monster Slayer's trigger (season1_quests.py SERVER_FACTS; Community: "kill at least one rock troll, then lose
    /// to the next one you meet several times until the troll talks"): once Good Money has opened it (fact 1000 = 1, Monster
    /// Slayer's own state), a won rock-troll fight sets fact 1011 to 1 and each lost one adds 1; at the Tuning number of
    /// losses fact 1010 offers the quest, and its giver is placed beside the player. The game shows it from its next start,
    /// as it reads facts only then. Null when the fight changes nothing.</summary>
    private Dictionary<int, int>? TrollFight(int monsterId, bool won)
    {
        var facts = profiles.Snapshot().Facts;
        if (WorldBestiary.Of(monsterId)?.Slug != "cavetroll" || facts.GetValueOrDefault(1000) != 1 ||
            facts.GetValueOrDefault(StoryEngine.TrollTriggerFact) > 0)
            return null;
        int fights = facts.GetValueOrDefault(StoryEngine.TrollFightsFact);
        if (won) return fights == 0 ? new() { [StoryEngine.TrollFightsFact] = 1 } : null;
        if (fights == 0) return null;
        var next = new Dictionary<int, int> { [StoryEngine.TrollFightsFact] = fights + 1 };
        if (fights >= world.Tuning.Get(WorldTuning.TrollDefeats)) next[StoryEngine.TrollTriggerFact] = 1;   // fights - 1 losses before this one
        return next;
    }

    /// <summary>[amount] of fight experience as the dashboard has it set (a share of the normal amount).</summary>
    private int Exp(int amount) =>
        (int)Math.Min(int.MaxValue / 8, (long)amount * (long)world.Tuning.Get(WorldTuning.ExpPercent) / 100);

    /// <summary>The experience bonus of a won fight against [monsterId], in percent of its base: the worn equipment
    /// (effect 65, a Dummy in the client, so the server pays it as BoostedExp) and the trinkets (TrinketBuffs).</summary>
    private int ExpBonusPercent(LocalProfileStore.PlayerState player, int monsterId) => Reconstruction.ExperienceBonus(Worn(player)) +
        TrinketBuffs.Amount(player, TrinketBuffs.Kind.Exp, WorldBestiary.FamilyOf(monsterId)) + Boost(player, Consumables.ExperienceScroll);

    /// <summary>A booster's bonus in percent while its modifier lasts (the Experience and Ingredients Scrolls), else 0.</summary>
    private static int Boost(LocalProfileStore.PlayerState? player, int consumable) =>
        Consumables.ById(consumable) is { } item && LiveModifiers(player, DateTimeOffset.UtcNow.ToUnixTimeSeconds()).Any(m => m.Id == item.Modifier)
            ? item.Power : 0;

    /// <summary>The weather a weather item forces for this player while it lasts (one at a time), else null.</summary>
    private static (int Code, int Start, int Expire)? ForcedWeather(LocalProfileStore.PlayerState? player) =>
        LiveModifiers(player, DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            .Select(m => (Item: Consumables.All.FirstOrDefault(c => c.Weather is not null && c.Modifier == m.Id), m.Start, m.Expire))
            .Where(x => x.Item is not null).Select(x => ((int, int, int)?)(x.Item!.Weather!.Value, x.Start, x.Expire)).FirstOrDefault();

    /// <summary>UseConsumable (99), from the item window's Use button (InventoryItemWindow.UseConsumable 0x17D279C ->
    /// PlayerModifiersModule.UseConsumable 0x18BF740): IntRequest [int consumableId]; reply [byte Success][int consumableId]
    /// [int expiry, Unix seconds] (UseConsumableResponse.Factory 0x1E79604). On success the client takes one item off itself
    /// (PlayerInventory.OnUseConsumableResponse 0x1A12B04) and adds the item's modifier as (expiry - duration, expiry)
    /// (OnUseConsumableResponse 0x18BF908), keeping Use off while it lasts. A weather item ends another weather item's
    /// modifier (pushed with GetPlayerModifiers, since the game shows what it has) and the weather comes at once (pushed).</summary>
    private byte[] HandleUseConsumable(ApiProtocol.ApiRequest req)
    {
        if (req.Data.Length != 4) throw new InvalidDataException("Invalid UseConsumable payload.");
        int id = new ByteBuffer(req.Data).ReadInt(), now = UnixSeconds(), expiry = 0;
        var item = Consumables.ById(id);
        if (item is not null && profiles.Snapshot().Player is not null)
            profiles.UpdatePlayer(new Dictionary<int, int>(), null, player =>
            {
                var owned = player.Items.GetValueOrDefault(ItemKinds.Consumables);
                var live = LiveModifiers(player, now);
                if (owned?.GetValueOrDefault(id) is not > 0 || live.Any(m => m.Id == item.Modifier)) return null;
                if (--owned[id] == 0) owned.Remove(id);
                if (item.Weather is not null) live.RemoveAll(m => Consumables.All.Any(c => c.Weather is not null && c.Modifier == m.Id));
                expiry = now + item.Duration;
                live.Add(new LocalProfileStore.ModifierState(item.Modifier, now, expiry));
                return player with { Modifiers = live };
            });
        log.LogInformation("  UseConsumable {Item} result={Result}", item?.Slug ?? id.ToString(), expiry > 0 ? "used" : "refused");
        if (expiry > 0 && item!.Weather is not null) lock (pushGate) pendingPushes.UnionWith([M_GetPlayerModifiers, M_GetWeather]);
        var b = new ByteBuffer(); b.WriteByte(expiry > 0 ? (byte)1 : (byte)0); b.WriteInt(id); b.WriteInt(expiry);
        return b.ToArray();
    }

    /// <summary>How many ingredients a won fight drops, in percent: the dashboard's share and the trinkets' bonus.</summary>
    private double LootPercent(LocalProfileStore.PlayerState player) =>
        world.Tuning.Get(WorldTuning.LootPercent) + TrinketBuffs.Amount(player, TrinketBuffs.Kind.Ingredients) +
        Boost(player, Consumables.IngredientsScroll);

    /// <summary>Saves the encounter in progress (or none), so its end still pays after a server restart.</summary>
    private void SaveFight(LocalProfileStore.FightState? fight)
    {
        if (profiles.Snapshot().Player is { } current && current.Fight != fight)
            profiles.UpdatePlayer(new Dictionary<int, int>(), null, player => player with { Fight = fight });
    }

    /// <summary>The saved encounter of [kind] (and [id]), while it still pays.</summary>
    private LocalProfileStore.FightState? SavedFight(string kind, long? id = null) =>
        profiles.Snapshot().Player?.Fight is { } fight && fight.Kind == kind && (id is null || fight.InstanceId == id) &&
        fight.Ends + 3600 > DateTimeOffset.UtcNow.ToUnixTimeSeconds() ? fight : null;

    /// <summary>Loot scaled by [share] in percent (the dashboard's share of fight ingredients when not given): 200 % doubles each,
    /// 150 % adds half of them by chance.</summary>
    private List<int> Looted(List<int> loot, double? share = null)
    {
        double percent = share ?? world.Tuning.Get(WorldTuning.LootPercent);
        if (percent == 100) return loot;
        var scaled = new List<int>();
        foreach (int item in loot)
            for (int copies = (int)(percent / 100) + (Random.Shared.NextDouble() * 100 < percent % 100 ? 1 : 0); copies > 0; copies--)
                scaled.Add(item);
        return scaled;
    }

    /// <summary>The perfect parries a fight's details count: with Tuning xp.deflectsAsParries also the deflects, which is what
    /// a perfect parry becomes once Hit Reflection is learnt (Reconstruction.DetailDeflects).</summary>
    private int PerfectParries(Func<int, int> detail) => detail(Reconstruction.DetailPerfectParries) +
        (world.Tuning.On(WorldTuning.DeflectsAsParries) ? detail(Reconstruction.DetailDeflects) : 0);

    /// <summary>As much of [loot] as the player's bag still holds; the rest is left behind (the client lists what the
    /// reply lists, so it stays in step).</summary>
    private static List<int> Fit(LocalProfileStore.PlayerState player, List<int> loot) =>
        loot.Take((int)Math.Max(0, Economy.BagSize(player) - SocialPolicy.Occupied(player))).ToList();

    /// <summary>Grants the fight experience of a won fight (see Reconstruction.BaseExp) and records the kill;
    /// <paramref name="record"/> may add more to the same saved revision. Response layout of CombatEnd (8,
    /// Factory 0x247E50C) and CombatEndSummonedMonster (114, 0x247EC60): [int lootCount][int × loot]
    /// [BaseExp][ComboExp][OilExp][TimeExp][PerfectParryExp][FirstTimeExp][BoostedExp][PackType].</summary>
    private byte[] CombatEndPayload(string label, CombatEndRequest end, (int MonsterId, int Difficulty)? monster,
        Action<LocalProfileStore.PlayerState>? record = null)
    {
        int baseExp = 0, comboExp = 0, oilExp = 0, parryExp = 0, firstExp = 0, boostedExp = 0, packType = 0, bonus = 0, gold = 0;
        var loot = new List<int>();
        var trollFacts = monster is { } troll ? TrollFight(troll.MonsterId, end.Won) : null;
        var facts = profiles.Snapshot().Facts;
        if (monster is { } fought && end.Won)
        {
            baseExp = Exp(Reconstruction.FightExp(fought.MonsterId, fought.Difficulty));
            comboExp = Exp(Reconstruction.CriticalHitExp * end.Detail(Reconstruction.DetailPerfectAttacks));
            parryExp = Exp(Reconstruction.PerfectParryExp * PerfectParries(end.Detail));
            oilExp = end.Detail(Reconstruction.DetailUsedProperOil) > 0 ? Exp(Reconstruction.ProperOilExp) : 0;
            gold = Economy.FightGold(fought.MonsterId, fought.Difficulty);
            if (profiles.Snapshot().Player is not null)
            {
                profiles.UpdatePlayer(trollFacts ?? new Dictionary<int, int>(), null, player =>
                {
                    var before = player with { Kills = new(player.Kills!) };
                    var kills = player.Kills!;
                    // The game's own "new monster" check reads its bestiary, which counts the story's fights too.
                    if (Reconstruction.AllKills(player, facts).GetValueOrDefault(fought.MonsterId) == 0)
                        firstExp = Exp(Reconstruction.FirstKillExp);
                    kills[fought.MonsterId] = kills.GetValueOrDefault(fought.MonsterId) + 1;
                    record?.Invoke(player);
                    loot = Looted(Economy.FightLoot(fought.MonsterId, fought.Difficulty), LootPercent(player));
                    // Equipment effects the client leaves to the server (Dummy classes): experience from the kill
                    // (65, reported as BoostedExp) and a chance of extra alchemy ingredients (Reconstruction.ExtraIngredientEffect).
                    var worn = Worn(player);
                    bonus = ExpBonusPercent(player, fought.MonsterId);
                    boostedExp = baseExp * bonus / 100;
                    if (Random.Shared.Next(100) < Reconstruction.ExtraIngredientChance(worn)) loot.AddRange(loot.Skip(2).DefaultIfEmpty(Economy.Tissue));
                    loot = Fit(player, loot);
                    AddItems(player, loot.Select(id => (ItemKinds.Ingredients, id, 1)));
                    var after = Reconstruction.WithExp(player, baseExp + comboExp + oilExp + parryExp + firstExp + boostedExp, gold);
                    return (social is null ? after : SocialPolicy.AwardCombatPack(before, after, out packType)) with { Fight = null };
                }, new TaskEngine.Action(label == "CombatEnd" ? 8 : 114, [end.Details]));
                Volatile.Write(ref fightOrens, gold);
            }
        }
        // The game lists a monster in its bestiary from the fight's start (FightNode.EnterNode 0x17EE928 adds it with no kill),
        // so a lost or fled fight keeps it with 0 kills, and it is still there after a restart.
        if (monster is { } seen && !end.Won && profiles.Snapshot().Player is not null)
            profiles.UpdatePlayer(trollFacts ?? new Dictionary<int, int>(), null, player =>
                {
                    bool added = player.Kills!.TryAdd(seen.MonsterId, 0);
                    return added || player.Fight is not null || TasksEnabled || trollFacts is not null ? player with { Fight = null } : null;
                },
                new TaskEngine.Action(label == "CombatEnd" ? 8 : 114, [end.Details]));
        LogFight(label, monster?.MonsterId, end.Won, end.Detail);
        var saved = profiles.Snapshot().Player;
        log.LogInformation("  {Label} win={Win} surrendered={Surrendered} monster={Monster} exp={Exp} (base {Base}, perfect hits {Combo}, " +
            "oil {Oil}, parries {Parry}, new monster {First}, bonus {Bonus}% = {Boosted}; fights at {Percent}%) total={Total} level={Level} " +
            "orens={Gold}", label, end.Win, end.Surrendered, monster?.MonsterId, baseExp + comboExp + oilExp + parryExp + firstExp +
            boostedExp, baseExp, comboExp, oilExp, parryExp, firstExp, bonus, boostedExp, world.Tuning.Get(WorldTuning.ExpPercent),
            saved?.Exp, saved is null ? null : Reconstruction.LevelForExp(saved.Exp), gold);
        if (trollFacts is not null)
            log.LogInformation("  Monster Slayer trigger troll fights={Fights} offered={Offered}",
                trollFacts[StoryEngine.TrollFightsFact], trollFacts.ContainsKey(StoryEngine.TrollTriggerFact));
        var b = new ByteBuffer();
        b.WriteInt(loot.Count); // Loot: item ids, one per unit (reconstructed profiles: ingredients)
        foreach (int item in loot) b.WriteInt(item);
        b.WriteInt(baseExp);
        b.WriteInt(comboExp);
        b.WriteInt(oilExp);     // OilExp: the client's own proper-oil flag (Details[10], SwordModule.GrantOilXP)
        b.WriteInt(0);          // TimeExp: the time threshold is not in the client (EVIDENCE.md §5)
        b.WriteInt(parryExp);
        b.WriteInt(firstExp);
        b.WriteInt(boostedExp); // BoostedExp: the worn equipment's experience bonus (effect 65, a Dummy in the client)
        b.WriteInt(packType);   // PackType: saved with the fight; native FightNode adds this pack to inventory.
        return b.ToArray();
    }

    /// GetInventoryResponse (Method 5): 9 empty Dictionary<int,int> maps + [int BagSize]. Shared by the
    /// 115 batch and the standalone re-sync.
    private byte[] BuildGetInventoryPayload()
    {
        // 1.1.116 GetInventoryResponse.Factory.ReadMap (0x1e7b1f8): [int pairCount] then [int id][int count];
        // counts below 1 are skipped. Order: ingredients, bombs, potions, oils, lures, senses potions,
        // consumables, friends packs, summoning scrolls, then BagSize.
        var player = profiles.Snapshot().Player;
        var items = player?.Items;
        var b = new ByteBuffer();
        WriteItemMap(b, items?.GetValueOrDefault(ItemKinds.Ingredients));
        WriteItemMap(b, items?.GetValueOrDefault(ItemKinds.Bombs));
        WriteItemMap(b, items?.GetValueOrDefault(ItemKinds.Potions));
        WriteItemMap(b, items?.GetValueOrDefault(ItemKinds.Oils));
        WriteItemMap(b, items?.GetValueOrDefault(ItemKinds.Lures));
        WriteItemMap(b, items?.GetValueOrDefault(ItemKinds.SensesPotions));
        WriteItemMap(b, items?.GetValueOrDefault(ItemKinds.Consumables)); // consumables (Consumables)
        WriteItemMap(b, items?.GetValueOrDefault(SocialService.PackItems));
        WriteItemMap(b, tasks.Catalog is null ? null : items?.GetValueOrDefault("summoning_scrolls"));
        b.WriteInt(Economy.BagSize(player));                     // BagSize
        return b.ToArray();
    }

    private static void WriteItemMap(ByteBuffer b, IReadOnlyDictionary<int, int>? map, bool zeros = false)
    {
        var rows = map?.Where(pair => pair.Value > 0 || zeros && pair.Value == 0).OrderBy(pair => pair.Key).ToList() ?? new();
        b.WriteInt(rows.Count);
        foreach (var (id, count) in rows) { b.WriteInt(id); b.WriteInt(count); }
    }

    /// <summary>AcquireSkill (64): [byte Success][int Skill]. Reconstructed profiles check the skill exists,
    /// is not owned, meets its level gate and requirement, and that enough points remain; legacy profiles
    /// keep the inherited echo.</summary>
    private byte[] HandleAcquireSkill(ApiProtocol.ApiRequest req)
    {
        int skillId = ReadIntParam(req, fallback: 1);
        if (profiles.Snapshot().Player is null) return BuildIntResponse(true, skillId);
        bool acquired = false;
        profiles.UpdatePlayer(new Dictionary<int, int>(), null, player =>
        {
            var skill = Reconstruction.SkillById(skillId);
            if (skill is null || player.Skills.Contains(skillId) || player.SkillPoints < skill.Cost ||
                Reconstruction.LevelForExp(player.Exp) < skill.RequiredLevel ||
                Reconstruction.SkillRequirements(skill).Any(required => !player.Skills.Contains(required)))
                return null;
            acquired = true;
            player.Skills.Add(skillId);
            return player with { SkillPoints = player.SkillPoints - skill.Cost };
        });
        log.LogInformation("  AcquireSkill result={Result}", acquired ? "acquired" : "refused");
        return BuildIntResponse(acquired, skillId);
    }

    /// <summary>ResetSkills (2002, this project's own: hook.js sends it from the skill details' button, Tuning skills.reset):
    /// request [int skill] (the shown skill's first rank; none from a hook before 0.5.1: every skill). That skill's learned
    /// ranks but a starting one, and every learned skill that needs one of them, are given back for the points they cost, for
    /// one fee. Reply [byte Success][int points back]; GetSkills is pushed after it, which the game takes as its skills and
    /// points.</summary>
    private byte[] HandleResetSkills(ApiProtocol.ApiRequest req)
    {
        int refund = 0;
        bool reset = false;
        int cost = (int)world.Tuning.Get(WorldTuning.ResetCost);
        string? slug = req.Data.Length == 4 ? Reconstruction.SkillById(new ByteBuffer(req.Data).ReadInt())?.Slug ?? "" : null;
        if (world.Tuning.On(WorldTuning.SkillsReset) && profiles.Snapshot().Player is not null)
            profiles.UpdatePlayer(new Dictionary<int, int>(), null, player =>
            {
                var learned = player.Skills.Where(id => Reconstruction.SkillById(id) is { Starting: false }).ToList();
                if (slug is not null) learned = WithDependents(learned, slug);
                if (learned.Count == 0) { reset = true; return null; }
                if (player.Gold < cost) return null;   // hook.js says why on the button
                reset = true;
                refund = learned.Sum(id => Reconstruction.SkillById(id)!.Cost);
                player.Skills.RemoveAll(learned.Contains);
                return player with { SkillPoints = player.SkillPoints + refund, Gold = player.Gold - cost };
            });
        if (reset) lock (pushGate) pendingPushes.UnionWith([63, M_GetPlayerInfo]);   // GetSkills, and the wallet
        log.LogInformation("  ResetSkills skill={Skill} result={Result} points={Points} cost={Cost}", slug ?? "all",
            reset ? "reset" : "refused", refund, cost);
        var b = new ByteBuffer();
        b.WriteByte(reset ? (byte)1 : (byte)0);
        b.WriteInt(refund);
        return b.ToArray();
    }

    /// <summary>Of the [learned] skills, the ranks of [slug] and those that need one of them (a higher rank, a sign), in turn.</summary>
    private static List<int> WithDependents(List<int> learned, string slug)
    {
        var gone = learned.Where(id => Reconstruction.SkillById(id)!.Slug == slug).ToHashSet();
        for (bool grew = true; grew;)
        {
            var more = learned.Where(id => !gone.Contains(id) && Reconstruction.SkillRequirements(Reconstruction.SkillById(id)!).Any(gone.Contains)).ToList();
            gone.UnionWith(more);
            grew = more.Count > 0;
        }
        return learned.Where(gone.Contains).ToList();
    }

    /// <summary>AddSkillPoints (93) is not a reconstructed grant: skill points follow level-ups on the
    /// server. Reconstructed profiles answer with their unchanged total.</summary>
    private byte[] HandleAddSkillPoints(ApiProtocol.ApiRequest req)
    {
        var player = profiles.Snapshot().Player;
        if (player is null) return BuildIntResponse(true, InitialSkillPoints + ReadIntParam(req, fallback: 0));
        return BuildIntResponse(false, player.SkillPoints);
    }

    /// ResolveRewardsResponse (Method 119, dump.cs 600035): [byte Success][List<Item> Items] where
    /// List<Item> = [int count][Item...]. Empty (no rewards) = [byte 1][int 0]. CRITICAL: the client polls
    /// ResolveRewards every ~7s as a POST-SYNC gate (RewardsModule); the 1-byte BooleanResponse catch-all
    /// under-ran the reader ("Tried to read 4 bytes, but only 0 available"), so the client retried forever,
    /// Game.ModulesInitialized never flipped true, and the bottom HUD never appeared. A valid empty reply
    /// lets the gate complete so the Map-state HUD shows.
    private static byte[] BuildResolveRewardsResponse()
    {
        var b = new ByteBuffer();
        b.WriteByte(1);  // Success
        b.WriteInt(0);   // Items list count (no pending rewards)
        return b.ToArray();
    }

    /// <summary>
    /// Exact 1.1.116 Factory.Deserialize (token 0x6004004, RVA 0x2481d74):
    /// Success, Locations, QuestNodeInstances, Exp, Gold, seven inventory dictionaries,
    /// Armors, Swords, then ExpiringQuestNodeInstances. Node TTL is not a node field.
    /// The synthetic location and successor match RPC60/115; all reward deltas stay zero.
    /// See the immediate-successor contract evidence and tests/results/successor-01.
    /// </summary>
    private byte[] BuildEndBehaviourGraphResponse(ApiProtocol.ApiRequest req)
    {
        var r = new ByteBuffer(req.Data);
        long instanceId = r.ReadLong();
        string outputName = r.ReadString();
        int count = r.ReadInt();
        if (count < 0 || count > 1024 || r.RemainingToRead != count * 8)
            throw new InvalidDataException("Invalid EndBehaviourGraph fact count.");
        var facts = new Dictionary<int, int>();
        for (int i = 0; i < count; i++) { int key = r.ReadInt(); if (!facts.TryAdd(key, r.ReadInt())) throw new InvalidDataException("Duplicate fact."); }
        log.LogInformation("  Method 57 graph save instanceId={InstanceId} outputName={OutputName} outputLength={OutputLength} facts={FactCount}",
            instanceId, SafeGraphOutputForLog(outputName), outputName.Length, count);
        // After "A Joint Venture" every graph output belongs to season 1 (unknown ones only save their facts).
        if (SeasonOne(profiles.Snapshot()) is not null)
            return StoryEndBehaviourGraph(instanceId, outputName, facts);
        // Every structurally valid graph still saves its facts. These two observed output labels
        // also advance the synthetic quest fixture; unknown labels do not change its stage.
        string? prologueStage = outputName switch
        {
            "thorstein" => LocalProfileStore.DeadHorseStage,
            "2ghouls_left" => LocalProfileStore.GriffinStage,
            _ => null,
        };
        Reconstruction.Reward? granted = null;
        LocalProfileStore.Profile snapshot;
        if (profiles.Snapshot().Player is null)
        {
            snapshot = prologueStage is null
                ? profiles.MergeFacts(facts, persistNoOp: false)
                : profiles.MergeFactsAndStage(facts, prologueStage, persistNoOp: false);
        }
        else
        {
            // Reconstructed profiles: tutorial stages, then the prologue stages; one-time rewards per output.
            string? nextStage = Reconstruction.NextStage(profiles.Snapshot().QuestStage, outputName) ?? prologueStage;
            string key = Reconstruction.RewardKey(outputName);
            // The quest endings on the Rewards page pay the active preset's amounts; the prologue's fights their own.
            var reward = world.Tuning.Rewards.For(RewardTables.PrologueKey + key)?.ToReward() ?? Reconstruction.RewardFor(outputName);
            string? reached = Reconstruction.CompletedStoryNode(outputName);
            snapshot = profiles.UpdatePlayer(facts, nextStage, player =>
            {
                bool marked = false;
                if (reached is not null && !(player.StoryDone ?? []).Contains(reached))
                {
                    player = player with { StoryDone = [.. player.StoryDone ?? [], reached] };
                    marked = true;
                }
                if (reward is null || player.Granted.Contains(key)) return marked ? player : null;
                granted = reward with { Exp = reward.Exp * (100 + Boost(player, Consumables.ExperienceScroll)) / 100 };
                player.Granted.Add(key);
                return Reconstruction.WithExp(GrantItems(player, reward.Items), granted.Exp, reward.Gold);
            });
            log.LogInformation("  Method 57 reward={Reward}", granted is null ? "none"
                : $"granted {granted.Exp} exp, {granted.Gold} orens, items {ItemList(granted.Items)}");
        }
        snapshot = CaughtUp(snapshot);
        log.LogInformation("  Method 57 synthetic quest stage={Stage}", snapshot.QuestStage ?? "legacy");
        var b = new ByteBuffer(); b.WriteByte(1);
        WriteStory(b, snapshot);
        // 1.1.116 Deserialize (0x2481d74): Exp and Gold are deltas (QuestEndRequestNode passes them to
        // PlayerData.AddXp/AddGold); then potions, bombs, oils, lures, senses potions, bestiary entries and
        // ingredients as [int pairCount][int id][int count], then the armour and sword id lists.
        b.WriteInt(granted?.Exp ?? 0);
        b.WriteInt(granted?.Gold ?? 0);
        WriteItemMap(b, granted?.Items.GetValueOrDefault(ItemKinds.Potions));
        WriteItemMap(b, granted?.Items.GetValueOrDefault(ItemKinds.Bombs));
        WriteItemMap(b, granted?.Items.GetValueOrDefault(ItemKinds.Oils));
        WriteItemMap(b, granted?.Items.GetValueOrDefault(ItemKinds.Lures));
        b.WriteInt(0); // senses potions
        // BestiaryEntries: the monsters of a story fight, once with its reward (Reconstruction.OutputKills).
        WriteItemMap(b, granted is null ? null : Reconstruction.OutputKills(outputName, snapshot.Facts));
        b.WriteInt(0); // ingredients
        WriteGear(b, granted?.Items);   // Armors, Swords
        WriteNodeTimers(b, snapshot);   // ExpiringQuestNodeInstances (after rewards in RPC57)
        return b.ToArray();
    }

    /// <summary>EndBehaviourGraph (57) after "A Joint Venture" (StoryEngine): saves the facts; for a season 1 node
    /// (by instance, or a journal button by output name) it starts or finishes the quest, records the output and,
    /// the first time the output is reached, grants its experience, gold and items and counts its monsters, and takes
    /// its price when the player has it (StoryEngine.PriceOf: Lothar's map, "map_bought"). The
    /// response has the same layout as for the prologue: the active nodes, then Exp and Gold (deltas the client
    /// adds; an endpoint output shows them in the quest-completed window), the item maps and BestiaryEntries.</summary>
    private byte[] StoryEndBehaviourGraph(long instanceId, string outputName, Dictionary<int, int> facts)
    {
        StoryEngine.Step? step = null;
        Reconstruction.Reward? granted = null;
        int paid = 0;
        var snapshot = profiles.UpdatePlayer(facts, null, player =>
        {
            var progress = player.Story ?? LocalProfileStore.StoryProgress.Empty;
            if (StoryEngine.Resolve(progress, instanceId, outputName) is not { } node) return null;
            step = StoryEngine.Advance(progress, node, outputName, StoryNow(progress));
            if (step is null) return null;
            // UpdatePlayer saves the facts after this change, so the ending's own facts join the client's.
            foreach (var (fact, value) in step.Facts) facts[fact] = value;
            player = player with { Story = step.Progress };
            if (!step.FirstTime) return player;
            if (StoryEngine.PriceOf(node, outputName) is int price && player.Gold >= price)
            {
                paid = price;
                player = player with { Gold = player.Gold - price };
            }
            foreach (var (monster, kills) in step.Output.Kills)
                player.Kills![monster] = player.Kills.GetValueOrDefault(monster) + kills;
            // A quest ending on the Rewards page pays the active preset's amounts; other outputs (fights, coin notices
            // a graph announces) the story's own.
            granted = world.Tuning.Rewards.For(RewardTables.KeyOf(step.Output))?.ToReward()
                      ?? new Reconstruction.Reward(step.Output.Exp, step.Output.Gold, step.Output.Items);
            granted = granted with { Exp = granted.Exp * (100 + Boost(player, Consumables.ExperienceScroll)) / 100 };
            return Reconstruction.WithExp(GrantItems(player, granted.Items), granted.Exp, granted.Gold);
        });
        if (step is not { FirstTime: true }) granted = null;
        log.LogInformation("  Method 57 story node={Node} output={Output} result={Result} reward={Reward}",
            step?.Node.Key ?? "unknown", SafeGraphOutputForLog(outputName),
            step is null ? "facts only" : (step.Output.Endpoint ? "quest finished" : "recorded") + (paid > 0 ? $", paid {paid}" : ""),
            granted is null ? "none" : $"granted {granted.Exp} exp, {granted.Gold} orens, items {ItemList(granted.Items)}");
        var b = new ByteBuffer(); b.WriteByte(1);
        WriteStory(b, snapshot);
        b.WriteInt(granted?.Exp ?? 0);
        b.WriteInt((granted?.Gold ?? 0) - paid);
        WriteItemMap(b, granted?.Items.GetValueOrDefault(ItemKinds.Potions));
        WriteItemMap(b, granted?.Items.GetValueOrDefault(ItemKinds.Bombs));
        WriteItemMap(b, granted?.Items.GetValueOrDefault(ItemKinds.Oils));
        WriteItemMap(b, granted?.Items.GetValueOrDefault(ItemKinds.Lures));
        b.WriteInt(0); // senses potions
        WriteItemMap(b, granted is null ? null : step!.Output.Kills);   // BestiaryEntries
        b.WriteInt(0); // ingredients
        WriteGear(b, granted?.Items);   // Armors, Swords
        WriteNodeTimers(b, snapshot);   // ExpiringQuestNodeInstances
        return b.ToArray();
    }

    /// <summary>Adds a reward's items: swords and armours join the equipment (GetEquipment 9), the rest the inventory.</summary>
    private static LocalProfileStore.PlayerState GrantItems(LocalProfileStore.PlayerState player,
        Dictionary<string, Dictionary<int, int>> items)
    {
        var gear = EquipmentOf(player);
        foreach (var (kind, map) in items)
        {
            if (kind == ItemKinds.Swords) { gear = gear with { Swords = [.. gear.Swords, .. map.Keys.Where(id => !gear.Swords.Contains(id))] }; continue; }
            if (kind == ItemKinds.Armors) { gear = gear with { Armors = [.. gear.Armors, .. map.Keys.Where(id => !gear.Armors.Contains(id))] }; continue; }
            if (!player.Items.TryGetValue(kind, out var owned)) player.Items[kind] = owned = new Dictionary<int, int>();
            foreach (var (id, count) in map) owned[id] = owned.GetValueOrDefault(id) + count;
        }
        return items.ContainsKey(ItemKinds.Swords) || items.ContainsKey(ItemKinds.Armors) ? player with { Equipment = gear } : player;
    }

    // The quest reply's armour and sword id lists, which the client adds to its storage.
    private static void WriteGear(ByteBuffer b, Dictionary<string, Dictionary<int, int>>? items)
    {
        foreach (string kind in new[] { ItemKinds.Armors, ItemKinds.Swords })
        {
            var ids = items?.GetValueOrDefault(kind)?.Keys.ToList() ?? new List<int>();
            b.WriteInt(ids.Count);
            foreach (int id in ids) b.WriteInt(id);
        }
    }

    private static string ItemList(Dictionary<string, Dictionary<int, int>> items) =>
        items.Count == 0 ? "none" : string.Join(", ", items.SelectMany(k => k.Value.Select(i => $"{k.Key} {i.Key} x{i.Value}")));

    /// <summary>The story clock: now, moved on by the local test endpoint's offset.</summary>
    private static long StoryNow(LocalProfileStore.StoryProgress progress) =>
        DateTimeOffset.UtcNow.ToUnixTimeSeconds() + progress.Clock;

    private static LocalProfileStore.EquipmentState EquipmentOf(LocalProfileStore.PlayerState player) =>
        player.Equipment ?? LocalProfileStore.EquipmentState.Starting;

    /// <summary>The equipped armour and sword.</summary>
    private static Reconstruction.Gear?[] Worn(LocalProfileStore.PlayerState player)
    {
        var gear = EquipmentOf(player);
        return new[] { Reconstruction.ArmorById(gear.Armor), Reconstruction.SwordById(gear.Sword) };
    }

    /// <summary>EquipArmor (11), EquipSteelSword (12), EquipSilverSword (13), EquipSword (55): IntRequest [int id];
    /// IntResponse [byte Result][int id]. Reconstructed profiles equip an owned item and keep it (GetEquipment 9);
    /// anything else is refused. Legacy profiles echo the id.</summary>
    private byte[] HandleEquip(ApiProtocol.ApiRequest req)
    {
        int id = ReadIntParam(req, fallback: 1);
        if (profiles.Snapshot().Player is null) return BuildIntResponse(true, id);
        bool armor = req.Method == M_EquipArmor, done = false;
        profiles.UpdatePlayer(new Dictionary<int, int>(), null, player =>
        {
            var gear = EquipmentOf(player);
            if (!(armor ? gear.Armors : gear.Swords).Contains(id)) return null;
            done = true;
            return player with { Equipment = armor ? gear with { Armor = id } : gear with { Sword = id } };
        });
        log.LogInformation("  Equip {Kind} id={Id} result={Result}", armor ? "armor" : "sword", id, done ? "equipped" : "refused");
        if (armor && done) lock (pushGate) pendingPushes.Add(M_GetPlayerModifiers);   // lasting potions follow the armor (LastingEffects)
        // Native OnEquipSwordResponse ignores Result: retain the saved selection on refusal.
        return BuildIntResponse(done, done ? id : CurrentEquipment(armor));
    }

    /// <summary>TrackQuest (72): IntRequest [int questId]; IntResponse [byte Result][int questId]. Season 1 keeps
    /// the tracked quest for GetFinishedSeasonQuests (70).</summary>
    private byte[] HandleTrackQuest(ApiProtocol.ApiRequest req)
    {
        int quest = ReadIntParam(req, fallback: 0);
        if (SeasonOne(profiles.Snapshot()) is { } story && story.Tracked != quest)
            profiles.UpdatePlayer(new Dictionary<int, int>(), null, player =>
                player with { Story = (player.Story ?? LocalProfileStore.StoryProgress.Empty) with { Tracked = quest } });
        return BuildIntResponse(true, quest);
    }

    /// <summary>
    /// Accepts exact pair-count or count-of-ints forms, bounded to 1024 pairs.
    /// This deliberate compatibility probe remains unverified against the old client serializer.
    /// </summary>
    private byte[] HandleSetFacts(ApiProtocol.ApiRequest req)
    {
        var r = new ByteBuffer(req.Data);
        int declared = r.ReadInt();
        if (r.RemainingToRead % 8 != 0 || r.RemainingToRead > 8192)
            throw new InvalidDataException("Invalid SetFacts pair payload.");
        int pairs = r.RemainingToRead / 8;
        // Upstream captures use count-of-ints; accept exact pair-count too while the old serializer is unverified.
        if (declared != pairs && declared != pairs * 2) throw new InvalidDataException("Invalid SetFacts count.");
        var facts = new Dictionary<int, int>();
        while (r.RemainingToRead > 0) { int key = r.ReadInt(); if (!facts.TryAdd(key, r.ReadInt())) throw new InvalidDataException("Duplicate fact."); }
        StoreFacts(facts);
        return ApiProtocol.Boolean(true);
    }

    /// GetFactsResponse (Method 58, dump.cs 598697) and GetAllFactsResponse (Method 59, dump.cs 598307)
    /// have the identical wire shape (single Dictionary<int,int> Facts field) — see WriteFactsDict.
    /// Serves the full persisted store; GetFactsRequest's RequestedFacts filter (dump.cs 602150) is
    /// ignored — a superset is safe, the handler merges it into the client-side fact database.
    private byte[] BuildGetFactsResponse()
    {
        var b = new ByteBuffer();
        WriteFactsDict(b);
        return b.ToArray();
    }
    /// No unverified error DTO is invented: an unsupported method is left unanswered (HandleApiAsync).
    private byte[] BuildCatchAllResponse(int method)
    {
        log.LogWarning("Unsupported RPC method={Method}; no verified response body", method);
        throw new NotSupportedException("Unsupported RPC.");
    }

    private byte[] BuildUseOilPotionsResponse(ApiProtocol.ApiRequest req)
    {
        // The 1.1.116 request has Oil and Potions fields and its response derives from
        // BooleanResponse. An empty pre-fight loadout serializes Oil as the unset sentinel -1
        // followed by an empty Potions list (count 0); this was observed on the 1.1.116 client.
        // Until item-use persistence is implemented, acknowledge only that form; never pretend
        // a selected item was consumed. Diagnostics classify fields without logging item IDs.
        if (profiles.Snapshot().Player is not null) return HandleUseOilPotions(req);
        if (req.Data.Length != 8) throw new InvalidDataException("Unsupported UseOilPotions payload shape.");
        var request = new ByteBuffer(req.Data);
        var oil = request.ReadInt();
        var potionCount = request.ReadInt();
        var oilClass = oil switch { -1 => "unset", 0 => "zero", > 0 => "selected", _ => "other-negative" };
        if (request.RemainingToRead != 0 || oil != -1 || potionCount != 0)
        {
            log.LogWarning("UseOilPotions refused: bytes={Bytes} oilClass={OilClass} potionListEmpty={PotionListEmpty}",
                req.Data.Length, oilClass, potionCount == 0);
            throw new NotSupportedException("UseOilPotions with selected consumables is not implemented.");
        }
        log.LogInformation("UseOilPotions acknowledged: oilClass={OilClass} potionListEmpty=true", oilClass);
        return ApiProtocol.Boolean(true);
    }

    /// <summary>Reconstructed UseOilPotions (89): [int Oil (-1 = none)][int potionCount][int potion…].
    /// Consumes one of each selected item when every one is owned; otherwise nothing changes and the
    /// BooleanResponse is false.</summary>
    private byte[] HandleUseOilPotions(ApiProtocol.ApiRequest req)
    {
        var r = new ByteBuffer(req.Data);
        int oil = r.ReadInt();
        int count = r.ReadInt();
        if (count < 0 || count > 16 || r.RemainingToRead != count * 4)
            throw new InvalidDataException("Unsupported UseOilPotions payload shape.");
        var potions = new List<int>();
        for (int i = 0; i < count; i++) potions.Add(r.ReadInt());
        var wanted = new List<(string Kind, int Id)>();
        if (oil != -1) wanted.Add((ItemKinds.Oils, oil));
        wanted.AddRange(potions.Select(potion => (ItemKinds.Potions, potion)));
        bool used = ConsumeItems(wanted, selectedPotions: potions);
        if (used) TakeLasting(potions, oil);
        log.LogInformation("UseOilPotions result={Result} oilSelected={Oil} potions={Count}", used ? "used" : "refused", oil != -1, count);
        return ApiProtocol.Boolean(used);
    }

    /// <summary>The lasting modifiers taken for the fight being prepared, and when (Unix seconds): the game has those from the
    /// preparation itself, so WritePlayerModifiers leaves them out until the fight ends or TakenWindowSeconds pass
    /// (AfterReplyAsync then gives them to the game).</summary>
    private sealed record TakenForFight(HashSet<int> Ids, long At);
    private TakenForFight? takenForFight;
    private int fightOrens;   // the last won fight's orens, until AfterReplyAsync tells hook.js
    private const int TakenWindowSeconds = 300;

    /// <summary>Tuning combat.lastingMinutes: the potions and oil a fight's preparation spent become lasting modifiers
    /// (LastingEffects); the game is sent its modifiers at once without them, so one they replace is gone for this fight.</summary>
    private void TakeLasting(IReadOnlyList<int> potions, int oil)
    {
        int minutes = (int)world.Tuning.Get(WorldTuning.LastingMinutes);
        if (minutes <= 0 || potions.Count == 0 && oil == -1 || profiles.Snapshot().Player is null) return;
        int now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        profiles.UpdatePlayer(new Dictionary<int, int>(), null, player => player with
        {
            Modifiers = LastingEffects.Taken(LiveModifiers(player, now), potions, oil, Economy.PotionCapacity(player), now, minutes),
        });
        Volatile.Write(ref takenForFight, new TakenForFight(
            potions.Select(p => LastingEffects.Base + p).Concat(oil == -1 ? [] : [LastingEffects.Base + oil]).ToHashSet(), now));
        lock (pushGate) pendingPushes.Add(M_GetPlayerModifiers);
        log.LogInformation("  Lasting for {Minutes} min: potions={Potions} oil={Oil}", minutes, potions.Count, oil != -1);
    }

    /// <summary>Consumes one of each listed item when every one is owned; otherwise nothing changes.</summary>
    private bool ConsumeItems(IReadOnlyList<(string Kind, int Id)> wanted,
        IReadOnlyList<(string Kind, int Id)>? mustOwn = null, IReadOnlyList<int>? selectedPotions = null)
    {
        if (wanted.Count == 0 && (mustOwn is null || mustOwn.Count == 0)) return true;
        bool used = false;
        profiles.UpdatePlayer(new Dictionary<int, int>(), null, player =>
        {
            if (selectedPotions is not null && !Economy.ValidPotionSelection(player, selectedPotions)) return null;
            foreach (var group in wanted.Concat(mustOwn ?? []).GroupBy(item => item))
                if (!player.Items.TryGetValue(group.Key.Kind, out var owned) || owned.GetValueOrDefault(group.Key.Id) < group.Count())
                    return null;
            used = true;
            if (wanted.Count == 0) return null;
            foreach (var (kind, id) in wanted)
            {
                var owned = player.Items[kind];
                owned[id]--;
                if (owned[id] == 0) owned.Remove(id);
            }
            return player;
        }, new TaskEngine.Action(89));
        return used;
    }

    /// <summary>ClaimMonsterKnowledgeReward (65): request [int MonsterId]; response (Factory.Deserialize
    /// 0x247D948) [byte Success][int MonsterId][int SkillPoints], the points being added by the client. A
    /// reconstructed profile claims its next reached tier (Reconstruction.KnowledgeTier) once; otherwise, and for
    /// legacy profiles, Success is false with no points.</summary>
    private byte[] HandleClaimMonsterKnowledgeReward(ApiProtocol.ApiRequest req)
    {
        var r = new ByteBuffer(req.Data);
        int monsterId = r.ReadInt();
        if (r.RemainingToRead != 0) throw new InvalidDataException("Unsupported ClaimMonsterKnowledgeReward payload shape.");
        int points = 0;
        var facts = profiles.Snapshot().Facts;
        if (profiles.Snapshot().Player is not null)
            profiles.UpdatePlayer(new Dictionary<int, int>(), null, player =>
            {
                int reached = Reconstruction.KnowledgeTier(monsterId, Reconstruction.AllKills(player, facts).GetValueOrDefault(monsterId));
                var claimed = new Dictionary<int, int>(player.KnowledgeClaimed ?? new Dictionary<int, int>());
                if (claimed.GetValueOrDefault(monsterId) >= reached) return null;
                claimed[monsterId] = claimed.GetValueOrDefault(monsterId) + 1;
                points = Reconstruction.KnowledgeTierSkillPoints;
                return player with { KnowledgeClaimed = claimed, SkillPoints = player.SkillPoints + points };
            });
        log.LogInformation("ClaimMonsterKnowledgeReward result={Result}", points > 0 ? "claimed" : "refused");
        var b = new ByteBuffer();
        b.WriteByte(points > 0 ? (byte)1 : (byte)0);
        // Both native subscribers ignore Success; an unresolved monster must accompany zero points.
        b.WriteInt(points > 0 ? monsterId : -1);
        b.WriteInt(points);
        return b.ToArray();
    }

    /// <summary>BuyAutoEquipItems (98), the combat preparation's "buy recommended items": the request has the
    /// PrepareToCombat shape and the response is a BooleanResponse. Reconstructed profiles pay the unit prices of
    /// auto_equip_items_prices (Economy.UnitPrices) and get one of each item; without enough gold, or on a legacy
    /// profile, nothing changes and the answer is false.</summary>
    private byte[] HandleBuyAutoEquipItems(ApiProtocol.ApiRequest req)
    {
        var (bombs, potions, oil) = ReadLoadout(new ByteBuffer(req.Data));
        var wanted = new List<(int Type, int Item)>();
        if (oil != -1) wanted.Add((Economy.TypeOil, oil));
        wanted.AddRange(bombs.Select(bomb => (Economy.TypeBomb, bomb)));
        wanted.AddRange(potions.Select(potion => (Economy.TypePotion, potion)));
        var prices = Economy.UnitPrices().ToDictionary(p => (p.Type, p.Item), p => p.Price);
        bool bought = false;
        if (profiles.Snapshot().Player is not null && wanted.Count > 0 && wanted.All(prices.ContainsKey))
        {
            int cost = wanted.Sum(w => prices[w]);
            profiles.UpdatePlayer(new Dictionary<int, int>(), null, player =>
            {
                if (player.Gold < cost || !Economy.ValidPotionSelection(player, potions) ||
                    SocialPolicy.Occupied(player) + wanted.Count > Economy.BagSize(player)) return null;
                AddItems(player, wanted.Select(w => (Economy.KindOf(w.Type)!, w.Item, 1)));
                bought = true;
                return player with { Gold = player.Gold - cost };
            });
        }
        log.LogInformation("BuyAutoEquipItems result={Result} oilSelected={Oil} bombs={Bombs} potions={Potions}",
            bought ? "bought" : "refused", oil != -1, bombs.Count, potions.Count);
        return ApiProtocol.Boolean(bought);
    }

    /// <summary>Adds items to a detached player state (Items by kind).</summary>
    private static void AddItems(LocalProfileStore.PlayerState player, IEnumerable<(string Kind, int Id, int Count)> items)
    {
        foreach (var (kind, id, count) in items)
        {
            if (!player.Items.TryGetValue(kind, out var owned)) player.Items[kind] = owned = new Dictionary<int, int>();
            owned[id] = owned.GetValueOrDefault(id) + count;
        }
    }

    /// <summary>BuyShopBundle (75): request [int bundleId][long nonce] (OrenTransactionProcessor sends a random
    /// long); response [byte Result][int BundleId][int OrensAmount] (Factory 0x247CA18). The client checks
    /// Result and BundleId and then refreshes the player's data. Reconstructed profiles pay the bundle's gold
    /// price (daily deals discounted) and get its items, stations and bags (Economy.BagSize), or nothing when its
    /// items do not fit in the bag; OrensAmount is the gold left.</summary>
    private byte[] HandleBuyShopBundle(ApiProtocol.ApiRequest req)
    {
        if (req.Data.Length != 12) throw new InvalidDataException("Invalid BuyShopBundle payload.");
        var r = new ByteBuffer(req.Data);
        int bundleId = r.ReadInt();
        long transaction = r.ReadLong();
        bool bought = false;
        int gold = profiles.Snapshot().Player?.Gold ?? 0;
        string outcome = "refused";
        // Oren packs are bought with real money only (76), never with orens.
        if (Economy.BundleById(bundleId) is { InAppPrice: null } bundle && Economy.Offered(bundle) && profiles.Snapshot().Player is not null)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            int price = Economy.PriceOf(bundle, now);
            profiles.UpdatePlayer(new Dictionary<int, int>(), null, player =>
            {
                gold = player.Gold;
                // The ledger settles a transaction once, across retries, reconnections and restarts: a known nonce
                // answers its first outcome, a nonce seen with another bundle is refused, and neither pays again.
                if (player.Transactions?.GetValueOrDefault(transaction) is { } known)
                {
                    bought = known.Bundle == bundleId && known.Bought;
                    outcome = known.Bundle == bundleId ? "replayed" : "nonce-reused";
                    return null;
                }
                LocalProfileStore.PlayerState Declined() => player with { Transactions = Record(player, transaction, bundleId, false, now) };
                if (player.Gold < price || (bundle.OneTime && Economy.BoughtBundles(player, now).Contains(bundleId))) return Declined();
                // what fits in the bag, counted as the client's CanBuyThisShopItem counts it
                int space = bundle.Items.Where(i => Economy.KindOf(i.Type) is not null).Sum(i => i.Amount);
                if (space > 0 && SocialPolicy.Occupied(player) + space > Economy.BagSize(player)) return Declined();
                var brewers = EnsureBrewers(player).ToList();
                var gear = EquipmentOf(player);
                if (bundle.Items.Any(i => (i.Type == Economy.TypeArmor && gear.Armors.Contains(i.Item)) ||
                                          (i.Type == Economy.TypeSword && gear.Swords.Contains(i.Item))))
                    return Declined();   // equipment is owned once
                foreach (var (type, item, amount) in bundle.Items)
                {
                    if (type == Economy.TypeArmor) gear = gear with { Armors = [.. gear.Armors, item] };
                    else if (type == Economy.TypeSword) gear = gear with { Swords = [.. gear.Swords, item] };
                    else if (type == Economy.TypeBrewer && Economy.Brewers.FirstOrDefault(b => b.Id == item) is { } kind)
                        for (int i = 0; i < amount; i++)
                            brewers.Add(new LocalProfileStore.BrewerState(brewers.Max(b => b.InstanceId) + 1, kind.Id, kind.Uses, Idle, 0));
                    else if (Economy.KindOf(type) is { } itemKind)
                        AddItems(player, new[] { (itemKind, item, amount) });
                }
                bought = true;
                outcome = "bought";
                gold = player.Gold - price;
                return player with
                {
                    Gold = gold, Brewers = brewers, Equipment = gear,
                    OneTimeBundles = bundle.OneTime && !bundle.Weekly ? [.. player.OneTimeBundles ?? [], bundleId] : player.OneTimeBundles,
                    WeeklyBundles = bundle.Weekly ? new(player.WeeklyBundles ?? []) { [bundleId] = Economy.WeekOf(now) } : player.WeeklyBundles,
                    Transactions = Record(player, transaction, bundleId, true, now),
                };
            });
        }
        log.LogInformation("BuyShopBundle bundle={Bundle} result={Result}", bundleId, outcome);
        var b = new ByteBuffer();
        b.WriteByte(bought ? (byte)1 : (byte)0);
        b.WriteInt(bundleId);
        b.WriteInt(gold);
        return b.ToArray();
    }

    /// <summary>BuyShopInAppBundle (76), the purchase of an oren pack with the store's receipt
    /// (ValidateReceiptStep.ValidateReceiptOnServer 0x18AD550; BuyShopInAppBundleRequest.Serialize 0x19352F0): [int
    /// BundleId][int n][n bytes ShopName][int n][n bytes Receipt][long Timestamp][int n][n bytes IsoCurrencyCode][int
    /// Quantity][int Price]. Response BuyShopInAppBundleResponse, an IntIntResponse [byte Result][int BundleId][int
    /// OrensAmount]: OnBuyShopInAppBundleResponse (0x18ADC74) succeeds when the result is true and the bundle id is
    /// the one bought, then synchronizes the inventory; a false result shows the failure window. A LAB client buys
    /// through the client's fake store, so the purchase is free: the server grants the pack's orens, once per
    /// Timestamp (the transaction ledger), and refuses anything that is not an oren pack. The receipt is neither kept
    /// nor logged.</summary>
    private byte[] HandleBuyShopInAppBundle(ApiProtocol.ApiRequest req)
    {
        var r = new ByteBuffer(req.Data);
        int bundleId = r.ReadInt();
        foreach (int limit in new[] { 64, 64 * 1024 })
        {
            int length = r.ReadInt();
            if (length < 0 || length > limit) throw new InvalidDataException("Invalid BuyShopInAppBundle field.");
            r.ReadBytes(length);   // shop name, then the receipt
        }
        long transaction = r.ReadLong();
        int currency = r.ReadInt();
        if (currency < 0 || currency > 16) throw new InvalidDataException("Invalid BuyShopInAppBundle currency.");
        r.ReadBytes(currency);
        r.ReadInt(); r.ReadInt();  // quantity and price: one pack is granted whatever they say
        if (r.RemainingToRead != 0) throw new InvalidDataException("Invalid BuyShopInAppBundle payload.");
        bool granted = false;
        string outcome = "refused";
        int gold = profiles.Snapshot().Player?.Gold ?? 0;
        if (Economy.OrenPackOf(bundleId) is { } pack && profiles.Snapshot().Player is not null &&
            WorldTuning.Current.On(WorldTuning.ShopOrenPacks))
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            profiles.UpdatePlayer(new Dictionary<int, int>(), null, player =>
            {
                gold = player.Gold;
                if (player.Transactions?.GetValueOrDefault(transaction) is { } known)
                {
                    granted = known.Bundle == bundleId && known.Bought;
                    outcome = known.Bundle == bundleId ? "replayed" : "nonce-reused";
                    return null;
                }
                granted = true;
                outcome = "granted";
                gold = player.Gold + pack.Orens;
                return player with { Gold = gold, Transactions = Record(player, transaction, bundleId, true, now) };
            });
        }
        log.LogInformation("BuyShopInAppBundle bundle={Bundle} result={Result}", bundleId, outcome);
        var b = new ByteBuffer();
        b.WriteByte(granted ? (byte)1 : (byte)0);
        b.WriteInt(bundleId);
        b.WriteInt(gold);
        return b.ToArray();
    }

    /// <summary>WorkingRecipe of an idle station: the client crafts while WorkingRecipe >= 0
    /// (BrewerInstance.IsCrafting) and looks that recipe up, so an idle station sends -1.</summary>
    private const int Idle = -1;

    /// <summary>The profile's transaction ledger with one more outcome, trimmed to the newest TransactionLimit.</summary>
    private static Dictionary<long, LocalProfileStore.TransactionRecord> Record(LocalProfileStore.PlayerState player,
        long transaction, int bundle, bool bought, long now)
    {
        var ledger = new Dictionary<long, LocalProfileStore.TransactionRecord>(player.Transactions ?? new())
            { [transaction] = new(bundle, bought, now) };
        return ledger.Count <= LocalProfileStore.TransactionLimit ? ledger
            : ledger.OrderByDescending(pair => pair.Value.At).Take(LocalProfileStore.TransactionLimit)
                .ToDictionary(pair => pair.Key, pair => pair.Value);
    }

    /// <summary>GetTransactionStatus (80): request [int][long transaction] (IntLongRequest), response IntResponse
    /// [byte Result][int status] with GetTransactionStatusResponse TRANSACTION_NOT_FOUND 1, INVALID 2, SUCCESS 3.
    /// OrenTransactionProcessor asks before buying: not found sends BuyShopBundle, success completes the
    /// purchase without buying again. The answer comes from the profile's transaction ledger.</summary>
    private byte[] HandleGetTransactionStatus(ApiProtocol.ApiRequest req)
    {
        if (req.Data.Length != 12) throw new InvalidDataException("Invalid GetTransactionStatus payload.");
        var r = new ByteBuffer(req.Data);
        r.ReadInt();
        long transaction = r.ReadLong();
        // Only a bought bundle counts as completed; a declined nonce is "not found", so the client asks
        // BuyShopBundle again and the ledger repeats the refusal without charging.
        bool done = profiles.Snapshot().Player?.Transactions?.GetValueOrDefault(transaction) is { Bought: true };
        return BuildIntResponse(true, done ? 3 : 1);
    }

    /// <summary>The player's stations, with the unlimited basic station always first. Stations saved with the old
    /// type ids 1201-1203 come back as the client's 1-3.</summary>
    private static List<LocalProfileStore.BrewerState> EnsureBrewers(LocalProfileStore.PlayerState player)
    {
        var brewers = player.Brewers?.Select(b => b.Type > 1200 ? b with { Type = b.Type - 1200 } : b).ToList()
            ?? new List<LocalProfileStore.BrewerState>();
        if (!brewers.Any(b => b.InstanceId == Economy.BasicBrewerInstance))
            brewers.Insert(0, new LocalProfileStore.BrewerState(Economy.BasicBrewerInstance, Economy.BasicBrewer.Id, -1, Idle, 0));
        // The season journal's trinket: a second unlimited station while trinket bonuses are on (an idle one goes when off).
        if (TrinketBuffs.Station(player))
        {
            if (!brewers.Any(b => b.InstanceId == TrinketBuffs.StationInstance))
                brewers.Insert(1, new LocalProfileStore.BrewerState(TrinketBuffs.StationInstance, Economy.BasicBrewer.Id, -1, Idle, 0));
        }
        else brewers.RemoveAll(b => b.InstanceId == TrinketBuffs.StationInstance && b.WorkingRecipe == Idle);
        return brewers;
    }

    /// <summary>GetKnownRecipes (6): [int count]{[int itemType][int n]{[int recipeId]}} (Factory.ReadHashSet
    /// 0x1E7C10C). Base alchemy skills and potion-specific recipe skills determine knowledge.</summary>
    private static byte[] BuildKnownRecipes(LocalProfileStore.PlayerState player)
    {
        var b = new ByteBuffer();
        var byType = Economy.Recipes.Where(recipe => Economy.KnowsRecipe(player, recipe))
            .GroupBy(r => r.ItemType).OrderBy(g => g.Key).ToList();
        b.WriteInt(byType.Count);
        foreach (var group in byType)
        {
            b.WriteInt(group.Key);
            b.WriteInt(group.Count());
            foreach (var recipe in group) b.WriteInt(recipe.Id);
        }
        return b.ToArray();
    }

    /// <summary>GetBrewers (69): [byte Success][int n]{[long InstanceId][int Type][int UsesLeft][int WorkingRecipe]
    /// [int FinishTime]} (Factory 0x24850D0, Brewer ctor order); WorkingRecipe -1 when idle.</summary>
    private byte[] BuildGetBrewers()
    {
        var player = profiles.Snapshot().Player;
        var brewers = player is null ? new List<LocalProfileStore.BrewerState>() : EnsureBrewers(player);
        var b = new ByteBuffer();
        b.WriteByte(1);
        b.WriteInt(brewers.Count);
        foreach (var brewer in brewers) WriteBrewer(b, brewer);
        return b.ToArray();
    }

    private static void WriteBrewer(ByteBuffer b, LocalProfileStore.BrewerState brewer)
    {
        b.WriteLong(brewer.InstanceId); b.WriteInt(brewer.Type); b.WriteInt(brewer.UsesLeft);
        b.WriteInt(brewer.WorkingRecipe); b.WriteInt(brewer.FinishTime);
    }

    /// <summary>GetCraftingQueue (44): [int n]{[int RecipeId][int Count][int StartTime][int EndTime]}; crafting
    /// runs on the stations (Brewer.WorkingRecipe), so the queue is empty.</summary>
    private static byte[] BuildGetCraftingQueue() => new byte[4];

    /// <summary>CraftItem (4): request [long BrewerInstanceId][int RecipeId][int ItemType]; response [byte Success]
    /// [long BrewerInstanceId][int UsesLeft][int WorkingRecipe][int FinishTime] (Factory 0x247F034). An idle
    /// station takes a known formula when every ingredient is owned; the ingredients are used up, a limited
    /// station loses a use, and the item is ready after the formula's time times the station's factor.</summary>
    private byte[] HandleCraftItem(ApiProtocol.ApiRequest req)
    {
        var r = new ByteBuffer(req.Data);
        long instance = r.ReadLong();
        int recipeId = r.ReadInt();
        int itemType = r.ReadInt();
        if (r.RemainingToRead != 0) throw new InvalidDataException("Unsupported CraftItem payload shape.");
        LocalProfileStore.BrewerState? result = null;
        bool crafted = false;
        if (profiles.Snapshot().Player is not null)
            profiles.UpdatePlayer(new Dictionary<int, int>(), null, player =>
            {
                var brewers = EnsureBrewers(player);
                int index = brewers.FindIndex(x => x.InstanceId == instance);
                if (index < 0) return null;
                result = brewers[index];
                var recipe = Economy.Recipes.FirstOrDefault(x => x.Id == recipeId && x.ItemType == itemType);
                if (recipe is not null) recipe = Economy.ApplyPolicy(recipe, skillBalance);
                var kind = Economy.Brewers.FirstOrDefault(x => x.Id == result.Type);
                if (recipe is null || kind is null || result.WorkingRecipe != Idle || result.UsesLeft == 0 ||
                    !Economy.KnowsRecipe(player, recipe)) return null;
                var owned = player.Items.GetValueOrDefault(ItemKinds.Ingredients) ?? new Dictionary<int, int>();
                if (recipe.Ingredients.Any(n => owned.GetValueOrDefault(n.Ingredient) < n.Amount)) return null;
                foreach (var (ingredient, amount) in recipe.Ingredients)
                {
                    owned[ingredient] -= amount;
                    if (owned[ingredient] == 0) owned.Remove(ingredient);
                }
                int finish = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds() + Economy.CraftingSeconds(recipe, kind);
                result = result with
                {
                    WorkingRecipe = recipe.Id, FinishTime = finish,
                    OutputCount = skillBalance.CraftOutputCount(player, recipe),
                    UsesLeft = result.UsesLeft > 0 ? result.UsesLeft - 1 : result.UsesLeft,
                };
                brewers[index] = result;
                crafted = true;
                return player with { Brewers = brewers };
            });
        log.LogInformation("CraftItem recipe={Recipe} result={Result}", recipeId, crafted ? "started" : "refused");
        var b = new ByteBuffer();
        b.WriteByte(crafted ? (byte)1 : (byte)0);
        b.WriteLong(instance);
        b.WriteInt(result?.UsesLeft ?? 0);
        b.WriteInt(result?.WorkingRecipe ?? 0);
        b.WriteInt(result?.FinishTime ?? 0);
        return b.ToArray();
    }

    /// <summary>ClaimRecipe (68): request [long BrewerInstanceId]; response [byte Success][long BrewerInstanceId]
    /// [int n]{[int Type][int ItemId]} (Factory 0x247DCE4), one entry per item. A finished station hands over
    /// its saved output quantity; a limited station with no uses left is used up.</summary>
    private byte[] HandleClaimRecipe(ApiProtocol.ApiRequest req)
    {
        long instance = new ByteBuffer(req.Data).ReadLong();
        var items = new List<(int Type, int Item)>();
        if (profiles.Snapshot().Player is not null)
            profiles.UpdatePlayer(new Dictionary<int, int>(), null, player =>
            {
                var brewers = EnsureBrewers(player);
                int index = brewers.FindIndex(x => x.InstanceId == instance);
                if (index < 0) return null;
                var brewer = brewers[index];
                var recipe = Economy.Recipes.FirstOrDefault(x => x.Id == brewer.WorkingRecipe);
                if (recipe is null || DateTimeOffset.UtcNow.ToUnixTimeSeconds() < brewer.FinishTime) return null;
                if (brewer.OutputCount is < 1 or > 2) return null;
                AddItems(player, new[] { (Economy.KindOf(recipe.ItemType)!, recipe.Output, brewer.OutputCount) });
                for (int i = 0; i < brewer.OutputCount; i++) items.Add((recipe.ItemType, recipe.Output));
                if (brewer.UsesLeft == 0) brewers.RemoveAt(index);
                else brewers[index] = brewer with { WorkingRecipe = Idle, FinishTime = 0, OutputCount = 1 };
                return player with { Brewers = brewers };
            }, new TaskEngine.Action(68));
        log.LogInformation("ClaimRecipe result={Result}", items.Count > 0 ? "claimed" : "refused");
        var b = new ByteBuffer();
        b.WriteByte(items.Count > 0 ? (byte)1 : (byte)0);
        b.WriteLong(instance);
        b.WriteInt(items.Count);
        foreach (var (type, item) in items) { b.WriteInt(type); b.WriteInt(item); }
        return b.ToArray();
    }

    /// <summary>CancelCrafting (45): request [long BrewerInstanceId]; BooleanResponse. The work stops and its
    /// ingredients are lost (UI/PANELS/ALCHEMY/BREWING_CANCEL_DESCRIPTION_TEXT); a used-up station goes.</summary>
    private byte[] HandleCancelCrafting(ApiProtocol.ApiRequest req)
    {
        long instance = new ByteBuffer(req.Data).ReadLong();
        bool cancelled = false;
        if (profiles.Snapshot().Player is not null)
            profiles.UpdatePlayer(new Dictionary<int, int>(), null, player =>
            {
                var brewers = EnsureBrewers(player);
                int index = brewers.FindIndex(x => x.InstanceId == instance && x.WorkingRecipe != Idle);
                if (index < 0) return null;
                if (brewers[index].UsesLeft == 0) brewers.RemoveAt(index);
                else brewers[index] = brewers[index] with { WorkingRecipe = Idle, FinishTime = 0, OutputCount = 1 };
                cancelled = true;
                return player with { Brewers = brewers };
            });
        return ApiProtocol.Boolean(cancelled);
    }

    /// <summary>UseSenses (42): request [int potionId][int n][long sensed…]; response [byte Success]. The senses
    /// view is free; a senses potion (Falcon) is used up when one is owned.</summary>
    private byte[] HandleUseSenses(ApiProtocol.ApiRequest req)
    {
        var r = new ByteBuffer(req.Data);
        int potion = r.ReadInt();
        int count = r.ReadInt();
        if (count < 0 || count > 256 || r.RemainingToRead != count * 8) throw new InvalidDataException("Invalid UseSenses payload.");
        var sensed = new List<long>();
        for (int i = 0; i < count; i++) sensed.Add(r.ReadLong());
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        bool ok = true;
        if (profiles.Snapshot().Player is not null)
        {
            // A potion that would reveal nothing new is not spent (the client removes it only on success).
            ok = potion <= 0 || (sensed.Count > 0 && ConsumeItems(new[] { (ItemKinds.SensesPotions, potion) }));
            if (ok && sensed.Count > 0)
            {
                Dictionary<long, long> ends;
                lock (worldGate) ends = sensed.ToDictionary(id => id, id => worldSpawns.TryGetValue(id, out var spawn)
                    ? spawn.SpawnTimeMs / 1000 + spawn.Ttl : now + WorldSpawns.LifetimeSeconds);
                profiles.UpdatePlayer(new Dictionary<int, int>(), null, player =>
                {
                    var kept = (player.Sensed ?? new Dictionary<long, long>()).Where(s => s.Value > now)
                        .ToDictionary(s => s.Key, s => s.Value);
                    foreach (var (id, end) in ends) kept[id] = end;
                    return player with { Sensed = kept };
                });
            }
        }
        else if (potion > 0) ok = false;
        log.LogInformation("UseSenses potion={Potion} sensed={Count} result={Result}", potion > 0, sensed.Count, ok);
        return ApiProtocol.Boolean(ok);
    }

    /// <summary>PrepareToCombat (10), sent by

    /// <summary>PrepareToCombatAbstractRequest.Serialize (0x2477798): [int bombCount][int bomb…]
    /// [int potionCount][int potion…][int Oil (-1 = none)].</summary>
    private static (List<int> Bombs, List<int> Potions, int Oil) ReadLoadout(ByteBuffer r)
    {
        List<int> ReadList()
        {
            int n = r.ReadInt();
            if (n < 0 || n > 16 || r.RemainingToRead < n * 4) throw new InvalidDataException("Invalid loadout list.");
            var list = new List<int>();
            for (int i = 0; i < n; i++) list.Add(r.ReadInt());
            return list;
        }
        var bombs = ReadList();
        var potions = ReadList();
        int oil = r.ReadInt();
        if (r.RemainingToRead != 0) throw new InvalidDataException("Unsupported loadout payload shape.");
        return (bombs, potions, oil);
    }

    /// <summary>PrepareToCombat (10), sent by a story combat preparation that does not send the standard
    /// request (FightEquipmentNode SendStandardServerRequest = 0, e.g. the wraiths of "A Joint Venture").
    /// Request (PrepareToCombatAbstractRequest.Serialize 0x2477798): [int bombCount][int bomb…]
    /// [int potionCount][int potion…][int Oil (-1 = none)]. Response (Factory.Deserialize 0x1E77CB0):
    /// [byte Success]. Reconstructed profiles spend the selected oil and potions when everything selected is
    /// owned; a selected bomb is only checked, because the fight takes it with its inventory quantity
    /// (BehaviourGraphModule.PreNestGraphEnded 0x17E828C: PlayerStorage&lt;Bomb&gt;.TryGetQuantity into an
    /// InventorableFightEquipment) and bombs are spent when thrown (ThrowBomb 39, or BombsUsed in EndNestCombat 53).
    /// Legacy profiles accept only an empty loadout.</summary>
    private byte[] HandlePrepareToCombat(ApiProtocol.ApiRequest req)
    {
        var (bombs, potions, oil) = ReadLoadout(new ByteBuffer(req.Data));
        var wanted = new List<(string Kind, int Id)>();
        if (oil != -1) wanted.Add((ItemKinds.Oils, oil));
        wanted.AddRange(potions.Select(potion => (ItemKinds.Potions, potion)));
        var selectedBombs = bombs.Select(bomb => (ItemKinds.Bombs, bomb)).ToList();
        bool ok = profiles.Snapshot().Player is not null ? ConsumeItems(wanted, selectedBombs, potions)
            : wanted.Count == 0 && selectedBombs.Count == 0;
        if (ok) TakeLasting(potions, oil);
        if (!ok && profiles.Snapshot().Player is null)
            throw new NotSupportedException("PrepareToCombat with selected consumables is not implemented for legacy profiles.");
        log.LogInformation("PrepareToCombat result={Result} oilSelected={Oil} bombs={Bombs} potions={Potions}",
            ok ? "used" : "refused", oil != -1, bombs.Count, potions.Count);
        var b = new ByteBuffer(); b.WriteByte(ok ? (byte)1 : (byte)0);
        return b.ToArray();
    }

    private byte[] BuildActiveQuestNodeInstances(LocalProfileStore.Profile? snapshot = null)
    {
        snapshot ??= CaughtUp(profiles.Snapshot());
        var b = new ByteBuffer();
        WriteStory(b, snapshot);
        WriteNodeTimers(b, snapshot);   // ExpiringQuestNodeInstances (immediately after nodes in RPC60)
        return b.ToArray();
    }

    /// <summary>The quest locations and nodes of RPC 60 and 57: the several nodes of "A Joint Venture" on
    /// their own places, otherwise the single node of the stage.</summary>
    private void WriteStory(ByteBuffer b, LocalProfileStore.Profile snapshot)
    {
        if (SeasonOne(snapshot) is { } story)
        {
            // Map nodes of started quests on their places (each copy on its own); queued nodes on the fixture place
            // beside the player (CloseFollow), where the client's FireQueuedGraph (0x17E89D0) finds the nearest
            // quest POI with the queued node id once the queuing graph ends; Collecting nodes there too, which the
            // client itself shows beside the player after 200 m of walking (CollectingQuestPoi.OnUpdate 0x19091D0).
            var shown = StoryEngine.Active(story, snapshot.Facts, StoryNow(story)).ToList();
            var placed = StoryView(shown.Where(n => !n.BesidePlayer));
            WriteQuestLocations(b, placed.Select(item => item.Place).DistinctBy(place => place.Id).ToList());
            var beside = shown.Where(n => n.BesidePlayer).ToList();
            b.WriteInt(placed.Count + beside.Count);
            foreach (var (node, place, copy) in placed)
                WriteStoryNode(b, node, node.Instance + copy, place.Id, node.Display);
            foreach (var node in beside)
                WriteStoryNode(b, node, node.Instance, TutPlaceId, BesideDisplay(node));
            return;
        }
        if (JointVentureView(snapshot) is { } view)
        {
            WriteQuestLocations(b, view.Select(item => item.Place).ToList());
            b.WriteInt(view.Count);
            foreach (var (node, place) in view)
            {
                b.WriteLong(node.InstanceId);
                b.WriteInt(node.NodeId); b.WriteString(place.Id);
                b.WriteString(node.PoiSettings);
                b.WriteString(node.Graph);
                b.WriteInt(Reconstruction.DisplayNormal);
            }
            return;
        }
        var single = StoryPlaceFor(snapshot);
        WriteQuestLocations(b, single is null ? [] : [single]);
        WriteQuestNodes(b, snapshot, single);
    }

    /// <summary>Season 1 progress of a reconstructed profile once "A Joint Venture" is over; null before that.</summary>
    private static LocalProfileStore.StoryProgress? SeasonOne(LocalProfileStore.Profile snapshot) =>
        snapshot.Player is { } player && snapshot.QuestStage == LocalProfileStore.JvDoneStage
            ? player.Story ?? LocalProfileStore.StoryProgress.Empty : null;

    /// <summary>ExpiringQuestNodeInstances, after a reply's nodes (Dictionary&lt;long, int&gt;: [int n] and n × [long instance][int
    /// unix seconds]): StoryModule.UpdateTTL (0x19A6814) gives each node of the reply its time to fire, which an Auto node
    /// (AutoQuestPoi.OnUpdate 0x19085B4) compares with the phone's own clock and then starts its graph. Each active Auto node
    /// fires when its timer's effect ends: the saved modifier's expiry (AddPlayerModifier, sent by the graph that lit the
    /// candle), or the graph's own time from now while the server has not saved it.</summary>
    private void WriteNodeTimers(ByteBuffer b, LocalProfileStore.Profile snapshot)
    {
        var timed = SeasonOne(snapshot) is { } story
            ? StoryEngine.Active(story, snapshot.Facts, StoryNow(story)).Where(n => n.Timer is [_, _]).ToList() : [];
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        b.WriteInt(timed.Count);
        foreach (var node in timed)
        {
            var saved = snapshot.Player?.Modifiers?.LastOrDefault(m => m.Id == node.Timer![0]);
            b.WriteLong(node.Instance);
            b.WriteInt(saved is { Expire: > 0 } ? saved.Expire : checked((int)(now + node.Timer![1])));
        }
    }

    /// <summary>The display of a node beside the player: queued ones follow it (CloseFollow), the others keep their own.</summary>
    private static int BesideDisplay(StoryEngine.Node node) => node.Queued ? Reconstruction.DisplayCloseFollow : node.Display;

    /// <summary>QuestNodeInstance (0x1934B40): [long InstanceId][int QuestNodeId][string PlaceId][string SettingsPath]
    /// [string BehaviourGraphName][int DisplayMode].</summary>
    private static void WriteStoryNode(ByteBuffer b, StoryEngine.Node node, long instance, string placeId, int display)
    {
        b.WriteLong(instance);
        b.WriteInt(node.Id); b.WriteString(placeId);
        b.WriteString(node.Poi);
        b.WriteString(node.Graph);
        b.WriteInt(display);
    }

    /// <summary>Season 1 nodes with their places, chosen once and kept (StoryEngine.Node: a band around the loaded
    /// area, near another node, or another node's place), one entry per copy. A node without a place yet is left
    /// out until an area is loaded.</summary>
    private List<(StoryEngine.Node Node, LocalProfileStore.StoryPlace Place, int Copy)> StoryView(IEnumerable<StoryEngine.Node> nodes)
    {
        var view = new List<(StoryEngine.Node, LocalProfileStore.StoryPlace, int)>();
        foreach (var node in nodes)
            for (int copy = 0; copy < Math.Max(1, node.Copies); copy++)
            {
                if (StoryPlaceOf(node, copy) is { } place) view.Add((node, place, copy));
                else log.LogWarning("  Story node {Node} has no place yet (no area loaded)", node.Key);
            }
        return view;
    }

    private static string StoryPlaceKey(StoryEngine.Node node, int copy) => copy == 0 ? node.Key : $"{node.Key}#{copy}";

    private LocalProfileStore.StoryPlace? StoryPlaceOf(StoryEngine.Node node, int copy = 0)
    {
        var saved = profiles.Snapshot().Player?.StoryPlaces ?? new Dictionary<string, LocalProfileStore.StoryPlace>();
        if (node.PlaceOf is not null && StoryEngine.NodeByKey(node.PlaceOf) is { } owner)
            return saved.GetValueOrDefault(owner.Key) ?? StoryPlaceOf(owner);
        string key = StoryPlaceKey(node, copy);
        // A giver shows only within the giver hide distance (QuestPoiInstance.ShouldBeInstantiated 0x1909F58), so
        // one left outside the loaded area or out of the player's sight (the player moved away) gets a new place.
        var area = playable.Area;
        var known = saved.GetValueOrDefault(key);
        if (known is not null && key == BlacksmithKey && BlacksmithDiscovered(known, saved)) return known;
        // A started quest's places stay where they were chosen (field round 2026-10-31: they jumped when the player was far,
        // or the server restarted before a GPS fix); the game's own Relocate quest button moves them.
        if (known is not null &&
            !(node.Giver && profiles.Snapshot().Player?.Story?.Started.Contains(node.Quest) != true &&
                (known.CellId is ulong cell && area.Count > 0 && !area.Contains(cell) || OutOfSight(known))))
            return known;
        // Spots of other nodes of unfinished quests and of copies are kept apart.
        var finished = profiles.Snapshot().Player?.Story?.Finished ?? new List<int>();
        var taken = StoryEngine.Nodes.Where(other => other.Quest == node.Quest || !finished.Contains(other.Quest))
            .SelectMany(other => Enumerable.Range(0, Math.Max(1, other.Copies)).Select(k => StoryPlaceKey(other, k)))
            .Where(other => other != key)
            .Select(other => saved.GetValueOrDefault(other)).OfType<LocalProfileStore.StoryPlace>().ToList();
        var near = node.Near is null ? null : StoryEngine.NodeByKey(node.Near) is { } anchor ? StoryPlaceOf(anchor) : null;
        if (node.Near is not null && near is null) return null;
        return ChooseStoryPlace(key, node.Min, node.Max, near, taken) ?? known;
    }

    /// <summary>The quest place caps (Tuning quests.softCap and quests.hardCap; the hard one is never below the soft one).</summary>
    private (double Soft, double Hard) QuestCaps()
    {
        double soft = world.Tuning.Get(WorldTuning.QuestSoftCap);
        return (soft, Math.Max(soft, world.Tuning.Get(WorldTuning.QuestHardCap)));
    }

    // Client: PoiSettings.questOnMapHideDistance (season1_story.py GIVER_DISTANCE); a giver farther from the player is not drawn.
    private const double GiverHideDistance = 350;

    // The blacksmith (his forge, farewell and the new smith stand on his place) stays once the player has come within sight of
    // him: before that he follows the player like any giver, so that he can be found at all. The mark is an entry of its own in
    // StoryPlaces, so a profile needs no new field and a reset clears it.
    private const string BlacksmithKey = "s01hq03_lothar", BlacksmithDiscoveredKey = "discovered-s01hq03_lothar";

    private bool BlacksmithDiscovered(LocalProfileStore.StoryPlace place, Dictionary<string, LocalProfileStore.StoryPlace> saved)
    {
        if (saved.ContainsKey(BlacksmithDiscoveredKey)) return true;
        if (playable.Area is not { Count: > 0 } area || playable.Cells(area, 0) is not { Count: > 0 } cells ||
            PlayerPositionIn(cells) is not { } at ||
            PlayableLocations.Distance(at.Lat, at.Lng, place.Lat, place.Lng) > GiverHideDistance) return false;
        profiles.UpdatePlayer(new Dictionary<int, int>(), null, p => p with
        {
            StoryPlaces = new Dictionary<string, LocalProfileStore.StoryPlace>(
                p.StoryPlaces ?? new Dictionary<string, LocalProfileStore.StoryPlace>()) { [BlacksmithDiscoveredKey] = place },
        });
        log.LogInformation("  Blacksmith discovered");
        return true;
    }

    private bool OutOfSight(LocalProfileStore.StoryPlace place) =>
        playable.Area is { Count: > 0 } area && playable.Cells(area, 0) is { Count: > 0 } cells && PlayerPositionIn(cells) is { } at &&
        PlayableLocations.Distance(at.Lat, at.Lng, place.Lat, place.Lng) > GiverHideDistance;

    /// <summary>The givers of the season 1 quests the client offers now, with their places.</summary>
    private List<(StoryEngine.Node Node, LocalProfileStore.StoryPlace Place)> StoryGivers(LocalProfileStore.Profile snapshot) =>
        SeasonOne(snapshot) is { } story
            ? StoryView(StoryEngine.Available(story, snapshot.Facts)
                    .Where(q => q.Id != WhatLurksQuest || Reconstruction.LevelForExp(snapshot.Player?.Exp ?? 0) >= WorldNests.PlayerMinimalLevel)
                    .Select(q => StoryEngine.RootOf(q.Id)!))
                .Select(item => (item.Node, item.Place)).ToList()
            : new List<(StoryEngine.Node, LocalProfileStore.StoryPlace)>();

    /// <summary>What Lurks in the Nemeta: its giver is a nemeton and it is played in one, so it is offered once nemeta open
    /// (Tuning nests.minLevel; Discord 2026-10-28: it started before level 10).</summary>
    private const int WhatLurksQuest = 159;

    /// <summary>The nodes of the current "A Joint Venture" stage with their places (null for other stages).
    /// A node whose place cannot be chosen yet (no area loaded) is left out until the next request.</summary>
    private List<(Reconstruction.StoryNode Node, LocalProfileStore.StoryPlace Place)>? JointVentureView(
        LocalProfileStore.Profile snapshot)
    {
        if (snapshot.Player is not { } player ||
            Reconstruction.JointVentureNodes(snapshot.QuestStage, player.StoryDone) is not { } nodes)
            return null;
        var view = new List<(Reconstruction.StoryNode, LocalProfileStore.StoryPlace)>();
        foreach (var node in nodes)
        {
            var saved = profiles.Snapshot().Player?.StoryPlaces ?? new Dictionary<string, LocalProfileStore.StoryPlace>();
            // Spots of the quest's other nodes are kept apart; earlier quests' spots may be reused.
            var taken = Reconstruction.JointVentureAll.Where(other => other.Key != node.Key)
                .Select(other => saved.GetValueOrDefault(other.Key)).OfType<LocalProfileStore.StoryPlace>().ToList();
            var known = saved.GetValueOrDefault(node.Key);
            var place = known ?? ChooseStoryPlace(node.Key, node.MinDistance, node.MaxDistance,
                node.Near is null ? null : saved.GetValueOrDefault(node.Near), taken);
            if (place is not null) view.Add((node, place));
            else log.LogWarning("  Story node {Node} has no place yet (no area loaded)", node.Key);
        }
        return view;
    }

    /// <summary>List&lt;Location&gt; (Location.Factory 0x19343C0): [int count] then [string placeId]
    /// [float lat][float lng][int biomeCount][int biome × count]. The fixture place keeps its zero
    /// coordinates; the chosen story places follow it.</summary>
    private void WriteQuestLocations(ByteBuffer b, IReadOnlyList<LocalProfileStore.StoryPlace> places)
    {
        b.WriteInt(1 + places.Count);
        b.WriteString(TutPlaceId); b.WriteFloat(TutLat); b.WriteFloat(TutLng); b.WriteInt(0);
        foreach (var place in places)
        {
            b.WriteString(place.Id); b.WriteFloat((float)place.Lat); b.WriteFloat((float)place.Lng);
            b.WriteInt(place.Biomes.Length);
            foreach (int biome in place.Biomes) b.WriteInt(biome);
        }
    }

    /// <summary>LoadCells (88): [int count][ulong cellId × count]; the client sends the 3×3 level-14
    /// cells around the player. They are kept in memory as the player's area and never logged.</summary>
    private byte[] HandleLoadCells(ApiProtocol.ApiRequest req)
    {
        try { playable.SetArea(PlayableLocations.ReadCellIds(req.Data)); }
        catch (InvalidDataException) { log.LogWarning("  LoadCells payload is not a cell list ({Len}B)", req.Data.Length); }
        return ApiProtocol.Boolean(true);
    }

    /// <summary>The point of the current story node for reconstructed profiles: the saved one, or a new
    /// pedestrian-safe place in the stage's distance band around the player's area (saved once chosen).
    /// Null keeps the fixture place, shown beside the player.</summary>
    private LocalProfileStore.StoryPlace? StoryPlaceFor(LocalProfileStore.Profile snapshot)
    {
        if (snapshot.Player is not { } player || snapshot.QuestStage is not { } stage ||
            Reconstruction.StoryDistance(stage) is not { } band)
            return null;
        var saved = player.StoryPlaces?.GetValueOrDefault(stage);
        return saved ?? ChooseStoryPlace(stage, band.Min, band.Max, near: null, taken: []);
    }

    /// <summary>Chooses and saves a pedestrian-safe place for a story stage or node: a playable place of the
    /// loaded area in the distance band around the player's GPS position, else the area's centre (or around
    /// <paramref name="near"/>), away from the places already taken, and within the soft cap of the player (else the
    /// hard cap; with no place in the band there, the places within the hard cap nearest the band, so a chained step or
    /// a long band never lands farther). A node that belongs beside another one falls back to that one's point. Null
    /// when no area is loaded or no place fits.</summary>
    private LocalProfileStore.StoryPlace? ChooseStoryPlace(string key, double min, double max,
        LocalProfileStore.StoryPlace? near, IReadOnlyCollection<LocalProfileStore.StoryPlace> taken)
    {
        var area = playable.Area;
        var cells = area.Count == 0 ? null : playable.Cells(area, epoch: 0);
        var options = new List<PlayableLocations.Place>();
        if (cells is { Count: > 0 })
        {
            var player = PlayerPositionIn(cells);
            double lat = near?.Lat ?? player?.Lat ?? cells.Average(c => c.Lat),
                lng = near?.Lng ?? player?.Lng ?? cells.Average(c => c.Lng);
            // Authored spacing: separate spots for separate goals; a companion node may stand closer.
            double spacing = near is null ? 100 : 40;
            double fromLat = player?.Lat ?? cells.Average(c => c.Lat), fromLng = player?.Lng ?? cells.Average(c => c.Lng);
            var (soft, hard) = QuestCaps();
            var all = cells.SelectMany(c => c.Places).ToList();
            // Tuning quests.walkingCap: only places that far on foot at most (a place across a river or round a fence can be
            // two or three times farther to walk than it looks); without the map service's answer, the distances as before.
            double walkCap = world.Tuning.Get(WorldTuning.QuestWalkingCap);
            var walking = walkCap > 0 ? playable.Walk(fromLat, fromLng, all, walkCap) : null;
            var walkable = walking is null ? null : all.Where((p, i) => walking[i] is not null).ToHashSet();
            bool Reach(PlayableLocations.Place p, double cap) =>
                PlayableLocations.Distance(fromLat, fromLng, p.Lat, p.Lng) <= cap && walkable?.Contains(p) != false;
            var band = all.Where(p => PlayableLocations.Distance(lat, lng, p.Lat, p.Lng) is var d && d >= min && d <= max).ToList();
            var inReach = band.Where(p => Reach(p, soft)).ToList();
            if (inReach.Count == 0) inReach = band.Where(p => Reach(p, hard)).ToList();
            if (inReach.Count == 0)
                inReach = all.Where(p => Reach(p, hard))
                    .OrderBy(p => Math.Abs(PlayableLocations.Distance(lat, lng, p.Lat, p.Lng) - min)).Take(5).ToList();
            if (inReach.Count == 0 && walkable is not null)   // nowhere walkable (the player far from every path): as before
                inReach = all.Where(p => PlayableLocations.Distance(fromLat, fromLng, p.Lat, p.Lng) <= hard)
                    .OrderBy(p => Math.Abs(PlayableLocations.Distance(lat, lng, p.Lat, p.Lng) - min)).Take(5).ToList();
            log.LogInformation("  Story place walking: {Walking}", walking is null ? walkCap > 0 ? "unavailable" : "off"
                : $"{walkable!.Count} of {all.Count} places within {walkCap} m");
            band = inReach;
            options = band.Where(p => taken.All(t => PlayableLocations.Distance(t.Lat, t.Lng, p.Lat, p.Lng) >= spacing)).ToList();
            // A crowded band still gets a spot, shared with another node if need be.
            if (options.Count == 0) options = band;
        }
        LocalProfileStore.StoryPlace place;
        if (options.Count > 0)
        {
            // Prefer open ground and woods (Grassland 4, Forest 1) to built-up spots.
            var open = options.Where(p => p.Biomes.Contains(1) || p.Biomes.Contains(4)).ToList();
            var pool = open.Count > 0 ? open : options;
            var pick = pool[Random.Shared.Next(pool.Count)];
            ulong cell = cells!.First(c => c.Places.Contains(pick)).Id;
            place = new LocalProfileStore.StoryPlace($"lab-story-{key}",
                pick.Lat, pick.Lng, pick.Biomes, cell);
        }
        else if (near is not null) place = near with { Id = $"lab-story-{key}" };
        else return null;
        profiles.UpdatePlayer(new Dictionary<int, int>(), null, p => p with
        {
            StoryPlaces = new Dictionary<string, LocalProfileStore.StoryPlace>(
                p.StoryPlaces ?? new Dictionary<string, LocalProfileStore.StoryPlace>()) { [key] = place },
        });
        log.LogInformation("  Story place chosen for {Key} options={Count}", key, options.Count);
        return place;
    }

    /// <summary>Quest node 287 for reconstructed profiles after the griffin; a griffin beaten before the
    /// closing stage existed counts too, by its one-time reward.</summary>
    private static Reconstruction.QuestNode? QueuedStoryNode(LocalProfileStore.Profile snapshot) =>
        snapshot.Player is { } player && (snapshot.QuestStage == LocalProfileStore.PrologueDoneStage ||
            (snapshot.QuestStage == LocalProfileStore.GriffinStage && player.Granted.Contains("griffin")))
            ? Reconstruction.JointVentureStart : null;

    private static void WriteQuestNodes(ByteBuffer b, LocalProfileStore.Profile snapshot,
        LocalProfileStore.StoryPlace? place = null)
    {
        if ((Reconstruction.TutorialNode(snapshot.QuestStage) ?? QueuedStoryNode(snapshot)) is { } node)
        {
            b.WriteInt(1);
            b.WriteLong(node.InstanceId);
            b.WriteInt(node.NodeId); b.WriteString(TutPlaceId);
            b.WriteString(node.PoiSettings);
            b.WriteString(node.Graph);
            b.WriteInt(2);
            return;
        }
        // "A Joint Venture" before the map is examined (the journal's button, not a map POI) and after its
        // end: no story node.
        if (snapshot.QuestStage is LocalProfileStore.JointVentureStage or LocalProfileStore.JvDoneStage)
        {
            b.WriteInt(0);
            return;
        }
        bool griffin = snapshot.QuestStage == LocalProfileStore.GriffinStage;
        bool deadHorse = snapshot.QuestStage == LocalProfileStore.DeadHorseStage ||
            (snapshot.QuestStage is null or Reconstruction.Prologue && snapshot.Facts.TryGetValue(10145, out int state) && state == 1);
        b.WriteInt(1);
        b.WriteLong(griffin ? GriffinInstanceId : deadHorse ? 5124756197357912298L : 5124757777905877225L);
        b.WriteInt(griffin ? 3 : deadHorse ? 2 : 1); b.WriteString(place?.Id ?? TutPlaceId);
        // Thorstein lies on the map, knocked off his horse, until his first dialog. Client (1.1.116 catalog):
        // poi_settings/s00/prolog/thorstein_hurt_lq with the thorstein_hurt_lq prefab (hurt mesh and the
        // thorstein_hurt_idle_map sound), beside the prolog_01 dialog's dlg_prolog_thorstein_getting_up. The
        // standing _common/thorstein_lq is the season 1 quests' Thorstein.
        b.WriteString(griffin ? GriffinSettingsPath : deadHorse
            ? "assets/_bundledassets/story/poi_settings/s00/prolog/dead_horse_head.asset"
            : "assets/_bundledassets/story/poi_settings/s00/prolog/thorstein_hurt_lq.asset");
        b.WriteString(griffin ? GriffinGraphPath : deadHorse
            ? "s00/prolog/prolog_01_dead_horse"
            : "s00/prolog/prolog_01_thorstein");
        b.WriteInt(place is null ? Reconstruction.DisplayCloseFollow : Reconstruction.StoryDisplayMode(snapshot.QuestStage));
    }

    /// <summary>RelocateQuest (77): LongRequest [long InstanceId] of the tracked quest's giver POI
    /// (StoryModule.RelocateQuest 0x19A5E24 via GetTrackedQuestGiverPOIInstanceID 0x19A5F24). Only quest nodes
    /// served as GetLocationsByCell (40) QuestNodeInstancePlacements get IsQuestGiver (0x190321C; nodes of RPC 60
    /// and 57 get false at 0x1900E2C). The client offers relocation (CheckTrackedQuestForRelocation 0x19A526C)
    /// when an active node of the quest is more than PoiSettings.AllowRelocateQuestMinDistance (1000 m on
    /// LAB 16) away and a giver of that quest stands in a cell other than the one the quest was started in
    /// (IsRelocatableQuest 0x19A57B8). Response (Factory 0x1E78DD4): [byte Success] followed by the RPC 60 body;
    /// the lists are read on refusal too. On success HandleRelocateQuestResponse (0x19A6CAC) looks the giver up
    /// again and saves its cell. The plan is built without writes and saved in one revision.</summary>
    private byte[] HandleRelocateQuest(ApiProtocol.ApiRequest req)
    {
        if (req.Data.Length != 8) throw new InvalidDataException("Invalid RelocateQuest payload.");
        // Reconnected sockets share this player. Publish the reply before another socket can plan the
        // same request, otherwise its revision guard can turn a successful retry into a refusal.
        lock (settled)
        {
            if (settled.TryGetValue((req.Method, req.Id), out var hit) && DateTime.UtcNow - hit.At < ReplayWindow) return hit.Payload;
            var response = RelocateQuest(new ByteBuffer(req.Data).ReadLong());
            RememberResponse(req, response);
            return response;
        }
    }

}
