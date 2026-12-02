using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using NurseLink.Audio;
using NurseLink.Client;
using NurseLink.Models;
using NurseLink.Server;
using NurseLink.ViewModels;

namespace NurseLink;

/// <summary>
/// 로그인한 사용자 한 명. 보통은 하나지만, 디버그 모드에선 6개 역할이 한 앱 안에서 각자 세션을 가집니다.
/// </summary>
public sealed class UserSession(DemoAccount user, NurseRole role, LinkClient client)
{
    public DemoAccount User { get; } = user;
    public NurseRole Role { get; } = role;
    public LinkClient Client { get; } = client;
    public string Name => User.DisplayName;

    /// <summary>이 사용자의 보드 (MainWindow 가 만들면 채워짐) — AI 가 "기존 업무"를 찾을 때 씀</summary>
    public BoardViewModel? Board { get; set; }

    public bool VoiceEnabled => AppSession.Settings.IsVoiceEnabled(Role);

    public async Task PlayAudioAsync(string audioId) =>
        AppSession.Player.Play(await Client.DownloadAudioAsync(audioId));
}

/// <summary>앱 전체에서 공유하는 상태 (데모라 단순하게 static)</summary>
public static class AppSession
{
    public static AppSettings Settings { get; } = AppSettings.Load();
    public static IReadOnlyList<string> Keyterms { get; } = Settings.LoadKeyterms();
    public static Stt.TextReplacer Replacer { get; } =
        new(Path.Combine(AppContext.BaseDirectory, Settings.ReplacementsFile));
    public static string DataDir => Path.Combine(AppContext.BaseDirectory, "data");

    public static HostServer? Host { get; set; }
    public static List<UserSession> Sessions { get; } = [];
    /// <summary>첫 번째로 로그인한 사용자 (디버그 모드에선 차팅)</summary>
    public static UserSession? Primary => Sessions.FirstOrDefault();
    public static bool IsDebugMode => Sessions.Count > 1;

    public static int MicDevice { get; set; }
    public static AudioPlayer Player { get; } = new();
    /// <summary>디버그 음성 테스트 창이 녹음 중이면 true — 그동안 말하기 버튼 입력은 무시</summary>
    public static bool VoiceTestActive { get; set; }

    public static IEnumerable<string> LocalIPv4() =>
        Dns.GetHostAddresses(Dns.GetHostName())
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))
            .Select(a => a.ToString());

    public static async Task ShutdownAsync()
    {
        Player.Dispose();
        foreach (var s in Sessions)
        {
            try { await s.Client.DisposeAsync(); } catch { /* ignore */ }
        }
        Sessions.Clear();
        if (Host != null) await Host.DisposeAsync();
        Host = null;
    }
}

public static class Ui
{
    public static void Post(Action action) => Application.Current?.Dispatcher.InvokeAsync(action);
}
