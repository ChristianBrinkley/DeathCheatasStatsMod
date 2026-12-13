using System.Globalization;
using System.Reflection;
using System.Text;
using HarmonyLib;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves.Managers;

namespace DeathCheatasStatsMod.DeathCheatasStatsModCode;

/// <summary>
/// Holds every relic's stats for the current run and saves them to the mod's own storage folder
/// (ModStorage), one file per run. Files are never deleted, so every run's stats are kept, like the
/// game's own run history. Nothing goes into the game's run save, so the mod doesn't change
/// any data the game sends to other players and can be marked "affects_gameplay": false.
/// </summary>
/// <remarks>
/// A run is identified by its start time, which is part of the game's save and is shared by every
/// player in a multiplayer run. A relic is identified by its owner's NetId, its id, and how many
/// earlier relics of the same id that player has, so duplicates get separate stats.
/// </remarks>
[HarmonyPatch]
public static class RelicStatStore
{
    /// <summary>Stat key used for the activation count.</summary>
    public const string Activations = "Activations";

    private const string FilePrefix = "run_";
    private const string FileSuffix = ".txt";

    private static readonly FieldInfo? StartTimeField = AccessTools.Field(typeof(RunManager), "_startTime");

    private static ModStorage? _storage;
    private static bool _storageFailed;

    private static long _runKey; // 0 = no run loaded
    private static Dictionary<string, Dictionary<string, int>> _stats = new();
    private static bool _dirty;

    public static void Initialize()
    {
        if (StartTimeField == null)
            MainFile.Logger.Error("Relic stats: RunManager._startTime not found; stats can't be tracked.");
    }

    private static readonly IReadOnlyDictionary<string, int> NoStats = new Dictionary<string, int>();

    /// <summary>
    /// The relic's stats (empty if it has none yet). This is a live view of the store, not a copy:
    /// read it right away and don't keep it, since later activity changes it.
    /// </summary>
    public static IReadOnlyDictionary<string, int> Get(RelicModel relic)
    {
        var key = RelicKey(relic);
        if (key == null || !EnsureRun()) return NoStats;
        return _stats.GetValueOrDefault(key) ?? NoStats;
    }

    public static void Add(RelicModel relic, string stat, int amount)
    {
        if (amount == 0) return;
        var key = RelicKey(relic);
        if (key == null || !EnsureRun()) return;
        if (!_stats.TryGetValue(key, out var s)) _stats[key] = s = new Dictionary<string, int>();
        var total = (s.TryGetValue(stat, out var old) ? old : 0) + amount;
        // A stat that cancels out (see RelicStats.OnPowerAmountChanged) is dropped rather than kept as 0.
        if (total == 0) s.Remove(stat);
        else s[stat] = total;
        _dirty = true;
    }

    private static string? RelicKey(RelicModel relic)
    {
        if (!relic.IsMutable || !RunManager.Instance.IsInProgress) return null;
        var owner = relic.Owner;
        if (owner == null) return null;

        // Number of earlier relics with the same id, so two copies of one relic are tracked apart.
        var copy = 0;
        foreach (var r in owner.Relics)
        {
            if (ReferenceEquals(r, relic)) break;
            if (r.Id.Equals(relic.Id)) copy++;
        }
        return MakeKey(owner.NetId, relic.Id, copy);
    }

    /// <summary>The key a relic's stats are stored under: owner NetId, relic id, and which copy it is (0 = first).</summary>
    public static string MakeKey(ulong netId, ModelId id, int copy) => $"{netId}/{id.Category}/{id.Entry}/{copy}";

    private static long _historyKey;
    private static Dictionary<string, Dictionary<string, int>>? _historyStats; // null = that run has no file

    /// <summary>
    /// Stats of a relic from any saved run (for the Run History screen). Null if the run has no stats file,
    /// e.g. it was played without the mod; empty if the file exists but the relic never recorded anything.
    /// Like <see cref="Get(RelicModel)"/>, this is a view of the store, not a copy.
    /// </summary>
    public static IReadOnlyDictionary<string, int>? GetHistory(long startTime, string relicKey)
    {
        if (startTime == 0) return null;
        if (startTime == _runKey) // the run currently loaded in memory (e.g. just ended)
            return _stats.GetValueOrDefault(relicKey) ?? NoStats;

        if (startTime != _historyKey)
        {
            _historyKey = startTime;
            var storage = Storage();
            _historyStats = storage != null && storage.Exists(FileName(startTime)) ? Load(startTime) : null;
        }
        if (_historyStats == null) return null;
        return _historyStats.GetValueOrDefault(relicKey) ?? NoStats;
    }

