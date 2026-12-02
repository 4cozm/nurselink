using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using NurseLink.Models;
using NurseLink.ViewModels;

namespace NurseLink.Views;

/// <summary>
/// 알림 관리: AI 가 찾은 알림·직접 추가한 알림을 보고 시간·내용·대상을 고치거나 삭제.
/// 보이는 범위는 보드와 같음 (차팅은 전체, 나머지는 나에게 오는 알림 + 내가 만든 알림).
/// </summary>
public partial class RemindersWindow : Window
{
    private static readonly Dictionary<UserSession, RemindersWindow> Open = new();

    private readonly UserSession _session;
    private readonly ObservableCollection<ReminderRowVm> _rows = [];

    public static void Show(UserSession session)
    {
        if (Open.TryGetValue(session, out var existing))
        {
            existing.Activate();
            return;
        }
        var w = new RemindersWindow(session);
        Open[session] = w;
        w.Closed += (_, _) => Open.Remove(session);
        w.Show();
    }

    private RemindersWindow(UserSession session)
    {
        InitializeComponent();
        FramelessWindow.Apply(this, resizable: true);
        FramelessWindow.EnableDrag(this, HeaderArea, allowMaximize: true);
        _session = session;
        TitleText.Text = $"⏰ 알림 관리 · {session.Name} ({session.Role.Label()})";
        RowsList.ItemsSource = _rows;

        if (session.Board is { } board)
        {
            board.RemindersUpdated += OnRemindersUpdated;
            Closed += (_, _) => board.RemindersUpdated -= OnRemindersUpdated;
        }
        Reload();
    }

    private void OnRemindersUpdated() => Ui.Post(() => Reload(keepDirty: true));

    /// <summary>목록 새로 그리기. 고치던 줄(저장 전)은 그대로 둠.</summary>
    private void Reload(bool keepDirty = false)
    {
        if (_session.Board is not { } board) return;
        var dirty = keepDirty ? _rows.Where(r => r.IsDirty).ToDictionary(r => r.Id) : [];
        var showDone = ShowDoneCheck.IsChecked == true;

        _rows.Clear();
        foreach (var r in board.VisibleReminders.Where(r => showDone || !r.Done).OrderBy(r => r.Done).ThenBy(r => r.DueAt))
        {
            if (dirty.TryGetValue(r.Id, out var keep))
            {
                _rows.Add(keep);
                continue;
            }
            var taskText = r.TaskId is { } tid
                ? board.OpenTasks().FirstOrDefault(t => t.Id == tid)?.Text ?? "(종료됐거나 안 보이는 업무)"
                : null;
            _rows.Add(new ReminderRowVm(r, taskText));
        }
        EmptyText.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnShowDoneChanged(object sender, RoutedEventArgs e) => Reload();

    private async void OnAdd(object sender, RoutedEventArgs e)
    {
        try
        {
            // 기본: 30분 뒤, 내 역할에게. 바로 아래 목록에서 고치면 됨.
            var due = DateTimeOffset.Now.AddMinutes(30);
            await _session.Client.AddReminderAsync(null, "새 알림 (내용을 고쳐주세요)", new DateTimeOffset(due.Year, due.Month, due.Day, due.Hour, due.Minute, 0, due.Offset), [_session.Role]);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "알림 추가 실패: " + ex.Message, "NurseLink");
        }
    }

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not ReminderRowVm row) return;
        if (row.ParseDue() is not { } due)
        {
            MessageBox.Show(this, "시간은 14:30 처럼 시:분 으로 입력해 주세요.", "NurseLink");
            return;
        }
        if (string.IsNullOrWhiteSpace(row.Title))
        {
            MessageBox.Show(this, "내용을 입력해 주세요.", "NurseLink");
            return;
        }
        try
        {
            await _session.Client.UpdateReminderAsync(row.Id, row.Title, due, row.Roles.ToList());
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "저장 실패: " + ex.Message, "NurseLink");
        }
    }

    private async void OnDelete(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not ReminderRowVm row) return;
        if (MessageBox.Show(this, $"이 알림을 삭제할까요?\n\n⏰ {row.Time} {row.Title}", "알림 삭제",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try { await _session.Client.DeleteReminderAsync(row.Id); }
        catch (Exception ex) { MessageBox.Show(this, "삭제 실패: " + ex.Message, "NurseLink"); }
    }

    /// <summary>"누구에게" 버튼: 역할 체크 메뉴</summary>
    private void OnRolesClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ReminderRowVm row, ContextMenu: { } menu } button) return;
        menu.Items.Clear();
        menu.Items.Add(new MenuItem { Header = "알림 받을 역할 (최소 1개)", IsEnabled = false, FontWeight = FontWeights.SemiBold });
        foreach (var role in ModelText.AllRoles)
        {
            var item = new MenuItem
            {
                Header = role.LongLabel(),
                IsCheckable = true,
                IsChecked = row.Roles.Contains(role),
                StaysOpenOnClick = true,
                Icon = new RoleEmblem { Role = role, Size = 11 },
            };
            item.Click += (_, _) =>
            {
                row.ToggleRole(role);
                item.IsChecked = row.Roles.Contains(role);
            };
            menu.Items.Add(item);
        }
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }
}
