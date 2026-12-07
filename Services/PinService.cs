using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace ClaudeCodeExplorer.Services;

/// <summary>A user-defined group conversations are pinned into, shown above the project groups.</summary>
public sealed class PinCategory
{
    public string Name { get; set; } = "";

    /// <summary>Pinned session ids. A session sits in at most one category.</summary>
    public List<string> SessionIds { get; set; } = new();
}

/// <summary>
/// Pin categories, persisted in %LOCALAPPDATA%\ClaudeCodeExplorer\pins.json. Deliberately a file of
/// their own, not part of settings.json: older builds rewrite settings.json with only the fields
/// they know, which would silently wipe the categories.
/// <para>
/// Compatibility with the older single-favorites build goes both ways through settings.json's
/// <see cref="AppSettings.FavoriteSessionIds"/>: every save mirrors all pinned ids into it (so that
/// build shows them as favorites), and every load folds in favorites not pinned yet (so nothing
/// starred there is lost).
/// </para>
/// </summary>
public static class PinService
{
    private static readonly string PinsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ClaudeCodeExplorer", "pins.json");

    /// <summary>
    /// The built-in category the star toggles into, always shown first. Legacy favorites are folded
    /// into it too. The name is reserved: no custom category can take it.
    /// </summary>
    public const string FavoritesCategory = "Favorites";

    public static bool IsFavorites(string? name) =>
        string.Equals(name, FavoritesCategory, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Loads the categories and folds every legacy favorite that isn't pinned yet into the
    /// "Favorites" category: all of them on the first run after upgrading, later only those starred
    /// meanwhile by an older build.
    /// </summary>
    public static List<PinCategory> Load()
    {
        var categories = ReadFile();
        var pinned = categories.SelectMany(k => k.SessionIds).ToHashSet(StringComparer.Ordinal);
        var newFavorites = SettingsService.GetLegacyFavorites()
            .Where(id => !string.IsNullOrEmpty(id) && pinned.Add(id))
            .ToList();

        if (newFavorites.Count > 0)
        {
            var target = categories.FirstOrDefault(k => IsFavorites(k.Name));
            if (target is null)
            {
                target = new PinCategory { Name = FavoritesCategory };
                categories.Add(target);
            }
            target.SessionIds.AddRange(newFavorites);
            Save(categories);
        }
        return categories;
    }

    /// <summary>Writes the categories and mirrors every pinned id into the legacy favorites list.</summary>
    public static void Save(List<PinCategory> categories)
    {
        try
        {
            var dir = Path.GetDirectoryName(PinsPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(PinsPath, JsonSerializer.Serialize(categories));
        }
        catch
        {
            // Best-effort, like the settings.
        }

        SettingsService.SetLegacyFavorites(categories
            .SelectMany(k => k.SessionIds)
            .Distinct(StringComparer.Ordinal)
            .ToList());
    }

    private static List<PinCategory> ReadFile()
    {
        try
        {
            if (File.Exists(PinsPath))
            {
                var list = JsonSerializer.Deserialize<List<PinCategory>>(File.ReadAllText(PinsPath));
                if (list is not null)
                    return list.Where(k => !string.IsNullOrWhiteSpace(k.Name) && k.SessionIds is not null).ToList();
            }
        }
        catch
        {
            // Unreadable → start empty; the legacy-favorites mirror still restores every pinned id.
        }
        return new List<PinCategory>();
    }
}
