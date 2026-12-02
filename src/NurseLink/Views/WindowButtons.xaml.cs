using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace NurseLink.Views;

/// <summary>카드 안에 넣는 최소화 / 최대화 / 닫기 버튼</summary>
public partial class WindowButtons : UserControl
{
    private static readonly Geometry MaximizeGeometry = Geometry.Parse("M0.5,0.5 H9.5 V9.5 H0.5 Z");
    private static readonly Geometry RestoreGeometry = Geometry.Parse("M2.5,0.5 H9.5 V7.5 M0.5,2.5 H7.5 V9.5 H0.5 Z");

    private Window? _window;

    public WindowButtons()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            _window = Window.GetWindow(this);
            if (_window != null) _window.StateChanged += (_, _) => UpdateMaxIcon();
        };
    }

    public bool ShowMaximize
    {
        get => MaxButton.Visibility == Visibility.Visible;
        set => MaxButton.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateMaxIcon()
    {
        var maximized = _window?.WindowState == WindowState.Maximized;
        MaxIcon.Data = maximized ? RestoreGeometry : MaximizeGeometry;
        MaxButton.ToolTip = maximized ? "이전 크기로" : "최대화";
    }

    private void OnMinimize(object sender, RoutedEventArgs e)
    {
        if (_window != null) _window.WindowState = WindowState.Minimized;
    }

    private void OnMaximize(object sender, RoutedEventArgs e)
    {
        if (_window == null) return;
        _window.WindowState = _window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void OnClose(object sender, RoutedEventArgs e) => _window?.Close();
}
