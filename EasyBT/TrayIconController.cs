using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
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

    // Cached reflection bits for opening the NativeMenu on left-click.
    // Avalonia exposes no public API for this; we invoke the same internal path right-click uses.
    // See https://github.com/AvaloniaUI/Avalonia/discussions/15859.
    private static readonly PropertyInfo? TrayIconImplProperty =
        typeof(TrayIcon).GetProperty("Impl", BindingFlags.NonPublic | BindingFlags.Instance);
    private static MethodInfo? _onRightClickedMethod;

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

        // Avalonia's TrayIcon opens the NativeMenu only on right-click. Reuse its internal
        // right-click handler so left-click also opens the menu.
        OpenMenu();
    }

    private void OpenMenu()
    {
        try
        {
            var impl = TrayIconImplProperty?.GetValue(_trayIcon);
            if (impl is null)
            {
                return;
            }

            var method = _onRightClickedMethod ??= impl.GetType()
                .GetMethod("OnRightClicked", BindingFlags.NonPublic | BindingFlags.Instance);
            method?.Invoke(impl, null);
        }
        catch
        {
            // If Avalonia ever renames the internal method, silently fall back to right-click-only behavior.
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
            // Avalonia's tray popup renders the NativeMenu with its own controls (not a
            // Win32 HMENU), so the \t-as-right-align convention does nothing. We can't
            // measure glyph widths from here, so approximate right alignment by padding
            // every name out to the widest one — percentages then sit in a rough column
            // near the right edge. Proportional font means it won't be glyph-perfect,
            // but it lines up far better than no padding at all.
            var widestName = 0;
            foreach (var d in devices)
            {
                if (d.Name.Length > widestName) widestName = d.Name.Length;
            }

            foreach (var device in devices)
            {
                var prefix = device.IsConnected ? "● " : "○ ";
                var captured = device;

                string label;
                if (device.IsConnected && device.BatteryPercent is { } pct)
                {
                    var padded = device.Name.PadRight(widestName);
                    label = $"{prefix}{padded}    {pct,3}%";
                }
                else
                {
                    label = prefix + device.Name;
                }

                _menu.Items.Add(new NativeMenuItem(label)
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
