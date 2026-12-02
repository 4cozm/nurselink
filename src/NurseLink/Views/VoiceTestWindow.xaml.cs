using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using NurseLink.Audio;
using NurseLink.Models;
using NurseLink.Stt;

namespace NurseLink.Views;

/// <summary>
/// 디버그용 음성 테스트 창. 마우스로 시작/정지, 그 사이 음성을 계속 실시간 전사.
/// 전사 결과와 녹음은 서버로 보내지 않습니다 (ElevenLabs 전사 요청만 나감).
/// </summary>
public partial class VoiceTestWindow : Window
{
    private static readonly Brush StartBrush = new SolidColorBrush(Color.FromRgb(0x25, 0x63, 0xEB));
    private static readonly Brush StopBrush = new SolidColorBrush(Color.FromRgb(0xDC, 0x26, 0x26));

    private readonly MicRecorder _mic = new();
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly Stopwatch _sw = new();
    private ScribeRealtimeClient? _stt;
    private bool _running;
    private bool _busy;
    private int _segments;
    private double? _connectedAt;
    private double? _firstPartialAt;

    private static VoiceTestWindow? _instance;

    /// <summary>이미 열려 있으면 앞으로 가져오고, 없으면 새로 엽니다.</summary>
    public static void ShowSingle()
    {
        if (_instance != null)
        {
            _instance.Activate();
            return;
        }
        _instance = new VoiceTestWindow();
        _instance.Closed += (_, _) => _instance = null;
        _instance.Show();
    }

    public VoiceTestWindow()
    {
        InitializeComponent();
        FramelessWindow.Apply(this, resizable: true);
        FramelessWindow.EnableDrag(this, HeaderArea, allowMaximize: true);

        var settings = AppSession.Settings;
        var mics = MicRecorder.ListDevices();
        if (mics.Count == 0) MicBox.Items.Add("(마이크 없음)");
        foreach (var m in mics) MicBox.Items.Add(m);
        MicBox.SelectedIndex = Math.Min(AppSession.MicDevice, Math.Max(0, MicBox.Items.Count - 1));

        KeytermCheck.Content = $"용어 주입 사용 ({AppSession.Keyterms.Count}개)";
        RefineCheck.IsEnabled = settings.HasAnthropicKey;
        RefineCheck.IsChecked = settings.HasAnthropicKey && settings.RefineWithClaude;
        if (!settings.HasAnthropicKey) RefineCheck.Content = "✨ Claude 다듬기 (설정에서 API 키 필요)";
        InfoText.Text = $"모델 {settings.SttModel} · 언어 {settings.LanguageCode} · 치환 규칙 {AppSession.Replacer.Count}개";

        if (!settings.HasApiKey)
        {
            ToggleButton.IsEnabled = false;
            StatsText.Text = "⚠ ElevenLabs API 키가 없어 테스트할 수 없습니다 (appsettings.local.json).";
        }

        _mic.ChunkAvailable += chunk => _stt?.EnqueueAudio(chunk);
        _mic.LevelChanged += level => Ui.Post(() => LevelBar.Value = level * 100);
        _clock.Tick += (_, _) => ClockText.Text = _sw.Elapsed.ToString(@"mm\:ss");

        Closing += async (_, e) =>
        {
            if (!_running) return;
            e.Cancel = true;      // 정리 후 닫기
            await StopAsync();
            Close();
        };
    }

    private async void OnToggle(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (_running) await StopAsync();
        else Start();
    }

