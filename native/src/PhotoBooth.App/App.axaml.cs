using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;

namespace PhotoBooth.App;

public sealed partial class App : Application
{
    public AppServices? Services { get; private set; }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            Services = new AppServices();
            ApplyThemeMode(Services.Settings.Get().Theme);
            Services.Settings.SettingsChanged += s => ApplyThemeMode(s.Theme);

            var mainWindow = new MainWindow(Services);
            desktop.MainWindow = mainWindow;
            desktop.Exit += (_, _) => Services?.Dispose();
        }
        base.OnFrameworkInitializationCompleted();
    }

    public void ApplyThemeMode(string themeMode)
    {
        RequestedThemeVariant = themeMode switch
        {
            "light" => ThemeVariant.Light,
            "dark" => ThemeVariant.Dark,
            _ => ThemeVariant.Default
        };
    }
}
