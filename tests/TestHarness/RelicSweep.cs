using System.Text;
using System.Text.Json;
using DeathCheatasStatsMod.DeathCheatasStatsModCode;
using HarmonyLib;
using MegaCrit.Sts2.Core.AutoSlay;
using MegaCrit.Sts2.Core.AutoSlay.Handlers;
using MegaCrit.Sts2.Core.AutoSlay.Helpers;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Rewards;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Settings;
using MegaCrit.Sts2.Core.Unlocks;
using DevConsoleType = MegaCrit.Sts2.Core.DevConsole.DevConsole;

namespace DeathCheatasStatsMod.Tests;

/// <summary>
/// Combat relic sweep, started with --relicsweep. For each relic: a fresh run (same seed), add the relic, play one
/// scripted elite fight that sets up many trigger conditions, and record what the mod tracked for the relic.
/// </summary>
/// <remarks>
/// Writes two files: the snapshot (one line per relic, stable from run to run) and the coverage report
/// (relics that recorded nothing, relics that failed, and errors the mod logged). Arguments:
/// --snapshot=&lt;path&gt;, --coverage=&lt;path&gt;, --relics=ID,ID,... (default: all), --seed=&lt;run seed&gt;.
/// </remarks>
[HarmonyPatch]
public static class RelicSweep
{
    private const string Encounter = "KNIGHTS_ELITE";
    private const int FightSeed = 1;
    private const int Turns = 6;
    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RunStartTimeout = TimeSpan.FromSeconds(60);

    // This many failures in a row means the game itself is stuck: stop and write what was recorded so far.
    private const int MaxFailuresInARow = 5;

    // Cards added to the hand on turn 1, so the fight has Attacks, Skills, a Power, exhaust, HP loss and draw.
    // Extra console commands for relics whose trigger the standard fight never creates. Run on turn 1 after the
    // setup cards, then the hand is played. Add entries as coverage grows.
    private static readonly Dictionary<string, string[]> RelicSetup = new()
    {
        ["HELICAL_DART"] = ["card SHIV Hand", "card SHIV Hand"], // triggers on playing a Shiv
    };

    private static readonly string[] SetupCards =
        ["INFLAME", "BASH", "POMMEL_STRIKE", "SHRUG_IT_OFF", "TRUE_GRIT", "BURNING_PACT", "OFFERING", "ANGER"];

    private static readonly List<string> ModErrors = new();
    private static readonly List<string> SkippedCommands = new();
    private static readonly List<string> ModWarnings = new();

    public static bool IsRequested => CommandLineHelper.HasArg("relicsweep");

    public static void Start() => TaskHelper.RunSafely(RunAsync());

    // Collect what DeathCheatasStatsMod logs while a relic is being swept.
    [HarmonyPatch(typeof(Logger), nameof(Logger.Error))]
    [HarmonyPostfix]
    private static void OnError(Logger __instance, string text)
    {
        if (ReferenceEquals(__instance, MainFile.Logger)) ModErrors.Add(text.Split('\n')[0]);
    }

    [HarmonyPatch(typeof(Logger), nameof(Logger.Warn))]
    [HarmonyPostfix]
    private static void OnWarn(Logger __instance, string text)
    {
        if (ReferenceEquals(__instance, MainFile.Logger)) ModWarnings.Add(text.Split('\n')[0]);
    }

