using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Openza.Tasks.Desktop.Dialogs;
using Openza.Tasks.Desktop.Services;
using Openza.Tasks.Desktop.Services.QuickAdd;

namespace Openza.Tasks.Desktop.Shell;

/// <summary>
/// Quick add from anywhere (#218, Deependra 2026-12-25): a key that works in any app opens one line that
/// adds a task to the Inbox. While it is on, closing the window keeps Openza running with an icon by the
/// clock, and Quit on that icon's menu closes it for good. Off by default.
/// </summary>
public partial class MainWindow
{
    private IGlobalHotkey? _quickAddHotkey;
    private QuickAddWindow? _quickAddWindow;
    private TrayIcon? _trayIcon;
    private bool _quitRequested;
    private bool _recordingQuickAddKey;
    private bool _startHidden;
    private WindowState _stateAfterHiddenStart;

    /// <summary>
    /// Opens Openza by the clock only, as when Windows starts it at sign-in. The window opens minimised
    /// and hides as soon as it is ready, so nothing takes the person's attention.
    /// </summary>
    public void StartHidden()
    {
        _startHidden = true;
        _stateAfterHiddenStart = WindowState;
        ShowActivated = false;
        WindowState = WindowState.Minimized;
    }

    private bool _quitAfterSnooze;

    /// <summary>
    /// Windows started Openza only to snooze a reminder: do it without showing a window, then close
    /// again unless quick add keeps Openza by the clock.
    /// </summary>
    public void StartToSnooze()
    {
        StartHidden();
        _quitAfterSnooze = true;
    }

    /// <summary>True when the quick add key is held by Openza right now.</summary>
    internal bool QuickAddKeyActive { get; private set; }

    private bool KeepsRunningByTheClock => _preferencesStore.Load().QuickAddEnabled && !_quitRequested;

    private void InitializeQuickAdd()
    {
        // Before the window's other key handlers, so recording a key never also runs a shortcut.
        AddHandler(KeyDownEvent, OnQuickAddKeyRecording, RoutingStrategies.Tunnel);
        Closed += (_, _) => DisposeQuickAdd();
    }

    /// <summary>Called once the window is ready: takes the saved key and shows the clock icon.</summary>
    private void StartQuickAdd()
    {
        _quickAddHotkey ??= GlobalHotkeys.Create(this);
        var preferences = _preferencesStore.Load();
        if (preferences.QuickAddEnabled) ApplyQuickAddKey(preferences.QuickAddKey);
        UpdateQuickAddSettings();
        if (_startHidden)
        {
            _startHidden = false;
            if (preferences.QuickAddEnabled || _quitAfterSnooze) Hide();
            WindowState = _stateAfterHiddenStart;
            ShowActivated = true;
        }
    }

    /// <summary>Asks the system for the key. Never silent: the result shows in Settings.</summary>
    private GlobalHotkeyResult ApplyQuickAddKey(string keyText)
    {
        EnsureTrayIcon();
        QuickAddKeyActive = false;
        if (_quickAddHotkey is null) return GlobalHotkeyResult.NotSupported;
        if (GlobalHotkeys.Parse(keyText) is not { } gesture) return GlobalHotkeyResult.Invalid;
        var result = _quickAddHotkey.Register(gesture, ShowQuickAdd);
        QuickAddKeyActive = result == GlobalHotkeyResult.Registered;
        return result;
    }

    internal void ShowQuickAdd()
    {
        if (!_initialized) return;
        _quickAddWindow ??= new QuickAddWindow(title => ViewModel.QuickAddToInboxAsync(title));
        _quickAddWindow.ShowBox();
    }

    private void ShowFromClock()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    internal void QuitFromClock()
    {
        _quitRequested = true;
        if (!IsVisible) Show();
        Close();
    }

    private void EnsureTrayIcon()
    {
        if (_trayIcon is not null || Avalonia.Application.Current is not { } application) return;
        var open = new NativeMenuItem("Open Openza");
        open.Click += (_, _) => ShowFromClock();
        var add = new NativeMenuItem("Add a task");
        add.Click += (_, _) => ShowQuickAdd();
        var quit = new NativeMenuItem("Quit");
        quit.Click += (_, _) => QuitFromClock();
        _trayIcon = new TrayIcon
        {
            Icon = Icon,
            ToolTipText = Title,
            Menu = new NativeMenu { Items = { open, add, new NativeMenuItemSeparator(), quit } },
        };
        _trayIcon.Clicked += (_, _) => ShowFromClock();
        TrayIcon.SetIcons(application, [_trayIcon]);
    }

    private void RemoveTrayIcon()
    {
        if (_trayIcon is null) return;
        if (Avalonia.Application.Current is { } application) TrayIcon.SetIcons(application, []);
        _trayIcon.Dispose();
        _trayIcon = null;
    }

    private void DisposeQuickAdd()
    {
        _quickAddHotkey?.Dispose();
        _quickAddHotkey = null;
        QuickAddKeyActive = false;
        _quickAddWindow?.CloseForGood();
        _quickAddWindow = null;
        RemoveTrayIcon();
    }

