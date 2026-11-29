using Openza.Tasks.Core.Services;

namespace Openza.Tasks.Core.PersonalCloud;

public sealed class PersonalCloudSyncLease : IDisposable
{
    private readonly FileStream _stream;

    private PersonalCloudSyncLease(FileStream stream) => _stream = stream;

    public static PersonalCloudSyncLease Acquire(string databasePath)
    {
        var path = LockPath(databasePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            try
            {
                PrivateFilePermissions.EnsureFile(path);
                return new PersonalCloudSyncLease(stream);
            }
            catch { stream.Dispose(); throw; }
        }
        catch (IOException exception)
        {
            throw new PersonalCloudK0ContractException("sync_busy", "Another Personal Cloud sync is already running. Retry when it finishes.", exception);
        }
    }

    public static bool IsHeld(string databasePath)
    {
        var path = LockPath(databasePath);
        if (!File.Exists(path)) return false;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return true; }
    }

    public void Dispose() => _stream.Dispose();

    private static string LockPath(string databasePath) => Path.GetFullPath(databasePath) + ".personal-cloud-sync.lock";
}
