using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NurseLink.Audio;
using NurseLink.Client;
using NurseLink.Models;
using NurseLink.Server;

namespace NurseLink.Views;

public partial class LoginWindow : Window
{
    private bool _loggedIn;

    public LoginWindow()
    {
        InitializeComponent();
        FramelessWindow.Apply(this, resizable: false);
        FramelessWindow.EnableDrag(this, RootArea, allowMaximize: false);
        BuildRoleTiles();

        var mics = MicRecorder.ListDevices();
        if (mics.Count == 0) MicBox.Items.Add("(마이크 없음)");
        foreach (var m in mics) MicBox.Items.Add(m);
        var s = AppSession.Settings;
        var saved = mics.FindIndex(m => m == s.MicDeviceName); // 지난번에 고른 마이크
        MicBox.SelectedIndex = Math.Max(0, saved);

        var input = s.IsMicButtonMode ? $"마이크 PTT ({s.ActiveKeyLabel})" : $"{s.ActiveKeyLabel} ({(s.IsToggleMode ? "토글" : "누르고 말하기")})";
        SttInfo.Text = s.HasApiKey
            ? $"음성 인식: ElevenLabs {s.SttModel} · 용어 {AppSession.Keyterms.Count}개 · {input}"
            : "⚠ ElevenLabs API 키가 없어 음성 전사 없이 동작합니다 (README 참고)";

        UpdateHostInfo();
        IdBox.Focus();
        Closed += (_, _) =>
        {
            if (!_loggedIn) Application.Current.Shutdown();
        };
    }

    private static readonly Dictionary<NurseRole, string> RoleHints = new()
    {
        [NurseRole.Charting] = "기록 · 오더",
        [NurseRole.Acting] = "투약 · 처치",
        [NurseRole.Transporter] = "환자 이송",
        [NurseRole.NurseAide] = "간호 보조 전반",
        [NurseRole.Caregiver] = "일상 돌봄",
        [NurseRole.CareWorker] = "일상 돌봄 · 지원",
    };

    private readonly Dictionary<NurseRole, RadioButton> _roleTiles = new();

