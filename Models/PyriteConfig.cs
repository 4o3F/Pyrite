using System;
using System.Collections.Generic;
using Tomlyn.Model;

namespace Pyrite.Models;

public sealed class PyriteConfig
{
    public List<string> FilterTeamSubmissions { get; set; } = [];
    public Dictionary<string, string> TeamGroupMap { get; set; } = [];
    public PresentationConfig Presentation { get; set; } = new();

    public static PyriteConfig Default()
    {
        return new PyriteConfig();
    }
}

public sealed class PresentationConfig
{
    public int RowsPerPage { get; set; } = 16;
    public float ScrollAnimationSeconds { get; set; } = 0.4f;
    public float RowFlyAnimationSeconds { get; set; } = 0.6f;
    public string LogoExtension { get; set; } = "png";
    public string TeamPhotoExtension { get; set; } = "jpg";
    public string? TeamPhotoFallbackPath { get; set; }
    public bool SkipNoMedal { get; set; }
    public float IntroScrollSeconds { get; set; } = 8.0f;
    public bool AutoAdvanceEnabled { get; set; }
    public bool BatchAwardEnabled { get; set; }
    public float AutoAdvanceIntervalSeconds { get; set; } = 1.0f;
    public float AutoAdvanceAwardIntervalSeconds { get; set; } = 5.0f;
    public float BatchNameScrollCycleSeconds { get; set; } = 30.0f;
    public float BatchNameWidthRatio { get; set; } = 0.5f;

    public static PresentationConfig FromToml(TomlTable table)
    {
        var config = new PresentationConfig();

        if (table.TryGetValue("rows_per_page", out var rowsPerPage) && rowsPerPage is long rows)
            config.RowsPerPage = (int)rows;

        if (table.TryGetValue("scroll_animation_seconds", out var scroll))
            config.ScrollAnimationSeconds = NormalizeAnimationDuration(scroll, config.ScrollAnimationSeconds);

        if (table.TryGetValue("row_fly_animation_seconds", out var rowFly))
            config.RowFlyAnimationSeconds = NormalizeAnimationDuration(rowFly, config.RowFlyAnimationSeconds);
        else if (table.TryGetValue("row_move_animation_seconds", out var rowMove))
            config.RowFlyAnimationSeconds = NormalizeAnimationDuration(rowMove, config.RowFlyAnimationSeconds);

        if (table.TryGetValue("logo_extension", out var logoExtension) && logoExtension is string logo)
            config.LogoExtension = logo;

        if (table.TryGetValue("team_photo_extension", out var teamPhotoExtension) && teamPhotoExtension is string photo)
            config.TeamPhotoExtension = photo;

        if (table.TryGetValue("team_photo_fallback_path", out var fallbackPath) && fallbackPath is string fallback)
            config.TeamPhotoFallbackPath = fallback;

        if (table.TryGetValue("skip_no_medal", out var skipNoMedal) && skipNoMedal is bool skip)
            config.SkipNoMedal = skip;

        if (table.TryGetValue("intro_scroll_seconds", out var introScrollSeconds))
            config.IntroScrollSeconds = NormalizeDuration(
                ConvertToFloat(introScrollSeconds, config.IntroScrollSeconds),
                config.IntroScrollSeconds);

        if (table.TryGetValue("auto_advance_enabled", out var autoAdvanceEnabled) && autoAdvanceEnabled is bool enabled)
            config.AutoAdvanceEnabled = enabled;

        if (table.TryGetValue("batch_award_enabled", out var batchAwardEnabled) && batchAwardEnabled is bool batchEnabled)
            config.BatchAwardEnabled = batchEnabled;

        if (table.TryGetValue("auto_advance_interval_seconds", out var autoAdvanceInterval))
            config.AutoAdvanceIntervalSeconds = NormalizeDuration(
                ConvertToFloat(autoAdvanceInterval, config.AutoAdvanceIntervalSeconds),
                config.AutoAdvanceIntervalSeconds);

        if (table.TryGetValue("auto_advance_award_interval_seconds", out var awardInterval))
            config.AutoAdvanceAwardIntervalSeconds = NormalizeDuration(
                ConvertToFloat(awardInterval, config.AutoAdvanceAwardIntervalSeconds),
                config.AutoAdvanceAwardIntervalSeconds);

        if (table.TryGetValue("batch_name_scroll_cycle_seconds", out var nameScrollCycle))
            config.BatchNameScrollCycleSeconds = NormalizeDuration(
                ConvertToFloat(nameScrollCycle, config.BatchNameScrollCycleSeconds),
                config.BatchNameScrollCycleSeconds);

        if (table.TryGetValue("batch_name_width_ratio", out var nameWidthRatio))
        {
            var ratio = nameWidthRatio switch
            {
                double d => d,
                long l => l,
                _ => config.BatchNameWidthRatio
            };
            config.BatchNameWidthRatio = double.IsFinite(ratio)
                ? (float)Math.Clamp(ratio, 0.1, 0.9)
                : config.BatchNameWidthRatio;
        }

        return config;
    }

    private static float NormalizeAnimationDuration(object value, float fallback)
    {
        var seconds = ConvertToFloat(value, fallback);
        return float.IsNaN(seconds) ? fallback : Math.Clamp(seconds, 0f, 10f);
    }

    private static float NormalizeDuration(float value, float fallback)
    {
        if (!float.IsFinite(value))
            return fallback;

        return Math.Clamp(value, 0.1f, 3600f);
    }

    private static float ConvertToFloat(object value, float fallback)
    {
        return value switch
        {
            double d => (float)d,
            long l => l,
            _ => fallback
        };
    }
}
