using System.IO;
using NAudio.Wave;

namespace NurseLink.Audio;

/// <summary>16kHz / 16bit / mono 로 마이크를 녹음. ElevenLabs pcm_16000 형식과 그대로 맞습니다.</summary>
public sealed class MicRecorder : IDisposable
{
    public const int SampleRate = 16000;

    private WaveInEvent? _wave;
    private MemoryStream _pcm = new();
    private TaskCompletionSource? _stopped;

    public int DeviceNumber { get; set; }

    /// <summary>약 100ms 단위 PCM 조각 (백그라운드 스레드)</summary>
    public event Action<byte[]>? ChunkAvailable;
    /// <summary>0~1 입력 레벨 (백그라운드 스레드)</summary>
    public event Action<float>? LevelChanged;

    public static List<string> ListDevices()
    {
        var list = new List<string>();
        for (var i = 0; i < WaveInEvent.DeviceCount; i++)
            list.Add(WaveInEvent.GetCapabilities(i).ProductName);
        return list;
    }

    public void Start()
    {
        if (_wave != null) return;

        _pcm = new MemoryStream();
        _stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var wave = new WaveInEvent
        {
            DeviceNumber = DeviceNumber,
            WaveFormat = new WaveFormat(SampleRate, 16, 1),
            BufferMilliseconds = 100,
            NumberOfBuffers = 3,
        };
        wave.DataAvailable += OnData;
        wave.RecordingStopped += (_, _) => _stopped?.TrySetResult();

        _wave = wave;
        try
        {
            wave.StartRecording();
        }
        catch
        {
            _wave = null;
            wave.Dispose();
            throw;
        }
    }

    private void OnData(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0) return;

        var chunk = new byte[e.BytesRecorded];
        Buffer.BlockCopy(e.Buffer, 0, chunk, 0, e.BytesRecorded);
        var pcm = _pcm;
        lock (pcm) pcm.Write(chunk, 0, chunk.Length);

        ChunkAvailable?.Invoke(chunk);

        var peak = 0;
        for (var i = 0; i + 1 < chunk.Length; i += 2)
        {
            var v = Math.Abs((int)BitConverter.ToInt16(chunk, i));
            if (v > peak) peak = v;
        }
        LevelChanged?.Invoke(Math.Min(1f, peak / 18000f));
    }

    /// <summary>녹음을 멈추고 지금까지의 PCM 전체를 돌려줍니다.</summary>
    public async Task<byte[]> StopAsync()
    {
        var wave = _wave;
        if (wave == null) return [];

        wave.StopRecording();
        await Task.WhenAny(_stopped!.Task, Task.Delay(1500));
        wave.Dispose();
        _wave = null;

        var pcm = _pcm;
        lock (pcm) return pcm.ToArray();
    }

    public void Dispose()
    {
        _wave?.Dispose();
        _wave = null;
    }
}
