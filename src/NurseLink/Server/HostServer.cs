using System.IO;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace NurseLink.Server;

/// <summary>
/// "이 PC가 호스트"를 고르면 앱 안에서 바로 뜨는 LAN 서버.
///  - /hub        : SignalR (업무 보드 실시간 동기화)
///  - /audio      : 원본 음성 업로드(POST) / 다운로드(GET /audio/{id})
/// </summary>
public sealed class HostServer : IAsyncDisposable
{
    private WebApplication? _app;

    /// <param name="mqtt">있으면 모바일 페이지용 클라우드 MQTT 다리도 함께 띄움</param>
    public async Task StartAsync(int port, string dataDir, MqttConfig? mqtt = null)
    {
        var audioDir = Path.Combine(dataDir, "audio");
        Directory.CreateDirectory(audioDir);

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = dataDir });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
        builder.Services.AddSignalR();
        builder.Services.AddSingleton(new TaskStore(dataDir));
        builder.Services.AddSingleton(new ReminderStore(dataDir));
        if (mqtt != null)
        {
            builder.Services.AddSingleton(mqtt);
            builder.Services.AddSingleton(new PushService(dataDir));
            builder.Services.AddHostedService<MobileBridge>();
        }

        var app = builder.Build();
        app.MapHub<NurseHub>("/hub");
        app.MapGet("/ping", () => "NurseLink");

        app.MapPost("/audio", async (HttpRequest request) =>
        {
            var id = Guid.NewGuid().ToString("N");
            await using (var file = File.Create(Path.Combine(audioDir, id + ".wav")))
                await request.Body.CopyToAsync(file);
            return Results.Ok(new Models.AudioUploadResult(id));
        });

        app.MapGet("/audio/{id}", async (string id) =>
        {
            if (!Guid.TryParseExact(id, "N", out _)) return Results.BadRequest();
            var path = Path.Combine(audioDir, id + ".wav");
            return File.Exists(path)
                ? Results.Bytes(await File.ReadAllBytesAsync(path), "audio/wav")
                : Results.NotFound();
        });

        await app.StartAsync();
        _app = app;
    }

    public async ValueTask DisposeAsync()
    {
        if (_app == null) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await _app.StopAsync(cts.Token);
        }
        catch { /* 종료 중 */ }
        await _app.DisposeAsync();
        _app = null;
    }
}