    private static long CurrentStartTime() =>
        RunManager.Instance.IsInProgress ? RawStartTime() : 0;

    private static long RawStartTime() =>
        StartTimeField?.GetValue(RunManager.Instance) is long t ? t : 0;

    /// <summary>Makes sure the stats for the current run are loaded. False if no run is identifiable.</summary>
    private static bool EnsureRun()
    {
        var key = CurrentStartTime();
        if (key == 0) return false;
        if (key == _runKey) return true;

        // A different run: anything unsaved from the previous one is past its last game save, so drop it.
        _runKey = key;
        _stats = Load(key);
        _dirty = false;
        return true;
    }

    private static ModStorage? Storage()
    {
        if (_storage != null || _storageFailed) return _storage;
        try
        {
            _storage = ModStorage.For(MainFile.ModId);
        }
        catch (Exception e)
        {
            MainFile.Logger.Error($"Relic stats: mod storage unavailable, stats won't be saved: {e}");
        }
        _storageFailed = _storage == null;
        return _storage;
    }

    private static string FileName(long runKey) => FilePrefix + runKey.ToString(CultureInfo.InvariantCulture) + FileSuffix;

    // File format: one relic per line, "relicKey<TAB>stat=value;stat=value".
    private static Dictionary<string, Dictionary<string, int>> Load(long runKey)
    {
        var result = new Dictionary<string, Dictionary<string, int>>();
        try
        {
            var storage = Storage();
            var name = FileName(runKey);
            if (storage == null || !storage.Exists(name)) return result;
            var text = storage.ReadText(name) ?? "";
            foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var tab = line.IndexOf('\t');
                if (tab <= 0) continue;
                var stats = new Dictionary<string, int>();
                foreach (var part in line[(tab + 1)..].Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    var eq = part.LastIndexOf('=');
                    if (eq > 0 && int.TryParse(part[(eq + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var v))
                        stats[part[..eq]] = v;
                }
                result[line[..tab]] = stats;
            }
        }
        catch (Exception e)
        {
            MainFile.Logger.Error($"Relic stats: failed to load stats for run {runKey}: {e}");
        }
        return result;
    }

    private static void Save()
    {
        if (!_dirty || _runKey == 0) return;
        try
        {
            var storage = Storage();
            if (storage == null) return;
            var sb = new StringBuilder();
            foreach (var (relic, stats) in _stats)
            {
                sb.Append(relic).Append('\t');
                sb.Append(string.Join(";", stats.Select(kv => $"{kv.Key}={kv.Value.ToString(CultureInfo.InvariantCulture)}")));
                sb.Append('\n');
            }
            var name = FileName(_runKey);
            if (!storage.WriteText(name, sb.ToString()))
            {
                MainFile.Logger.Warn($"Relic stats: couldn't write {name}.");
                return;
            }
            _dirty = false;
        }
        catch (Exception e)
        {
            MainFile.Logger.Error($"Relic stats: failed to save stats: {e}");
        }
    }

    // Save our file exactly when the game writes its run save (entering a floor, after combat, some
    // event choices). Continuing a run goes back to the last of these saves, so our stats do too.
    [HarmonyPatch(typeof(RunSaveManager), nameof(RunSaveManager.SaveRun), typeof(AbstractRoom))]
    [HarmonyPrefix]
    private static void BeforeGameSave()
    {
        if (_runKey != 0 && _runKey == CurrentStartTime()) Save();
    }

    // Leaving the run (save & quit, disconnect): drop anything recorded since the game's last save,
    // since continuing replays it from that point and would otherwise count it twice.
    [HarmonyPatch(typeof(RunManager), nameof(RunManager.CleanUp))]
    [HarmonyPrefix]
    private static void BeforeCleanUp()
    {
        _runKey = 0;
        _stats = new();
        _dirty = false;
        _historyKey = 0; // the run's file may have changed; re-read it next time
    }

    // The run is over (win or loss): write its final stats so they're kept with the other runs.
    [HarmonyPatch(typeof(RunManager), nameof(RunManager.OnEnded))]
    [HarmonyPostfix]
    private static void AfterRunEnded()
    {
        if (_runKey != 0 && _runKey == RawStartTime()) Save();
    }
}
