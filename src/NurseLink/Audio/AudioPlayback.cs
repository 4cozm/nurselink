using System.IO;
using System.Media;
using NAudio.Wave;

namespace NurseLink.Audio;

public static class Wav
{
    public static byte[] FromPcm16Mono(byte[] pcm, int sampleRate)
    {
        using var ms = new MemoryStream(44 + pcm.Length);
        using var w = new BinaryWriter(ms);
        w.Write("RIFF"u8);
        w.Write(36 + pcm.Length);
        w.Write("WAVE"u8);
        w.Write("fmt "u8);
        w.Write(16);
        w.Write((short)1);          // PCM
        w.Write((short)1);          // mono
        w.Write(sampleRate);
        w.Write(sampleRate * 2);    // byte rate
        w.Write((short)2);          // block align
        w.Write((short)16);         // bits
        w.Write("data"u8);
        w.Write(pcm.Length);
        w.Write(pcm);
        w.Flush();
        return ms.ToArray();
    }
}

/// <summary>원본 음성 재생 (기본 출력 장치 = 보통 블루투스 헤드셋)</summary>
public sealed class AudioPlayer : IDisposable
{
    private WaveOutEvent? _out;
    private WaveFileReader? _reader;

    public void Play(byte[] wav)
    {
        Stop();
        _reader = new WaveFileReader(new MemoryStream(wav));
        _out = new WaveOutEvent();
        _out.Init(_reader);
        _out.Play();
    }

    public void Stop()
    {
        _out?.Stop();
        _out?.Dispose();
        _out = null;
        _reader?.Dispose();
        _reader = null;
    }

    public void Dispose() => Stop();
}

/// <summary>새 업무 도착 알림음 ("띵-동")</summary>
public static class Chime
{
    private static readonly byte[] Sound = Build([(880.0, 0.13), (1318.5, 0.28)]);
    private static WaveOutEvent? _out;

    public static void Play()
    {
        try
        {
            _out?.Dispose();
            _out = new WaveOutEvent();
            _out.Init(new WaveFileReader(new MemoryStream(Sound)));
            _out.Play();
        }
        catch
        {
            SystemSounds.Asterisk.Play();
        }
    }

    private static byte[] Build((double Freq, double Seconds)[] notes)
    {
        const int rate = 16000;
        using var ms = new MemoryStream();
        foreach (var (freq, seconds) in notes)
        {
            var n = (int)(rate * seconds);
            for (var i = 0; i < n; i++)
            {
                var t = (double)i / rate;
                var envelope = Math.Min(1, i / 160.0) * Math.Exp(-4 * t / seconds);
                var sample = (short)(Math.Sin(2 * Math.PI * freq * t) * envelope * 9000);
                ms.WriteByte((byte)(sample & 0xFF));
                ms.WriteByte((byte)((sample >> 8) & 0xFF));
            }
        }
        return Wav.FromPcm16Mono(ms.ToArray(), rate);
    }
}
