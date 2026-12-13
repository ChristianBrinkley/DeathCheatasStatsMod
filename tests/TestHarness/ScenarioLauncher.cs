using Godot;
using MegaCrit.Sts2.Core.AutoSlay.Scenarios;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Nodes;

namespace DeathCheatasStatsMod.Tests;

/// <summary>
/// Starts the game's built-in scenario runner when the game is launched with --scenario=&lt;path&gt;.
/// The Steam build never starts it itself (NGame.IsReleaseGame() is hard-coded to true).
/// </summary>
[ModInitializer(nameof(Initialize))]
public static class ScenarioLauncher
{
    public static readonly MegaCrit.Sts2.Core.Logging.Logger Logger =
        new("DeathCheatasStatsModTests", MegaCrit.Sts2.Core.Logging.LogType.Generic);

    public static void Initialize()
    {
        if (!CommandLineHelper.HasArg("scenario"))
        {
            Logger.Info("No --scenario argument; the test harness does nothing.");
            return;
        }
        StartWhenGameExists();
    }

    // The runner waits on NGame.Instance.GameStartupComplete, so NGame must exist before it starts.
    private static void StartWhenGameExists()
    {
        if (NGame.Instance == null)
        {
            Callable.From(StartWhenGameExists).CallDeferred();
            return;
        }
        Logger.Info($"Starting scenario {CommandLineHelper.GetValue("scenario")}");
        ScenarioRunner.StartFromCommandLine();
    }
}
