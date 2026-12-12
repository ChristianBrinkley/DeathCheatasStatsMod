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
    private static string GetExtraText(RelicModel relic)
    {
        var lines = RelicStats.GetLines(relic);
        var count = RelicActivationTracker.GetCount(relic);
        lines.Add($"Activated {count} {(count == 1 ? "time" : "times")} this run.");
        return string.Join("\n", lines);
    }

    // HoverTip.Title has a private setter and the constructors only accept a localization key for it,
    // so we write the backing field directly to use a plain string.
    private static readonly FieldInfo? TitleField =
        AccessTools.Field(typeof(HoverTip), "<Title>k__BackingField");

    // The game merges tips that share an Id (IHoverTip.RemoveDupes), so give ours a unique one.
    private static readonly FieldInfo? IdField =
        AccessTools.Field(typeof(HoverTip), "<Id>k__BackingField");

    // Patch every NHoverTipSet.CreateAndShow overload whose first two params are (Control, IEnumerable<IHoverTip>).
    private static IEnumerable<MethodBase> TargetMethods()
    {
        return AccessTools.GetDeclaredMethods(typeof(NHoverTipSet)).Where(m =>
        {
            if (m.Name != nameof(NHoverTipSet.CreateAndShow)) return false;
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
            if (!RunManager.Instance.IsInProgress) return;

            var relic = FindRelic(__0, __1);
            // Only relics the player actually owns have a count; skip shop/reward/compendium previews.
            if (relic == null || !relic.IsMutable || relic.Owner == null) return;

            // The relic's own description is always the first tip (RelicModel.HoverTips),
            // followed by keyword tips. Put ours directly under the description.
            var tips = __1.ToList();
            tips.Insert(Math.Min(1, tips.Count), MakeTip(relic));
            __1 = tips;
        }
        catch (Exception e)
        {
            MainFile.Logger.Error($"Failed to add relic tooltip: {e}");
        }
    }

    private static RelicModel? FindRelic(Control owner, IEnumerable<IHoverTip> tips)
    {
        return owner switch
        {
            NRelicInventoryHolder holder => holder.Relic?.Model,
            NRelic node => node.Model,
            // Other relic displays (rewards, shop, ...): the relic's own tip comes first.
            _ => tips.FirstOrDefault()?.CanonicalModel as RelicModel,
        };
    }

    private static IHoverTip MakeTip(RelicModel relic)
    {
        object tip = new HoverTip(relic.Title, GetExtraText(relic));
        if (TitleField != null)
            TitleField.SetValue(tip, ExtraTitle); // tip is boxed, so this edits our copy
        else
            MainFile.Logger.Warn("HoverTip title field not found; using the relic's title instead.");
        IdField?.SetValue(tip, $"{MainFile.ModId}.RelicExtra.{relic.Id}");
        return (HoverTip)tip;
    }
}
