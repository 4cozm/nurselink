using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NurseLink.Models;

namespace NurseLink.Server;

/// <summary>휴대폰(PWA)이 보낸 푸시 구독 하나</summary>
public sealed record PushSubscription(string Endpoint, string P256dh, string Auth, int Role, string User, DateTimeOffset At);

/// <summary>
/// 표준 Web Push 를 호스트 PC 가 직접 보냄 (따로 푸시 서버 없음).
///  - VAPID 키는 처음 실행할 때 만들어 data/vapid.json 에 보관
///  - 구독은 data/push-subs.json (역할별)
///  - 본문 암호화: RFC 8291 (aes128gcm), 인증: RFC 8292 (VAPID, ES256 JWT)
/// 외부 패키지 없이 .NET 기본 암호화만 써서 맥 빌드에서도 그대로 돌아갑니다.
/// </summary>
public sealed class PushService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    /// <summary>푸시를 받아 주는 브라우저 회사 서버만 허용 (아무 주소로나 요청을 보내지 않게)</summary>
    private static readonly string[] AllowedHosts =
        ["push.apple.com", "fcm.googleapis.com", "googleapis.com", "push.services.mozilla.com", "notify.windows.com"];

    private const string Subject = "https://4cozm.github.io/nurselink/";

    private readonly object _gate = new();
    private readonly string _subsFile;
    private readonly List<PushSubscription> _subs;
    private readonly ECParameters _vapid;

    /// <summary>휴대폰이 구독할 때 쓰는 공개 키 (base64url, 65바이트 비압축 점)</summary>
    public string PublicKey { get; }

    public PushService(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        _subsFile = Path.Combine(dataDir, "push-subs.json");
        _vapid = LoadOrCreateVapid(Path.Combine(dataDir, "vapid.json"));
        PublicKey = B64Url([0x04, .. _vapid.Q.X!, .. _vapid.Q.Y!]);
        try
        {
            _subs = File.Exists(_subsFile)
                ? JsonSerializer.Deserialize<List<PushSubscription>>(File.ReadAllText(_subsFile), Json) ?? []
                : [];
        }
        catch
        {
            _subs = [];
        }
    }

    public static bool IsAllowedEndpoint(string endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps &&
        AllowedHosts.Any(h => u.Host == h || u.Host.EndsWith("." + h, StringComparison.OrdinalIgnoreCase));

    public void Subscribe(PushSubscription sub)
    {
        lock (_gate)
        {
            _subs.RemoveAll(s => s.Endpoint == sub.Endpoint);
            _subs.Add(sub);
            Save();
        }
    }

    public void Unsubscribe(string endpoint)
    {
        lock (_gate)
        {
            if (_subs.RemoveAll(s => s.Endpoint == endpoint) > 0) Save();
        }
    }

    /// <summary>새 업무: 아직 확인 안 한 담당 역할(보낸 역할 제외)의 휴대폰으로</summary>
    public void NotifyNewTask(NurseTask task)
    {
        var roles = task.Assignees.Select(a => a.Role)
            .Where(r => r != task.FromRole && !task.Acks.Any(a => a.Role == r))
            .Select(r => (int)r).ToHashSet();
        if (roles.Count == 0) return;
        var body = task.Text.Length > 120 ? task.Text[..120] + "…" : task.Text;
        _ = SendToRolesAsync(roles, $"새 업무 · {task.FromUser}", body, "task-" + task.Id.ToString("N"));
    }

    public Task SendToRolesAsync(IReadOnlySet<int> roles, string title, string body, string tag)
    {
        List<PushSubscription> targets;
        lock (_gate) targets = _subs.Where(s => roles.Contains(s.Role)).ToList();
        return Task.WhenAll(targets.Select(s => SendAsync(s, title, body, tag)));
    }

    /// <summary>한 구독으로 보냄. 성공하면 true. 만료된 구독(404/410)은 지움.</summary>
    public async Task<bool> SendAsync(PushSubscription sub, string title, string body, string tag)
    {
        try
        {
            var payload = JsonSerializer.SerializeToUtf8Bytes(new { title, body, tag, url = "./" }, Json);
            var content = Encrypt(payload, FromB64Url(sub.P256dh), FromB64Url(sub.Auth));
            var endpoint = new Uri(sub.Endpoint);
            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new ByteArrayContent(content) };
            req.Content.Headers.ContentType = new("application/octet-stream");
            req.Content.Headers.Add("Content-Encoding", "aes128gcm");
            req.Headers.Add("TTL", "86400");
            req.Headers.Add("Urgency", "high");
            req.Headers.Add("Topic", tag.Length > 32 ? tag[..32] : tag);
            req.Headers.TryAddWithoutValidation("Authorization", $"vapid t={VapidJwt(endpoint)}, k={PublicKey}");
            using var res = await Http.SendAsync(req);
            if (res.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) Unsubscribe(sub.Endpoint);
            if (!res.IsSuccessStatusCode)
                LastError = $"{(int)res.StatusCode} {await res.Content.ReadAsStringAsync()}".Trim();
            return res.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            return false;
        }
    }

    public string? LastError { get; private set; }

    // ───────── 암호화 (RFC 8291) ─────────

    internal static byte[] Encrypt(byte[] plaintext, byte[] uaPublic, byte[] authSecret)
    {
        using var server = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var sp = server.ExportParameters(false);
        byte[] asPublic = [0x04, .. sp.Q.X!, .. sp.Q.Y!];

        using var ua = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = uaPublic[1..33], Y = uaPublic[33..65] },
        });
        var ecdhSecret = server.DeriveRawSecretAgreement(ua.PublicKey);

        byte[] keyInfo = [.. "WebPush: info\0"u8, .. uaPublic, .. asPublic];
        var ikm = HKDF.DeriveKey(HashAlgorithmName.SHA256, ecdhSecret, 32, authSecret, keyInfo);

        var salt = RandomNumberGenerator.GetBytes(16);
        var prk = HKDF.Extract(HashAlgorithmName.SHA256, ikm, salt);
        var cek = HKDF.Expand(HashAlgorithmName.SHA256, prk, 16, "Content-Encoding: aes128gcm\0"u8.ToArray());
        var nonce = HKDF.Expand(HashAlgorithmName.SHA256, prk, 12, "Content-Encoding: nonce\0"u8.ToArray());

        byte[] padded = [.. plaintext, 0x02]; // 마지막 레코드 표시
        var cipher = new byte[padded.Length];
        var tag = new byte[16];
        using (var gcm = new AesGcm(cek, 16)) gcm.Encrypt(nonce, padded, cipher, tag);

        const int recordSize = 4096;
        byte[] header = [.. salt, 0, 0, recordSize >> 8 & 0xff, recordSize & 0xff, (byte)asPublic.Length, .. asPublic];
        return [.. header, .. cipher, .. tag];
    }

    // ───────── VAPID (RFC 8292) ─────────

    private string VapidJwt(Uri endpoint)
    {
        var head = B64Url("""{"typ":"JWT","alg":"ES256"}"""u8.ToArray());
        var claims = B64Url(JsonSerializer.SerializeToUtf8Bytes(new
        {
            aud = endpoint.GetLeftPart(UriPartial.Authority),
            exp = DateTimeOffset.UtcNow.AddHours(12).ToUnixTimeSeconds(),
            sub = Subject,
        }));
        var unsigned = head + "." + claims;
        using var ecdsa = ECDsa.Create(_vapid);
        var sig = ecdsa.SignData(Encoding.ASCII.GetBytes(unsigned), HashAlgorithmName.SHA256); // r||s (64바이트)
        return unsigned + "." + B64Url(sig);
    }

    private sealed record VapidFile(string D, string X, string Y);

    private static ECParameters LoadOrCreateVapid(string path)
    {
        try
        {
            if (File.Exists(path) && JsonSerializer.Deserialize<VapidFile>(File.ReadAllText(path), Json) is { } f)
                return new ECParameters
                {
                    Curve = ECCurve.NamedCurves.nistP256,
                    D = FromB64Url(f.D),
                    Q = new ECPoint { X = FromB64Url(f.X), Y = FromB64Url(f.Y) },
                };
        }
        catch
        {
            // 깨졌으면 새로 만듦 (기존 구독은 다시 해야 함)
        }
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var p = key.ExportParameters(true);
        File.WriteAllText(path, JsonSerializer.Serialize(new VapidFile(B64Url(p.D!), B64Url(p.Q.X!), B64Url(p.Q.Y!)), Json));
        return p;
    }

    private void Save()
    {
        var tmp = _subsFile + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_subs, Json));
        File.Move(tmp, _subsFile, overwrite: true);
    }

    internal static string B64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static byte[] FromB64Url(string s)
    {
        s = s.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
    }
}
