using System.Security.Cryptography;
using System.Text.Json;
using Openza.Tasks.Core.Migration;

namespace Openza.Tasks.Application.Continuity;

public static class WindowsPackageContinuityReadiness
{
    private const string DatabaseName = AppDataPaths.DatabaseFileName;
    private const string DatabaseWalName = DatabaseName + "-wal";
    private const string CompletionName = "complete.json";
    private const string ConvertedSettingsName = "converted-settings.json";
    private const string SettingsName = "settings.avalonia.json";
    private static readonly string[] InputNameArray = ["settings.json", "personal-cloud-connection.json", "personal-cloud-provisioning.json", "msal-cache.bin", DatabaseName, DatabaseWalName];
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public const string ArchiveName = "windows-continuity-v1";
    public static IReadOnlyList<string> InputNames { get; } = Array.AsReadOnly(InputNameArray);

    private sealed record Plan(int Version, string FamilyName, Dictionary<string, string?> Inputs, string? DatabaseBackupHash);
    private sealed record Completion(int Version, string SettingsHash);

    public static async Task<bool> IsReadyAsync(
        WindowsPackageDataContext data, string familyName, CancellationToken cancellationToken = default)
    {
        var root = data.Runtime.DataDirectory;
        try
        {
            RejectLink(root);
            var archive = Path.Combine(root, ArchiveName);
            RejectLink(archive);
            if (!Directory.Exists(archive)) return false;

            var plan = await ReadJsonAsync<Plan>(Path.Combine(archive, "plan.json"), cancellationToken).ConfigureAwait(false);
            if (plan is null || plan.Version != 1 || plan.FamilyName != familyName || plan.Inputs is null ||
                plan.Inputs.Count != InputNameArray.Length || InputNameArray.Any(name => !plan.Inputs.ContainsKey(name)))
                return false;

            foreach (var name in InputNameArray.Where(name => name is not (DatabaseName or DatabaseWalName)))
                if (plan.Inputs[name] is { } hash && hash != await HashFileAsync(Path.Combine(archive, name), cancellationToken).ConfigureAwait(false))
                    return false;
            if (plan.DatabaseBackupHash is { } backupHash &&
                backupHash != await HashFileAsync(Path.Combine(archive, "original.db"), cancellationToken).ConfigureAwait(false))
                return false;

            var completion = await ReadJsonAsync<Completion>(Path.Combine(archive, CompletionName), cancellationToken).ConfigureAwait(false);
            if (completion?.Version != 1 || completion.SettingsHash !=
                await HashFileAsync(Path.Combine(archive, ConvertedSettingsName), cancellationToken).ConfigureAwait(false))
                return false;

            using var settings = JsonDocument.Parse(await ReadFileAsync(Path.Combine(root, SettingsName), cancellationToken).ConfigureAwait(false));
            var preferences = settings.RootElement;
            return preferences.ValueKind == JsonValueKind.Object &&
                preferences.TryGetProperty("ProjectSortSettings", out var projects) && projects.ValueKind == JsonValueKind.Object &&
                preferences.TryGetProperty("TaskViewSettings", out var views) && views.ValueKind == JsonValueKind.Object &&
                preferences.TryGetProperty("WindowsContinuityNotices", out var notices) && notices.ValueKind == JsonValueKind.Array &&
                notices.EnumerateArray().All(notice => notice.ValueKind == JsonValueKind.String);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or
            ArgumentException or InvalidOperationException or CryptographicException)
        {
            return false;
        }
    }

    private static async Task<T?> ReadJsonAsync<T>(string path, CancellationToken cancellationToken)
    {
        using var document = JsonDocument.Parse(await ReadFileAsync(path, cancellationToken).ConfigureAwait(false));
        return JsonSerializer.Deserialize<T>(document.RootElement.GetRawText(), Json);
    }

    private static async Task<byte[]> ReadFileAsync(string path, CancellationToken cancellationToken)
    {
        RejectLink(path);
        return await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string> HashFileAsync(string path, CancellationToken cancellationToken)
    {
        RejectLink(path);
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
    }

    private static void RejectLink(string path)
    {
        if (new FileInfo(path).LinkTarget is not null || new DirectoryInfo(path).LinkTarget is not null)
            throw new IOException("Linked continuity files are not supported.");
    }
}
