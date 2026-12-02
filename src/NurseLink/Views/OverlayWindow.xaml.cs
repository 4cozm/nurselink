using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using NurseLink.Models;
using NurseLink.ViewModels;

namespace NurseLink.Views;

public sealed record OverlayContext(VoiceComposer Composer, BoardViewModel Board);

/// <summary>
/// 음성 입력창 + 받은 업무 카드가 뜨는 투명 창.
///  - 보통: 화면 오른쪽 위에 항상 떠 있음
///  - 디버그 모드(anchor 지정): 자기 보드 창의 오른쪽 위에 붙어 다님
/// </summary>
public partial class OverlayWindow : Window
{
    private readonly VoiceComposer _composer;
    private readonly UserSession _session;
    private readonly Window? _anchor;
    private bool _allowClose;

    public OverlayWindow(VoiceComposer composer, BoardViewModel board, UserSession session, Window? anchor = null)
    {
        InitializeComponent();
        _composer = composer;
        _session = session;
        _anchor = anchor;
        DataContext = new OverlayContext(composer, board);

        composer.EditRequested += () => Dispatcher.InvokeAsync(FocusEditor, DispatcherPriority.Input);
        Loaded += (_, _) => Reposition();
        SizeChanged += (_, _) => Reposition();

        if (anchor != null)
        {
            // 보드 창 위에만 뜨도록 (다른 사람 보드 위로 겹치지 않게). Owner 는 보드가 화면에 뜬 뒤 MainWindow 가 지정.
            Topmost = false;
            Width = 360;
            anchor.LocationChanged += (_, _) => Reposition();
            anchor.SizeChanged += (_, _) => Reposition();
            anchor.StateChanged += (_, _) => Reposition();
        }
        else
        {
            SystemParameters.StaticPropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(SystemParameters.WorkArea)) Reposition();
            };
        }
    }

    public void ForceClose()
    {
        _allowClose = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowClose) e.Cancel = true; // Alt+F4 로 실수로 닫히지 않게
        base.OnClosing(e);
    }

    private void Reposition()
    {
        if (_anchor != null)
        {
            var maximized = _anchor.WindowState == WindowState.Maximized;
            var left = maximized ? SystemParameters.WorkArea.Left : _anchor.Left;
            var top = maximized ? SystemParameters.WorkArea.Top : _anchor.Top;
            var width = maximized ? SystemParameters.WorkArea.Width : _anchor.ActualWidth;
            IncomingScroll.MaxHeight = Math.Max(160, _anchor.ActualHeight - 280);
            Left = left + width - ActualWidth - 6;
            Top = top + 96; // 보드 상단 바 아래
            return;
        }
        var area = SystemParameters.WorkArea;
        IncomingScroll.MaxHeight = Math.Max(200, area.Height - 260);
        Left = area.Right - ActualWidth;
        Top = area.Top;
    }

    private void FocusEditor()
    {
        Activate();
        ReviewEditor.Focus();
        ReviewEditor.CaretIndex = ReviewEditor.Text.Length;
    }

    // ───────── 음성 입력창 ─────────

    private void OnReviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2) return;
        _composer.IsEditing = true;
        Dispatcher.InvokeAsync(FocusEditor, DispatcherPriority.Input);
    }

    private async void OnEditorKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await _composer.EnterAsync(); // 고쳤으면 다시 분석, 그대로면 보내기
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            _composer.IsEditing = false;
        }
    }

    // ───────── 동작 줄 수정 (새 업무·댓글 글 더블클릭) ─────────

    private void OnActionTextMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2 || (sender as FrameworkElement)?.DataContext is not ActionVm vm) return;
        Activate(); // 키보드 입력을 받으려면 창이 활성화돼야 함
        vm.IsEditing = true;
        e.Handled = true;
    }

    private void OnActionEditorVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is TextBox { IsVisible: true } box)
            Dispatcher.InvokeAsync(() =>
            {
                box.Focus();
                box.CaretIndex = box.Text.Length;
            }, DispatcherPriority.Input);
    }

    private void OnActionEditorKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Escape) || (sender as FrameworkElement)?.DataContext is not ActionVm vm) return;
        e.Handled = true; // Enter 가 "보내기"로 넘어가지 않게
        vm.IsEditing = false;
    }

    private void OnActionEditorLostFocus(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ActionVm vm) vm.IsEditing = false;
    }

    /// <summary>"새 업무" 줄 우클릭: 담당 넣고 빼기</summary>
    private void OnActionMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ActionVm { IsCreate: true } vm, ContextMenu: { } menu })
        {
            e.Handled = true; // 상태 변경·댓글 줄엔 메뉴 없음
            return;
        }
        menu.Items.Clear();
        MainWindow.AddAssigneeItems(menu, vm.Action.Assignees, role =>
        {
            vm.ToggleRole(role);
            return Task.CompletedTask;
        });
    }

    private async void OnSend(object sender, RoutedEventArgs e) => await _composer.SendAsync();
    private void OnCancel(object sender, RoutedEventArgs e) => _composer.Cancel();
    private void OnPlayDraft(object sender, RoutedEventArgs e) => _composer.PlayDraft();

    // ───────── 시간이 된 알림 ─────────

    private async void OnAckReminder(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not DueReminderVm r) return;
        try { await _session.Client.AckReminderAsync(r.Id); }
        catch (Exception ex) { MessageBox.Show("알림 확인 실패: " + ex.Message, "NurseLink"); }
    }

    private async void OnSnoozeReminder(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not DueReminderVm r) return;
        try { await _session.Client.SnoozeReminderAsync(r.Id, 10); }
        catch (Exception ex) { MessageBox.Show("알림 미루기 실패: " + ex.Message, "NurseLink"); }
    }

    // ───────── 수신 카드 ─────────

    private async void OnAckIncoming(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TaskVm vm) return;
        try { await _session.Client.AckAsync(vm.Id); } // 내 역할만 확인 — 다른 담당의 알림은 그대로
        catch (Exception ex) { MessageBox.Show("확인 처리 실패: " + ex.Message, "NurseLink"); }
    }

    private async void OnPlayIncoming(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TaskVm { AudioId: { } id }) return;
        try { await _session.PlayAudioAsync(id); }
        catch (Exception ex) { MessageBox.Show("원본 음성을 불러오지 못했습니다.\n" + ex.Message, "NurseLink"); }
    }
}
