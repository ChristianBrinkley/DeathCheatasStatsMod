using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Audio.Debug;
using MegaCrit.Sts2.Core.AutoSlay.Scenarios;
using MegaCrit.Sts2.Core.Nodes.Audio;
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
        if (!CommandLineHelper.HasArg("scenario") && !RelicSweep.IsRequested)
        {
            Logger.Info("No --scenario or --relicsweep argument; the test harness does nothing.");
            return;
        }
        new Harmony("DeathCheatasStatsModTests").PatchAll(typeof(ScenarioLauncher).Assembly);
        StartWhenGameExists();
    }

    // Both runners wait on NGame.Instance.GameStartupComplete, so NGame must exist before they start.
    private static void StartWhenGameExists()
    {
        if (NGame.Instance == null)
        {
            Callable.From(StartWhenGameExists).CallDeferred();
            return;
        }
        TaskHelper.RunSafely(MuteAudio());
        if (RelicSweep.IsRequested)
        {
            Logger.Info("Starting the relic sweep");
            RelicSweep.Start();
            return;
        }
        Logger.Info($"Starting scenario {CommandLineHelper.GetValue("scenario")}");
        ScenarioRunner.StartFromCommandLine();
    }

    /// <summary>
    /// Silences the game for the test session. Only the live volume is set, not the saved settings, so the
    /// player's volume is unchanged the next time the game starts normally.
    /// </summary>
    private static async Task MuteAudio()
    {
        // Game startup applies the saved volumes partway through, so mute again once startup is done.
        SetVolumeToZero();
        await NGame.Instance!.GameStartupComplete;
        SetVolumeToZero();
        Logger.Info("Audio muted for the test session.");
    }

    private static void SetVolumeToZero()
    {
        NAudioManager.Instance?.SetMasterVol(0f);
        NDebugAudioManager.Instance?.SetMasterAudioVolume(0f);
    }
}
