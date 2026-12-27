using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using UupDist.Views;
namespace UupDist;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        // 锁定浅色主题变体：UUP 界面按浅色方案设计（白卡片深字），
        // 避免 Fluent 跟随系统把下拉弹出层/复选框模板切成深色，造成黑板黑字。
        RequestedThemeVariant = ThemeVariant.Light;
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new MainWindow();
        base.OnFrameworkInitializationCompleted();
    }
}
