using System.Windows;

namespace LockController.Services;

public enum AppTheme
{
    Dark,
    Light
}

public interface IThemeService
{
    AppTheme CurrentTheme { get; }
    void ApplyTheme(AppTheme theme);
    void ToggleTheme();
}

public sealed class WpfThemeService : IThemeService
{
    private const string DarkThemePath = "Themes/DarkTheme.xaml";
    private const string LightThemePath = "Themes/LightTheme.xaml";

    public AppTheme CurrentTheme { get; private set; } = AppTheme.Dark;

    public void ApplyTheme(AppTheme theme)
    {
        CurrentTheme = theme;
        var app = Application.Current;
        if (app is null) return;

        var targetUri = new Uri(theme == AppTheme.Dark ? DarkThemePath : LightThemePath, UriKind.Relative);
        var merged = app.Resources.MergedDictionaries;

        var existing = merged.FirstOrDefault(d =>
            d.Source is not null &&
            (d.Source.OriginalString.EndsWith(DarkThemePath, StringComparison.OrdinalIgnoreCase) ||
             d.Source.OriginalString.EndsWith(LightThemePath, StringComparison.OrdinalIgnoreCase)));

        var replacement = new ResourceDictionary { Source = targetUri };
        if (existing is not null)
        {
            var idx = merged.IndexOf(existing);
            merged[idx] = replacement;
        }
        else
        {
            merged.Insert(0, replacement);
        }
    }

    public void ToggleTheme() => ApplyTheme(CurrentTheme == AppTheme.Dark ? AppTheme.Light : AppTheme.Dark);
}
