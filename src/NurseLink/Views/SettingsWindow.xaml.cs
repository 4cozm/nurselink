using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NurseLink.Audio;
using NurseLink.Input;
using NurseLink.Models;

namespace NurseLink.Views;

/// <summary>말하기 방식(키보드 단축키 / 마이크 PTT 버튼)과 마이크 설정</summary>
public partial class SettingsWindow : Window
{
    private static SettingsWindow? _instance;

    private readonly DispatcherTimer _captureTimeout = new() { Interval = TimeSpan.FromSeconds(10) };
    private string _keyboardKey;
    private string _micKey;
    private KeyCapture? _capture;
    private Action<int, double>? _onCaptured;

    public static void ShowSingle()
    {
        if (_instance != null)
        {
            _instance.Activate();
            return;
        }
        _instance = new SettingsWindow();
        _instance.Closed += (_, _) => _instance = null;
        _instance.Show();
    }

    public SettingsWindow()
    {
        InitializeComponent();
        FramelessWindow.Apply(this, resizable: false);
        FramelessWindow.EnableDrag(this, RootArea, allowMaximize: false);

        var s = AppSession.Settings;
        _keyboardKey = s.PushToTalkKey;
        _micKey = s.MicButtonKey;

        var mics = MicRecorder.ListDevices();
        if (mics.Count == 0) MicBox.Items.Add("(마이크 없음)");
        foreach (var m in mics) MicBox.Items.Add(m);
        MicBox.SelectedIndex = Math.Min(AppSession.MicDevice, Math.Max(0, MicBox.Items.Count - 1));

        BehaviorHold.IsChecked = !s.IsToggleMode;
        BehaviorToggle.IsChecked = s.IsToggleMode;
        (s.IsMicButtonMode ? ModeMic : ModeKeyboard).IsChecked = true;
        UpdateKeyTexts();
        UpdatePanels();

        RefineCheck.IsChecked = s.RefineWithClaude;
        UpdateKeyStatus();

        foreach (var role in Models.ModelText.AllRoles)
        {
            var voice = RoleCheck(role, s.IsVoiceEnabled(role));
            _voiceChecks.Add(voice);
            VoiceRolesPanel.Children.Add(voice);

            var showAll = RoleCheck(role, s.IsShowAllTasks(role));
            _showAllChecks.Add(showAll);
            ShowAllRolesPanel.Children.Add(showAll);
        }

        _captureTimeout.Tick += (_, _) => FinishCapture(timedOut: true);
        Closed += (_, _) => StopCapture();
    }

    private void OnModeChanged(object sender, RoutedEventArgs e) => UpdatePanels();

    private void UpdatePanels()
    {
        if (KeyboardPanel == null) return; // InitializeComponent 도중
        var mic = ModeMic.IsChecked == true;
        KeyboardPanel.Visibility = mic ? Visibility.Collapsed : Visibility.Visible;
        MicPanel.Visibility = mic ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateKeyTexts()
    {
        KeyboardKeyText.Text = AppSettings.KeyLabel(_keyboardKey);
        MicKeyText.Text = AppSettings.KeyLabel(_micKey);
    }

    // ───────── 키 / 버튼 등록 ─────────

    private void OnCaptureKeyboardKey(object sender, RoutedEventArgs e) =>
        StartCapture("등록할 키를 누르세요… (Esc 취소)", (vk, _) =>
        {
            _keyboardKey = AppSettings.KeyNameFromVirtualKey(vk);
            UpdateKeyTexts();
        });

    private void OnCaptureMicButton(object sender, RoutedEventArgs e) =>
        StartCapture("마이크의 PTT 버튼을 한 번 눌렀다 떼세요… (Esc 취소)", (vk, ms) =>
        {
            _micKey = AppSettings.KeyNameFromVirtualKey(vk);
            UpdateKeyTexts();
            MicDiagnosticText.Text = ms < 0
                ? $"✓ 감지: {AppSettings.KeyLabel(_micKey)} · 뗌 신호 없음 → 눌러서 시작, 다시 눌러서 끝"
                : ms < 150
                    ? $"✓ 감지: {AppSettings.KeyLabel(_micKey)} · 누름 {ms / 1000:0.00}초 (딸깍형) → 눌러서 시작, 다시 눌러서 끝"
                    : $"✓ 감지: {AppSettings.KeyLabel(_micKey)} · 누름 {ms / 1000:0.00}초 → 꾹 누르고 말하다 떼면 끝 (짧게 누르면 토글)";
        });

    private void StartCapture(string hint, Action<int, double> onCaptured)
    {
        StopCapture();
        CaptureHint.Text = hint;
        CaptureHint.Visibility = Visibility.Visible;
        KeyCaptureButton.IsEnabled = MicCaptureButton.IsEnabled = false;
        _onCaptured = onCaptured;
        try
        {
            _capture = new KeyCapture();
            _capture.Captured += (vk, ms) => Dispatcher.InvokeAsync(() => FinishCapture(timedOut: false, vk, ms));
            _captureTimeout.Start();
        }
        catch (Exception ex)
        {
            StopCapture();
            CaptureHint.Text = "키 입력을 감지할 수 없습니다: " + ex.Message;
        }
    }

    private void FinishCapture(bool timedOut, int vk = -1, double ms = 0)
    {
        if (_capture == null) return;
        if (timedOut)
        {
            // 눌림만 오고 뗌 신호가 안 오는 장치
            vk = _capture.PendingVirtualKey;
            ms = -1;
        }
        var callback = _onCaptured;
        StopCapture();

        if (vk < 0)
        {
            CaptureHint.Text = "입력이 감지되지 않았어요. 마이크가 블루투스로 연결돼 있는지 확인하고 다시 시도하세요.";
            CaptureHint.Visibility = Visibility.Visible;
            return;
        }
        if (vk == KeyCapture.VK_ESCAPE) return; // 취소
        callback?.Invoke(vk, ms);
    }

    private void StopCapture()
    {
        _captureTimeout.Stop();
        _capture?.Dispose();
        _capture = null;
        _onCaptured = null;
        CaptureHint.Visibility = Visibility.Collapsed;
        KeyCaptureButton.IsEnabled = MicCaptureButton.IsEnabled = true;
    }

    // ───────── Claude API 키 ─────────

    private bool _clearKey;
    private readonly List<CheckBox> _voiceChecks = [];
    private readonly List<CheckBox> _showAllChecks = [];

    /// <summary>휘장 + 역할 이름이 붙은 체크박스</summary>
    private static CheckBox RoleCheck(NurseRole role, bool isChecked)
    {
        var header = new StackPanel { Orientation = Orientation.Horizontal };
        header.Children.Add(new RoleEmblem { Role = role, Size = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 5, 0) });
        header.Children.Add(new TextBlock { Text = role.Label(), VerticalAlignment = VerticalAlignment.Center });
        return new CheckBox { Content = header, Tag = role, IsChecked = isChecked, Margin = new Thickness(0, 0, 16, 6) };
    }

