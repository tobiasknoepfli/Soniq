using System.IO;
using NAudio.Wave;

namespace Soniq.Audio;

/// <summary>Plays a recorded test clip on the default output device.</summary>
public static class Playback
{
    private static WaveOutEvent? _output;

    public static Task PlayAsync(float[] mono, int sampleRate)
    {
        Stop();
        var bytes = new byte[mono.Length * 4];
        Buffer.BlockCopy(mono, 0, bytes, 0, bytes.Length);
        var stream = new RawSourceWaveStream(new MemoryStream(bytes), WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1));
        var output = new WaveOutEvent();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        output.PlaybackStopped += (_, _) =>
        {
            stream.Dispose();
            done.TrySetResult();
        };
        output.Init(stream);
        _output = output;
        output.Play();
        return done.Task;
    }

    public static void Stop()
    {
        var output = _output;
        _output = null;
        if (output == null) return;
        try { output.Stop(); } catch { }
        output.Dispose();
    }
}
