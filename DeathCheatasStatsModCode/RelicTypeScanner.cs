using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Models;

namespace DeathCheatasStatsMod.DeathCheatasStatsModCode;

/// <summary>
/// Finds every relic class, in the game and in other mods, and runs the per-class setup
/// (<see cref="RelicContext.PatchRelicType"/>, <see cref="RelicStats.PatchRelicType"/>,
/// <see cref="RewardTracker.PatchRelicType"/>) once for each.
/// Assemblies already loaded are scanned at startup; mods that load after this one are caught by
/// AppDomain.AssemblyLoad, so their relics are tracked too.
/// </summary>
public static class RelicTypeScanner
{
    private static readonly object Lock = new();
    private static readonly HashSet<Type> Handled = new();
    private static Harmony _harmony = null!;

    public static void Initialize(Harmony harmony)
    {
        _harmony = harmony;

        // Subscribe before scanning, so an assembly loading in between can't be missed (Handled skips repeats).
        AppDomain.CurrentDomain.AssemblyLoad += (_, args) => Scan(args.LoadedAssembly, logIfAny: true);

        int types = 0, hooks = 0, modifiers = 0;
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            var (t, h, m) = Scan(assembly, logIfAny: false);
            types += t; hooks += h; modifiers += m;
        }
        MainFile.Logger.Info($"Relic stats: found {types} relic classes: patched {hooks} relic hooks and " +
                             $"{modifiers} relic modifier hooks, tracking {RelicStats.MaxEnergyRelicCount} max energy relics.");
    }

    private static (int Types, int Hooks, int Modifiers) Scan(Assembly assembly, bool logIfAny)
    {
        try
        {
            if (assembly.IsDynamic) return default;
            lock (Lock)
            {
                int types = 0, hooks = 0, modifiers = 0;
                foreach (var type in RelicTypes(assembly))
                {
                    if (!Handled.Add(type)) continue;
                    types++;
                    hooks += RelicContext.PatchRelicType(_harmony, type);
                    modifiers += RelicStats.PatchRelicType(_harmony, type) + RewardTracker.PatchRelicType(_harmony, type);
                }
                if (logIfAny && types > 0)
                    MainFile.Logger.Info($"Relic stats: tracking {types} relics from {assembly.GetName().Name} " +
                                         $"({hooks} relic hooks, {modifiers} modifier hooks).");
                return (types, hooks, modifiers);
            }
        }
        catch (Exception e)
        {
            // This can run while another mod is loading: never let an error escape into its load.
            MainFile.Logger.Error($"Relic stats: failed to scan {assembly.FullName} for relics: {e}");
            return default;
        }
    }

    /// <summary>The concrete RelicModel subclasses in one assembly.</summary>
    private static IEnumerable<Type> RelicTypes(Assembly assembly)
    {
        Type?[] types;
        try { types = assembly.GetTypes(); }
        catch (ReflectionTypeLoadException e) { types = e.Types; }

        foreach (var type in types)
            if (type is { IsAbstract: false } && type.IsSubclassOf(typeof(RelicModel)))
                yield return type;
    }
}
