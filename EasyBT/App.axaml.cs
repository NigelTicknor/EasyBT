using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using EasyBT.Services;
using EasyBT.Services.Windows;

namespace EasyBT;

public partial class App : Application
{
    private TrayIconController? _trayController;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

            IBluetoothService bluetooth = OperatingSystem.IsWindows()
                ? new WindowsBluetoothService()
                : new NoopBluetoothService();

            _trayController = new TrayIconController(bluetooth, desktop);

            desktop.Exit += (_, _) => _trayController?.Dispose();
        }

        base.OnFrameworkInitializationCompleted();
    }
}
