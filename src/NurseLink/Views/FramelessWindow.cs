using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Shell;

namespace NurseLink.Views;

/// <summary>
/// 윈도우 기본 제목 표시줄을 없애고 창 전체를 카드처럼 보이게 합니다.
/// WindowChrome 을 쓰므로 스냅, 최소화 애니메이션, 가장자리 크기 조절은 그대로 유지되고,
/// Windows 11 에서는 둥근 모서리 + 그림자가 적용됩니다.
/// </summary>
public static class FramelessWindow
{
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_ROUND = 2;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    public static void Apply(Window window, bool resizable)
    {
        WindowChrome.SetWindowChrome(window, new WindowChrome
        {
            CaptionHeight = 0,
            ResizeBorderThickness = resizable ? new Thickness(6) : new Thickness(0),
            GlassFrameThickness = new Thickness(0, 0, 0, 1), // DWM 그림자 유지용
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false,
        });

        window.SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(window).Handle;
            var preference = DWMWCP_ROUND;
            try { DwmSetWindowAttribute(handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref preference, sizeof(int)); }
            catch { /* Windows 10 이하: 네모 모서리 */ }
        };

        // 최대화하면 창이 화면 밖으로 살짝 넘치므로 그만큼 안쪽 여백
        window.StateChanged += (_, _) =>
            window.BorderThickness = window.WindowState == WindowState.Maximized ? new Thickness(8) : new Thickness(0);
    }

    /// <summary>이 영역을 잡고 끌면 창 이동, 더블클릭하면 최대화/복원</summary>
    public static void EnableDrag(Window window, UIElement area, bool allowMaximize)
    {
        area.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2 && allowMaximize)
            {
                window.WindowState = window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
                return;
            }
            if (e.ButtonState != MouseButtonState.Pressed) return;
            try { window.DragMove(); }
            catch (InvalidOperationException) { /* 마우스가 이미 떼어진 경우 */ }
        };
    }
}