    // ---- Settings ----

    private void UpdateQuickAddSettings(string? message = null, bool problem = false)
    {
        var preferences = _preferencesStore.Load();
        var supported = _quickAddHotkey?.IsSupported == true;
        _updatingQuickAddSettings = true;
        try
        {
            QuickAddToggle.IsEnabled = supported;
            QuickAddToggle.IsChecked = supported && preferences.QuickAddEnabled;
            QuickAddOptions.IsVisible = supported && preferences.QuickAddEnabled;
            QuickAddKeyButton.Content = _recordingQuickAddKey ? "Press the new keys…" : preferences.QuickAddKey;
            StartAtSignInToggle.IsVisible = StartAtSignIn.IsSupported;
            StartAtSignInToggle.IsChecked = preferences.StartAtSignIn;
        }
        finally { _updatingQuickAddSettings = false; }

        if (!supported)
        {
            message = "Not available on this system yet.";
            problem = false;
        }
        else if (message is null && preferences.QuickAddEnabled && !QuickAddKeyActive && !_recordingQuickAddKey)
        {
            message = $"Another app already uses {preferences.QuickAddKey}. Choose another key.";
            problem = true;
        }
        QuickAddKeyMessage.Text = message;
        QuickAddKeyMessage.IsVisible = message is not null;
        QuickAddKeyMessage.Foreground = problem
            ? this.FindResource("OpenzaDangerBrush") as IBrush ?? Brushes.Firebrick
            : this.FindResource("OpenzaTextSecondaryBrush") as IBrush;
    }

    private bool _updatingQuickAddSettings;

    private async void OnQuickAddChanged(object? sender, RoutedEventArgs e)
    {
        if (_updatingQuickAddSettings || !_initialized) return;
        var enabled = QuickAddToggle.IsChecked == true;
        await _preferencesStore.UpdateAsync(preferences => preferences with
        {
            QuickAddEnabled = enabled,
            // Starting at sign-in only makes sense while quick add keeps Openza by the clock.
            StartAtSignIn = enabled && preferences.StartAtSignIn,
        });
        if (enabled)
        {
            ApplyQuickAddKey(_preferencesStore.Load().QuickAddKey);
        }
        else
        {
            _quickAddHotkey?.Unregister();
            QuickAddKeyActive = false;
            RemoveTrayIcon();
            if (StartAtSignIn.IsSupported) await StartAtSignIn.SetAsync(false);
        }
        UpdateQuickAddSettings();
    }

    private void OnQuickAddKeyClicked(object? sender, RoutedEventArgs e)
    {
        // While choosing, the old key must not open the box instead of being recorded.
        _quickAddHotkey?.Unregister();
        QuickAddKeyActive = false;
        _recordingQuickAddKey = true;
        UpdateQuickAddSettings("Press the keys you want, such as Ctrl+Alt+Space. Esc keeps the current key.");
        QuickAddKeyButton.Focus();
    }

    private void OnQuickAddKeyRecording(object? sender, KeyEventArgs e)
    {
        if (!_recordingQuickAddKey) return;
        e.Handled = true;
        if (e.Key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift
            or Key.LWin or Key.RWin)
            return; // Wait for the main key.

        var current = _preferencesStore.Load().QuickAddKey;
        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None)
        {
            FinishRecording(current, null);
            return;
        }

        var gesture = new KeyGesture(e.Key, e.KeyModifiers);
        if (!GlobalHotkeys.IsAllowed(gesture))
        {
            UpdateQuickAddSettings("Use Ctrl, Alt or the Windows key with a letter, number, F key or Space. Esc keeps the current key.", problem: true);
            return;
        }
        FinishRecording(current, GlobalHotkeys.Format(gesture));
    }

    private async void FinishRecording(string current, string? chosen)
    {
        _recordingQuickAddKey = false;
        if (chosen is null || chosen == current)
        {
            ApplyQuickAddKey(current);
            UpdateQuickAddSettings();
            return;
        }

        var result = ApplyQuickAddKey(chosen);
        if (result == GlobalHotkeyResult.Registered)
        {
            await _preferencesStore.UpdateAsync(preferences => preferences with { QuickAddKey = chosen });
            UpdateQuickAddSettings($"Press {chosen} in any app to add a task.");
            return;
        }

        // Keep the key that worked, and say plainly why the new one did not.
        ApplyQuickAddKey(current);
        UpdateQuickAddSettings(result == GlobalHotkeyResult.InUse
            ? $"Another app already uses {chosen}. Choose another key."
            : $"{chosen} can't be used. Choose another key.", problem: true);
    }

    private async void OnStartAtSignInChanged(object? sender, RoutedEventArgs e)
    {
        if (_updatingQuickAddSettings || !_initialized) return;
        var (enabled, problem) = await StartAtSignIn.SetAsync(StartAtSignInToggle.IsChecked == true);
        await _preferencesStore.UpdateAsync(preferences => preferences with { StartAtSignIn = enabled });
        UpdateQuickAddSettings(problem, problem is not null);
    }
}
