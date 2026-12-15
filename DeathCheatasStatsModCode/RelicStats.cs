using System.Collections;
using System.Globalization;
using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Powers;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;

namespace DeathCheatasStatsMod.DeathCheatasStatsModCode;

/// <summary>
/// Records what each relic actually contributed during the run (block gained, damage dealt, powers applied, ...).
///
/// Direct effects: when a relic's hook is running (<see cref="RelicContext.Current"/>), the game's own
/// result notifications (Hook.AfterBlockGained, ...) are credited to that relic.
///
/// Modifier effects (Pen Nib, Bag of Preparation, ...): each relic Modify* override records how much it changed
/// the value as "pending". The game only calls Hook.AfterModifying* when a modification was really applied
/// (never for previews), so the pending amount is committed only then.
/// </summary>
public static class RelicStats
{
    // Stat keys. Power and orb stats are "PG:<id>" (power gained by the owner), "PA:<id>" (power applied to
    // others), "PT:<id>" (power gained by the owner for one turn, e.g. Reptile Trinket's Strength) and
    // "O:<id>" (orb channeled), where <id> is "<category>/<entry>" of the model's ModelId.
    private const string Block = "Block", Damage = "Damage", Heal = "Heal", Draw = "Draw", Energy = "Energy",
        Gold = "Gold", MaxHp = "MaxHp", Stars = "Stars",
        ExtraBlock = "Block+", ExtraDamage = "Damage+", ExtraDraw = "Draw+", ExtraEnergy = "Energy+",
        ExtraGold = "Gold+", Prevented = "Prevented", EnergyPerTurn = "MaxEnergy";

    private static readonly (string Key, string Label)[] FixedLabels =
    [
        (Block, "Block gained"), (ExtraBlock, "Extra block"),
        (Damage, "Damage dealt"), (ExtraDamage, "Extra damage"), (Prevented, "Damage prevented"),
        (Heal, "HP healed"), (MaxHp, "Max HP gained"),
        (Draw, "Cards drawn"), (ExtraDraw, "Extra cards drawn"),
        (EnergyPerTurn, "Energy provided"), (Energy, "Energy gained"), (ExtraEnergy, "Extra energy"),
        (Stars, "Stars gained"),
        (Gold, "Gold gained"), (ExtraGold, "Extra gold"),
    ];

    // ---------- Public API ----------

    /// <summary>Display lines ("Block gained: 132") for every non-zero stat in the given stats (from the current
    /// run or a past one), in a stable order.</summary>
    public static List<string> GetLines(RelicModel relic, IReadOnlyDictionary<string, int> savedStats)
    {
        var stats = new Dictionary<string, int>(savedStats);
        stats.Remove(RelicStatStore.Activations);
        foreach (var key in stats.Where(kv => kv.Value == 0).Select(kv => kv.Key).ToList())
            stats.Remove(key);
        // Show 0 for stats the relic is expected to produce but hasn't yet.
        foreach (var key in ExpectedKeys(relic))
            stats.TryAdd(key, 0);

        var lines = new List<string>();
        foreach (var (key, label) in FixedLabels)
            if (stats.TryGetValue(key, out var v))
                lines.Add($"{label}: {v}");
        foreach (var (key, v) in stats.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (key.StartsWith("PG:")) lines.Add($"{ModelName<PowerModel>(key[3..])} gained: {v}");
            else if (key.StartsWith("PA:")) lines.Add($"{ModelName<PowerModel>(key[3..])} applied: {v}");
            else if (key.StartsWith("PT:")) lines.Add($"Temporary {ModelName<PowerModel>(key[3..])} gained: {v}");
            else if (key.StartsWith("O:")) lines.Add($"{ModelName<OrbModel>(key[2..])} channeled: {v}");
        }

        // Cards picked from card rewards the relic modified or added (Silver Crucible, White Star), and relics
        // obtained from relic rewards it added (Black Star), in order.
        AddList(lines, stats, CardRewardTracker.PickPrefix, "Cards picked:", CardName);
        AddList(lines, stats, RewardTracker.RelicPrefix, "Relics obtained:", ModelName<RelicModel>);
        return lines;
    }

