using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Modding;

namespace DeathCheatasStatsMod.DeathCheatasStatsModCode;

//You're recommended but not required to keep all your code in this package and all your assets in the DeathCheatasStatsMod folder.
[ModInitializer(nameof(Initialize))]
public partial class MainFile : Node
{
    public const string ModId = "DeathCheatasStatsMod"; //At the moment, this is used only for the Logger and harmony names.

    public static MegaCrit.Sts2.Core.Logging.Logger Logger { get; } = new(ModId, MegaCrit.Sts2.Core.Logging.LogType.Generic);

    public static void Initialize()
    {
        var assembly = Assembly.GetExecutingAssembly();

        //If you want to use scripts defined in your mod for Godot scenes, uncomment the following line.
        //Godot.Bridge.ScriptManagerBridge.LookupScriptsInAssembly(assembly);
     
        RelicStatStore.Initialize();
        StatsConfig.Register();

        Harmony harmony = new(ModId);

        harmony.PatchAll(assembly);

        // These patch every relic subclass dynamically, so they can't use [HarmonyPatch] attributes.
        RelicStats.Initialize(harmony);
        RelicContext.Initialize(harmony);
        RelicTypeScanner.Initialize(harmony); // patches each relic class, including ones from mods loaded later
    }
}
