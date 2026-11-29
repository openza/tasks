using System.Security.Cryptography;
using System.Text.Json;
using Openza.Tasks.Application.Continuity;
using Openza.Tasks.Application.Runtime;
using Openza.Tasks.Cli;
using Openza.Tasks.Core.Credentials;

namespace Openza.Tasks.Tests;

public sealed class CliWindowsPackageAccessTests
{
    [Fact]
    [Trait("Category", "WindowsSmoke")]
    public async Task Packaged_cli_uses_the_desktop_local_folder_resource_and_read_only_credentials()
    {
        var localFolder = Path.Combine(Path.GetTempPath(), "openza-cli-package", Guid.NewGuid().ToString("N"));
        var credentials = new SyntheticReadOnlyCredentials();
        var platform = new SyntheticPackagePlatform(
            new("Openza.OpenzaTasks.Dev", "CN=Openza", "Openza.OpenzaTasks.Dev_synthetic", localFolder), credentials);
        var access = new CliWindowsPackageAccess(platform);
        await CreateReadyContinuityStateAsync(localFolder, "Openza.OpenzaTasks.Dev_synthetic");

        var runtime = await access.ResolveRuntimeAsync(OpenzaChannel.Dev, null);
        var store = access.CreateCredentialStore(runtime, _ => throw new InvalidOperationException("Unpackaged credential fallback used."));

        Assert.Equal(Path.GetFullPath(localFolder), runtime.DataDirectory);
        Assert.Equal("tasks-dev", runtime.CredentialNamespace);
        Assert.Equal("Openza.Tasks.Desktop/Openza.OpenzaTasks.Dev_synthetic/tasks-dev", Assert.Single(platform.Resources));
        Assert.Equal("synthetic-token", await store.GetAsync("todoist-token"));
        await Assert.ThrowsAsync<NotSupportedException>(() => store.SaveAsync("todoist-token", "replacement"));
        await Assert.ThrowsAsync<NotSupportedException>(() => store.RemoveAsync("todoist-token"));
        Assert.Equal(1, credentials.Reads);
    }

    [Fact]
    public async Task Packaged_cli_rejects_a_channel_identity_mismatch_without_fallback()
    {
        var platform = new SyntheticPackagePlatform(
            new("Openza.OpenzaTasks", "CN=DAC3BFD1-0B27-4912-85AF-DB96E18108D1", "Openza.OpenzaTasks_synthetic", "/synthetic/local"),
            new SyntheticReadOnlyCredentials());
        var access = new CliWindowsPackageAccess(platform);

        await Assert.ThrowsAsync<WindowsPackageContextException>(() => access.ResolveRuntimeAsync(OpenzaChannel.Dev, null));
        Assert.Empty(platform.Resources);
    }

    private static async Task CreateReadyContinuityStateAsync(string root, string familyName)
    {
        var archive = Path.Combine(root, WindowsPackageContinuityReadiness.ArchiveName);
        Directory.CreateDirectory(archive);
        var settings = JsonSerializer.SerializeToUtf8Bytes(new
        {
            ProjectSortSettings = new Dictionary<string, object?>(),
            TaskViewSettings = new Dictionary<string, object?>(),
            WindowsContinuityNotices = Array.Empty<string>(),
        });
        await File.WriteAllBytesAsync(Path.Combine(root, "settings.avalonia.json"), settings);
        await File.WriteAllBytesAsync(Path.Combine(archive, "converted-settings.json"), settings);
        var inputs = WindowsPackageContinuityReadiness.InputNames.ToDictionary(name => name, _ => (string?)null);
        await File.WriteAllTextAsync(Path.Combine(archive, "plan.json"), JsonSerializer.Serialize(new
        {
            Version = 1,
            FamilyName = familyName,
            Inputs = inputs,
            DatabaseBackupHash = (string?)null,
        }));
        await File.WriteAllTextAsync(Path.Combine(archive, "complete.json"), JsonSerializer.Serialize(new
        {
            Version = 1,
            SettingsHash = Convert.ToHexString(SHA256.HashData(settings)),
        }));
    }

    private sealed class SyntheticPackagePlatform(WindowsPackagePlatformContext package, ICredentialStore credentials)
        : ICliWindowsPackagePlatform
    {
        public List<string> Resources { get; } = [];
        public WindowsPackagePlatformContext? GetCurrentPackage() => package;
        public ICredentialStore CreateReadOnlyCredentialStore(string resource)
        {
            Resources.Add(resource);
            return credentials;
        }
    }

    private sealed class SyntheticReadOnlyCredentials : ICredentialStore
    {
        public int Reads { get; private set; }
        public Task<string?> GetAsync(string key, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Reads++;
            return Task.FromResult<string?>(key == "todoist-token" ? "synthetic-token" : null);
        }
        public Task SaveAsync(string key, string value, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task RemoveAsync(string key, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
