using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

namespace Vn.CatalogTool;

/// <summary>XAML 없이 코드로만 — 창 하나짜리 도구라 테마만 얹는다.</summary>
public sealed class App : Application
{
    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        RequestedThemeVariant = ThemeVariant.Default;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new CatalogWindow(Program.StartPath);
        }

        base.OnFrameworkInitializationCompleted();
    }
}
