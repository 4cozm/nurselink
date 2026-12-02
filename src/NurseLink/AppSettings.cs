using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Input;
using Microsoft.Extensions.Configuration;

namespace NurseLink;

/// <summary>말하기 버튼을 눌렀다/뗐을 때의 동작</summary>
public enum PttBehavior
{
    Hold,    // 누르는 동안만 녹음
    Toggle,  // 한 번 눌러 시작, 다시 눌러 끝
    Auto,    // 짧게 누르면 Toggle, 길게 누르고 있으면 Hold (마이크 PTT 버튼용)
}

public sealed class AppSettings
{
    public const string UserSettingsFile = "usersettings.json";

    public string ElevenLabsApiKey { get; set; } = "";
    public string SttModel { get; set; } = "scribe_v3_live";
    public string SttEndpoint { get; set; } = "wss://api.elevenlabs.io/v1/speech-to-text/realtime";
    public string LanguageCode { get; set; } = "ko";
    public string KeytermsFile { get; set; } = "keyterms.txt";
    public int MaxKeyterms { get; set; } = 100;
    public string ReplacementsFile { get; set; } = "replacements.txt";
    /// <summary>true 면 "어, 음" 같은 군말·반복을 빼고 전사 (ElevenLabs no_verbatim)</summary>
    public bool NoVerbatim { get; set; }
    public int ServerPort { get; set; } = 5080;
    public int ReminderSeconds { get; set; } = 60;

    // ───────── 말하기 입력 (설정 창에서 바꾸면 usersettings.json 에 저장) ─────────

    /// <summary>"Keyboard" = 등록한 키보드 키, "MicButton" = 블루투스 마이크의 PTT 버튼</summary>
    public string InputMode { get; set; } = "Keyboard";
    public string PushToTalkKey { get; set; } = "F9";
    /// <summary>키보드 모드 동작: "Hold" 또는 "Toggle"</summary>
    public string PushToTalkMode { get; set; } = "Hold";
    /// <summary>마이크 PTT 버튼이 보내는 키. 대부분 MediaPlayPause</summary>
    public string MicButtonKey { get; set; } = "MediaPlayPause";
    /// <summary>마지막으로 고른 마이크 이름 (로그인 화면에서 자동 선택)</summary>
    public string MicDeviceName { get; set; } = "";

    /// <summary>역할별 음성 인식 사용 여부 (설정 창에서 바꾼 것만 저장). 기본값: 차팅만 켜짐.</summary>
    public Dictionary<string, bool> VoiceEnabledByRole { get; set; } = new();

    public bool IsVoiceEnabled(Models.NurseRole role) =>
        VoiceEnabledByRole.TryGetValue(role.ToString(), out var on) ? on : role == Models.NurseRole.Charting;

    public void SetVoiceEnabled(Models.NurseRole role, bool on) => VoiceEnabledByRole[role.ToString()] = on;

    /// <summary>역할별 "다른 사람 업무도 보기". 기본값: 차팅만 전체, 나머지는 내 업무(배정됐거나 내가 보낸 것)만.</summary>
    public Dictionary<string, bool> ShowAllTasksByRole { get; set; } = new();

    public bool IsShowAllTasks(Models.NurseRole role) =>
        ShowAllTasksByRole.TryGetValue(role.ToString(), out var on) ? on : role == Models.NurseRole.Charting;

    public void SetShowAllTasks(Models.NurseRole role, bool on) => ShowAllTasksByRole[role.ToString()] = on;

    // ───────── 모바일 페이지용 클라우드 MQTT (appsettings.local.json 에만 넣음 — git 제외) ─────────

    /// <summary>예: xxxxxxxx.s1.eu.hivemq.cloud. 비어 있으면 모바일 다리를 띄우지 않음.</summary>
    public string MqttHost { get; set; } = "";
    public int MqttPort { get; set; } = 8883;
    public bool MqttUseTls { get; set; } = true;
    public string MqttUsername { get; set; } = "";
    public string MqttPassword { get; set; } = "";
    public string MqttTopicPrefix { get; set; } = "nurselink";

    public Server.MqttConfig? GetMqttConfig() => string.IsNullOrWhiteSpace(MqttHost)
        ? null
        : new Server.MqttConfig(MqttHost.Trim(), MqttPort, MqttUseTls, MqttUsername, MqttPassword,
            string.IsNullOrWhiteSpace(MqttTopicPrefix) ? "nurselink" : MqttTopicPrefix.Trim());

    // ───────── Claude 다듬기 ─────────

    /// <summary>음성 전사 후 Claude 로 군말 제거·용어 교정</summary>
    public bool RefineWithClaude { get; set; } = true;
    public string ClaudeModel { get; set; } = "claude-haiku-5-5";
    /// <summary>Windows DPAPI(현재 사용자)로 암호화한 Anthropic API 키 (base64). 다른 PC/계정에선 풀리지 않음.</summary>
    public string AnthropicApiKeyProtected { get; set; } = "";

    /// <summary>
    /// 기본 키 (평문). appsettings.local.json 에만 넣습니다 — 이 파일은 git 에서 제외돼 있음.
    /// 설정 창에서 키를 저장하면 그 키(암호화본)가 우선합니다.
    /// </summary>
    public string AnthropicApiKey { get; set; } = "";

    public bool HasAnthropicKey => !string.IsNullOrEmpty(GetAnthropicKey());

