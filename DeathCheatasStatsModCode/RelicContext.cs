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

    public static void Initialize(Harmony harmony)
    {
        var relicPrefix = new HarmonyMethod(typeof(RelicHookPatch), nameof(RelicHookPatch.Prefix));
        var relicFinalizer = new HarmonyMethod(typeof(RelicHookPatch), nameof(RelicHookPatch.Finalizer));
        var relicCount = 0;
        foreach (var method in FindRelicTaskHooks())
        {
            try
            {
                harmony.Patch(method, prefix: relicPrefix, finalizer: relicFinalizer);
                relicCount++;
            }
            catch (Exception e)
            {
                MainFile.Logger.Warn($"Could not patch relic hook {method.DeclaringType?.Name}.{method.Name}: {e.Message}");
            }
        }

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

        MainFile.Logger.Info($"Relic stats: patched {relicCount} relic hooks and {hookCount} hook dispatchers.");
    }

    /// <summary>All concrete relic methods that override an AbstractModel/RelicModel virtual returning Task.</summary>
    private static IEnumerable<MethodInfo> FindRelicTaskHooks()
    {
        foreach (var type in RelicTypes())
        {
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if (method.ReturnType != typeof(Task) || !method.IsVirtual || method.IsAbstract) continue;
                var baseType = method.GetBaseDefinition().DeclaringType;
                if (baseType == typeof(AbstractModel) || baseType == typeof(RelicModel))
                    yield return method;
            }
        }
    }

    /// <summary>Every concrete RelicModel subclass in the game and in any mod loaded so far.</summary>
    public static IEnumerable<Type> RelicTypes()
    {
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly.IsDynamic) continue;
            Type?[] types;
            try { types = assembly.GetTypes(); }
            catch (ReflectionTypeLoadException e) { types = e.Types; }
            catch { continue; }

            foreach (var type in types)
                if (type is { IsAbstract: false } && type.IsSubclassOf(typeof(RelicModel)))
                    yield return type;
        }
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