    private void BuildRoleTiles()
    {
        foreach (var role in ModelText.AllRoles)
        {
            var header = new StackPanel { Orientation = Orientation.Horizontal };
            header.Children.Add(new RoleEmblem { Role = role, Size = 13, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 7, 0) });
            header.Children.Add(new TextBlock { Text = role.Label(), FontSize = 14, FontWeight = FontWeights.Bold, Foreground = RoleStyle.SolidColor(role) });
            var content = new StackPanel();
            content.Children.Add(header);
            content.Children.Add(new TextBlock { Text = RoleHints[role], FontSize = 11, Foreground = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B)), Margin = new Thickness(0, 3, 0, 0) });

            var tile = new RadioButton
            {
                GroupName = "role",
                Style = (Style)FindResource("RoleTile"),
                Margin = new Thickness(3),
                Content = content,
                Tag = role,
                IsChecked = role == NurseRole.Charting,
            };
            _roleTiles[role] = tile;
            RoleGrid.Children.Add(tile);
        }
    }

    private NurseRole SelectedRole =>
        _roleTiles.FirstOrDefault(kv => kv.Value.IsChecked == true).Key;

    /// <summary>아이디를 입력하면 그 계정의 역할을 자동 선택</summary>
    private void OnIdChanged(object sender, TextChangedEventArgs e)
    {
        if (DemoAccounts.FindById(IdBox.Text) is { } account && _roleTiles.TryGetValue(account.Role, out var tile))
            tile.IsChecked = true;
    }

    private void OnVoiceTest(object sender, RoutedEventArgs e)
    {
        AppSession.MicDevice = Math.Max(0, MicBox.SelectedIndex);
        VoiceTestWindow.ShowSingle();
    }

    private void OnModeChanged(object sender, RoutedEventArgs e)
    {
        if (HostBox == null) return; // InitializeComponent 도중
        HostBox.IsEnabled = ModeJoin.IsChecked == true;
        UpdateHostInfo();
    }

    private void UpdateHostInfo()
    {
        if (HostInfo == null) return;
        var port = AppSession.Settings.ServerPort;
        HostInfo.Text = ModeHost.IsChecked == true
            ? $"다른 PC는 이 주소로 접속: {string.Join("  /  ", AppSession.LocalIPv4().Select(ip => $"{ip}:{port}"))}"
            : "호스트 PC 로그인 화면에 보이는 IP를 입력하세요 (예: 192.168.0.10)";
    }

    private async void OnStart(object sender, RoutedEventArgs e)
    {
        ErrorText.Visibility = Visibility.Collapsed;

        var account = DemoAccounts.Find(IdBox.Text, PwBox.Password);
        if (account == null)
        {
            ShowError("아이디 또는 비밀번호가 올바르지 않습니다.");
            return;
        }
        await LaunchAsync([(account, SelectedRole)], StartButton, "시작하기");
    }

    /// <summary>디버그: 6개 역할 계정에 한꺼번에 로그인해서 각자 보드를 바둑판으로 띄움</summary>
    private async void OnDebugLogin(object sender, RoutedEventArgs e)
    {
        ErrorText.Visibility = Visibility.Collapsed;
        await LaunchAsync(DemoAccounts.All.Select(a => (a, a.Role)).ToList(), DebugLoginButton, "🧪 디버그: 전체 계정 로그인");
    }

    private async Task LaunchAsync(List<(DemoAccount Account, NurseRole Role)> logins, Button button, string buttonText)
    {
        if (ModeJoin.IsChecked == true && string.IsNullOrWhiteSpace(HostBox.Text))
        {
            ShowError("호스트 PC의 IP를 입력하세요.");
            return;
        }

        StartButton.IsEnabled = DebugLoginButton.IsEnabled = false;
        button.Content = "연결 중…";
        var clients = new List<LinkClient>();

        try
        {
            var settings = AppSession.Settings;
            string baseUrl;
            if (ModeHost.IsChecked == true)
            {
                var host = new HostServer();
                AppSession.Host = host;
                await host.StartAsync(settings.ServerPort, AppSession.DataDir, settings.GetMqttConfig());
                baseUrl = $"http://127.0.0.1:{settings.ServerPort}";
            }
            else
            {
                baseUrl = LinkClient.NormalizeBaseUrl(HostBox.Text, settings.ServerPort);
            }

            var started = new List<(UserSession Session, List<NurseTask> Snapshot)>();
            foreach (var (account, role) in logins)
            {
                var client = new LinkClient();
                clients.Add(client);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                var snapshot = await client.ConnectAsync(baseUrl, account.DisplayName, role, cts.Token);
                started.Add((new UserSession(account, role, client), snapshot));
            }

            AppSession.MicDevice = Math.Max(0, MicBox.SelectedIndex);
            if (MicBox.SelectedItem is string mic && mic != settings.MicDeviceName)
            {
                settings.MicDeviceName = mic;
                try { settings.SaveUserSettings(); } catch { /* 저장 실패는 무시 */ }
            }

            var tiles = started.Count > 1 ? Tiles(started.Count) : null;
            for (var i = 0; i < started.Count; i++)
            {
                AppSession.Sessions.Add(started[i].Session);
                new MainWindow(started[i].Session, started[i].Snapshot, tiles?[i]).Show();
            }
            _loggedIn = true;
            _ = Stt.TranscriptRefiner.WarmUpAsync(); // Claude 지시문 캐시 미리 데우기 (백그라운드)
            Close();
        }
        catch (Exception ex)
        {
            AppSession.Sessions.Clear();
            foreach (var c in clients)
            {
                try { await c.DisposeAsync(); } catch { /* ignore */ }
            }
            if (AppSession.Host != null)
            {
                await AppSession.Host.DisposeAsync();
                AppSession.Host = null;
            }
            ShowError(ex is OperationCanceledException
                ? "호스트에 연결하지 못했습니다. IP와 같은 와이파이/네트워크인지, 호스트 PC 방화벽 허용을 확인하세요."
                : "시작 실패: " + ex.Message);
            StartButton.IsEnabled = DebugLoginButton.IsEnabled = true;
            button.Content = buttonText;
        }
    }

    /// <summary>화면을 3×2 (6개 기준) 바둑판으로 나눈 창 위치</summary>
    private static List<Rect> Tiles(int count)
    {
        var area = SystemParameters.WorkArea;
        var cols = count <= 2 ? count : count <= 4 ? 2 : 3;
        var rows = (int)Math.Ceiling(count / (double)cols);
        var w = area.Width / cols;
        var h = area.Height / rows;
        return Enumerable.Range(0, count)
            .Select(i => new Rect(area.Left + i % cols * w, area.Top + i / cols * h, w, h))
            .ToList();
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }
}
