using System.Text.Json.Nodes;
using GitHub.Copilot;
using Magpilot.Agent.Runtime;
using Magpilot.Agent.Runtime.Sdk;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Magpilot.Agent.Tests;

public sealed class CopilotConfigRepairTests : IDisposable
{
    private readonly string _home = Path.Combine(
        Path.GetTempPath(),
        $"magpilot-config-repair-{Guid.NewGuid():N}");

    public CopilotConfigRepairTests() => Directory.CreateDirectory(_home);

    public void Dispose() => Directory.Delete(_home, recursive: true);

    private string ConfigPath => Path.Combine(_home, "config.json");

    private string SettingsPath => Path.Combine(_home, "settings.json");

    [Fact]
    public void Adds_installed_at_enables_the_plugin_and_keeps_comments()
    {
        var plugin = Path.Combine(_home, "installed-plugins", "m", "p");
        Directory.CreateDirectory(plugin);
        File.WriteAllText(ConfigPath, $$"""
            // User settings belong in settings.json.
            // This file is managed automatically.
            {
              "firstLaunchAt": "2026-01-01T00:00:00.000Z",
              "installedPlugins": [
                { "name": "p", "marketplace": "m", "enabled": true, "cache_path": {{System.Text.Json.JsonSerializer.Serialize(plugin)}} }
              ]
            }
            """);
        File.WriteAllText(SettingsPath, "{}");

        Assert.True(CopilotConfigRepair.Repair(_home, NullLogger.Instance));

        var text = File.ReadAllText(ConfigPath);
        Assert.StartsWith("// User settings belong in settings.json.", text);
        var config = JsonNode.Parse(text, documentOptions: new() { CommentHandling = System.Text.Json.JsonCommentHandling.Skip })!;
        Assert.NotNull(config["installedPlugins"]![0]!["installed_at"]);
        Assert.Equal("2026-01-01T00:00:00.000Z", (string?)config["firstLaunchAt"]);
        Assert.True((bool)JsonNode.Parse(File.ReadAllText(SettingsPath))!["enabledPlugins"]!["p@m"]!);
        Assert.True(File.Exists(ConfigPath + ".magpilot-bak"));
    }

    [Fact]
    public void Leaves_explicitly_disabled_plugins_disabled()
    {
        File.WriteAllText(ConfigPath, """{"installedPlugins":[{"name":"p","marketplace":"m","enabled":true}]}""");
        File.WriteAllText(SettingsPath, """{"enabledPlugins":{"p@m":false}}""");

        Assert.True(CopilotConfigRepair.Repair(_home, NullLogger.Instance));

        Assert.False((bool)JsonNode.Parse(File.ReadAllText(SettingsPath))!["enabledPlugins"]!["p@m"]!);
    }

    [Fact]
    public void Valid_config_is_not_touched_and_repair_is_idempotent()
    {
        const string valid = """{"installedPlugins":[{"name":"p","marketplace":"m","installed_at":"2026-01-01T00:00:00.000Z","enabled":true}]}""";
        File.WriteAllText(ConfigPath, valid);

        Assert.False(CopilotConfigRepair.Repair(_home, NullLogger.Instance));
        Assert.Equal(valid, File.ReadAllText(ConfigPath));
        Assert.False(File.Exists(SettingsPath));

        File.WriteAllText(ConfigPath, """{"installedPlugins":[{"name":"p","marketplace":"m","enabled":true}]}""");
        Assert.True(CopilotConfigRepair.Repair(_home, NullLogger.Instance));
        Assert.False(CopilotConfigRepair.Repair(_home, NullLogger.Instance));
    }

    [Fact]
    public void Missing_or_unparseable_config_is_ignored()
    {
        Assert.False(CopilotConfigRepair.Repair(_home, NullLogger.Instance));

        File.WriteAllText(ConfigPath, "{ not json");
        Assert.False(CopilotConfigRepair.Repair(_home, NullLogger.Instance));
    }

    [Fact]
    public void Recognizes_the_runtime_schema_failure_through_inner_exceptions()
    {
        var inner = new IOException(
            "Failed to reload plugin configuration: /h/config.json: configuration failed schema validation (invalid keys: installedPlugins)");

        Assert.True(CopilotConfigRepair.IsLegacyPluginConfigFailure(new InvalidOperationException("wrapped", inner)));
        Assert.False(CopilotConfigRepair.IsLegacyPluginConfigFailure(new IOException("disk full")));
    }

    [Fact]
    public async Task Bundled_runtime_accepts_a_repaired_home_and_discovers_the_plugin()
    {
        var project = Path.Combine(_home, "project");
        var plugin = Path.Combine(_home, "installed-plugins", "m", "p");
        Directory.CreateDirectory(project);
        Directory.CreateDirectory(Path.Combine(plugin, "skills", "repaired-skill"));
        File.WriteAllText(
            Path.Combine(plugin, "skills", "repaired-skill", "SKILL.md"),
            "---\nname: repaired-skill\ndescription: A repair test skill\n---\n\nTest skill.\n");
        File.WriteAllText(
            Path.Combine(plugin, "plugin.json"),
            """{"name":"p","version":"1.0.0","skills":["skills/"]}""");
        File.WriteAllText(SettingsPath, "{}");
        File.WriteAllText(ConfigPath, System.Text.Json.JsonSerializer.Serialize(new
        {
            installedPlugins = new[]
            {
                new { name = "p", marketplace = "m", enabled = true, cache_path = plugin },
            },
        }));

        Assert.True(CopilotConfigRepair.Repair(_home, NullLogger.Instance));

        await using var client = new CopilotClient(new CopilotClientOptions
        {
            Connection = RuntimeConnection.ForStdio(),
            Mode = CopilotClientMode.CopilotCli,
            BaseDirectory = _home,
            WorkingDirectory = project,
        });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await client.StartAsync(cts.Token);
        var create = SdkSessionProfileMapper.Create(SessionRuntimeProfile.Default, project);
        create.OnPermissionRequest = PermissionHandler.ApproveAll;
        await using var session = await client.CreateSessionAsync(create, cts.Token);

        var skills = await session.Rpc.Skills.ListAsync(cancellationToken: cts.Token);
        Assert.Contains(skills.Skills, skill => skill.Name == "repaired-skill");
    }
}