    private void UpdateKeyStatus()
    {
        var s = AppSession.Settings;
        if (ApiKeyBox.Password.Length > 0)
            KeyStatusText.Text = "새 키가 입력됐어요. 저장을 누르면 이 PC·이 Windows 계정에서만 풀리도록 암호화해서 저장합니다.";
        else if (_clearKey)
            KeyStatusText.Text = "저장을 누르면 키가 삭제됩니다.";
        else if (s.HasAnthropicKey)
            KeyStatusText.Text = $"✓ 저장된 키: {s.MaskedAnthropicKey}  (바꾸려면 새 키를 입력)";
        else
            KeyStatusText.Text = "저장된 키가 없어요. console.anthropic.com 에서 발급한 키(sk-ant-…)를 붙여넣으세요.";
        ClearKeyButton.IsEnabled = s.HasAnthropicKey && !_clearKey;
    }

    private void OnApiKeyChanged(object sender, RoutedEventArgs e)
    {
        if (ApiKeyBox.Password.Length > 0) _clearKey = false;
        UpdateKeyStatus();
    }

    private void OnClearKey(object sender, RoutedEventArgs e)
    {
        _clearKey = true;
        ApiKeyBox.Clear();
        UpdateKeyStatus();
    }

    // ───────── 저장 ─────────

    private void OnSave(object sender, RoutedEventArgs e)
    {
        var s = AppSession.Settings;
        s.InputMode = ModeMic.IsChecked == true ? "MicButton" : "Keyboard";
        s.PushToTalkKey = _keyboardKey;
        s.PushToTalkMode = BehaviorToggle.IsChecked == true ? "Toggle" : "Hold";
        s.MicButtonKey = _micKey;
        s.RefineWithClaude = RefineCheck.IsChecked == true;
        foreach (var check in _voiceChecks)
            s.SetVoiceEnabled((NurseRole)check.Tag, check.IsChecked == true);
        foreach (var check in _showAllChecks)
            s.SetShowAllTasks((NurseRole)check.Tag, check.IsChecked == true);

        var newKey = ApiKeyBox.Password.Trim();
        if (newKey.Length > 0)
        {
            if (!newKey.StartsWith("sk-ant-", StringComparison.Ordinal) &&
                MessageBox.Show(this, "Anthropic API 키는 보통 sk-ant- 로 시작해요. 그래도 저장할까요?", "NurseLink",
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;
            s.SetAnthropicKey(newKey);
        }
        else if (_clearKey)
        {
            s.SetAnthropicKey(null);
        }
        ApiKeyBox.Clear();

        if (MicBox.SelectedItem is string micName && MicRecorder.ListDevices().Count > 0)
        {
            AppSession.MicDevice = Math.Max(0, MicBox.SelectedIndex);
            s.MicDeviceName = micName;
        }

        try { s.SaveUserSettings(); }
        catch (Exception ex) { MessageBox.Show(this, "설정 파일 저장 실패 (이번 실행에만 적용됩니다): " + ex.Message, "NurseLink"); }

        s.NotifyChanged();
        Close();
    }

    private void OnCancel(object sender, RoutedEventArgs e) => Close();
}
