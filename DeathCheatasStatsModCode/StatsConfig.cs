using BaseLib.Config;

namespace DeathCheatasStatsMod.DeathCheatasStatsModCode;

/// <summary>
/// The mod's page in BaseLib's mod configuration screen. BaseLib builds a toggle for each static bool
/// property and saves the values to mod_configs/DeathCheatasStatsMod.cfg.
/// </summary>
/// <remarks>
/// Option labels come from the "settings_ui" localization table, key "DEATHCHEATASSTATSMOD-&lt;SLUGIFIED_NAME&gt;.title"
/// (DeathCheatasStatsMod/localization/eng/settings_ui.json, packed into the mod's .pck).
/// </remarks>
public class StatsConfig : SimpleModConfig
{
    /// <summary>Show the per-relic stat lines (block gained, damage dealt, ...) in relic tooltips.</summary>
    public static bool ShowRelicStats { get; set; } = true;

    /// <summary>Show the "Activated N times this run." line in relic tooltips.</summary>
    public static bool ShowActivationCount { get; set; } = true;

    public static void Register()
    {
        try
        {
            ModConfigRegistry.Register(MainFile.ModId, new StatsConfig());
        }
        catch (Exception e)
        {
            MainFile.Logger.Error($"Failed to register mod config: {e}");
        }
    }
}
