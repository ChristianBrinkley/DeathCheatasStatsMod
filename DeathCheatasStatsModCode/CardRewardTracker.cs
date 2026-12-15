using System.Runtime.CompilerServices;
using HarmonyLib;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;

namespace DeathCheatasStatsMod.DeathCheatasStatsModCode;

/// <summary>
/// Stats for relics that change card rewards (Silver Crucible upgrades the cards in its first 3 rewards):
/// one activation per card reward they modify, and the cards picked from those rewards. Cards picked from card
/// rewards a relic added (White Star) are recorded the same way, with <see cref="RewardTracker"/>.
/// </summary>
/// <remarks>
/// The card reward screen flashes each modifying relic once per card every time it opens, so those flashes
/// are not counted (see <see cref="InRewardScreenRefresh"/>). Instead, an activation is counted when the
/// reward is generated, which happens once per reward.
/// </remarks>
[HarmonyPatch]
public static class CardRewardTracker
{
    /// <summary>Stat keys for picked cards: "CP&lt;n&gt;:&lt;category&gt;/&lt;entry&gt;", plus "+" if upgraded. n is the pick order.</summary>
    public const string PickPrefix = "CP";

    /// <summary>Reward cards that a relic modified, until they're picked.</summary>
    private static readonly ConditionalWeakTable<CardModel, List<RelicModel>> RewardCards = new();

    /// <summary>True while the card reward screen is laying out its cards (and flashing the relics that modified them).</summary>
    public static bool InRewardScreenRefresh { get; private set; }

    [HarmonyPatch(typeof(NCardRewardSelectionScreen), nameof(NCardRewardSelectionScreen.RefreshOptions))]
    [HarmonyPrefix]
    private static void BeforeRefresh() => InRewardScreenRefresh = true;

    [HarmonyPatch(typeof(NCardRewardSelectionScreen), nameof(NCardRewardSelectionScreen.RefreshOptions))]
    [HarmonyFinalizer]
    private static void AfterRefresh() => InRewardScreenRefresh = false;

    // Called once each time a card reward's options are rolled (including rerolls).
    [HarmonyPatch(typeof(Hook), nameof(Hook.TryModifyCardRewardOptions))]
    [HarmonyPostfix]
    private static void AfterModifyRewards(bool __result, List<CardCreationResult> cardRewardOptions, ref List<AbstractModel> modifiers)
    {
        try
        {
            if (!__result) return;
            foreach (var relic in modifiers.OfType<RelicModel>())
                if (RelicStats.NeverFlashes(relic)) // relics that flash themselves are already counted by the flash
                    RelicStatStore.Add(relic, RelicStatStore.Activations, 1);

            foreach (var option in cardRewardOptions)
            {
                var relics = option.ModifyingRelics.ToList();
                if (relics.Count > 0) RewardCards.AddOrUpdate(option.Card, relics);
            }
        }
        catch (Exception e)
        {
            MainFile.Logger.Error($"Relic stats: failed to record a modified card reward: {e}");
        }
    }

    // CardReward adds the picked card to the deck with this overload.
    [HarmonyPatch(typeof(CardPileCmd), nameof(CardPileCmd.Add),
        typeof(CardModel), typeof(PileType), typeof(CardPilePosition), typeof(AbstractModel), typeof(bool))]
    [HarmonyPrefix]
    private static void BeforeAddCard(CardModel card, PileType newPileType)
    {
        try
        {
            if (newPileType != PileType.Deck || card == null) return;
            var relics = RewardCards.TryGetValue(card, out var modifiers) ? modifiers.ToList() : new List<RelicModel>();
            RewardCards.Remove(card);
            // A card picked from a card reward a relic added (White Star, Prayer Wheel).
            if (RewardTracker.ClaimingCardReward is { } source && !relics.Contains(source)) relics.Add(source);
            if (relics.Count == 0) return;
            var cardKey = $"{card.Id.Category}/{card.Id.Entry}{(card.IsUpgraded ? "+" : "")}";
            foreach (var relic in relics)
            {
                var order = RelicStatStore.Get(relic).Keys.Count(k => k.StartsWith(PickPrefix)) + 1;
                RelicStatStore.Add(relic, $"{PickPrefix}{order}:{cardKey}", 1);
            }
        }
        catch (Exception e)
        {
            MainFile.Logger.Error($"Relic stats: failed to record a picked reward card: {e}");
        }
    }

    /// <summary>The pick order of a picked-card stat key, or null if the key isn't one.</summary>
    public static int? PickOrder(string key) => RewardTracker.ListOrder(PickPrefix, key);
}
