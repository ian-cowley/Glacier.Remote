using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Glacier.Remote.App.Views;

namespace Glacier.Remote.App;

public sealed partial class App : Application
{
    private TrayIcon? _trayIcon;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var mainWindow = new MainWindow();
            desktop.MainWindow = mainWindow;
            SetupTrayIcon(desktop, mainWindow);
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void SetupTrayIcon(IClassicDesktopStyleApplicationLifetime desktop, MainWindow mainWindow)
    {
        try
        {
            using var iconStream = AssetLoader.Open(new Uri("avares://Glacier.Remote.App/Assets/glacier-remote.ico"));
            var menu = new NativeMenu();

            var openItem = new NativeMenuItem("Open Glacier.Remote");
            openItem.Click += (_, _) =>
            {
                mainWindow.Show();
                mainWindow.WindowState = WindowState.Normal;
                mainWindow.Activate();
            };

            var exitItem = new NativeMenuItem("Exit");
            exitItem.Click += (_, _) => desktop.Shutdown();

            menu.Add(openItem);
            menu.Add(new NativeMenuItemSeparator());
            menu.Add(exitItem);

            _trayIcon = new TrayIcon
            {
                Icon = new WindowIcon(iconStream),
                ToolTipText = "Glacier.Remote — LAN Remote Desktop",
                Menu = menu,
                IsVisible = true
            };
            _trayIcon.Clicked += (_, _) =>
            {
                mainWindow.Show();
                mainWindow.WindowState = WindowState.Normal;
                mainWindow.Activate();
            };

            desktop.Exit += (_, _) => _trayIcon?.Dispose();
        }
        catch (Exception ex)
        {
            // Tray icons are optional on minimal Linux desktop environments.
            Trace.WriteLine($"[App] Tray icon initialization skipped: {ex.Message}");
        }
    }
}
