using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.HoverTips;
using MegaCrit.Sts2.Core.Nodes.Relics;
using MegaCrit.Sts2.Core.Runs;

namespace DeathCheatasStatsMod.DeathCheatasStatsModCode;

/// <summary>
/// Adds an extra text box underneath a relic's hover tip while a run is in progress.
/// </summary>
[HarmonyPatch]
public static class RelicTooltipPatch
{
    /// <summary>Title shown at the top of the extra box.</summary>
    public const string ExtraTitle = "DeathCheata's Stats";

    /// <summary>The text shown in the extra box for the hovered relic.</summary>
    private static string GetExtraText(RelicModel relic, IReadOnlyDictionary<string, int> stats)
    {
        var lines = StatsConfig.ShowRelicStats ? RelicStats.GetLines(relic, stats) : new List<string>();
        if (StatsConfig.ShowActivationCount)
        {
            var count = stats.TryGetValue(RelicStatStore.Activations, out var c) ? c : 0;
            lines.Add($"Activated {count} {(count == 1 ? "time" : "times")} this run.");
        }
        return string.Join("\n", lines);
    }

    // HoverTip.Title has a private setter and the constructors only accept a localization key for it,
    // so we write the backing field directly to use a plain string.
    private static readonly FieldInfo? TitleField =
        AccessTools.Field(typeof(HoverTip), "<Title>k__BackingField");

    // The game merges tips that share an Id (IHoverTip.RemoveDupes), so give ours a unique one.
    private static readonly FieldInfo? IdField =
        AccessTools.Field(typeof(HoverTip), "<Id>k__BackingField");

    // Patch NHoverTipSet.CreateAndRegister(Control, IEnumerable<IHoverTip>), which every CreateAndShow overload goes through.
    // CreateAndShow itself is so small that the JIT inlines it into some callers (e.g. NRelicBasicHolder.OnFocus on the
    // Run History screen), and inlined copies skip Harmony patches.
    private static IEnumerable<MethodBase> TargetMethods()
    {
        return AccessTools.GetDeclaredMethods(typeof(NHoverTipSet)).Where(m =>
        {
            if (m.Name != "CreateAndRegister") return false;
            var p = m.GetParameters();
            return p.Length >= 2
                   && typeof(Control).IsAssignableFrom(p[0].ParameterType)
                   && p[1].ParameterType == typeof(IEnumerable<IHoverTip>);
        });
    }

    private static void Prefix(Control __0, ref IEnumerable<IHoverTip> __1)
    {
        try
        {
            if (!StatsConfig.ShowRelicStats && !StatsConfig.ShowActivationCount) return; // both turned off in the mod config

            var relic = FindRelic(__0, __1);
            if (relic == null) return;

            IReadOnlyDictionary<string, int> stats;
            if (RunHistoryPatch.TryGetStats(relic, out var historyStats))
            {
                stats = historyStats; // a relic on the Run History screen
            }
            else
            {
                // Only relics the player owns in the current run have stats; skip shop/reward/compendium previews.
                if (!RunManager.Instance.IsInProgress || !relic.IsMutable || relic.Owner == null) return;
                stats = RelicStatStore.Get(relic);
            }

            var text = GetExtraText(relic, stats);
            if (text.Length == 0) return;

            // The relic's own description is always the first tip (RelicModel.HoverTips),
            // followed by keyword tips. Put ours directly under the description.
            var tips = __1.ToList();
            tips.Insert(Math.Min(1, tips.Count), MakeTip(relic, text));
            __1 = tips;
        }
        catch (Exception e)
        {
            MainFile.Logger.Error($"Failed to add relic tooltip: {e}");
        }
    }

    private static RelicModel? FindRelic(Control owner, IEnumerable<IHoverTip> tips)
    {
        // Some screens pass the relic node itself, others a child of it (the Run History screen
        // passes NRelic.Icon), so check the owner and a few of its parents.
        Node? node = owner;
        for (var depth = 0; node != null && depth < 4; depth++, node = node.GetParent())
        {
            var model = node switch
            {
                NRelicInventoryHolder holder => holder.Relic?.Model,
                NRelicBasicHolder basic => basic.Relic?.Model,
                NRelic relicNode => relicNode.Model,
                _ => null,
            };
            if (model != null) return model;
        }
        // Other relic displays (rewards, shop, ...): the relic's own tip comes first.
        return tips.FirstOrDefault()?.CanonicalModel as RelicModel;
    }

    private static IHoverTip MakeTip(RelicModel relic, string text)
    {
        object tip = new HoverTip(relic.Title, text);
        if (TitleField != null)
            TitleField.SetValue(tip, ExtraTitle); // tip is boxed, so this edits our copy
        else
            MainFile.Logger.Warn("HoverTip title field not found; using the relic's title instead.");
        IdField?.SetValue(tip, $"{MainFile.ModId}.RelicExtra.{relic.Id}");
        return (HoverTip)tip;
    }
}
