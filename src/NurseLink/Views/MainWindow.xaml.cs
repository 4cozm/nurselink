using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using NurseLink.Audio;
using NurseLink.Models;
using NurseLink.Stt;
using NurseLink.ViewModels;

namespace NurseLink.Views;

/// <summary>
/// 사용자 한 명의 칸반 보드 창. X를 누르면 트레이로 숨고, 트레이 메뉴의 "종료"로만 앱이 끝납니다.
/// 디버그 모드에선 역할마다 하나씩 열려 화면에 바둑판으로 배치됩니다.
/// </summary>
public partial class MainWindow : Window
{
    private readonly BoardViewModel? _board;
    private readonly OverlayWindow _overlay;
    private readonly DispatcherTimer _reminder;
    private readonly DispatcherTimer _dueTimer;

    private async Task LoadRemindersAsync()
    {
        try
        {
            var list = await Session.Client.GetRemindersAsync();
            _board!.SetReminders(list);
            _board.RefreshDue(DateTimeOffset.Now);
            UpdateReminderBadge();
        }
        catch
        {
            // 연결 직후 실패해도 다음 변경 때 받아옴
        }
    }

    /// <summary>상단 ⏰ 버튼 옆 숫자: 앞으로 울릴 내 알림 수</summary>
    private void UpdateReminderBadge()
    {
        var pending = _board!.AllReminders.Count(r => !r.Done && r.Roles.Contains(Session.Role));
        ReminderCount.Text = pending.ToString();
        ReminderCountBadge.Visibility = pending > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnOpenReminders(object sender, RoutedEventArgs e) => RemindersWindow.Show(Session);
    private Point _dragStart;

    public UserSession Session { get; }
    public VoiceComposer Composer { get; }
    public BoardViewModel Board => _board!;

    /// <param name="tile">디버그 모드에서 바둑판 배치할 위치 (null = 화면 가운데 한 개)</param>
    public MainWindow(UserSession session, List<NurseTask> snapshot, Rect? tile = null)
    {
        InitializeComponent();
        FramelessWindow.Apply(this, resizable: true);
        FramelessWindow.EnableDrag(this, HeaderBar, allowMaximize: true);

        Session = session;
        var settings = AppSession.Settings;
        var role = session.Role;

        _board = new BoardViewModel(role, session.Name);
        _board.ShowAll = settings.IsShowAllTasks(role); // 차팅 외에는 기본으로 내 업무만
        _board.Load(snapshot);
        session.Board = _board;
        DataContext = _board;

        Title = $"NurseLink — {session.Name} ({role.Label()})";
        UserText.Text = $"{session.Name} · {role.LongLabel()}";
        UserText.Foreground = RoleStyle.SolidColor(role);
        MyEmblem.Role = role;
        ApplyTheme(role);
        BuildLegend();

        if (tile is { } r)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = r.Left;
            Top = r.Top;
            Width = r.Width;
            Height = r.Height;
            MinWidth = 600;
            MinHeight = 380;
            LegendBar.Visibility = Visibility.Collapsed; // 작은 창에선 범례 숨김 (휘장에 마우스를 올리면 역할 이름이 뜸)
        }

        Composer = new VoiceComposer(session);

        var client = session.Client;
        client.TaskUpserted += t => Ui.Post(() =>
        {
            if (_board.Upsert(t)) Chime.Play();
        });
        client.TaskDeleted += id => Ui.Post(() => _board.Remove(id));
        client.SnapshotReceived += list => Ui.Post(() => _board.Load(list));
        client.ConnectionChanged += (ok, msg) => Ui.Post(() => SetConnection(ok, msg));
        SetConnection(true, "연결됨");

        // 호스트 PC 이고 MQTT 설정이 있으면 모바일 다리 상태 표시
        if (AppSession.Host != null && AppSession.Settings.GetMqttConfig() != null)
        {
            void OnMobile() => Ui.Post(UpdateMobileStatus);
            Server.MobileBridge.StatusChanged += OnMobile;
            Closed += (_, _) => Server.MobileBridge.StatusChanged -= OnMobile;
            UpdateMobileStatus();
        }

        // 음성 입력창 + 받은 업무 카드: 한 명일 땐 화면 오른쪽 위, 디버그 모드에선 자기 보드 창 오른쪽 위
        _overlay = new OverlayWindow(Composer, _board, session, anchor: tile != null ? this : null);
        Loaded += (_, _) =>
        {
            if (tile != null) _overlay.Owner = this; // 디버그: 자기 보드 위에만 뜨게
            _overlay.Show();
        };

        // 확인 안 한 업무·시간 된 알림이 남아 있으면 주기적으로 다시 알림음
        _reminder = new DispatcherTimer { Interval = TimeSpan.FromSeconds(Math.Max(15, settings.ReminderSeconds)) };
        _reminder.Tick += (_, _) =>
        {
            if (_board.Incoming.Count > 0 || _board.DueReminders.Count > 0) Chime.Play();
        };
        _reminder.Start();

        // ───────── 시간 알림 ─────────
        client.RemindersChanged += list => Ui.Post(() =>
        {
            _board.SetReminders(list);
            if (_board.RefreshDue(DateTimeOffset.Now)) Chime.Play();
            UpdateReminderBadge();
        });
        _ = LoadRemindersAsync();
        // 5초마다 시간이 된 알림이 있는지 확인
        _dueTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _dueTimer.Tick += (_, _) =>
        {
            if (_board.RefreshDue(DateTimeOffset.Now)) Chime.Play();
            UpdateReminderBadge();
        };
        _dueTimer.Start();

        _board.Incoming.CollectionChanged += (_, _) => AppShell.UpdateTray();

        Closing += (_, e) =>
        {
            if (AppShell.IsExiting) return;
            e.Cancel = true; // X 버튼 = 트레이로 숨기기
            Hide();
            _overlay.Hide();
            AppShell.ShowRunningHintOnce();
        };

        Closed += (_, _) =>
        {
            _reminder.Stop();
            _dueTimer.Stop();
            _overlay.ForceClose();
        };

        UpdateFilterLabel();
        settings.Changed += () => Ui.Post(() =>
        {
            _board.ShowAll = settings.IsShowAllTasks(role);
            UpdateFilterLabel();
        });

        AppShell.Register(this);
    }

