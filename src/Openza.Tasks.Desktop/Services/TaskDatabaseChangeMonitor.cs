namespace Openza.Tasks.Desktop.Services;

public sealed class TaskDatabaseChangeMonitor : IDisposable
{
    private readonly FileSystemWatcher _watcher;
    private int _changed;

    public TaskDatabaseChangeMonitor(string databasePath)
    {
        var path = Path.GetFullPath(databasePath);
        _watcher = new FileSystemWatcher(Path.GetDirectoryName(path)!, Path.GetFileName(path))
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
        };
        _watcher.Changed += (_, _) => SignalChange();
        _watcher.Created += (_, _) => SignalChange();
        _watcher.Renamed += (_, _) => SignalChange();
        _watcher.Error += (_, _) => SignalChange();
        _watcher.EnableRaisingEvents = true;
    }

    public bool TakeChange() => Interlocked.Exchange(ref _changed, 0) != 0;

    private void SignalChange() => Interlocked.Exchange(ref _changed, 1);

    public void Dispose() => _watcher.Dispose();
}
