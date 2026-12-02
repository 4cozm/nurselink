using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using NurseLink.Audio;

namespace NurseLink.Stt;

/// <summary>
/// ElevenLabs Scribe Realtime WebSocket 클라이언트 (SDK 없이 직접 구현).
///  - 누르고 말하기와 맞추려고 commit_strategy=manual 사용: 키를 떼면 commit 을 보내고 최종 전사를 기다림
///  - 연결되기 전에 들어온 음성은 채널에 쌓였다가 연결 즉시 전송되므로 첫 음절이 잘리지 않음
/// 프로토콜: https://elevenlabs.io/docs/api-reference/speech-to-text/v-1-speech-to-text-realtime
/// </summary>
public sealed class ScribeRealtimeClient : IAsyncDisposable
{
    private static readonly HashSet<string> ErrorTypes =
    [
        "error", "auth_error", "quota_exceeded", "commit_throttled", "unaccepted_terms", "rate_limited",
        "queue_overflow", "resource_exhausted", "session_time_limit_exceeded", "input_error",
        "invalid_request", "chunk_size_exceeded", "insufficient_audio_activity", "transcriber_error",
    ];

    private readonly AppSettings _settings;
    private readonly IReadOnlyList<string> _keyterms;
    private readonly string _commitStrategy;
    private readonly ClientWebSocket _ws = new();
    private readonly Channel<string> _outbox = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private readonly List<string> _segments = [];
    private readonly TaskCompletionSource<bool> _finalCommit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string _partial = "";
    private volatile bool _commitRequested;
    private volatile bool _failed;
    private Task? _run;

    /// <summary>지금까지 들린 전체 문장 (확정 + 진행 중)</summary>
    public event Action<string>? TextChanged;
    public event Action<string>? Failed;
    /// <summary>서버 세션 시작 (연결 + 인증 성공)</summary>
    public event Action? SessionStarted;
    /// <summary>현재 확정 안 된 구간의 진행 중 텍스트</summary>
    public event Action<string>? PartialReceived;
    /// <summary>확정된 문장 한 덩어리</summary>
    public event Action<string>? SegmentCommitted;

    /// <param name="commitStrategy">"manual" = 직접 commit (누르고 말하기), "vad" = 말이 끊기면 서버가 자동 확정</param>
    public ScribeRealtimeClient(AppSettings settings, IReadOnlyList<string> keyterms, string commitStrategy = "manual")
    {
        _settings = settings;
        _keyterms = keyterms;
        _commitStrategy = commitStrategy;
        _ws.Options.SetRequestHeader("xi-api-key", settings.ElevenLabsApiKey);
    }

    public string CurrentText
    {
        get
        {
            lock (_gate)
                return string.Join(" ", _segments.Append(_partial).Where(s => !string.IsNullOrWhiteSpace(s))).Trim();
        }
    }

    public void Start() => _run = RunAsync();

    public void EnqueueAudio(byte[] pcm) =>
        _outbox.Writer.TryWrite(ChunkJson(Convert.ToBase64String(pcm), commit: false));

    /// <summary>commit 을 보내고 최종 전사를 기다립니다. 시간 초과 시 그때까지의 텍스트를 반환.</summary>
    public async Task<string> FinishAsync(TimeSpan timeout)
    {
        if (!_failed)
        {
            _commitRequested = true;
            _outbox.Writer.TryWrite(ChunkJson("", commit: true));
            _outbox.Writer.TryComplete();
            await Task.WhenAny(_finalCommit.Task, Task.Delay(timeout));
        }
        return CurrentText;
    }

    private Uri BuildUri()
    {
        static string E(string s) => Uri.EscapeDataString(s);
        var query = new List<string>
        {
            "model_id=" + E(_settings.SttModel),
            "audio_format=pcm_" + MicRecorder.SampleRate,
            "commit_strategy=" + E(_commitStrategy),
        };
        if (!string.IsNullOrWhiteSpace(_settings.LanguageCode)) query.Add("language_code=" + E(_settings.LanguageCode));
        if (_settings.NoVerbatim) query.Add("no_verbatim=true");
        query.AddRange(_keyterms.Select(k => "keyterms=" + E(k)));
        return new Uri($"{_settings.SttEndpoint}?{string.Join("&", query)}");
    }

    private static string ChunkJson(string base64, bool commit) =>
        $"{{\"message_type\":\"input_audio_chunk\",\"audio_base_64\":\"{base64}\",\"commit\":{(commit ? "true" : "false")},\"sample_rate\":{MicRecorder.SampleRate}}}";

    private async Task RunAsync()
    {
        try
        {
            await _ws.ConnectAsync(BuildUri(), _cts.Token);
            var receive = Task.Run(ReceiveLoopAsync);

            await foreach (var msg in _outbox.Reader.ReadAllAsync(_cts.Token))
            {
                var bytes = Encoding.UTF8.GetBytes(msg);
                await _ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, _cts.Token);
            }
            await receive;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!_cts.IsCancellationRequested) Fail("음성 인식 연결 실패: " + ex.Message);
        }
    }

    private async Task ReceiveLoopAsync()
    {
        var buffer = new byte[16 * 1024];
        using var ms = new MemoryStream();
        try
        {
            while (_ws.State == WebSocketState.Open && !_cts.IsCancellationRequested)
            {
                ms.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await _ws.ReceiveAsync(new ArraySegment<byte>(buffer), _cts.Token);
                    if (result.MessageType == WebSocketMessageType.Close) return;
                    ms.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                Handle(Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!_cts.IsCancellationRequested) Fail("음성 인식 수신 오류: " + ex.Message);
        }
        finally
        {
            _finalCommit.TrySetResult(false);
        }
    }

    private void Handle(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var type = root.TryGetProperty("message_type", out var mt) ? mt.GetString() : null;

        switch (type)
        {
            case "session_started":
                SessionStarted?.Invoke();
                break;

            case "partial_transcript":
                var partial = Str(root, "text");
                lock (_gate) _partial = partial;
                PartialReceived?.Invoke(partial);
                TextChanged?.Invoke(CurrentText);
                break;

            case "committed_transcript":
                var text = Str(root, "text").Trim();
                lock (_gate)
                {
                    if (text.Length > 0) _segments.Add(text);
                    _partial = "";
                }
                if (text.Length > 0) SegmentCommitted?.Invoke(text);
                PartialReceived?.Invoke("");
                TextChanged?.Invoke(CurrentText);
                if (_commitRequested) _finalCommit.TrySetResult(true);
                break;

            default:
                if (type != null && ErrorTypes.Contains(type))
                    Fail(type == "insufficient_audio_activity"
                        ? "말소리가 잘 안 들렸어요. 다시 말하거나 직접 입력하세요."
                        : $"음성 인식 오류 ({type}): {Str(root, "error")}");
                break; // warning, *_with_timestamps 등은 무시
        }
    }

    private void Fail(string message)
    {
        _failed = true;
        _finalCommit.TrySetResult(false);
        Failed?.Invoke(message);
    }

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    public async ValueTask DisposeAsync()
    {
        _outbox.Writer.TryComplete();
        try
        {
            if (_ws.State == WebSocketState.Open)
            {
                using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await _ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", closeCts.Token);
            }
        }
        catch
        {
            // 이미 닫힘
        }
        _cts.Cancel();
        if (_run != null) await Task.WhenAny(_run, Task.Delay(1000));
        _ws.Dispose();
        _cts.Dispose();
    }
}
