using Openza.Tasks.Application.Runtime;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Openza.Tasks.Desktop.Services.Continuity;

public static class WindowsContinuityHost
{
#if OPENZA_WINDOWS_CONTINUITY
    public const bool IsEnabled = true;
#else
    public const bool IsEnabled = false;
#endif
    private static IWindowsContinuityPlatform? _platform = null;
#if OPENZA_WINDOWS_CONTINUITY
    private static WindowsActivationCoordinator? _activation;
#endif
    private static IDisposable? _activationRegistration;
    public static Exception? StartupFailure { private get; set; }
    public static WindowsContinuitySession? Session { get; private set; }

    public static bool TryRedirectActivation()
    {
#if OPENZA_WINDOWS_CONTINUITY
        return WindowsActivationCoordinator.RegisterAndRedirect(() =>
        {
            var channel = OpenzaRuntimeContext.ReadChannel(typeof(WindowsContinuityHost).Assembly);
            new NativeWindowsContinuityPlatform(channel).GetCurrentPackage().Validate(channel);
            return new NativeWindowsActivationPlatform();
        }, out _activation);
#else
        return false;
#endif
    }

    public static void AttachReadyWindow(Window window)
    {
#if OPENZA_WINDOWS_CONTINUITY
        _activationRegistration = _activation?.AttachReadyWindow(new NativeWindowsActivationWindow(window));
#endif
    }

    public static WindowsContinuitySession? Resolve(OpenzaChannel channel, string? devOverride)
    {
#if OPENZA_WINDOWS_CONTINUITY
        if (!OperatingSystem.IsWindows() || (channel != OpenzaChannel.Dev && channel != OpenzaChannel.Production) ||
            (channel == OpenzaChannel.Dev && !string.IsNullOrWhiteSpace(devOverride)))
            throw new WindowsContinuityException("The continuity build requires Windows, an approved channel and its matching package LocalFolder; data-directory overrides are disabled for this build.");
        if (Session is not null) return Session;
        _platform = new NativeWindowsContinuityPlatform(channel);
        Session = new WindowsContinuitySession(_platform, channel);
#endif
        return Session;
    }

    public static void Prepare()
    {
        if (StartupFailure is { } failure) throw failure;
        // Resolve DesktopDataPaths before checking Session. No native work in normal
        // cross-platform builds; Windows failures never fall back to another profile.
        _ = DesktopDataPaths.Runtime;
        if (Session is { } session && _platform is { } platform)
            Task.Run(() => new WindowsContinuityCoordinator().PrepareAsync(session, platform,
                DesktopMicrosoftAuthService.ClientId, DesktopMicrosoftAuthService.TenantId)).GetAwaiter().GetResult();
    }

    public static void Close()
    {
        _activationRegistration?.Dispose();
        _activationRegistration = null;
        Session?.Dispose();
        Session = null;
    }

    private const string StartupStopped = "Openza Tasks couldn't finish moving your tasks to the new app, so it stopped. Nothing was deleted. Restart your computer. If it happens again, write to hello@openza.org.";

    public static Window CreateFailureWindow(Exception exception)
    {
        var failure = exception;
        while (failure is TypeInitializationException { InnerException: { } inner }) failure = inner;
        var (message, detail) = failure switch
        {
            System.Runtime.InteropServices.COMException or UnauthorizedAccessException =>
                ("Openza Tasks couldn't open your saved sign-ins or files, so it stopped. Nothing was deleted. Restart your computer and try again.", null),
            WindowsContinuityException => (StartupStopped, failure.Message),
            _ => (StartupStopped, (string?)null),
        };
        var text = new StackPanel { Margin = new Thickness(24), Spacing = 12 };
        text.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
        text.Children.Add(new Openza.Tasks.Desktop.Views.TechnicalDetails { Details = detail });
        return new Window
        {
            Title = "Openza Tasks couldn't start", Width = 720, Height = 320,
            Content = new ScrollViewer { Content = text },
        };
    }
}
