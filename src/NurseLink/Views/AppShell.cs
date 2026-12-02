using System.Windows;
using NurseLink.Input;
using NurseLink.Models;

namespace NurseLink.Views;

/// <summary>
/// 앱 전체에 하나만 있어야 하는 것들: 트레이 아이콘, 전역 말하기 버튼 훅, 종료.
/// 보드 창(MainWindow)은 사용자마다 하나씩 (디버그 모드에선 6개) 등록됩니다.
/// </summary>
public static class AppShell
{
    private static readonly List<MainWindow> BoardList = [];
    private static TrayIcon? _tray;
    private static PushToTalkHook? _hook;
    private static string? _hookError;
    private static MainWindow? _lastVoiceBoard;
    private static MainWindow? _pressedBoard;

    public static bool IsExiting { get; private set; }
    public static IReadOnlyList<MainWindow> Boards => BoardList;

    public static void Register(MainWindow board)
    {
        BoardList.Add(board);
        // 말하기 버튼은 마지막으로 클릭한(활성화된) 보드 중 음성이 켜진 사용자에게 감
        board.Activated += (_, _) =>
        {
            if (board.Session.VoiceEnabled) _lastVoiceBoard = board;
        };

        if (_tray == null)
        {
            _tray = new TrayIcon(open: ShowBoards, settings: SettingsWindow.ShowSingle, voiceTest: VoiceTestWindow.ShowSingle, exit: ExitApp);
            AppSession.Settings.Changed += () => Ui.Post(InstallHook);
        }
        InstallHook();
        UpdateTray();
    }

    private static MainWindow? VoiceTarget =>
        _lastVoiceBoard is { Session.VoiceEnabled: true } ? _lastVoiceBoard : BoardList.FirstOrDefault(b => b.Session.VoiceEnabled);

    /// <summary>말하기 키 훅 (다시) 등록. 음성이 켜진 사용자가 없으면 훅을 걸지 않음.</summary>
    public static void InstallHook()
    {
        _hook?.Dispose();
        _hook = null;
        _hookError = null;
        if (BoardList.Any(b => b.Session.VoiceEnabled))
        {
            try
            {
                _hook = new PushToTalkHook(AppSession.Settings.ResolveActiveVirtualKey());
                // 훅 콜백은 빨리 돌려줘야 하므로 실제 작업은 Dispatcher 로 미룸.
                // 누를 때 정한 보드로 뗌도 보냄 (중간에 다른 창을 눌러도 섞이지 않게)
                _hook.Pressed += () => Ui.Post(() =>
                {
                    _pressedBoard = VoiceTarget;
                    _pressedBoard?.Composer.OnPttPressed();
                });
                _hook.Released += () => Ui.Post(() => (_pressedBoard ?? VoiceTarget)?.Composer.OnPttReleased());
            }
            catch (Exception ex)
            {
                _hookError = "단축키 등록 실패: " + ex.Message;
            }
        }
        foreach (var b in BoardList) b.RefreshHint(_hookError);
    }

    public static void UpdateTray()
    {
        if (_tray == null || AppSession.Primary is not { } primary) return;
        var unread = BoardList.Sum(b => b.Board.Incoming.Count);
        var who = AppSession.IsDebugMode ? "디버그 (전체 계정)" : $"{primary.Name} ({primary.Role.Label()})";
        _tray.SetStatus(unread > 0 ? $"NurseLink · {who} · 미확인 {unread}건" : $"NurseLink · {who}", unread > 0);
    }

    public static void ShowRunningHintOnce() => _tray?.ShowRunningHintOnce();

    public static void ShowBoards()
    {
        foreach (var b in BoardList) b.ShowBoard();
    }

    /// <summary>트레이 메뉴의 "종료" — 실제로 앱을 끝냄 (호스트면 서버도 내려감)</summary>
    public static async void ExitApp()
    {
        if (IsExiting) return;
        if (AppSession.Host != null &&
            MessageBox.Show("이 PC가 호스트예요. 종료하면 다른 PC들도 연결이 끊깁니다.\n종료할까요?", "NurseLink",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        IsExiting = true;
        _hook?.Dispose();
        _hook = null;
        foreach (var b in BoardList.ToList()) b.Close();
        _tray?.Dispose();
        _tray = null;
        await AppSession.ShutdownAsync();
        Application.Current.Shutdown();
    }
}