    /// <summary>Adds a heading and one "- name" line per ordered-list stat key ("&lt;prefix&gt;&lt;n&gt;:&lt;id&gt;").</summary>
    private static void AddList(List<string> lines, Dictionary<string, int> stats, string prefix, string heading,
        Func<string, string> name)
    {
        var items = stats.Keys
            .Select(key => (Order: RewardTracker.ListOrder(prefix, key), Key: key))
            .Where(p => p.Order != null)
            .OrderBy(p => p.Order)
            .Select(p => name(p.Key[(p.Key.IndexOf(':') + 1)..]))
            .ToList();
        if (items.Count == 0) return;
        lines.Add(heading);
        lines.AddRange(items.Select(item => $"- {item}"));
    }

    public static void Initialize(Harmony harmony)
    {
        // Direct effects. Priority.First so they run before RelicContext clears the current relic.
        Prefix(harmony, typeof(Hook), nameof(Hook.AfterBlockGained), nameof(OnBlockGained));
        Prefix(harmony, typeof(Hook), nameof(Hook.AfterDamageReceived), nameof(OnDamageReceived));
        Prefix(harmony, typeof(Hook), nameof(Hook.AfterCurrentHpChanged), nameof(OnCurrentHpChanged));
        Prefix(harmony, typeof(Hook), nameof(Hook.AfterCardDrawn), nameof(OnCardDrawn));
        Prefix(harmony, typeof(Hook), nameof(Hook.AfterPowerAmountChanged), nameof(OnPowerAmountChanged));
        Prefix(harmony, typeof(Hook), nameof(Hook.AfterOrbChanneled), nameof(OnOrbChanneled));
        Prefix(harmony, typeof(PlayerCmd), nameof(PlayerCmd.GainEnergy), nameof(OnGainEnergy));
        Prefix(harmony, typeof(PlayerCmd), nameof(PlayerCmd.GainGold), nameof(OnGainGold));
        Prefix(harmony, typeof(PlayerCmd), nameof(PlayerCmd.GainStars), nameof(OnGainStars));
        Prefix(harmony, typeof(CreatureCmd), nameof(CreatureCmd.GainMaxHp), nameof(OnGainMaxHp), nameof(RestoreMaxHpFlag));
        Prefix(harmony, typeof(CreatureCmd), nameof(CreatureCmd.Heal), nameof(OnHealStart), nameof(RestoreHealFlag));

        // Modifier effects: reset pending amounts at the start of each Modify pass...
        Prefix(harmony, typeof(Hook), nameof(Hook.ModifyBlock), nameof(ResetBlock));
        Prefix(harmony, typeof(Hook), nameof(Hook.ModifyDamage), nameof(ResetDamage));
        Prefix(harmony, typeof(Hook), "ModifyDamageInternal", nameof(ResetDamage));
        Prefix(harmony, typeof(Hook), nameof(Hook.ModifyHandDraw), nameof(ResetDraw));
        Prefix(harmony, typeof(Hook), nameof(Hook.ModifyEnergyGain), nameof(ResetEnergy));
        Prefix(harmony, typeof(Hook), nameof(Hook.ModifyGoldGained), nameof(ResetGold));
        Prefix(harmony, typeof(Hook), nameof(Hook.ModifyHpLost), nameof(ResetPrevented));
        // ...and commit them when the game confirms the modification was applied.
        Prefix(harmony, typeof(Hook), nameof(Hook.AfterModifyingBlockAmount), nameof(CommitBlock));
        Prefix(harmony, typeof(Hook), nameof(Hook.AfterModifyingDamageAmount), nameof(CommitDamage));
        Prefix(harmony, typeof(Hook), nameof(Hook.AfterModifyingHandDraw), nameof(CommitDraw));
        Prefix(harmony, typeof(Hook), nameof(Hook.AfterModifyingEnergyGain), nameof(CommitEnergy));
        Prefix(harmony, typeof(Hook), nameof(Hook.AfterModifyingGoldGained), nameof(CommitGold));
        Prefix(harmony, typeof(Hook), nameof(Hook.AfterModifyingHpLostBeforeOsty), nameof(CommitPrevented));
        Prefix(harmony, typeof(Hook), nameof(Hook.AfterModifyingHpLostAfterOsty), nameof(CommitPrevented));

        Prefix(harmony, typeof(Hook), nameof(Hook.AfterEnergyReset), nameof(OnEnergyReset));
    }