    public string? GetAnthropicKey()
    {
        if (!string.IsNullOrEmpty(AnthropicApiKeyProtected))
        {
            try
            {
                var bytes = ProtectedData.Unprotect(Convert.FromBase64String(AnthropicApiKeyProtected), null, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(bytes);
            }
            catch
            {
                // 다른 PC에서 복사해 온 설정 등 → 아래 기본 키로
            }
        }
        if (!string.IsNullOrWhiteSpace(AnthropicApiKey)) return AnthropicApiKey.Trim();
        var env = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
        return string.IsNullOrWhiteSpace(env) ? null : env.Trim();
    }

    public void SetAnthropicKey(string? key)
    {
        AnthropicApiKeyProtected = string.IsNullOrWhiteSpace(key)
            ? ""
            : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(key.Trim()), null, DataProtectionScope.CurrentUser));
    }

    /// <summary>화면 표시용: 앞 7자 + 끝 4자만 (예: sk-ant-…a1b2)</summary>
    public string MaskedAnthropicKey
    {
        get
        {
            var key = GetAnthropicKey();
            if (string.IsNullOrEmpty(key)) return "";
            return key.Length <= 12 ? "••••" : $"{key[..7]}…{key[^4..]}";
        }
    }

    /// <summary>입력 설정이 바뀌면 (단축키 훅 다시 등록 등)</summary>
    public event Action? Changed;

    public bool IsMicButtonMode => string.Equals(InputMode, "MicButton", StringComparison.OrdinalIgnoreCase);
    public bool IsToggleMode => string.Equals(PushToTalkMode, "Toggle", StringComparison.OrdinalIgnoreCase);
    public bool HasApiKey => !string.IsNullOrWhiteSpace(ElevenLabsApiKey);

    public string ActiveKeyName => IsMicButtonMode ? MicButtonKey : PushToTalkKey;
    public string ActiveKeyLabel => KeyLabel(ActiveKeyName);
    public PttBehavior Behavior => IsMicButtonMode ? PttBehavior.Auto : IsToggleMode ? PttBehavior.Toggle : PttBehavior.Hold;

    /// <summary>appsettings.json → appsettings.local.json → usersettings.json → 환경변수 ELEVENLABS_API_KEY</summary>
    public static AppSettings Load()
    {
        AppSettings settings;
        try
        {
            var config = new ConfigurationBuilder()
                .SetBasePath(AppContext.BaseDirectory)
                .AddJsonFile("appsettings.json", optional: true)
                .AddJsonFile("appsettings.local.json", optional: true)
                .AddJsonFile(UserSettingsFile, optional: true)
                .Build();
            settings = config.Get<AppSettings>() ?? new AppSettings();
        }
        catch
        {
            settings = new AppSettings();
        }

        var envKey = Environment.GetEnvironmentVariable("ELEVENLABS_API_KEY");
        if (!settings.HasApiKey && !string.IsNullOrWhiteSpace(envKey))
            settings.ElevenLabsApiKey = envKey.Trim();

        return settings;
    }

    /// <summary>입력 관련 설정만 usersettings.json 에 저장 (API 키 파일은 건드리지 않음)</summary>
    public void SaveUserSettings()
    {
        var path = Path.Combine(AppContext.BaseDirectory, UserSettingsFile);
        var json = new JsonObject
        {
            [nameof(InputMode)] = InputMode,
            [nameof(PushToTalkKey)] = PushToTalkKey,
            [nameof(PushToTalkMode)] = PushToTalkMode,
            [nameof(MicButtonKey)] = MicButtonKey,
            [nameof(MicDeviceName)] = MicDeviceName,
            [nameof(RefineWithClaude)] = RefineWithClaude,
            [nameof(VoiceEnabledByRole)] = JsonSerializer.SerializeToNode(VoiceEnabledByRole),
            [nameof(ShowAllTasksByRole)] = JsonSerializer.SerializeToNode(ShowAllTasksByRole),
            [nameof(AnthropicApiKeyProtected)] = AnthropicApiKeyProtected,
        };
        File.WriteAllText(path, json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    public void NotifyChanged() => Changed?.Invoke();

    public IReadOnlyList<string> LoadKeyterms()
    {
        var path = Path.Combine(AppContext.BaseDirectory, KeytermsFile);
        if (!File.Exists(path)) return [];
        return File.ReadAllLines(path)
            .Select(l => l.Trim())
            .Where(l => l.Length is > 0 and <= 50 && !l.StartsWith('#'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(Math.Max(0, MaxKeyterms))
            .ToList();
    }

    public int ResolveActiveVirtualKey() => ResolveVirtualKey(ActiveKeyName);

    // ───────── 키 이름 ↔ 가상키 ─────────

    /// <summary>WPF Key 이름("F9", "MediaPlayPause") 또는 "vk:179" 형식</summary>
    public static int ResolveVirtualKey(string name)
    {
        if (name.StartsWith("vk:", StringComparison.OrdinalIgnoreCase) && int.TryParse(name[3..], out var vk))
            return vk;
        if (Enum.TryParse<Key>(name, ignoreCase: true, out var key) && key != Key.None)
            return KeyInterop.VirtualKeyFromKey(key);
        return 0x78; // F9
    }

    public static string KeyNameFromVirtualKey(int vk)
    {
        var key = KeyInterop.KeyFromVirtualKey(vk);
        return key == Key.None ? $"vk:{vk}" : key.ToString();
    }

    public static string KeyLabel(string name) => name switch
    {
        "MediaPlayPause" => "재생/일시정지 버튼",
        "MediaNextTrack" => "다음 곡 버튼",
        "MediaPreviousTrack" => "이전 곡 버튼",
        "MediaStop" => "정지 버튼",
        "VolumeUp" => "볼륨 + 버튼",
        "VolumeDown" => "볼륨 - 버튼",
        "VolumeMute" => "음소거 버튼",
        _ when name.StartsWith("vk:", StringComparison.OrdinalIgnoreCase) => $"특수 버튼 ({name})",
        _ => name,
    };
}
