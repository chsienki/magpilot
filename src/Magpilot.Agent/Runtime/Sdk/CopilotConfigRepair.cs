using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Magpilot.Agent.Runtime.Sdk;

/// <summary>
/// Repairs plugin records in the Copilot home that the bundled runtime rejects.
/// An <c>installedPlugins</c> entry without <c>installed_at</c> (written by older
/// tooling) fails schema validation of <c>config.json</c>, which makes every
/// session create or resume on that home fail or stall, and leaves the plugin's
/// skills unavailable. Repair adds the missing field and makes sure enabled
/// plugins are enabled in <c>settings.json</c>, where the runtime reads them.
/// </summary>
internal static class CopilotConfigRepair
{
    private const string BackupSuffix = ".magpilot-bak";

    private static readonly JsonDocumentOptions ReadOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    public static string ConfigDirectory(string? baseDirectory)
    {
        if (!string.IsNullOrEmpty(baseDirectory))
            return baseDirectory;

        var fromEnvironment = Environment.GetEnvironmentVariable("COPILOT_HOME");
        return !string.IsNullOrEmpty(fromEnvironment)
            ? fromEnvironment
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".copilot");
    }

    public static bool IsLegacyPluginConfigFailure(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current.Message.Contains("configuration failed schema validation", StringComparison.Ordinal) &&
                current.Message.Contains("installedPlugins", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns true when files were changed. Never throws: an unreadable or
    /// unwritable home is left for the runtime to report.
    /// </summary>
    public static bool Repair(string configDirectory, ILogger log)
    {
        var configPath = Path.Combine(configDirectory, "config.json");
        try
        {
            if (!File.Exists(configPath))
                return false;

            var original = File.ReadAllText(configPath);
            if (JsonNode.Parse(original, documentOptions: ReadOptions) is not JsonObject config ||
                config["installedPlugins"] is not JsonArray plugins)
            {
                return false;
            }

            var enabled = new List<string>();
            var configChanged = false;
            foreach (var entry in plugins.OfType<JsonObject>())
            {
                if (entry["installed_at"] is null)
                {
                    entry["installed_at"] = InstalledAt(entry);
                    configChanged = true;
                }

                if (entry["enabled"]?.GetValueKind() != JsonValueKind.False &&
                    entry["name"]?.GetValue<string>() is { Length: > 0 } name &&
                    entry["marketplace"]?.GetValue<string>() is { Length: > 0 } marketplace)
                {
                    enabled.Add($"{name}@{marketplace}");
                }
            }

            // Only homes that carry invalid records are touched; a valid config
            // is the runtime's own and stays as it is.
            if (!configChanged)
                return false;

            var backup = configPath + BackupSuffix;
            if (!File.Exists(backup))
                File.WriteAllText(backup, original);
            File.WriteAllText(configPath, LeadingComments(original) + config.ToJsonString(WriteOptions));
            var settingsChanged = EnablePlugins(
                Path.Combine(configDirectory, "settings.json"),
                enabled,
                log);

            log.LogWarning(
                "Repaired legacy plugin records in {ConfigPath} (settings changed: {SettingsChanged})",
                configPath,
                settingsChanged);
            return true;
        }
        catch (Exception ex) when (
            ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            log.LogWarning(ex, "Could not repair plugin records in {ConfigPath}", configPath);
            return false;
        }
    }

    private static bool EnablePlugins(string settingsPath, List<string> keys, ILogger log)
    {
        if (keys.Count == 0)
            return false;

        JsonObject settings;
        if (File.Exists(settingsPath))
        {
            var text = File.ReadAllText(settingsPath);
            if (string.IsNullOrWhiteSpace(text))
            {
                settings = [];
            }
            else if (JsonNode.Parse(text, documentOptions: ReadOptions) is JsonObject parsed)
            {
                settings = parsed;
            }
            else
            {
                log.LogWarning("Leaving {SettingsPath} alone: it is not a JSON object", settingsPath);
                return false;
            }
        }
        else
        {
            settings = [];
        }

        if (settings["enabledPlugins"] is not JsonObject enabledPlugins)
        {
            enabledPlugins = [];
            settings["enabledPlugins"] = enabledPlugins;
        }

        var changed = false;
        foreach (var key in keys)
        {
            if (enabledPlugins.ContainsKey(key))
                continue;
            enabledPlugins[key] = true;
            changed = true;
        }

        if (changed)
            File.WriteAllText(settingsPath, settings.ToJsonString(WriteOptions));
        return changed;
    }

    private static string InstalledAt(JsonObject entry)
    {
        var when = DateTime.UtcNow;
        if (entry["cache_path"]?.GetValue<string>() is { Length: > 0 } cachePath &&
            Directory.Exists(cachePath))
        {
            when = Directory.GetCreationTimeUtc(cachePath);
        }

        return when.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
    }

    // config.json starts with comment lines that the runtime rewrites on its own;
    // keep them so the file still reads as managed.
    private static string LeadingComments(string text)
    {
        var comments = new StringBuilder();
        foreach (var line in text.Split('\n'))
        {
            if (!line.TrimStart().StartsWith("//", StringComparison.Ordinal))
                break;
            comments.Append(line.TrimEnd('\r')).Append('\n');
        }

        return comments.ToString();
    }
}
