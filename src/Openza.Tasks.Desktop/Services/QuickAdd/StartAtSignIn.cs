namespace Openza.Tasks.Desktop.Services.QuickAdd;

/// <summary>
/// Starting Openza quietly by the clock when the person signs in. On Windows this is the package's
/// startup task, which the person can also switch off in Task Manager under Startup apps.
/// Other systems: not offered yet.
/// </summary>
public static class StartAtSignIn
{
    public const string TaskId = "OpenzaTasksStartup";

    public static bool IsSupported =>
#if OPENZA_WINDOWS_CONTINUITY
        true;
#else
        false;
#endif

    /// <summary>True when Windows started Openza because the person signed in.</summary>
    public static bool LaunchedAtSignIn
    {
        get
        {
#if OPENZA_WINDOWS_CONTINUITY
            try
            {
                return IsSupported && Microsoft.Windows.AppLifecycle.AppInstance.GetCurrent().GetActivatedEventArgs().Kind ==
                    Microsoft.Windows.AppLifecycle.ExtendedActivationKind.StartupTask;
            }
            catch (Exception) { return false; }
#else
            return false;
#endif
        }
    }

    /// <summary>Turns starting at sign-in on or off. Returns whether it is on afterwards, and why not if it is off.</summary>
    public static async Task<(bool Enabled, string? Problem)> SetAsync(bool enable)
    {
#if OPENZA_WINDOWS_CONTINUITY
        if (!IsSupported) return (false, "Starting at sign-in needs the Openza app from the Microsoft Store.");
        try
        {
            var task = await Windows.ApplicationModel.StartupTask.GetAsync(TaskId);
            if (!enable)
            {
                task.Disable();
                return (false, null);
            }
            var state = await task.RequestEnableAsync();
            return state switch
            {
                Windows.ApplicationModel.StartupTaskState.Enabled or Windows.ApplicationModel.StartupTaskState.EnabledByPolicy => (true, null),
                Windows.ApplicationModel.StartupTaskState.DisabledByUser =>
                    (false, "Windows has Openza switched off under Startup apps. Turn it on in Task Manager, then try again."),
                Windows.ApplicationModel.StartupTaskState.DisabledByPolicy => (false, "Your organisation does not allow apps to start at sign-in."),
                _ => (false, "Windows did not allow Openza to start at sign-in."),
            };
        }
        catch (Exception exception) { return (false, $"Windows did not allow it: {exception.Message}"); }
#else
        await Task.CompletedTask;
        return (false, enable ? "Starting at sign-in is not available on this system yet." : null);
#endif
    }
}
