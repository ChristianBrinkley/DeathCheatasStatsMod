using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rewards;

namespace DeathCheatasStatsMod.DeathCheatasStatsModCode;

/// <summary>
/// Stats for relics that add rewards after combat (Amethyst Aubergine's gold, Black Star's relic, White Star's card
/// reward, ...). The reward is only claimed later, outside the relic's own code, so each reward a relic adds is
/// remembered, and what the player gets from it (gold, a relic, a card) is credited to the relic when it's claimed.
/// </summary>
/// <remarks>
/// Claiming deliberately doesn't set <see cref="RelicContext.Current"/>: everything else that happens during the
/// claim (the obtained relic's pickup effects, a card reward's alternatives) belongs to other models.
/// </remarks>
[HarmonyPatch]
public static class RewardTracker
{
    /// <summary>Stat keys for relics obtained from a relic's rewards: "RR&lt;n&gt;:&lt;category&gt;/&lt;entry&gt;". n is the order.</summary>
    public const string RelicPrefix = "RR";

    /// <summary>Rewards a relic added, until they're claimed (or the reward screen goes away).</summary>
    private static readonly ConditionalWeakTable<Reward, RelicModel> AddedBy = new();

    private static readonly AsyncLocal<(RelicModel Relic, Reward Reward)?> ClaimingValue = new();

    /// <summary>The relic whose reward is being claimed right now, and that reward, or null.</summary>
    public static (RelicModel Relic, Reward Reward)? Claiming => ClaimingValue.Value;

    private static readonly string[] ModifyRewardsHooks =
        [nameof(AbstractModel.TryModifyRewards), nameof(AbstractModel.TryModifyRewardsLate)];

    private static readonly HarmonyMethod ModifyPrefix = new(typeof(RewardTracker), nameof(BeforeModifyRewards));
    private static readonly HarmonyMethod ModifyPostfix = new(typeof(RewardTracker), nameof(AfterModifyRewards));

    /// <summary>True if the relic type adds or changes rewards (overrides TryModifyRewards or TryModifyRewardsLate).</summary>
    public static bool ModifiesRewards(Type type) => ModifyRewardsMethods(type).Any();

    private static IEnumerable<MethodInfo> ModifyRewardsMethods(Type type) =>
        type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => ModifyRewardsHooks.Contains(m.Name) && m is { IsVirtual: true, IsAbstract: false }
                        && m.GetBaseDefinition().DeclaringType == typeof(AbstractModel));

    /// <summary>Per relic type setup (see <see cref="RelicTypeScanner"/>): patches its reward hooks. Returns the number patched.</summary>
    public static int PatchRelicType(Harmony harmony, Type type)
    {
        var count = 0;
        foreach (var method in ModifyRewardsMethods(type))
        {
            try
            {
                harmony.Patch(method, prefix: ModifyPrefix, postfix: ModifyPostfix);
                count++;
            }
            catch (Exception e)
            {
                MainFile.Logger.Warn($"Could not patch {type.Name}.{method.Name}: {e.Message}");
            }
        }
        return count;
    }

    private static void BeforeModifyRewards(List<Reward> rewards, out int __state) => __state = rewards?.Count ?? 0;

    private static void AfterModifyRewards(RelicModel __instance, List<Reward> rewards, int __state)
    {
        try
        {
            if (rewards == null || rewards.Count <= __state || __instance is not { IsMutable: true, Owner: not null }) return;
            for (var i = __state; i < rewards.Count; i++)
                AddedBy.AddOrUpdate(rewards[i], __instance);
            // Relics that flash themselves (Amethyst Aubergine) are already counted by the flash.
            if (RelicStats.NeverFlashes(__instance))
                RelicStatStore.Add(__instance, RelicStatStore.Activations, 1);
        }
        catch (Exception e)
        {
            MainFile.Logger.Error($"Relic stats: failed to record a relic's added reward: {e}");
        }
    }

    [HarmonyPatch(typeof(Reward), nameof(Reward.SelectUnsynchronized))]
    [HarmonyPrefix]
    private static void BeforeClaim(Reward __instance, out (RelicModel, Reward)? __state)
    {
        __state = ClaimingValue.Value;
        ClaimingValue.Value = AddedBy.TryGetValue(__instance, out var relic) ? (relic, __instance) : null;
    }

    [HarmonyPatch(typeof(Reward), nameof(Reward.SelectUnsynchronized))]
    [HarmonyFinalizer]
    private static void AfterClaim((RelicModel, Reward)? __state) => ClaimingValue.Value = __state;

    [HarmonyPatch(typeof(RelicCmd), nameof(RelicCmd.Obtain), typeof(RelicModel), typeof(Player), typeof(int))]
    [HarmonyPrefix]
    private static void BeforeObtainRelic(RelicModel relic)
    {
        try
        {
            if (Claiming is not ({ } source, RelicReward) || relic == null) return;
            var order = RelicStatStore.Get(source).Keys.Count(k => k.StartsWith(RelicPrefix)) + 1;
            RelicStatStore.Add(source, $"{RelicPrefix}{order}:{relic.Id.Category}/{relic.Id.Entry}", 1);
        }
        catch (Exception e)
        {
            MainFile.Logger.Error($"Relic stats: failed to record a relic obtained from a reward: {e}");
        }
    }

    /// <summary>The relic whose card reward is being claimed, or null.</summary>
    public static RelicModel? ClaimingCardReward => Claiming is ({ } relic, CardReward) ? relic : null;

    /// <summary>The relic whose gold reward is being claimed, or null.</summary>
    public static RelicModel? ClaimingGoldReward => Claiming is ({ } relic, GoldReward) ? relic : null;

    /// <summary>The order of an ordered-list stat key ("CP2:card/BASH" with prefix "CP" is 2), or null if it isn't one.</summary>
    public static int? ListOrder(string prefix, string key)
    {
        if (!key.StartsWith(prefix)) return null;
        var colon = key.IndexOf(':');
        return colon > prefix.Length && int.TryParse(key[prefix.Length..colon], out var n) ? n : null;
    }
}