    private static async Task RunAsync()
    {
        var exitCode = 3;
        try
        {
            await NGame.Instance!.GameStartupComplete;
            Preflight();
            var console = new DevConsoleType(shouldAllowDebugCommands: true);
            var seed = CommandLineHelper.GetValue("seed") ?? "1";
            var snapshotPath = CommandLineHelper.GetValue("snapshot") ?? "relics.snapshot.txt";
            var coveragePath = CommandLineHelper.GetValue("coverage") ?? "relics.coverage.txt";
            var resultsPath = CommandLineHelper.GetValue("results") ?? "relics.results.json";
            var results = new List<RelicResult>();
            var relicIds = SelectRelics();
            Log($"Sweeping {relicIds.Count} relics (run seed {seed}, {Encounter} with fight seed {FightSeed}).");

            var snapshot = new SortedDictionary<string, string>(StringComparer.Ordinal);
            var neverTriggered = new List<string>();
            var failed = new List<string>();
            var errors = new List<string>();
            var warnings = new List<string>();

            var failuresInARow = 0;
            for (var i = 0; i < relicIds.Count; i++)
            {
                var id = relicIds[i];
                if (failuresInARow >= MaxFailuresInARow)
                {
                    var notRun = relicIds.Skip(i).ToList();
                    Log($"Stopping: {failuresInARow} relics failed in a row. {notRun.Count} relics not swept.");
                    foreach (var skipped in notRun)
                    {
                        snapshot[skipped] = "NOT RUN (sweep stopped)";
                        results.Add(NewResult(skipped, "not run"));
                    }
                    failed.Add($"Sweep stopped after {failuresInARow} failures in a row; not swept: {string.Join(", ", notRun)}");
                    break;
                }
                Log($"[{i + 1}/{relicIds.Count}] {id}");
                ModErrors.Clear();
                ModWarnings.Clear();
                SkippedCommands.Clear();
                var result = NewResult(id, "recorded");
                var clock = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    var (stats, lines) = await SweepOne(console, id, seed);
                    snapshot[id] = stats.Count == 0
                        ? "(nothing recorded)"
                        : string.Join(";", stats.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}"));
                    if (stats.Count == 0)
                    {
                        neverTriggered.Add(id);
                        result.Status = "never triggered";
                    }
                    result.Activations = stats.TryGetValue(RelicStatStore.Activations, out var a) ? a : 0;
                    result.Lines = lines;
                    failuresInARow = 0;
                }
                catch (Exception e)
                {
                    var reason = e.Message.Split('\n')[0];
                    snapshot[id] = "FAILED: " + reason;
                    failed.Add($"{id}: {reason}");
                    failuresInARow++;
                    Log($"  failed: {reason}");
                    result.Status = "failed";
                    result.Failure = reason;
                }
                result.Snapshot = snapshot[id];
                result.Seconds = Math.Round(clock.Elapsed.TotalSeconds, 1);
                result.Errors = ModErrors.ToList();
                result.Warnings = ModWarnings.ToList();
                result.Skipped = SkippedCommands.ToList();
                results.Add(result);
                errors.AddRange(ModErrors.Select(m => $"{id}: {m}"));
                warnings.AddRange(ModWarnings.Select(m => $"{id}: {m}"));
            }

            WriteSnapshot(snapshotPath, seed, snapshot);
            WriteCoverage(coveragePath, relicIds.Count, neverTriggered, failed, errors, warnings);
            WriteResults(resultsPath, seed, results);
            Log($"Done: {relicIds.Count - neverTriggered.Count - failed.Count} recorded stats, {neverTriggered.Count} never triggered, " +
                $"{failed.Count} failed, {errors.Count} mod errors.");
            exitCode = failed.Count > 0 || errors.Count > 0 ? 1 : 0;
        }
        catch (Exception e)
        {
            Log($"Sweep aborted: {e}");
        }
        finally
        {
            NGame.Instance?.GetTree().Quit(exitCode);
        }
    }

    private static void Preflight()
    {
        SaveManager.Instance.PrefsSave.FastMode = FastModeType.Instant;
        SaveManager.Instance.SetFtuesEnabled(enabled: false);
        CombatTimeScale = double.TryParse(CommandLineHelper.GetValue("timescale"), out var t) ? t : 10.0;
        Log($"Game clock speed in combat: {CombatTimeScale}x");
    }

    // Instant mode skips most waits, but animations and enemy turns still run on the game clock. Only combat is
    // sped up: starting a run at a high clock speed stalls the game's asset loading.
    private static double CombatTimeScale = 1.0;

    private static List<string> SelectRelics()
    {
        var filter = CommandLineHelper.GetValue("relics");
        var all = ModelDb.AllRelics.Select(r => r.Id.Entry).Distinct().OrderBy(e => e, StringComparer.Ordinal).ToList();
        if (string.IsNullOrWhiteSpace(filter)) return all;
        var wanted = filter.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => s.ToUpperInvariant()).ToHashSet();
        return all.Where(wanted.Contains).ToList();
    }

    // ---------- One relic ----------

    private static async Task<(Dictionary<string, int> Stats, List<string> Lines)> SweepOne(DevConsoleType console, string relicId, string seed)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var player = await NewRun(seed);
        // Answers card choices made during combat (e.g. "exhaust a card"), which would otherwise wait for a click.
        // A fresh seeded selector per relic, so earlier relics' choices don't change this relic's.
        using var selector = CardSelectorStack.SetTestSelector(new AutoSlayCardSelector(new Rng(1)));
        var runMs = clock.ElapsedMilliseconds;
        await Run(console, player, $"relic add {relicId}");
        await HandleScreens(); // relics that open a card/relic choice when obtained
        var relic = player.Relics.LastOrDefault(r => r.Id.Entry == relicId)
                    ?? throw new InvalidOperationException("the relic was not added");

        await Run(console, player, $"fight {Encounter} {FightSeed}");
        await HandleScreens();
        var setupMs = clock.ElapsedMilliseconds;
        Godot.Engine.TimeScale = CombatTimeScale;
        try
        {
            await PlayBusyCombat(console, player, relicId);
        }
        finally
        {
            Godot.Engine.TimeScale = 1.0;
        }
        var combatMs = clock.ElapsedMilliseconds;
        await ClaimRewards(); // relics that add rewards (Amethyst Aubergine) or change them (Silver Crucible)
        Log($"  timing: new run {runMs} ms, relic and fight setup {setupMs - runMs} ms, combat {combatMs - setupMs} ms, " +
            $"rewards {clock.ElapsedMilliseconds - combatMs} ms");

        // Copy now: the next run clears the store.
        var stats = RelicStatStore.Get(relic);
        // What the tooltip would show for these stats (stats lines only; the activation line is added by the tooltip).
        var lines = RelicStats.GetLines(relic, stats);
        foreach (var line in lines) Log($"  tooltip: {line}");
        return (stats.ToDictionary(kv => kv.Key, kv => kv.Value), lines);
    }

    private static async Task<Player> NewRun(string seed)
    {
        // Time limits, so a stalled run start fails this relic instead of hanging the sweep.
        if (RunManager.Instance.IsInProgress)
            await NGame.Instance!.ReturnToMainMenu().WaitAsync(RunStartTimeout);
        var player = Player.CreateForNewRun<Ironclad>(new UnlockState(SaveManager.Instance.Progress), 1uL);
        var runState = await NGame.Instance!.StartNewSingleplayerRun(player, shouldSave: false, ActModel.GetDefaultList(),
            Array.Empty<ModifierModel>(), seed, GameMode.Standard, isCustomGame: false).WaitAsync(RunStartTimeout);
        await Until(() => runState.CurrentRoom != null && runState.CurrentRoom.RoomType != RoomType.Unassigned, "the run did not start");
        return LocalContext.GetMe(runState) ?? throw new InvalidOperationException("no local player");
    }

    /// <summary>
    /// Six turns against an elite, set up so that most trigger conditions happen at least once:
    /// card plays of every type, exhaust, HP loss and dropping below half HP, a potion, debuffs on the player,
    /// enemies dying one at a time, and turns ending.
    /// </summary>
    private static async Task PlayBusyCombat(DevConsoleType console, Player player, string relicId)
    {
        await Until(() => IsPlayableTurnAfter(player, 0), "combat did not start");
        var lastTurn = 0;
        while (CombatManager.Instance.IsInProgress)
        {
            await Until(() => IsPlayableTurnAfter(player, lastTurn) || !CombatManager.Instance.IsInProgress,
                $"no playable turn after turn {lastTurn}");
            if (!CombatManager.Instance.IsInProgress) break;
            var turn = lastTurn = player.PlayerCombatState!.TurnNumber;
            var creature = player.Creature;

            if (turn >= 3 && creature.CurrentHp < creature.MaxHp) await TryRun(console, player, $"heal {creature.MaxHp} 0");
            await TryRun(console, player, "energy 10");
            switch (turn)
            {
                case 2:
                    var toHalf = creature.CurrentHp - (int)(creature.MaxHp * 0.4m);
                    if (toHalf > 0) await TryRun(console, player, $"damage {toHalf} 0");
                    await TryRun(console, player, "potion BLOCK_POTION");
                    await UsePotions(player);
                    break;
                case 3:
                    await TryRun(console, player, "power WEAK_POWER 2 0");
                    await TryRun(console, player, "power VULNERABLE_POWER 2 0");
                    await TryRun(console, player, "power FRAIL_POWER 2 0");
                    break;
                case 4:
                    if (CombatManager.Instance.DebugOnlyGetState()?.Enemies.Count(e => e.IsAlive) > 1)
                        await TryRun(console, player, "kill 0");
                    break;
            }

            await PlayHand(player, turn);
            if (!CombatManager.Instance.IsInProgress) break;

            // The setup cards go in after the drawn hand is played, half on turn 1 and half on turn 2,
            // so the hand (max 10) has room for them.
            if (turn <= 2)
            {
                var half = (SetupCards.Length + 1) / 2;
                foreach (var card in turn == 1 ? SetupCards.Take(half) : SetupCards.Skip(half))
                    await TryRun(console, player, $"card {card} Hand");
                if (turn == 1 && RelicSetup.TryGetValue(relicId, out var extra))
                    foreach (var command in extra) await TryRun(console, player, command);
                await TryRun(console, player, "energy 10");
                await PlayHand(player, turn);
                if (!CombatManager.Instance.IsInProgress) break;
            }

            if (turn >= Turns)
            {
                await Run(console, player, "win");
                break;
            }
            if (player.PlayerCombatState is { Phase: PlayerTurnPhase.Play } state && state.TurnNumber == turn)
                PlayerCmd.EndTurn(player, canBackOut: false);
        }
        await Until(() => !CombatManager.Instance.IsInProgress, "combat did not end");
    }

    // Like AutoSlay's CombatRoomHandler, but in hand order (deterministic) instead of random.
    private static async Task PlayHand(Player player, int turn)
    {
        var tried = new HashSet<CardModel>();
        for (var played = 0; played < 30; played++)
        {
            if (player.PlayerCombatState is not { Phase: PlayerTurnPhase.Play } state || state.TurnNumber != turn) return;
            var card = PileType.Hand.GetPile(player).Cards
                .FirstOrDefault(c => !tried.Contains(c) && c.CanPlay(out UnplayableReason _, out AbstractModel? _));
            if (card == null) return;
            tried.Add(card);
            Creature? target = card.TargetType == TargetType.AnyEnemy
                ? card.CombatState?.HittableEnemies.FirstOrDefault()
                : null;
            await CardCmd.AutoPlay(new BlockingPlayerChoiceContext(), card, target).WaitAsync(StepTimeout);
            await Task.Delay(50);
            if (!CombatManager.Instance.IsInProgress) return;
        }
    }

    private static async Task UsePotions(Player player)
    {
        foreach (var potion in player.Potions.ToList())
        {
            Creature? target = potion.TargetType switch
            {
                TargetType.AnyEnemy => player.Creature.CombatState?.HittableEnemies.FirstOrDefault(),
                TargetType.AnyAlly or TargetType.AnyPlayer or TargetType.Self => player.Creature,
                _ => null,
            };
            potion.EnqueueManualUse(target);
            await Task.Delay(300);
        }
    }

    private static bool IsPlayableTurnAfter(Player player, int turn) =>
        player.PlayerCombatState is { Phase: PlayerTurnPhase.Play } state && state.TurnNumber > turn;

    // ---------- Screens opened by relics (card choices, transforms, ...) ----------

    private static Dictionary<Type, IScreenHandler>? _screenHandlers;

    /// <summary>Closes any choice screen on top, using AutoSlay's handlers (they pick at random from a fixed seed).</summary>
    private static async Task HandleScreens()
    {
        _screenHandlers ??= (Dictionary<Type, IScreenHandler>)AccessTools.Field(typeof(AutoSlayer), "_screenHandlers")
            .GetValue(new AutoSlayer())!;
        var rng = new Rng(1);
        for (var i = 0; i < 10; i++)
        {
            await NGame.Instance!.AwaitProcessFrame(CancellationToken.None);
            var top = NOverlayStack.Instance?.Peek();
            if (top == null || !_screenHandlers.TryGetValue(top.GetType(), out var handler)) return;
            Log($"  closing {top.GetType().Name}");
            await handler.HandleAsync(rng, CancellationToken.None).WaitAsync(StepTimeout);
        }
    }

    private static readonly AccessTools.FieldRef<NCardRewardSelectionScreen, TaskCompletionSource<int?>?> CardPickPending =
        AccessTools.FieldRefAccess<NCardRewardSelectionScreen, TaskCompletionSource<int?>?>("_completionSource");

    /// <summary>
    /// Takes every combat reward (the first card of card rewards), then proceeds. Like AutoSlay's
    /// RewardsScreenHandler, but it waits for the screen to change instead of a fixed half second per click.
    /// </summary>
    private static async Task ClaimRewards()
    {
        await Until(() => NOverlayStack.Instance?.Peek() is NRewardsScreen, "the rewards screen did not open");
        var tried = new HashSet<NRewardButton>();
        for (var step = 0; step < 20; step++)
        {
            var top = NOverlayStack.Instance?.Peek();
            switch (top)
            {
                case NCardRewardSelectionScreen cards:
                    // Pressing a card skips the screen's 0.35 s click lockout; it only needs the screen to be waiting.
                    await Until(() => CardPickPending(cards) != null, "the card reward screen is not waiting for a pick");
                    var holder = UiHelper.FindAll<NCardHolder>(cards).FirstOrDefault()
                                 ?? throw new InvalidOperationException("the card reward has no cards");
                    holder.EmitSignal(NCardHolder.SignalName.Pressed, holder);
                    await Until(() => NOverlayStack.Instance?.Peek() != cards, "the card reward screen did not close");
                    continue;
                case NRewardsScreen rewards:
                    var hasPotionSlot = LocalContext.GetMe(RunManager.Instance.DebugOnlyGetState())?.HasOpenPotionSlots == true;
                    var button = UiHelper.FindAll<NRewardButton>(rewards).FirstOrDefault(b =>
                        b.IsEnabled && !tried.Contains(b) && (b.Reward is not PotionReward || hasPotionSlot));
                    if (button == null)
                    {
                        var proceed = UiHelper.FindFirst<NProceedButton>(rewards);
                        if (proceed == null) return;
                        proceed.ForceClick();
                        await Until(() => !Godot.GodotObject.IsInstanceValid(rewards) || NOverlayStack.Instance?.Peek() != rewards
                                          || (NMapScreen.Instance?.IsOpen ?? false), "the rewards screen did not close");
                        return;
                    }
                    tried.Add(button);
                    button.ForceClick();
                    // Done when the reward is taken (its button goes away) or it opened a screen (card reward).
                    await Until(() => !Godot.GodotObject.IsInstanceValid(button) || !button.IsEnabled || !button.IsVisibleInTree()
                                      || NOverlayStack.Instance?.Peek() != rewards, "a reward was not taken");
                    continue;
                default:
                    // Something else opened (e.g. a relic's pickup choice): close it with AutoSlay's handlers.
                    await HandleScreens();
                    if (NOverlayStack.Instance?.Peek() == top) return;
                    continue;
            }
        }
    }

    // ---------- Helpers ----------

    private static async Task Run(DevConsoleType console, Player player, string command)
    {
        var result = console.ProcessNetCommand(player, command);
        if (!result.success) throw new InvalidOperationException($"'{command}' failed: {result.msg}");
        if (result.task != null) await result.task.WaitAsync(StepTimeout);
        await NGame.Instance!.AwaitProcessFrame(CancellationToken.None);
        await NGame.Instance!.AwaitProcessFrame(CancellationToken.None);
    }

    /// <summary>Like <see cref="Run"/>, but a failure only gets logged (e.g. Sozu blocks potions).</summary>
    private static async Task TryRun(DevConsoleType console, Player player, string command)
    {
        try
        {
            await Run(console, player, command);
        }
        catch (Exception e)
        {
            var reason = e.Message.Split('\n')[0];
            SkippedCommands.Add(reason);
            Log($"  skipped: {reason}");
        }
    }

    private static Task Until(Func<bool> condition, string what) =>
        WaitHelper.Until(condition, CancellationToken.None, StepTimeout, what);

    private static void Log(string text) => ScenarioLauncher.Logger.Info("[Sweep] " + text);

    private static void WriteSnapshot(string path, string seed, SortedDictionary<string, string> snapshot)
    {
        var sb = new StringBuilder();
        sb.Append($"# Relic sweep snapshot: Ironclad, run seed {seed}, {Encounter} (fight seed {FightSeed}), {Turns} turns.\n");
        sb.Append("# Regenerate with: tests/run_tests.ps1 -Sweep -UpdateSnapshot\n");
        foreach (var (id, stats) in snapshot) sb.Append(id).Append('\t').Append(stats).Append('\n');
        File.WriteAllText(path, sb.ToString());
    }

    // ---------- Results for the HTML report (tests/report_template.html) ----------

    private sealed class RelicResult
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Rarity { get; set; } = "";
        public string Description { get; set; } = "";
        public string Status { get; set; } = "";
        public string Snapshot { get; set; } = "";
        public int Activations { get; set; }
        public List<string> Lines { get; set; } = new();
        public string? Failure { get; set; }
        public double Seconds { get; set; }
        public List<string> Errors { get; set; } = new();
        public List<string> Warnings { get; set; } = new();
        public List<string> Skipped { get; set; } = new();
    }

    private static RelicResult NewResult(string id, string status)
    {
        var result = new RelicResult { Id = id, Name = id, Status = status };
        var relic = ModelDb.AllRelics.FirstOrDefault(r => r.Id.Entry == id);
        if (relic == null) return result;
        try
        {
            result.Name = relic.Title.GetFormattedText();
            result.Rarity = relic.Rarity.ToString();
            result.Description = relic.DynamicDescription.GetFormattedText();
        }
        catch (Exception)
        {
            // Some text needs a relic in a run to format; the id is enough then.
        }
        return result;
    }

    private static void WriteResults(string path, string seed, List<RelicResult> results)
    {
        var data = new
        {
            Setup = $"Ironclad, run seed {seed}, {Encounter} (fight seed {FightSeed}), {Turns} turns, combat at {CombatTimeScale}x",
            Finished = DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
            Relics = results.OrderBy(r => r.Id, StringComparer.Ordinal),
        };
        File.WriteAllText(path, JsonSerializer.Serialize(data, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
    }

    private static void WriteCoverage(string path, int total, List<string> never, List<string> failed,
        List<string> errors, List<string> warnings)
    {
        var sb = new StringBuilder();
        sb.Append($"Relics swept: {total}\n");
        sb.Append($"Recorded stats: {total - never.Count - failed.Count}\n\n");
        Section(sb, "NEVER TRIGGERED (nothing recorded: the sweep doesn't test these yet)", never);
        Section(sb, "FAILED (the sweep could not finish the relic's fight)", failed);
        Section(sb, "MOD ERRORS (logged by DeathCheatasStatsMod)", errors);
        Section(sb, "MOD WARNINGS", warnings);
        File.WriteAllText(path, sb.ToString());
    }

    private static void Section(StringBuilder sb, string title, List<string> items)
    {
        sb.Append($"{title}: {items.Count}\n");
        foreach (var item in items) sb.Append("  ").Append(item).Append('\n');
        sb.Append('\n');
    }
}
