using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models;

namespace DeathCheatasStatsMod.DeathCheatasStatsModCode;

/// <summary>
/// Tracks which relic's code is currently running, so effects (block, damage, ...) can be credited to it.
///
/// Every relic hook override (e.g. Anchor.BeforeCombatStart) is patched to set <see cref="Current"/> while it runs.
/// It's an AsyncLocal, so the value flows through every await inside the relic's hook.
/// Every Hook.* dispatcher clears it again, so reactions from other models (powers, cards, other relics)
/// aren't credited to the relic that set them off.
/// </summary>
public static class RelicContext
{
    private static readonly AsyncLocal<RelicModel?> CurrentRelic = new();

    /// <summary>The relic whose hook is currently executing, or null.</summary>
    public static RelicModel? Current => CurrentRelic.Value;

    private static readonly HarmonyMethod RelicPrefix = new(typeof(RelicHookPatch), nameof(RelicHookPatch.Prefix));
    private static readonly HarmonyMethod RelicFinalizer = new(typeof(RelicHookPatch), nameof(RelicHookPatch.Finalizer));

    /// <summary>Patches the game's Hook.* dispatchers. Relic classes are patched by <see cref="PatchRelicType"/>.</summary>
    public static void Initialize(Harmony harmony)
    {
        // Runs after any stat-recording prefix on the same Hook method (those use Priority.First).
        var hookPrefix = new HarmonyMethod(typeof(HookDispatchPatch), nameof(HookDispatchPatch.Prefix))
            { priority = Priority.Last };
        var hookFinalizer = new HarmonyMethod(typeof(HookDispatchPatch), nameof(HookDispatchPatch.Finalizer));
        var hookCount = 0;
        foreach (var method in typeof(Hook).GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly))
        {
            if (method.ReturnType != typeof(Task) || method.IsGenericMethodDefinition || method.IsSpecialName) continue;
            try
            {
                harmony.Patch(method, prefix: hookPrefix, finalizer: hookFinalizer);
                hookCount++;
            }
            catch (Exception e)
            {
                MainFile.Logger.Warn($"Could not patch Hook.{method.Name}: {e.Message}");
            }
        }

        MainFile.Logger.Info($"Relic stats: patched {hookCount} hook dispatchers.");
    }

    /// <summary>
    /// Patches every hook override of one relic class (methods overriding an AbstractModel/RelicModel virtual
    /// that returns Task) so it sets <see cref="Current"/> while it runs. Returns the number of methods patched.
    /// </summary>
    public static int PatchRelicType(Harmony harmony, Type type)
    {
        var count = 0;
        foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
        {
            if (method.ReturnType != typeof(Task) || !method.IsVirtual || method.IsAbstract) continue;
            var baseType = method.GetBaseDefinition().DeclaringType;
            if (baseType != typeof(AbstractModel) && baseType != typeof(RelicModel)) continue;
            try
            {
                harmony.Patch(method, prefix: RelicPrefix, finalizer: RelicFinalizer);
                count++;
            }
            catch (Exception e)
            {
                MainFile.Logger.Warn($"Could not patch relic hook {type.Name}.{method.Name}: {e.Message}");
            }
        }
        return count;
    }

    private static class RelicHookPatch
    {
        public static void Prefix(RelicModel __instance, out RelicModel? __state)
        {
            __state = CurrentRelic.Value;
            CurrentRelic.Value = __instance;
        }

        public static void Finalizer(RelicModel? __state) => CurrentRelic.Value = __state;
    }

    private static class HookDispatchPatch
    {
        public static void Prefix(out RelicModel? __state)
        {
            __state = CurrentRelic.Value;
            CurrentRelic.Value = null;
        }

        public static void Finalizer(RelicModel? __state) => CurrentRelic.Value = __state;
    }
}
