using System.Text;
using System.Text.Json;
using Dotrack.Abstractions.Commands;
using Dotrack.Plugin.Mirror.Protocol;
using Xunit;

namespace Dotrack.Plugin.Mirror.E2E.Tests;

/// <summary>
/// Core cross-process smoke verification for real <c>Dotrack.Host</c> plugin installation,
/// <c>doctor</c> integrity validation, and <c>ISecretStore</c> isolation.
/// </summary>
[Collection("MirrorE2E")]
public sealed class MirrorEndToEndTests(MirrorE2EFixture fixture)
{
    [Fact]
    public async Task PluginInstall_DoctorHealthy_AndAuthSecretStoreIsolation_WorkEndToEnd()
    {
        // Perform a real `dotrack plugin install` into an isolated DOTRACK_HOME and verify doctor health
        var home = await fixture.CreateIsolatedInstalledHomeAsync(freshInstall: true);

        var doctor = await fixture.RunDotrackAsync(home, ["doctor", "--skip-network", "--output", "json"]);
        Assert.True(doctor.ExitCode == ExitCodes.Success, $"doctor failed:\nSTDOUT:\n{doctor.Stdout}\nSTDERR:\n{doctor.Stderr}");
        using (var doc = JsonDocument.Parse(doctor.Stdout))
        {
            Assert.True(doc.RootElement.GetProperty("healthy").GetBoolean());
            Assert.Equal(0, doc.RootElement.GetProperty("summary").GetProperty("fail").GetInt32());
        }

        var pluginInfo = await fixture.RunDotrackAsync(home, ["plugin", "info", "dotrack-plugin-mirror", "--output", "json"]);
        Assert.True(pluginInfo.ExitCode == ExitCodes.Success, $"plugin info failed:\n{pluginInfo.Stderr}");
        using (var doc = JsonDocument.Parse(pluginInfo.Stdout))
        {
            Assert.Equal("dotrack-plugin-mirror", doc.RootElement.GetProperty("id").GetString());
            Assert.Equal("healthy", doc.RootElement.GetProperty("status").GetString());
        }

        // Credentials persisted via ISecretStore (never plaintext in config.json and never printed by auth show).
        const string apiToken = "api_e2e_relay_secret_value_11223344";

        var setApi = await fixture.RunDotrackAsync(
            home,
            ["mirror", "auth", "set", "relay-api-token", "--token-stdin", "--allow-cleartext-fallback", "--output", "json"],
            stdinBytes: Encoding.UTF8.GetBytes(apiToken + "\n"));
        Assert.True(setApi.ExitCode == ExitCodes.Success, $"auth set relay-api-token failed:\n{setApi.Stderr}");

        var show = await fixture.RunDotrackAsync(home, ["mirror", "auth", "show", "--output", "json"]);
        Assert.True(show.ExitCode == ExitCodes.Success, $"auth show failed:\n{show.Stderr}");
        Assert.DoesNotContain(apiToken, show.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(apiToken, show.Stderr, StringComparison.Ordinal);

        using (var doc = JsonDocument.Parse(show.Stdout))
        {
            Assert.Equal(MirrorProtocolConstants.SecretStoreScope, doc.RootElement.GetProperty("scope").GetString());
            var keys = doc.RootElement.GetProperty("storedKeys").EnumerateArray().Select(static e => e.GetString()!).ToArray();
            Assert.Contains("relay-api-token", keys);
        }

        // Verify isolated secret storage and ensure config.json contains no plaintext secret.
        // On macOS, native Keychain stores secrets directly without writing a cleartext fallback file.
        var secretFile = Path.Combine(home, "config", "secrets", "dotrack.mirror.json");
        if (!OperatingSystem.IsMacOS())
        {
            Assert.True(File.Exists(secretFile), $"Expected scoped secret file at '{secretFile}'.");
        }
        else if (File.Exists(secretFile))
        {
            var secretRaw = await File.ReadAllTextAsync(secretFile);
            Assert.Contains("relay-api-token", secretRaw, StringComparison.Ordinal);
        }

        var configFile = Path.Combine(home, "config", "config.json");
        if (File.Exists(configFile))
        {
            var configContent = await File.ReadAllTextAsync(configFile);
            Assert.DoesNotContain(apiToken, configContent, StringComparison.Ordinal);
        }

        var clear = await fixture.RunDotrackAsync(home, ["mirror", "auth", "clear", "--all", "--output", "json"]);
        Assert.True(clear.ExitCode == ExitCodes.Success, $"auth clear failed:\n{clear.Stderr}");
        using (var doc = JsonDocument.Parse(clear.Stdout))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("deletedCount").GetInt32());
        }

        // Verify cross-process delete cleared the secret store completely (works for both file store and macOS Keychain)
        var showAfterClear = await fixture.RunDotrackAsync(home, ["mirror", "auth", "show", "--output", "json"]);
        Assert.True(showAfterClear.ExitCode == ExitCodes.Success, $"auth show after clear failed:\n{showAfterClear.Stderr}");
        using (var doc = JsonDocument.Parse(showAfterClear.Stdout))
        {
            var keysAfterClear = doc.RootElement.GetProperty("storedKeys").EnumerateArray().Select(static e => e.GetString()!).ToArray();
            Assert.Empty(keysAfterClear);
        }
    }
}
