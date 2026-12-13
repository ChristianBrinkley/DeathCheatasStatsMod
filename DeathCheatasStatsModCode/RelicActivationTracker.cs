using Creature = MegaCrit.Sts2.Core.Entities.Creatures.Creature;
using HarmonyLib;
using MegaCrit.Sts2.Core.Models;

namespace DeathCheatasStatsMod.DeathCheatasStatsModCode;

/// <summary>
/// Counts how many times each relic has activated during the current run.
/// A relic "activates" whenever the game flashes it (RelicModel.Flash), which every relic does when its effect triggers.
/// </summary>
[HarmonyPatch]
public static class RelicActivationTracker
{
    // Flash() forwards to Flash(IEnumerable<Creature>), so patching this overload catches every activation.
    [HarmonyPatch(typeof(RelicModel), nameof(RelicModel.Flash), typeof(IEnumerable<Creature>))]
    [HarmonyPostfix]
    private static void AfterFlash(RelicModel __instance)
    {
        try
        {
            // The card reward screen flashes relics every time it opens; CardRewardTracker counts those once per reward.
            if (CardRewardTracker.InRewardScreenRefresh) return;
            RelicStatStore.Add(__instance, RelicStatStore.Activations, 1);
        }
        catch (Exception e)
        {
            MainFile.Logger.Error($"Failed to count relic activation: {e}");
        }
    }
}
