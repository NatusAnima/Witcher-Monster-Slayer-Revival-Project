namespace WitcherRevival.Server.Net;

/// <summary>Explicit LAB policy, not recovered historical drop odds, numeric pack ids or reward quantities.
/// Pack type 15 and the herbalist slug are observed in the original client. Numeric id 1 is reconstructed.</summary>
public static class SocialPolicy
{
    /// <summary>The inventory space the client counts as used (PlayerInventory.GetAllItemsInEquipmentQuantity); the
    /// capacity is Economy.BagSize.</summary>
    public static long Occupied(LocalProfileStore.PlayerState player)
    {
        var brewers = player.Brewers ?? [];
        long stacks = player.Items.Values.SelectMany(items => items.Values).Sum(count => (long)Math.Max(0, count));
        // EnsureBrewers always exposes the unlimited basic station, even before it has been saved.
        long stations = brewers.Count + (brewers.Any(b => b.InstanceId == Economy.BasicBrewerInstance) ? 0 : 1);
        return stacks + stations + brewers.Count(b => b.WorkingRecipe >= 0);
    }

    /// <summary>Call inside the successful combat's existing UpdatePlayer callback, after kills are incremented.
    /// The ordinary combat replay guard protects this same saved revision. Returns the pack id for CombatEnd.
    /// Nemeton and story kills count too but hand out no pack, so PackKills keeps the kill total packs were paid up to
    /// and this fight pays every pack owed since (older saves start from the kills before this fight).</summary>
    public static LocalProfileStore.PlayerState AwardCombatPack(
        LocalProfileStore.PlayerState before, LocalProfileStore.PlayerState after, out int pack)
    {
        pack = 0;
        int every = (int)WorldTuning.Current.Get(WorldTuning.PackEveryWins);
        if (every == 0) return after;
        long current = after.Kills?.Values.Sum(n => (long)Math.Max(0, n)) ?? 0;
        long paid = Math.Min(after.PackKills ?? before.Kills?.Values.Sum(n => (long)Math.Max(0, n)) ?? 0, current);
        after = after with { PackKills = current };
        long owed = current / every - paid / every;
        if (owed <= 0 || Occupied(after) >= Economy.BagSize(after)) return after;
        var items = after.Items.ToDictionary(e => e.Key, e => new Dictionary<int, int>(e.Value));
        if (!items.TryGetValue(SocialService.PackItems, out var packs)) items[SocialService.PackItems] = packs = new();
        packs[SocialService.PackId] = checked(packs.GetValueOrDefault(SocialService.PackId) + (int)owed);
        pack = SocialService.PackId;
        return after with { Items = items };
    }
}