    private void Start()
    {
        var useVad = VadCheck.IsChecked == true;
        var keyterms = KeytermCheck.IsChecked == true ? AppSession.Keyterms : [];
        var stt = new ScribeRealtimeClient(AppSession.Settings, keyterms, useVad ? "vad" : "manual");

        _segments = 0;
        _connectedAt = null;
        _firstPartialAt = null;

        stt.SessionStarted += () => Ui.Post(() =>
        {
            _connectedAt ??= _sw.Elapsed.TotalSeconds;
            UpdateStats();
        });
        stt.PartialReceived += text => Ui.Post(() =>
        {
            if (text.Length > 0) _firstPartialAt ??= _sw.Elapsed.TotalSeconds;
            PartialText.Text = text;
            UpdateStats();
        });
        var refine = RefineCheck.IsChecked == true;
        stt.SegmentCommitted += text => Ui.Post(async () =>
        {
            var replaced = AppSession.Replacer.Apply(text);
            AppendLine(replaced == text
                ? $"[{_sw.Elapsed:mm\\:ss}] {text}"
                : $"[{_sw.Elapsed:mm\\:ss}] {replaced}    ← 원문: {text}");
            if (!refine) return;
            // 테스트 창은 보드를 바꾸지 않음 — 첫 로그인 사용자의 열린 업무를 참고만 해서 어떤 동작이 나올지 보여줌
            var me = AppSession.Primary;
            var result = await TranscriptRefiner.AnalyzeAsync(text, me?.Role ?? NurseRole.Charting, refine: true, me?.Board?.OpenTasks());
            if (result.Error != null)
            {
                AppendLine($"      ✨ 다듬기 실패: {result.Error}");
                return;
            }
            AppendLine($"      ✨ Claude 분석 {result.ElapsedMs:0}ms · 캐시 {(result.CacheReadTokens > 0 ? "적중" : "새로 저장")}");
            foreach (var a in result.Actions)
            {
                AppendLine(a.Kind switch
                {
                    BoardActionKind.Create => $"      ➕ 새 업무 → {a.Assignees.AssigneeText()}" + (a.NeedsReview ? $"  ⚠ {a.Note}" : "") + $" : {a.Text}",
                    BoardActionKind.Update => $"      🔄 {a.State?.Label()} 처리 : {a.TaskText}",
                    _ => $"      💬 댓글 \"{a.Text}\" ← {a.TaskText}",
                });
            }
        });
        stt.Failed += message => Ui.Post(() => AppendLine("⚠ " + message));

        try
        {
            _mic.DeviceNumber = Math.Max(0, MicBox.SelectedIndex);
            _sw.Restart();
            stt.Start();
            _mic.Start();
        }
        catch (Exception ex)
        {
            _ = stt.DisposeAsync().AsTask();
            _sw.Stop();
            AppendLine("⚠ 마이크를 열 수 없습니다: " + ex.Message);
            return;
        }

        _stt = stt;
        _running = true;
        AppSession.VoiceTestActive = true; // 테스트 중엔 F9 입력창이 마이크를 같이 쓰지 않게
        if (TranscriptBox.Text.Length > 0) AppendLine("");
        AppendLine($"── 시작 {DateTime.Now:HH:mm:ss} · {(useVad ? "VAD 자동 확정" : "수동 확정")} · 용어 {keyterms.Count}개 ──");
        PartialText.Text = "";
        SetControls(running: true);
        _clock.Start();
        UpdateStats();
    }

    private async Task StopAsync()
    {
        _busy = true;
        ToggleButton.IsEnabled = false;
        ToggleButton.Content = "정리 중…";

        await _mic.StopAsync();
        var stoppedAt = _sw.Elapsed.TotalSeconds;
        _clock.Stop();
        LevelBar.Value = 0;

        double? finalMs = null;
        var stt = _stt;
        _stt = null;
        if (stt != null)
        {
            await stt.FinishAsync(TimeSpan.FromSeconds(8));
            finalMs = (_sw.Elapsed.TotalSeconds - stoppedAt) * 1000;
            await stt.DisposeAsync();
        }
        _sw.Stop();

        _running = false;
        _busy = false;
        AppSession.VoiceTestActive = false;
        PartialText.Text = "";
        AppendLine($"── 정지 ({stoppedAt:0.0}초) ──");
        SetControls(running: false);
        UpdateStats(finalMs);
    }

    private void SetControls(bool running)
    {
        ToggleButton.IsEnabled = true;
        ToggleButton.Content = running ? "■ 정지" : "● 녹음 시작";
        ToggleButton.Background = running ? StopBrush : StartBrush;
        MicBox.IsEnabled = !running;
        VadCheck.IsEnabled = !running;
        KeytermCheck.IsEnabled = !running;
        RefineCheck.IsEnabled = !running && AppSession.Settings.HasAnthropicKey;
    }

    private void UpdateStats(double? stopToFinalMs = null)
    {
        var parts = new List<string>
        {
            _connectedAt is { } c ? $"연결 {c:0.00}초" : "연결 대기",
            _firstPartialAt is { } f ? $"첫 글자 {f:0.00}초" : "첫 글자 -",
        };
        if (stopToFinalMs is { } ms) parts.Add($"정지→최종 {ms:0}ms");
        parts.Add($"확정 문장 {_segments}개");
        StatsText.Text = string.Join("  ·  ", parts);
    }

    private void AppendLine(string line)
    {
        if (line.StartsWith('[')) _segments++;
        TranscriptBox.AppendText(line + Environment.NewLine);
        TranscriptBox.ScrollToEnd();
        UpdateStats();
    }

    private void OnCopy(object sender, RoutedEventArgs e)
    {
        if (TranscriptBox.Text.Length > 0) Clipboard.SetText(TranscriptBox.Text);
    }

    private void OnClear(object sender, RoutedEventArgs e)
    {
        TranscriptBox.Clear();
        _segments = 0;
        UpdateStats();
    }
}
