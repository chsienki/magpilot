using System.Diagnostics;
using System.Text.Json;
using GitHub.Copilot;
using Magpilot.Agent.Runtime;
using Magpilot.Agent.Runtime.Sdk;
using Magpilot.Agent.Sessions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Magpilot.Agent.Tests;

public sealed class SdkClientPoolIntegrationTests
{
    [Fact]
    public async Task Sessions_discover_user_project_and_enabled_plugin_skills()
    {
        var root = Path.Combine(Path.GetTempPath(), $"magpilot-skills-{Guid.NewGuid():N}");
        var home = Path.Combine(root, "home");
        var project = Path.Combine(root, "project");
        var plugin = Path.Combine(home, "installed-plugins", "test-marketplace", "test-plugin");
        var disabledPlugin = Path.Combine(home, "installed-plugins", "test-marketplace", "disabled-plugin");
        Directory.CreateDirectory(home);
        Directory.CreateDirectory(project);
        CreateSkill(Path.Combine(home, "skills"), "user-test-skill");
        CreateSkill(Path.Combine(project, ".github", "skills"), "project-test-skill");
        CreateSkill(Path.Combine(plugin, "skills"), "plugin-test-skill");
        CreateSkill(Path.Combine(disabledPlugin, "skills"), "disabled-test-skill");
        File.WriteAllText(Path.Combine(plugin, "plugin.json"),
            """{"name":"test-plugin","version":"1.0.0","skills":["skills/"]}""");
        File.WriteAllText(Path.Combine(disabledPlugin, "plugin.json"),
            """{"name":"disabled-plugin","version":"1.0.0","skills":["skills/"]}""");
        File.WriteAllText(Path.Combine(home, "settings.json"),
            """{"enabledPlugins":{"test-plugin@test-marketplace":true,"disabled-plugin@test-marketplace":false}}""");
        File.WriteAllText(Path.Combine(home, "config.json"), JsonSerializer.Serialize(new
        {
            installedPlugins = new[]
            {
                new { name = "test-plugin", marketplace = "test-marketplace", version = "1.0.0", installed_at = "2026-01-01T00:00:00.000Z", enabled = true, cache_path = plugin },
                new { name = "disabled-plugin", marketplace = "test-marketplace", version = "1.0.0", installed_at = "2026-01-01T00:00:00.000Z", enabled = false, cache_path = disabledPlugin },
            },
        }));

        try
        {
            await using var client = new CopilotClient(new CopilotClientOptions
            {
                Connection = RuntimeConnection.ForStdio(),
                Mode = CopilotClientMode.CopilotCli,
                BaseDirectory = home,
                WorkingDirectory = project,
            });
            await client.StartAsync();
            var create = SdkSessionProfileMapper.Create(SessionRuntimeProfile.Default, project);
            create.OnPermissionRequest = PermissionHandler.ApproveAll;
            await using (var session = await client.CreateSessionAsync(create))
            {
                await AssertDiscoveredSkillsAsync(session);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task AssertDiscoveredSkillsAsync(CopilotSession session)
    {
        var skills = await session.Rpc.Skills.ListAsync();
        Assert.Contains(skills.Skills, skill => skill.Name == "user-test-skill");
        Assert.Contains(skills.Skills, skill => skill.Name == "project-test-skill");
        Assert.Contains(skills.Skills, skill => skill.Name == "plugin-test-skill");
        Assert.DoesNotContain(skills.Skills, skill => skill.Name == "disabled-test-skill");
    }

    private static void CreateSkill(string directory, string name)
    {
        var path = Path.Combine(directory, name);
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "SKILL.md"),
            $"---\nname: {name}\ndescription: A discovery test skill\n---\n\nTest skill.\n");
    }

    [Fact]
    public async Task Bundled_runtime_starts_responds_and_stops()
    {
        var pool = new SdkClientPool(
            NullLoggerFactory.Instance,
            NullLogger<SdkClientPool>.Instance);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        try
        {
            var host = await pool.AcquireAsync(
                SessionRuntimeProfile.Default,
                cts.Token);
            var response = await host.Client.PingAsync(
                "magpilot-sdk-pool-test",
                cts.Token);

            Assert.Equal("pong: magpilot-sdk-pool-test", response.Message);
        }
        finally
        {
            await pool.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Sdk_session_recognizes_its_own_lock_and_detaches_cleanly()
    {
        var pool = new SdkClientPool(
            NullLoggerFactory.Instance,
            NullLogger<SdkClientPool>.Instance);
        var broker = new SdkPermissionBroker(
            new YoloRegistry(NullLogger<YoloRegistry>.Instance),
            NullLogger<SdkPermissionBroker>.Instance);
        var runtime = new SdkSessionRuntime(
            pool,
            broker,
            NullLogger<SdkSessionRuntime>.Instance);
        var profile = SessionRuntimeProfile.Resolve(
            model: null,
            reasoningEffort: null);
        string? sessionId = null;

        try
        {
            sessionId = await runtime.NewSessionAsync(
                Environment.CurrentDirectory,
                profile,
                CancellationToken.None);

            Assert.True(runtime.IsAttached(sessionId));
            Assert.False(runtime.HasForeignLiveHolder(sessionId));

            var foreignLock = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".copilot",
                "session-state",
                sessionId,
                $"inuse.{Environment.ProcessId}.lock");
            try
            {
                File.WriteAllText(foreignLock, "");
                Assert.Equal(
                    [Environment.ProcessId],
                    runtime.ForeignLiveHolderPids(sessionId));
            }
            finally
            {
                File.Delete(foreignLock);
            }

            var detached = await runtime.CloseAsync(
                sessionId,
                CancellationToken.None);

            Assert.NotNull(detached);
            Assert.False(runtime.IsAttached(sessionId));
            Assert.False(runtime.HasForeignLiveHolder(sessionId));

            var host = await pool.AcquireAsync(
                profile,
                CancellationToken.None);
            await host.Client.DeleteSessionAsync(
                sessionId,
                CancellationToken.None);
            sessionId = null;
        }
        finally
        {
            if (sessionId is not null)
            {
                if (runtime.IsAttached(sessionId))
                {
                    await runtime.CloseAsync(
                        sessionId,
                        CancellationToken.None);
                }
                var host = await pool.AcquireAsync(
                    profile,
                    CancellationToken.None);
                await host.Client.DeleteSessionAsync(
                    sessionId,
                    CancellationToken.None);
            }
            await pool.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Sdk_runtime_child_remains_recognizable_after_attachment()
    {
        var pool = new SdkClientPool(
            NullLoggerFactory.Instance,
            NullLogger<SdkClientPool>.Instance);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        try
        {
            await pool.AcquireAsync(SessionRuntimeProfile.Default, cts.Token);
            var children = Process.GetProcessesByName("copilot-runtime")
                .Concat(OperatingSystem.IsWindows()
                    ? Process.GetProcessesByName("copilot")
                    : [])
                .ToArray();
            try
            {
                Assert.Contains(children, process =>
                    ProcessAncestry.IsDirectSdkRuntimeChild(
                        process.Id,
                        Environment.ProcessId));
            }
            finally
            {
                foreach (var process in children)
                    process.Dispose();
            }
        }
        finally
        {
            await pool.StopAsync(CancellationToken.None);
        }
    }
}