    /// <summary>
    /// Per relic type setup, run once for each relic type by <see cref="RelicTypeScanner"/>: patches the type's
    /// Modify* overrides and notes whether it changes max energy. Returns the number of methods patched.
    /// </summary>
    public static int PatchRelicType(Harmony harmony, Type type)
    {
        var maxEnergy = type.GetMethod(nameof(AbstractModel.ModifyMaxEnergy), BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (maxEnergy != null && maxEnergy.DeclaringType != typeof(AbstractModel))
            MaxEnergyRelicTypes.Add(type);
        return PatchRelicModifiers(harmony, type);
    }

    // ---------- Expected stats (shown as 0 before the relic first activates) ----------

    // Static part of the prediction (which modifier hooks a relic type overrides), cached per type.
    private static readonly Dictionary<Type, HashSet<string>> ModifierKindsByType = new();

    private static HashSet<string> ModifierKinds(Type type)
    {
        if (ModifierKindsByType.TryGetValue(type, out var kinds)) return kinds;
        kinds = new HashSet<string>();
        foreach (var (hookName, info) in ModifierHooks)
        {
            var method = type.GetMethod(hookName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (method != null && method.DeclaringType != typeof(AbstractModel)) kinds.Add(info.Kind);
        }
        if (MaxEnergyRelicTypes.Contains(type)) kinds.Add(EnergyPerTurn);
        ModifierKindsByType[type] = kinds;
        return kinds;
    }

    // Recorded by the scan when a relic's code calls RelicModel.Flash (which counts as an activation).
    private const string FlashCall = "RelicModel.Flash";

    /// <summary>
    /// True for relics that never call Flash (Strike Dummy, Miniature Cannon, Ring of the Snake, ...).
    /// They change values silently, so their modifier effects are counted as activations instead.
    /// </summary>
    public static bool NeverFlashes(RelicModel relic) => !CalledCommands(relic.GetType()).Contains(FlashCall);

    // Relic type -> "Class.Method" of every MegaCrit *Cmd method its code calls (plus FlashCall). Cached per type.
    private static readonly Dictionary<Type, HashSet<string>> CommandsByType = new();

    /// <summary>
    /// Scans the relic's compiled code (its own methods, the compiler-generated classes for its async
    /// methods and lambdas, and its base classes up to RelicModel) for calls to game commands.
    /// Runs on whatever relic code is installed, so it adapts to game updates and modded relics.
    /// </summary>
    private static HashSet<string> CalledCommands(Type relicType)
    {
        if (CommandsByType.TryGetValue(relicType, out var calls)) return calls;
        calls = new HashSet<string>();
        for (var type = relicType; type != null && type != typeof(RelicModel); type = type.BaseType)
            ScanType(type, calls);
        CommandsByType[relicType] = calls;
        return calls;
    }

    private static void ScanType(Type type, HashSet<string> calls)
    {
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance |
                                 BindingFlags.Static | BindingFlags.DeclaredOnly;
        foreach (var method in type.GetMethods(all))
            ScanMethod(method, calls);
        foreach (var nested in type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
            ScanType(nested, calls);
    }

    private static void ScanMethod(MethodInfo method, HashSet<string> calls)
    {
        byte[]? il;
        try { il = method.GetMethodBody()?.GetILAsByteArray(); }
        catch { return; }
        if (il == null) return;

        for (var i = 0; i + 4 < il.Length; i++)
        {
            if (il[i] != 0x28 && il[i] != 0x6F) continue; // call / callvirt
            var token = BitConverter.ToInt32(il, i + 1);
            var table = token >>> 24;
            if (table != 0x06 && table != 0x0A && table != 0x2B) continue; // MethodDef / MemberRef / MethodSpec
            try
            {
                var target = method.Module.ResolveMethod(token);
                var owner = target?.DeclaringType;
                if (owner?.Namespace == "MegaCrit.Sts2.Core.Commands")
                    calls.Add($"{owner.Name}.{target!.Name}");
                else if (owner == typeof(RelicModel) && target!.Name == nameof(RelicModel.Flash))
                    calls.Add(FlashCall);
            }
            catch
            {
                // Not a real call token (operand bytes of another instruction); ignore.
            }
        }
    }

    private static readonly Dictionary<Type, PowerModel?> PowersByType = new();
    private static Dictionary<Type, HashSet<string>>? _temporaryPowersByRelic;

    /// <summary>The powers (as id keys) a relic type gives for one turn, through the game's temporary power
    /// helpers (ReptileTrinketPower gives Strength, HelicalDartPower gives Dexterity).</summary>
    private static HashSet<string> TemporaryPowers(Type relicType)
    {
        if (_temporaryPowersByRelic == null)
        {
            var map = new Dictionary<Type, HashSet<string>>();
            foreach (var power in ModelDb.AllPowers)
            {
                if (power is not ITemporaryPower temp || power.Type != PowerType.Buff) continue;
                try
                {
                    if (temp.OriginModel is not RelicModel origin) continue;
                    if (!map.TryGetValue(origin.GetType(), out var set)) map[origin.GetType()] = set = new HashSet<string>();
                    set.Add(IdKey(temp.InternallyAppliedPower));
                }
                catch (Exception)
                {
                    // A helper whose origin can't be resolved (test mocks) just isn't mapped.
                }
            }
            _temporaryPowersByRelic = map;
        }
        return _temporaryPowersByRelic.TryGetValue(relicType, out var powers) ? powers : NoPowers;
    }

    private static readonly HashSet<string> NoPowers = new();

    private static PowerModel? CanonicalPower(Type powerType)
    {
        if (!PowersByType.TryGetValue(powerType, out var power))
            PowersByType[powerType] = power = ModelDb.AllPowers.FirstOrDefault(p => p.GetType() == powerType);
        return power;
    }

    /// <summary>
    /// Stat keys the relic should produce, worked out from the typed numbers in its description
    /// (BlockVar, HealVar, PowerVar&lt;StrengthPower&gt;, ...) and the modifier hooks it overrides.
    /// </summary>
    private static IEnumerable<string> ExpectedKeys(RelicModel relic)
    {
        var keys = new HashSet<string>();
        try
        {
            var type = relic.GetType();
            keys.UnionWith(ModifierKinds(type));

            // A number only counts if the relic's code actually calls the matching command. Numbers like
            // Tuning Fork's "every 10 Skills" (stored as a CardsVar) are thresholds, not effects.
            var calls = CalledCommands(type);
            foreach (var dynamicVar in relic.DynamicVars.Values)
            {
                switch (dynamicVar)
                {
                    case BlockVar when calls.Contains("CreatureCmd.GainBlock"): keys.Add(Block); break;
                    case DamageVar when calls.Contains("CreatureCmd.Damage") || calls.Contains("DamageCmd.Attack"):
                        keys.Add(Damage);
                        break;
                    case HealVar when calls.Contains("CreatureCmd.Heal"): keys.Add(Heal); break;
                    case MaxHpVar when calls.Contains("CreatureCmd.GainMaxHp"): keys.Add(MaxHp); break;
                    case StarsVar when calls.Contains("PlayerCmd.GainStars"): keys.Add(Stars); break;
                    case CardsVar when calls.Contains("CardPileCmd.Draw") || calls.Contains("CardPileCmd.DrawWithoutBlockingOnOtherPlayers"):
                        keys.Add(Draw);
                        break;
                    // Amethyst Aubergine gives its gold as a reward, claimed later.
                    case GoldVar when calls.Contains("PlayerCmd.GainGold") || RewardTracker.ModifiesRewards(type):
                        keys.Add(Gold);
                        break;
                    case EnergyVar when calls.Contains("PlayerCmd.GainEnergy"): keys.Add(Energy); break;
                    default:
                        var varType = dynamicVar.GetType();
                        if (varType.IsGenericType && varType.GetGenericTypeDefinition() == typeof(PowerVar<>)
                            && calls.Contains("PowerCmd.Apply")
                            && CanonicalPower(varType.GetGenericArguments()[0]) is { } power)
                        {
                            // Buffs go on the relic's owner, debuffs on enemies. A relic with a temporary
                            // version of the power (Reptile Trinket's Strength) gives it for one turn.
                            var powerKey = IdKey(power);
                            keys.Add(TemporaryPowers(type).Contains(powerKey) ? "PT:" + powerKey
                                : (power.Type == PowerType.Debuff ? "PA:" : "PG:") + powerKey);
                        }
                        break;
                }
            }
        }
        catch (Exception e)
        {
            MainFile.Logger.Warn($"Could not work out expected stats for {relic.GetType().Name}: {e.Message}");
        }
        return keys;
    }

    // ---------- Storage ----------

    private static void Add(RelicModel relic, string key, decimal amount)
    {
        var value = (int)Math.Round(amount, MidpointRounding.AwayFromZero);
        RelicStatStore.Add(relic, key, value);
    }


    private static string IdKey(AbstractModel model) => $"{model.Id.Category}/{model.Id.Entry}";

    private static string ModelName<T>(string idKey) where T : AbstractModel
    {
        var slash = idKey.IndexOf('/');
        if (slash < 0) return idKey;
        try
        {
            var model = ModelDb.GetByIdOrNull<T>(new ModelId(idKey[..slash], idKey[(slash + 1)..]));
            var title = model switch
            {
                PowerModel p => p.Title.GetFormattedText(),
                OrbModel o => o.Title.GetFormattedText(),
                CardModel c => c.Title,
                RelicModel r => r.Title.GetFormattedText(),
                _ => null,
            };
            if (!string.IsNullOrWhiteSpace(title)) return title;
        }
        catch (Exception e)
        {
            MainFile.Logger.Warn($"Could not look up name for {idKey}: {e.Message}");
        }
        return idKey[(slash + 1)..];
    }

    /// <summary>"Bash+" for "card/BASH+": the card's name, with "+" kept for upgraded cards.</summary>
    private static string CardName(string idKey) =>
        idKey.EndsWith('+') ? ModelName<CardModel>(idKey[..^1]) + "+" : ModelName<CardModel>(idKey);

    /// <summary>The relic currently running, if it's a real owned relic.</summary>
    private static RelicModel? Active()
    {
        var relic = RelicContext.Current;
        return relic is { IsMutable: true } && relic.Owner != null ? relic : null;
    }

    // ---------- Direct effect handlers ----------

    private static void OnBlockGained(decimal amount) => Safe(() =>
    {
        if (Active() is { } relic) Add(relic, Block, amount);
    });

    private static void OnDamageReceived(Creature target, DamageResult result) => Safe(() =>
    {
        if (Active() is { } relic && target != relic.Owner.Creature) Add(relic, Damage, result.TotalDamage);
    });

    // Heal() calls Hook.AfterCurrentHpChanged; GainMaxHp() calls Heal(). Only count heals that aren't part of a max HP gain.
    private static readonly AsyncLocal<bool> InHeal = new();
    private static readonly AsyncLocal<bool> InMaxHpGain = new();

    private static void OnHealStart(out bool __state) { __state = InHeal.Value; InHeal.Value = true; }
    private static void RestoreHealFlag(bool __state) => InHeal.Value = __state;

    private static void OnCurrentHpChanged(Creature creature, decimal delta) => Safe(() =>
    {
        if (delta <= 0 || !InHeal.Value || InMaxHpGain.Value) return;
        if (Active() is { } relic && creature == relic.Owner.Creature) Add(relic, Heal, delta);
    });

    private static void OnGainMaxHp(decimal amount, out bool __state)
    {
        __state = InMaxHpGain.Value;
        InMaxHpGain.Value = true;
        Safe(() => { if (Active() is { } relic) Add(relic, MaxHp, amount); });
    }

    private static void RestoreMaxHpFlag(bool __state) => InMaxHpGain.Value = __state;

    private static void OnCardDrawn() => Safe(() =>
    {
        if (Active() is { } relic) Add(relic, Draw, 1);
    });

    private static void OnPowerAmountChanged(PowerModel power, decimal amount) => Safe(() =>
    {
        // Only increases count: the stats are "gained"/"applied" totals. Red Skull takes its Strength back by
        // applying a negative amount, which would otherwise cancel out what it gave.
        if (amount <= 0 || Active() is not { } relic) return;
        var mine = power.Owner == relic.Owner.Creature;
        if (mine && power is ITemporaryPower temp && power.Type == PowerType.Buff)
        {
            // A temporary buff (Reptile Trinket, Helical Dart) is a helper power that applies the real power
            // itself. Count it once, as temporary. When the helper is first applied (its whole amount is this
            // change), it applied the real power while this relic was active, so that was credited too: take
            // it back. When it stacks, the helper applies the rest from its own hook, which isn't credited.
            var real = IdKey(temp.InternallyAppliedPower);
            Add(relic, "PT:" + real, amount);
            if (power.Amount == amount) Add(relic, "PG:" + real, -amount);
            return;
        }
        Add(relic, (mine ? "PG:" : "PA:") + IdKey(power), amount);
    });

    private static void OnOrbChanneled(OrbModel orb) => Safe(() =>
    {
        if (Active() is { } relic) Add(relic, "O:" + IdKey(orb), 1);
    });

    private static void OnGainEnergy(decimal amount) => Safe(() => { if (Active() is { } r) Add(r, Energy, amount); });
    // Gold from a gold reward a relic added (Amethyst Aubergine) is the relic's too.
    private static void OnGainGold(decimal amount) => Safe(() =>
    {
        if ((Active() ?? RewardTracker.ClaimingGoldReward) is { } r) Add(r, Gold, amount);
    });
    private static void OnGainStars(decimal amount) => Safe(() => { if (Active() is { } r) Add(r, Stars, amount); });

    // ---------- Modifier effects ----------

    // kind -> relic -> amount the relic changed the value by during the current Modify pass.
    private static readonly Dictionary<string, Dictionary<RelicModel, decimal>> Pending = new();

    /// <summary>How the game uses a Modify* hook's return value (see the Hook.Modify* dispatchers).</summary>
    private enum ModifyMode
    {
        Replace,  // the new value (hand draw, energy, gold, HP loss)
        Bonus,    // an amount added to the value, 0 = no change (damage/block additive)
        Factor,   // a multiplier, 1 = no change (damage/block multiplicative)
    }

    // Patched relic Modify* override -> (stat kind, index of the input value parameter, sign, mode).
    private static readonly Dictionary<MethodBase, (string Kind, int ArgIndex, int Sign, ModifyMode Mode)> ModifierMethods = new();

    // Base hook name -> (stat kind, input parameter name, sign, mode). Sign -1: the relic is credited for reducing the value.
    private static readonly Dictionary<string, (string Kind, string Param, int Sign, ModifyMode Mode)> ModifierHooks = new()
    {
        ["ModifyBlockAdditive"] = (ExtraBlock, "block", 1, ModifyMode.Bonus),
        ["ModifyBlockMultiplicative"] = (ExtraBlock, "block", 1, ModifyMode.Factor),
        ["ModifyDamageAdditive"] = (ExtraDamage, "amount", 1, ModifyMode.Bonus),
        ["ModifyDamageMultiplicative"] = (ExtraDamage, "amount", 1, ModifyMode.Factor),
        ["ModifyDamageMultiplicativeLate"] = (ExtraDamage, "amount", 1, ModifyMode.Factor),
        ["ModifyHandDraw"] = (ExtraDraw, "count", 1, ModifyMode.Replace),
        ["ModifyHandDrawLate"] = (ExtraDraw, "count", 1, ModifyMode.Replace),
        ["ModifyEnergyGain"] = (ExtraEnergy, "amount", 1, ModifyMode.Replace),
        ["ModifyGoldGained"] = (ExtraGold, "amount", 1, ModifyMode.Replace),
        ["ModifyHpLostBeforeOsty"] = (Prevented, "amount", -1, ModifyMode.Replace),
        ["ModifyHpLostBeforeOstyLate"] = (Prevented, "amount", -1, ModifyMode.Replace),
        ["ModifyHpLostAfterOsty"] = (Prevented, "amount", -1, ModifyMode.Replace),
        ["ModifyHpLostAfterOstyLate"] = (Prevented, "amount", -1, ModifyMode.Replace),
    };

    private static readonly HarmonyMethod ModifyPostfix = new(typeof(RelicStats), nameof(AfterRelicModify));

    private static int PatchRelicModifiers(Harmony harmony, Type type)
    {
        var count = 0;
        foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
        {
            if (!method.IsVirtual || method.IsAbstract || method.ReturnType != typeof(decimal)) continue;
            if (method.GetBaseDefinition().DeclaringType != typeof(AbstractModel)) continue;
            if (!ModifierHooks.TryGetValue(method.Name, out var info)) continue;
            var index = Array.FindIndex(method.GetParameters(), p => p.Name == info.Param);
            if (index < 0) continue;
            try
            {
                ModifierMethods[method] = (info.Kind, index, info.Sign, info.Mode);
                harmony.Patch(method, postfix: ModifyPostfix);
                count++;
            }
            catch (Exception e)
            {
                MainFile.Logger.Warn($"Could not patch {type.Name}.{method.Name}: {e.Message}");
            }
        }
        return count;
    }

    private static void AfterRelicModify(RelicModel __instance, object[] __args, decimal __result, MethodBase __originalMethod)
    {
        try
        {
            if (!ModifierMethods.TryGetValue(__originalMethod, out var info)) return;
            var input = (decimal)__args[info.ArgIndex];
            var change = info.Mode switch
            {
                ModifyMode.Bonus => __result,
                ModifyMode.Factor => input * (__result - 1),
                _ => __result - input,
            };
            var delta = change * info.Sign;
            if (delta == 0) return;
            if (!Pending.TryGetValue(info.Kind, out var byRelic)) Pending[info.Kind] = byRelic = new();
            byRelic[__instance] = byRelic.GetValueOrDefault(__instance) + delta;
        }
        catch (Exception e)
        {
            MainFile.Logger.Error($"Failed to record relic modifier: {e}");
        }
    }

    private static void ResetPending(string kind)
    {
        if (Pending.TryGetValue(kind, out var byRelic)) byRelic.Clear();
    }

    private static void CommitPending(string kind, object? modifiers) => Safe(() =>
    {
        if (modifiers is not IEnumerable list || !Pending.TryGetValue(kind, out var byRelic)) return;
        foreach (var relic in list.OfType<RelicModel>())
        {
            if (!byRelic.Remove(relic, out var delta)) continue;
            // A damage modifier that lowers damage prevented it, and a damage-taken modifier that raises it
            // (The Boot) added damage, so file a negative amount under the opposite label.
            var key = (kind, delta < 0) switch
            {
                (ExtraDamage, true) => Prevented,
                (Prevented, true) => ExtraDamage,
                _ => kind,
            };
            Add(relic, key, key == kind ? delta : -delta);
            if (NeverFlashes(relic)) RelicStatStore.Add(relic, RelicStatStore.Activations, 1);
        }
    });

    // ---------- Max energy relics (Sozu, Philosopher's Stone, ...) ----------

    // Relic types that override ModifyMaxEnergy. Filled by PatchRelicType.
    private static readonly HashSet<Type> MaxEnergyRelicTypes = new();

    public static int MaxEnergyRelicCount => MaxEnergyRelicTypes.Count;

    // ModifyMaxEnergy is also called for UI display, so instead of patching it, credit each relic's
    // energy bonus once per turn when the game refills the player's energy.
    private static void OnEnergyReset(Player player) => Safe(() =>
    {
        if (MaxEnergyRelicTypes.Count == 0) return;
        foreach (var relic in player.Relics)
        {
            if (!MaxEnergyRelicTypes.Contains(relic.GetType())) continue;
            decimal baseEnergy = player.MaxEnergy;
            Add(relic, EnergyPerTurn, relic.ModifyMaxEnergy(player, baseEnergy) - baseEnergy);
        }
    });

    private static void ResetBlock() => ResetPending(ExtraBlock);
    private static void ResetDamage() => ResetPending(ExtraDamage);
    private static void ResetDraw() => ResetPending(ExtraDraw);
    private static void ResetEnergy() => ResetPending(ExtraEnergy);
    private static void ResetGold() => ResetPending(ExtraGold);
    private static void ResetPrevented() => ResetPending(Prevented);

    private static void CommitBlock(object modifiers) => CommitPending(ExtraBlock, modifiers);
    private static void CommitDamage(object modifiers) => CommitPending(ExtraDamage, modifiers);
    private static void CommitDraw(object modifiers) => CommitPending(ExtraDraw, modifiers);
    private static void CommitEnergy(object modifiers) => CommitPending(ExtraEnergy, modifiers);
    private static void CommitGold(object modifiers) => CommitPending(ExtraGold, modifiers);
    private static void CommitPrevented(object modifiers) => CommitPending(Prevented, modifiers);

    // ---------- Helpers ----------

    private static void Safe(Action action)
    {
        try { action(); }
        catch (Exception e) { MainFile.Logger.Error($"Relic stats error: {e}"); }
    }

    /// <summary>Patches every overload of type.name with the given handler(s); logs instead of throwing.</summary>
    private static void Prefix(Harmony harmony, Type type, string name, string prefix, string? finalizer = null)
    {
        var pre = new HarmonyMethod(typeof(RelicStats), prefix) { priority = Priority.First };
        var fin = finalizer == null ? null : new HarmonyMethod(typeof(RelicStats), finalizer);
        var targets = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(m => m.Name == name).ToList();
        if (targets.Count == 0) MainFile.Logger.Warn($"Relic stats: {type.Name}.{name} not found.");
        foreach (var target in targets)
        {
            try { harmony.Patch(target, prefix: pre, finalizer: fin); }
            catch (Exception e) { MainFile.Logger.Warn($"Relic stats: could not patch {type.Name}.{name}: {e.Message}"); }
        }
    }
}