    /// <summary>"보기" 첫 항목: 전체 보기 중인지, 내 업무만 보는 중인지</summary>
    private void UpdateFilterLabel()
    {
        if (FilterBox.Items[0] is ComboBoxItem first)
        {
            first.Content = _board!.ShowAll ? "전체" : "내 업무 전체";
            first.ToolTip = _board.ShowAll ? null : "나에게 배정됐거나 내가 보낸 업무만 보여요. 옵션 → 설정 → '다른 사람 업무도 보기'에서 바꿀 수 있어요.";
        }
    }

    /// <summary>상단 말하기 안내 (음성 켜짐/꺼짐, 단축키 오류)</summary>
    public void RefreshHint(string? hookError)
    {
        HintText.Text = hookError ?? (Session.VoiceEnabled
            ? (AppSession.Settings.IsMicButtonMode ? "🎙 " : "⌨ ") + Composer.HintText
            : "🔇 " + Composer.HintText);
    }

    public void ShowBoard()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        _overlay.Show();
        Activate();
    }

    /// <summary>역할별 배경: 흰색 바탕에 대표색을 아주 옅게 (유리 느낌). 요양보호사는 꽃무늬를 아주 옅게.</summary>
    private void ApplyTheme(NurseRole role)
    {
        var tint = role switch
        {
            NurseRole.Charting => Color.FromRgb(0x16, 0x1C, 0x36),
            NurseRole.Acting => Color.FromRgb(0x52, 0x76, 0xAE),
            NurseRole.NurseAide => Color.FromRgb(0x1A, 0x6B, 0x52),
            NurseRole.Transporter => Color.FromRgb(0x5A, 0xB4, 0xE8),
            NurseRole.Caregiver => Color.FromRgb(0x74, 0x24, 0x56),
            _ => Color.FromRgb(0xE8, 0x7A, 0x98),
        };
        // 창 배경은 반투명이면 검정 위에 섞이므로, 흰색에 미리 섞은 불투명 색을 씀
        static Color OnWhite(Color c, double amount) => Color.FromRgb(
            (byte)(255 - (255 - c.R) * amount), (byte)(255 - (255 - c.G) * amount), (byte)(255 - (255 - c.B) * amount));
        Background = new LinearGradientBrush(
            [
                new GradientStop(Colors.White, 0),
                new GradientStop(OnWhite(tint, 0.065), 0.5),
                new GradientStop(OnWhite(tint, 0.143), 1),
            ],
            new Point(0, 0), new Point(1, 1));

        if (role == NurseRole.Transporter)
        {
            // 하늘색 + 얇은 남색 사선 (아주 옅게)
            ThemeLayer.Fill = new VisualBrush(new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse("M0,40 L40,0"),
                Stroke = new SolidColorBrush(Color.FromRgb(0x1B, 0x2A, 0x5E)),
                StrokeThickness = 1.2,
            })
            {
                TileMode = TileMode.Tile,
                Viewport = new Rect(0, 0, 40, 40),
                ViewportUnits = BrushMappingMode.Absolute,
                Viewbox = new Rect(0, 0, 40, 40),
                ViewboxUnits = BrushMappingMode.Absolute,
            };
            ThemeLayer.Opacity = 0.065;
        }
        else if (role == NurseRole.CareWorker)
        {
            try
            {
                ThemeLayer.Fill = new ImageBrush(new System.Windows.Media.Imaging.BitmapImage(new Uri("pack://application:,,,/Assets/floral.png")))
                {
                    TileMode = TileMode.Tile,
                    Viewport = new Rect(0, 0, 230, 434),
                    ViewportUnits = BrushMappingMode.Absolute,
                };
                ThemeLayer.Opacity = 0.13;
            }
            catch
            {
                // 이미지가 없으면 색만
            }
        }
    }

    private void UpdateMobileStatus()
    {
        var ok = Server.MobileBridge.IsConnected;
        MobileText.Visibility = Visibility.Visible;
        MobileText.Foreground = ok ? new SolidColorBrush(Color.FromRgb(0x16, 0xA3, 0x4A)) : Brushes.DarkOrange;
        MobileText.Text = ok ? "📱 모바일 연결됨" : "📱 모바일 연결 중…";
        MobileText.ToolTip = ok ? "클라우드 MQTT 브로커에 연결됨 — 휴대폰 페이지에서 상태 변경 가능"
            : Server.MobileBridge.LastError ?? "브로커에 연결하는 중";
    }

    private void SetConnection(bool ok, string message)
    {
        ConnDot.Fill = ok ? Brushes.LimeGreen : Brushes.Orange;
        var hostInfo = AppSession.Host != null
            ? $" · 호스트 ({string.Join(", ", AppSession.LocalIPv4())}:{AppSession.Settings.ServerPort})"
            : "";
        ConnText.Text = message + hostInfo;
    }

    // ───────── 카드 버튼 ─────────

    private static TaskVm? Vm(object sender) => (sender as FrameworkElement)?.DataContext as TaskVm;

    private async void OnAck(object sender, RoutedEventArgs e) => await ChangeState(Vm(sender), TaskState.Acknowledged); // 내 역할로 확인

    private async void OnMenuState(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string tag } item && Enum.TryParse<TaskState>(tag, out var state))
            await ChangeState(item.DataContext as TaskVm, state);
    }

    private async void OnPlay(object sender, RoutedEventArgs e)
    {
        if (Vm(sender)?.AudioId is not { } id) return;
        try { await Session.PlayAudioAsync(id); }
        catch (Exception ex) { MessageBox.Show(this, "원본 음성을 불러오지 못했습니다.\n" + ex.Message, "NurseLink"); }
    }

    // ───────── 댓글 ─────────

    private void OnToggleComments(object sender, RoutedEventArgs e)
    {
        if (Vm(sender) is { } vm) vm.IsExpanded = !vm.IsExpanded;
    }

    private async void OnAddComment(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Parent: Panel panel } && panel.Children.OfType<TextBox>().FirstOrDefault() is { } box)
            await SubmitComment(box);
    }

    private async void OnCommentKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not TextBox box) return;
        e.Handled = true;
        await SubmitComment(box);
    }

    private async Task SubmitComment(TextBox box)
    {
        if (box.DataContext is not TaskVm vm || box.Text.Trim().Length == 0) return;
        var text = box.Text.Trim();
        box.Clear();
        try { await Session.Client.AddCommentAsync(vm.Id, text); }
        catch (Exception ex)
        {
            box.Text = text;
            MessageBox.Show(this, "댓글 등록 실패: " + ex.Message, "NurseLink");
        }
    }

    private void BuildLegend()
    {
        var gray = new SolidColorBrush(Color.FromRgb(0x47, 0x55, 0x69));
        LegendPanel.Children.Add(new TextBlock { Text = "담당 휘장", Foreground = gray, FontSize = 11, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Center });
        foreach (var role in ModelText.AllRoles)
        {
            var item = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 16, 0) };
            item.Children.Add(new RoleEmblem { Role = role, Size = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 5, 0) });
            item.Children.Add(new TextBlock { Text = role.LongLabel(), FontSize = 11, Foreground = gray, VerticalAlignment = VerticalAlignment.Center });
            LegendPanel.Children.Add(item);
        }
        LegendPanel.Children.Add(new TextBlock { Text = "· 작고 흐린 휘장 = 2순위", FontSize = 11, Foreground = gray, VerticalAlignment = VerticalAlignment.Center });
    }

    // ───────── 카드 우클릭 메뉴: 상태 + 담당 ─────────

    private void OnCardContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: TaskVm vm, ContextMenu: { } menu }) return;
        menu.Items.Clear();

        // 미확인으로 되돌리기는 없음 (이미 확인한 걸 되돌릴 수 없게)
        foreach (var (state, label, enabled) in new[]
                 {
                     (TaskState.Acknowledged, vm.Model.IsClosed ? "↩ 되돌리기 (확인함으로)" : "확인 (내 역할)", vm.CanAck || vm.Model.IsClosed),
                     (TaskState.InProgress, "▶ 진행 중", vm.State != TaskState.InProgress),
                     (TaskState.Done, "✅ 완료", vm.State != TaskState.Done),
                     (TaskState.Canceled, "✖ 취소", vm.State != TaskState.Canceled),
                 })
        {
            var item = new MenuItem { Header = label, IsEnabled = enabled };
            item.Click += async (_, _) => await ChangeState(vm, state);
            menu.Items.Add(item);
        }

        menu.Items.Add(new Separator());
        AddAssigneeItems(menu, vm.Model.Assignees, role => ToggleAssignee(vm, role));

        if (vm.NeedsReview)
        {
            menu.Items.Add(new Separator());
            var confirm = new MenuItem { Header = "✓ 이 배정이 맞아요 (확인 표시 지우기)" };
            confirm.Click += async (_, _) => await SaveAssignees(vm, vm.Model.Assignees.ToList());
            menu.Items.Add(confirm);
        }

        menu.Items.Add(new Separator());
        var delete = new MenuItem { Header = "🗑 삭제…", Foreground = new SolidColorBrush(Color.FromRgb(0xDC, 0x26, 0x26)) };
        delete.Click += async (_, _) => await DeleteTask(vm);
        menu.Items.Add(delete);
    }

    /// <summary>삭제는 모든 사람 보드에서 사라지고 되돌릴 수 없으므로 한 번 더 확인</summary>
    private async Task DeleteTask(TaskVm vm)
    {
        var preview = vm.Text.Length > 60 ? vm.Text[..60] + "…" : vm.Text;
        var answer = MessageBox.Show(this,
            $"이 업무를 삭제할까요?\n\n“{preview}”\n\n모든 사람의 보드에서 사라지고, 원본 음성도 함께 지워져요. 되돌릴 수 없어요.",
            "업무 삭제", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;
        try { await Session.Client.DeleteTaskAsync(vm.Id); }
        catch (Exception ex) { MessageBox.Show(this, "삭제 실패: " + ex.Message, "NurseLink"); }
    }

    /// <summary>카드 클릭(끌기 아님) → 전사 원문·원본 음성 펼치기/접기</summary>
    private void OnCardClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source ||
            IsInside<ButtonBase>(source) || IsInside<TextBoxBase>(source)) return;
        var p = e.GetPosition(this);
        if (Math.Abs(p.X - _dragStart.X) >= SystemParameters.MinimumHorizontalDragDistance ||
            Math.Abs(p.Y - _dragStart.Y) >= SystemParameters.MinimumVerticalDragDistance) return; // 끌었던 경우
        if (Vm(sender) is { } vm) vm.IsDetailOpen = !vm.IsDetailOpen;
    }

    /// <summary>역할마다 체크 항목 (체크 = 담당). 카드 메뉴와 음성 확인창 메뉴에서 같이 씀.</summary>
    public static void AddAssigneeItems(ItemsControl menu, IReadOnlyList<Assignment> assignees, Func<NurseRole, Task> toggle)
    {
        menu.Items.Add(new MenuItem { Header = "담당 (체크한 역할에게 알림)", IsEnabled = false, FontWeight = FontWeights.SemiBold });
        foreach (var role in ModelText.AllRoles)
        {
            var current = assignees.FirstOrDefault(a => a.Role == role);
            var item = new MenuItem
            {
                Header = role.LongLabel() + (current?.Priority > 1 ? "  · 2순위" : ""),
                IsCheckable = true,
                IsChecked = current != null,
                Icon = new RoleEmblem { Role = role, Size = 11 },
            };
            item.Click += async (_, _) => await toggle(role);
            menu.Items.Add(item);
        }
    }

    private async Task ToggleAssignee(TaskVm vm, NurseRole role)
    {
        var list = vm.Model.Assignees.Select(a => new Assignment(a.Role, a.Priority)).ToList();
        var existing = list.FirstOrDefault(a => a.Role == role);
        if (existing != null) list.Remove(existing);
        else list.Add(new Assignment(role));
        if (list.Count == 0)
        {
            MessageBox.Show(this, "담당은 최소 1명 이상이어야 해요.", "NurseLink");
            return;
        }
        await SaveAssignees(vm, list);
    }

    private async Task SaveAssignees(TaskVm vm, List<Assignment> list)
    {
        try { await Session.Client.SetAssigneesAsync(vm.Id, list); }
        catch (Exception ex) { MessageBox.Show(this, "담당 변경 실패: " + ex.Message, "NurseLink"); }
    }

    private async Task ChangeState(TaskVm? vm, TaskState state)
    {
        if (vm == null) return;
        try
        {
            if (state == TaskState.Acknowledged && vm.CanAck)
                await Session.Client.AckAsync(vm.Id); // 내 역할 확인 (이미 "확인함" 칸에 있어도 내 역할은 따로 기록)
            else if (vm.State != state)
                await Session.Client.SetStateAsync(vm.Id, state);
        }
        catch (Exception ex) { MessageBox.Show(this, "상태 변경 실패: " + ex.Message, "NurseLink"); }
    }

    // ───────── 드래그 앤 드롭 ─────────

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint point);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X, Y;
    }

    private DragGhostAdorner? _ghost;
    private InsertionAdorner? _insertion;

    private void OnCardMouseDown(object sender, MouseButtonEventArgs e) => _dragStart = e.GetPosition(this);

    private void OnCardMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _ghost != null) return;
        var p = e.GetPosition(this);
        if (Math.Abs(p.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(p.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        if (e.OriginalSource is not DependencyObject source || IsInside<ButtonBase>(source) || IsInside<TextBoxBase>(source)) return;
        if (FindTask(source) is not { } vm || FindCard(source, vm) is not { } card) return;

        // 마우스를 따라다닐 카드 미리보기 + 원래 자리는 흐리게
        var layer = AdornerLayer.GetAdornerLayer(RootPanel);
        _ghost = new DragGhostAdorner(RootPanel, card, e.GetPosition(card));
        _ghost.MoveTo(e.GetPosition(RootPanel));
        layer?.Add(_ghost);
        card.Opacity = 0.35;

        var dragSource = (DependencyObject)sender;
        GiveFeedbackEventHandler feedback = (_, _) => MoveGhostToCursor();
        DragDrop.AddGiveFeedbackHandler(dragSource, feedback);
        try
        {
            DragDrop.DoDragDrop(dragSource, vm, DragDropEffects.Move);
        }
        finally
        {
            DragDrop.RemoveGiveFeedbackHandler(dragSource, feedback);
            layer?.Remove(_ghost);
            _ghost = null;
            HideInsertion();
            card.Opacity = 1;
        }
    }

    private void MoveGhostToCursor()
    {
        if (_ghost == null || !GetCursorPos(out var pt)) return;
        _ghost.MoveTo(RootPanel.PointFromScreen(new Point(pt.X, pt.Y)));
    }

    private void OnRootDragOver(object sender, DragEventArgs e)
    {
        // 칸 밖: 놓을 수 없음
        e.Effects = DragDropEffects.None;
        e.Handled = true;
        HideInsertion();
    }

    private void OnColumnDragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (e.Data.GetData(typeof(TaskVm)) is not TaskVm vm || ColumnList(sender) is not { } list)
        {
            e.Effects = DragDropEffects.None;
            return;
        }
        if (sender is not FrameworkElement { Tag: string tag } || !Enum.TryParse<TaskState>(tag, out var target) || !CanDropInto(vm, target))
        {
            e.Effects = DragDropEffects.None;
            HideInsertion();
            return;
        }
        e.Effects = DragDropEffects.Move;
        var (_, lineY) = DropSlot(list, e.GetPosition(list), vm);
        ShowInsertion(list, lineY);
    }

    /// <summary>
    /// 끌어다 놓을 수 있는 칸인가 (지금 내 보드에 보이는 칸 기준):
    ///  - 미확인 칸: 미확인 카드끼리 순서 바꾸기만 (되돌리기 불가)
    ///  - 확인함 칸: 미확인 카드를 놓으면 "내 역할로 확인" → 내가 담당이고 아직 확인 안 했을 때만 (차팅 등 담당 아니면 불가)
    ///  - 진행 중·종료: 누구든 가능
    /// </summary>
    private static bool CanDropInto(TaskVm vm, TaskState target) => target switch
    {
        TaskState.Unread => vm.DisplayState == TaskState.Unread,
        TaskState.Acknowledged when vm.DisplayState == TaskState.Unread => vm.CanAck,
        _ => true,
    };

    /// <summary>칸 번호 (완료·취소는 같은 종료 칸)</summary>
    private static TaskState ColumnOf(TaskState s) => s is TaskState.Done or TaskState.Canceled ? TaskState.Done : s;

    /// <summary>
    /// 지금 보이는 칸 안에서 순서만 바꾸면 실제 상태는 그대로 (종료 칸의 완료/취소, 내 보드에서만 확인함인 미확인 업무 포함).
    /// 다른 칸으로 옮기면 그 칸 상태로.
    /// </summary>
    private static TaskState DropState(TaskVm vm, TaskState target) =>
        ColumnOf(vm.DisplayState) == ColumnOf(target) ? vm.State : target;

    private async void OnColumnDrop(object sender, DragEventArgs e)
    {
        HideInsertion();
        if (e.Data.GetData(typeof(TaskVm)) is not TaskVm vm ||
            sender is not FrameworkElement { Tag: string tag } ||
            !Enum.TryParse<TaskState>(tag, out var target) ||
            ColumnList(sender) is not { } list ||
            !CanDropInto(vm, target)) return;
        var state = DropState(vm, target);

        var (index, _) = DropSlot(list, e.GetPosition(list), vm);
        var others = list.Items.OfType<TaskVm>().Where(t => t != vm).ToList();

        // 같은 칸에서 제자리에 놓았으면 아무것도 안 함
        if (ColumnOf(vm.DisplayState) == ColumnOf(target))
        {
            var currentIndex = list.Items.OfType<TaskVm>().ToList().IndexOf(vm);
            if (currentIndex == index) return;
        }

        try { await Session.Client.MoveAsync(vm.Id, state, BoardViewModel.SortOrderAt(others, index)); }
        catch (Exception ex) { MessageBox.Show(this, "이동 실패: " + ex.Message, "NurseLink"); }
    }

    /// <summary>마우스 위치 기준 삽입 위치(끌고 있는 카드 제외 index)와 선을 그릴 Y</summary>
    private static (int Index, double LineY) DropSlot(ItemsControl list, Point mouse, TaskVm dragged)
    {
        var index = 0;
        var lastBottom = 2.0;
        for (var i = 0; i < list.Items.Count; i++)
        {
            if (list.Items[i] == dragged) continue;
            if (list.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement container) continue;
            var top = container.TranslatePoint(new Point(0, 0), list).Y;
            var height = container.ActualHeight;
            if (mouse.Y < top + height / 2) return (index, Math.Max(2, top - 4));
            index++;
            lastBottom = top + height - 4; // 카드 아래 여백(8)의 가운데
        }
        return (index, lastBottom);
    }

    private void ShowInsertion(ItemsControl list, double y)
    {
        if (_insertion?.AdornedElement != list)
        {
            HideInsertion();
            _insertion = new InsertionAdorner(list);
            AdornerLayer.GetAdornerLayer(list)?.Add(_insertion);
        }
        _insertion.Y = y;
    }

    private void HideInsertion()
    {
        if (_insertion == null) return;
        AdornerLayer.GetAdornerLayer(_insertion.AdornedElement)?.Remove(_insertion);
        _insertion = null;
    }

    private static ItemsControl? ColumnList(object column) =>
        column is DependencyObject d ? FindDescendant<ItemsControl>(d) : null;

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found) return found;
            if (FindDescendant<T>(child) is { } deeper) return deeper;
        }
        return null;
    }

    /// <summary>카드 전체(ItemsControl 의 항목 컨테이너)</summary>
    private static FrameworkElement? FindCard(DependencyObject? d, TaskVm vm)
    {
        for (; d != null; d = ParentOf(d))
            if (d is ContentPresenter { Content: var c } cp && ReferenceEquals(c, vm) && VisualTreeHelper.GetParent(cp) is Panel)
                return cp;
        return null;
    }

    private static DependencyObject? ParentOf(DependencyObject d) =>
        d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);

    private static TaskVm? FindTask(DependencyObject? d)
    {
        for (; d != null; d = ParentOf(d))
        {
            if (d is FrameworkElement { DataContext: TaskVm vm }) return vm;
            if (d is FrameworkContentElement { DataContext: TaskVm vm2 }) return vm2;
        }
        return null;
    }

    private static bool IsInside<T>(DependencyObject? d)
    {
        for (; d != null; d = ParentOf(d))
            if (d is T) return true;
        return false;
    }

    // ───────── 옵션 ─────────

    private void OnOptions(object sender, RoutedEventArgs e)
    {
        var menu = OptionsButton.ContextMenu!;
        menu.PlacementTarget = OptionsButton;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void OnVoiceTest(object sender, RoutedEventArgs e) => VoiceTestWindow.ShowSingle();
    private void OnInputSettings(object sender, RoutedEventArgs e) => SettingsWindow.ShowSingle();

    // ───────── 필터 / 직접 입력 ─────────

    private void OnFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_board != null) _board.Filter = (BoardFilter)Math.Max(0, FilterBox.SelectedIndex);
    }

    private void OnManualKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) OnManualSend(sender, e);
    }

    private async void OnManualSend(object sender, RoutedEventArgs e)
    {
        var text = ManualBox.Text.Trim();
        if (text.Length == 0) return;
        ManualSendButton.IsEnabled = false;
        try
        {
            // 직접 입력한 글은 다듬지 않고 담당만 판단
            var result = await TranscriptRefiner.AnalyzeAsync(text, Session.Role, refine: false);
            var create = result.FirstCreate;
            var created = await Session.Client.SendTaskAsync(text, null, null, create?.Assignees, create?.NeedsReview ?? false, create?.Note,
                create?.Segments, create?.TimePhrases);
            foreach (var r in create?.Reminders ?? [])
                await Session.Client.AddReminderAsync(created.Id, r.Title, r.DueAt, r.Roles);
            ManualBox.Clear();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "전송 실패: " + ex.Message, "NurseLink");
        }
        finally
        {
            ManualSendButton.IsEnabled = true;
        }
    }
}
