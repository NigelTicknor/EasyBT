using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using EasyBT.Models;
using EasyBT.Services;

namespace EasyBT;

public sealed class TrayIconController : IDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(4);
    private static readonly Uri IconUri = new("avares://EasyBT/Assets/bt_icon.png");

    private readonly IBluetoothService _bluetooth;
    private readonly IClassicDesktopStyleApplicationLifetime _desktop;
    private readonly TrayIcon _trayIcon;
    private readonly NativeMenu _menu;
    private readonly CancellationTokenSource _cts = new();
    private readonly TrayIcons _trayIcons;

    private IReadOnlyList<BluetoothDeviceInfo> _lastDevices = [];
    private readonly object _refreshLock = new();
    private Task? _currentRefresh;

    public TrayIconController(IBluetoothService bluetooth, IClassicDesktopStyleApplicationLifetime desktop)
    {
        _bluetooth = bluetooth;
        _desktop = desktop;
        _menu = new NativeMenu();

        _trayIcon = new TrayIcon
        {
            ToolTipText = "EasyBT",
            Menu = _menu,
            IsVisible = true,
            Icon = LoadIcon(),
        };
        _trayIcon.Clicked += OnTrayClicked;

        _trayIcons = [_trayIcon];
        TrayIcon.SetIcons(Application.Current!, _trayIcons);

        RebuildMenu(_lastDevices, loading: true);

        _ = RunPollLoopAsync(_cts.Token);
        _ = RefreshAsync();
    }

    private static WindowIcon? LoadIcon()
    {
        try
        {
            using var stream = AssetLoader.Open(IconUri);
            return new WindowIcon(stream);
        }
        catch
        {
            return null;
        }
    }

    private async void OnTrayClicked(object? sender, EventArgs e)
    {
        // Force a fresh enumeration BEFORE opening the menu so the user sees current state.
        try
        {
            await RefreshAsync().ConfigureAwait(true);
        }
        catch { }

        // Avalonia's TrayIcon opens the NativeMenu only on right-click. Synthesize one at the
        // current cursor position so left-click also opens the menu.
        if (OperatingSystem.IsWindows())
        {
            OpenMenuViaSyntheticRightClick();
        }
    }

    private async Task RunPollLoopAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(PollInterval);
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                await RefreshAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }

    private Task RefreshAsync()
    {
        // Coalesce concurrent callers onto a single in-flight refresh so the click handler can
        // await whatever's already running instead of skipping and opening with stale data.
        lock (_refreshLock)
        {
            if (_currentRefresh is { IsCompleted: false })
            {
                return _currentRefresh;
            }

            _currentRefresh = DoRefreshAsync();
            return _currentRefresh;
        }
    }

    private async Task DoRefreshAsync()
    {
        try
        {
            var devices = await _bluetooth.GetPairedDevicesAsync(_cts.Token).ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                _lastDevices = devices;
                RebuildMenu(devices, loading: false);
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            // Swallow — next poll will retry. The tray UI shouldn't crash on a transient native failure.
        }
    }

    [SupportedOSPlatform("windows")]
    private static void OpenMenuViaSyntheticRightClick()
    {
        const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
        const uint MOUSEEVENTF_RIGHTUP = 0x0010;
        mouse_event(MOUSEEVENTF_RIGHTDOWN, 0, 0, 0, UIntPtr.Zero);
        mouse_event(MOUSEEVENTF_RIGHTUP, 0, 0, 0, UIntPtr.Zero);
    }

    [DllImport("user32.dll")]
    private static extern void mouse_event(uint dwFlags, int dx, int dy, uint dwData, UIntPtr dwExtraInfo);

    private void RebuildMenu(IReadOnlyList<BluetoothDeviceInfo> devices, bool loading)
    {
        _menu.Items.Clear();

        if (loading)
        {
            _menu.Items.Add(new NativeMenuItem("Loading…") { IsEnabled = false });
        }
        else if (devices.Count == 0)
        {
            _menu.Items.Add(new NativeMenuItem("No paired devices") { IsEnabled = false });
        }
        else
        {
            foreach (var device in devices)
            {
                var prefix = device.IsConnected ? "● " : "○ ";
                var captured = device;
                _menu.Items.Add(new NativeMenuItem(prefix + device.Name)
                {
                    Command = new RelayCommand(() => _ = ToggleAsync(captured)),
                });
            }
        }

        _menu.Items.Add(new NativeMenuItemSeparator());
        _menu.Items.Add(new NativeMenuItem("Refresh")
        {
            Command = new RelayCommand(() => _ = RefreshAsync()),
        });
        _menu.Items.Add(new NativeMenuItem("Exit")
        {
            Command = new RelayCommand(Shutdown),
        });
    }

    private async Task ToggleAsync(BluetoothDeviceInfo device)
    {
        try
        {
            if (device.IsConnected)
            {
                await _bluetooth.DisconnectAsync(device.Address, _cts.Token).ConfigureAwait(false);
            }
            else
            {
                await _bluetooth.ConnectAsync(device.Address, _cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            // Surface nothing for v1 — refresh will reflect actual state.
        }

        await RefreshAsync().ConfigureAwait(false);
        _ = ScheduleDelayedRefresh(TimeSpan.FromMilliseconds(700));
        _ = ScheduleDelayedRefresh(TimeSpan.FromSeconds(2));
    }

    private async Task ScheduleDelayedRefresh(TimeSpan delay)
    {
        try
        {
            await Task.Delay(delay, _cts.Token).ConfigureAwait(false);
            await RefreshAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
    }

    private void Shutdown()
    {
        try { _cts.Cancel(); } catch { }
        _trayIcon.IsVisible = false;
        _desktop.Shutdown();
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { }
        _trayIcon.Clicked -= OnTrayClicked;
        _trayIcon.IsVisible = false;
        _cts.Dispose();
    }
}
