using DeathCheatasStatsMod.DeathCheatasStatsModCode;
using Godot;
using MegaCrit.Sts2.Core.AutoSlay.Helpers;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.DevConsole;
using MegaCrit.Sts2.Core.DevConsole.ConsoleCommands;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Rewards;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;

namespace DeathCheatasStatsMod.Tests;

/// <summary>
/// Console command for scenarios: drives the post-combat card reward like a player would, and checks the
/// stats the mod recorded.
/// <list type="bullet">
/// <item><c>cardreward open</c>: click the card reward on the rewards screen.</item>
/// <item><c>cardreward skip</c>: close the card reward screen without picking (the reward stays).</item>
/// <item><c>cardreward pick</c>: pick a card (the first upgraded one, else the first).</item>
/// <item><c>cardreward proceed</c>: leave the rewards screen.</item>
/// <item><c>cardreward check &lt;RELIC_ID&gt; &lt;activations&gt; &lt;picks&gt;</c>: the relic's activation count is
/// &lt;activations&gt;, and its picked cards are the first &lt;picks&gt; cards picked here, in order.</item>
/// </list>
/// </summary>
public class CardRewardTestCmd : AbstractConsoleCmd
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    /// <summary>Every card picked with `cardreward pick`, as "category/entry" plus "+" if upgraded.</summary>
    private static readonly List<string> Picked = new();

    public override string CmdName => "cardreward";
    public override string Args => "open|skip|pick|proceed|check <relic-id> <activations> <picks>";
    public override string Description => "Test harness: drive the card reward screen and check relic stats.";
    public override bool IsNetworked => false;

    public override CmdResult Process(Player? issuingPlayer, string[] args)
    {
        if (args.Length == 0) return new CmdResult(false, "Usage: cardreward " + Args);
        try
        {
            return args[0] switch
            {
                "open" => Open(),
                "skip" => Skip(),
                "pick" => Pick(),
                "proceed" => Proceed(),
                "check" when args.Length == 4 => Check(issuingPlayer, args[1], args[2], args[3]),
                _ => new CmdResult(false, "Usage: cardreward " + Args),
            };
        }
        catch (Exception e)
        {
            return new CmdResult(false, $"{e.GetType().Name}: {e.Message}");
        }
    }

    private static T? Top<T>() where T : class => NOverlayStack.Instance?.Peek() as T;

    private static CmdResult Open() => new(OpenAsync(), true, "Opening the card reward");

    private static async Task OpenAsync()
    {
        // After `win`, the rewards screen takes a moment to appear.
        NRewardButton? button = null;
        await WaitHelper.Until(() =>
        {
            var rewards = Top<NRewardsScreen>();
            button = rewards == null ? null
                : UiHelper.FindAll<NRewardButton>(rewards).FirstOrDefault(b => b.IsEnabled && b.Reward is CardReward);
            return button != null;
        }, CancellationToken.None, Timeout, "No rewards screen with a card reward appeared.");
        await UiHelper.Click(button!, 100);
        await WaitHelper.Until(() => Top<NCardRewardSelectionScreen>() != null, CancellationToken.None, Timeout,
            "The card reward screen did not open.");
        await Task.Delay(500); // the screen ignores picks for 0.35s after opening
    }

    private static CmdResult Skip()
    {
        var screen = Top<NCardRewardSelectionScreen>();
        if (screen == null) return new CmdResult(false, "The card reward screen is not open.");
        // The first alternative is "Skip", which closes the screen and keeps the reward.
        var skip = UiHelper.FindAll<NCardRewardAlternativeButton>(screen).FirstOrDefault();
        if (skip == null) return new CmdResult(false, "The card reward screen has no Skip button.");
        return new CmdResult(CloseAsync(screen, () => UiHelper.Click(skip, 100)), true, "Skipping the card reward");
    }

    private static CmdResult Pick()
    {
        var screen = Top<NCardRewardSelectionScreen>();
        if (screen == null) return new CmdResult(false, "The card reward screen is not open.");
        var holders = UiHelper.FindAll<NCardHolder>(screen);
        var holder = holders.FirstOrDefault(h => h.CardModel?.IsUpgraded == true) ?? holders.FirstOrDefault();
        if (holder?.CardModel == null) return new CmdResult(false, "The card reward screen has no cards.");
        var card = holder.CardModel;
        Picked.Add($"{card.Id.Category}/{card.Id.Entry}{(card.IsUpgraded ? "+" : "")}");
        return new CmdResult(CloseAsync(screen, () =>
        {
            holder.EmitSignal(NCardHolder.SignalName.Pressed, holder);
            return Task.CompletedTask;
        }), true, $"Picking {card.Id.Entry}{(card.IsUpgraded ? "+" : "")}");
    }

    private static async Task CloseAsync(NCardRewardSelectionScreen screen, Func<Task> action)
    {
        await action();
        await WaitHelper.Until(() => !GodotObject.IsInstanceValid(screen) || !screen.IsVisibleInTree(),
            CancellationToken.None, Timeout, "The card reward screen did not close.");
        await WaitHelper.Until(() => Top<NRewardsScreen>() != null || Top<NCardRewardSelectionScreen>() == null,
            CancellationToken.None, Timeout, "Did not return to the rewards screen.");
    }

    private static CmdResult Proceed()
    {
        var rewards = Top<NRewardsScreen>();
        if (rewards == null) return new CmdResult(false, "The rewards screen is not open.");
        var proceed = UiHelper.FindFirst<NProceedButton>(rewards);
        if (proceed == null) return new CmdResult(false, "The rewards screen has no proceed button.");
        return new CmdResult(ProceedAsync(rewards, proceed), true, "Leaving the rewards screen");
    }

    private static async Task ProceedAsync(NRewardsScreen rewards, NProceedButton proceed)
    {
        await UiHelper.Click(proceed, 100);
        // Like AutoSlay's RewardsScreenHandler: done when the screen is gone or the map has opened over it.
        await WaitHelper.Until(() => !GodotObject.IsInstanceValid(rewards) || Top<NRewardsScreen>() != rewards
                                     || (NMapScreen.Instance?.IsOpen ?? false),
            CancellationToken.None, Timeout, "The rewards screen did not close and the map did not open.");
    }

    private static CmdResult Check(Player? player, string relicId, string activationsArg, string picksArg)
    {
        player ??= LocalContext.GetMe(RunManager.Instance.DebugOnlyGetState());
        if (player == null) return new CmdResult(false, "No player.");
        if (!int.TryParse(activationsArg, out var expectedActivations) || !int.TryParse(picksArg, out var pickCount))
            return new CmdResult(false, "Activations and picks must be numbers.");
        if (pickCount > Picked.Count)
            return new CmdResult(false, $"Expected {pickCount} picks, but the scenario only picked {Picked.Count} cards.");

        var relic = player.Relics.FirstOrDefault(r => r.Id.Entry.Equals(relicId, StringComparison.OrdinalIgnoreCase));
        if (relic == null) return new CmdResult(false, $"The player has no {relicId}.");

        var stats = RelicStatStore.Get(relic);
        var activations = stats.GetValueOrDefault(RelicStatStore.Activations);
        var picks = stats.Keys
            .Select(k => (Order: CardRewardTracker.PickOrder(k), Key: k))
            .Where(p => p.Order != null)
            .OrderBy(p => p.Order)
            .Select(p => p.Key[(p.Key.IndexOf(':') + 1)..])
            .ToList();
        var expectedPicks = Picked.Take(pickCount).ToList();
        var all = string.Join(";", stats.Select(kv => $"{kv.Key}={kv.Value}"));

        var errors = new List<string>();
        if (activations != expectedActivations)
            errors.Add($"activations {activations}, expected {expectedActivations}");
        if (!picks.SequenceEqual(expectedPicks))
            errors.Add($"picks [{string.Join(", ", picks)}], expected [{string.Join(", ", expectedPicks)}]");

        return errors.Count == 0
            ? new CmdResult(true, $"PASS {relicId}: {all}")
            : new CmdResult(false, $"FAIL {relicId}: {string.Join("; ", errors)}. Stats: {all}");
    }
}
