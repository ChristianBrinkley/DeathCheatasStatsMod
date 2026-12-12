using System.Runtime.CompilerServices;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Relics;
using MegaCrit.Sts2.Core.Nodes.Screens.RunHistoryScreen;
using MegaCrit.Sts2.Core.Runs;

namespace DeathCheatasStatsMod.DeathCheatasStatsModCode;

/// <summary>
/// Links the relics shown on the Run History screen to the stats saved for that run, so the
/// relic tooltip can show them (see <see cref="RelicTooltipPatch"/>).
/// </summary>
/// <remarks>
/// The screen shows a run with NRunHistory.DisplayRun, then NRelicHistory.LoadRelics creates a
/// relic model for each of the selected player's relics (in pickup order) and passes each one to
/// NRelicBasicHolder.Create. We note the run and player during LoadRelics and tag each relic as it
/// is created, counting copies of the same relic like RelicStatStore does during the run.
/// </remarks>
[HarmonyPatch]
public static class RunHistoryPatch
{
    private sealed class HistoryRelic(long startTime, string key)
    {
        public long StartTime { get; } = startTime;
        public string Key { get; } = key;
    }

    private static readonly ConditionalWeakTable<RelicModel, HistoryRelic> Relics = new();

    private static long _shownStartTime;

    // Set only while LoadRelics runs.
    private static ulong? _loadingNetId;
    private static readonly Dictionary<ModelId, int> CopiesSeen = new();

    /// <summary>The saved stats of a relic shown on the Run History screen. False for any other relic,
    /// or if that run was played without the mod.</summary>
    public static bool TryGetStats(RelicModel relic, out IReadOnlyDictionary<string, int> stats)
    {
        stats = null!;
        if (!Relics.TryGetValue(relic, out var info)) return false;
        var saved = RelicStatStore.GetHistory(info.StartTime, info.Key);
        if (saved == null) return false;
        stats = saved;
        return true;
    }

    [HarmonyPatch(typeof(NRunHistory), "DisplayRun")]
    [HarmonyPrefix]
    private static void BeforeDisplayRun(RunHistory history)
    {
        _shownStartTime = history?.StartTime ?? 0;
    }

    [HarmonyPatch(typeof(NRelicHistory), nameof(NRelicHistory.LoadRelics))]
    [HarmonyPrefix]
    private static void BeforeLoadRelics(Player player)
    {
        _loadingNetId = player?.NetId;
        CopiesSeen.Clear();
    }

    [HarmonyPatch(typeof(NRelicHistory), nameof(NRelicHistory.LoadRelics))]
    [HarmonyFinalizer]
    private static void AfterLoadRelics()
    {
        if (_loadingNetId != null)
            MainFile.Logger.Info($"Relic stats: linked {CopiesSeen.Values.Sum()} Run History relics to run {_shownStartTime}.");
        _loadingNetId = null;
        CopiesSeen.Clear();
    }

    [HarmonyPatch(typeof(NRelicBasicHolder), nameof(NRelicBasicHolder.Create))]
    [HarmonyPrefix]
    private static void BeforeCreateHolder(RelicModel relic)
    {
        try
        {
            if (_loadingNetId is not { } netId || relic == null || _shownStartTime == 0) return;
            var copy = CopiesSeen.GetValueOrDefault(relic.Id);
            CopiesSeen[relic.Id] = copy + 1;
            Relics.AddOrUpdate(relic, new HistoryRelic(_shownStartTime, RelicStatStore.MakeKey(netId, relic.Id, copy)));
        }
        catch (Exception e)
        {
            MainFile.Logger.Error($"Relic stats: failed to link a Run History relic: {e}");
        }
    }
}
