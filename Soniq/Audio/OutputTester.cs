using System.IO;
using System.Reflection;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Soniq.Audio;

/// <summary>What Windows reports about an output before anything is played.</summary>
public sealed class OutputInfo
{
    public int SampleRate { get; init; }
    public int Channels { get; init; }
    public int ChannelMask { get; init; }
    public string FormatText { get; init; } = "";
    public float Volume { get; init; }
    public bool Muted { get; init; }
    public IReadOnlyList<string> ChannelNames { get; init; } = Array.Empty<string>();

    public string LayoutText => Channels switch
    {
        1 => "mono",
        2 => "stereo",
        6 => "5.1 surround",
        8 => "7.1 surround",
        _ => $"{Channels} channels"
    };
}

public sealed class OutputTestResult
{
    public bool Started { get; init; }
    public string? Error { get; init; }
    public double ToneDb { get; init; } = -120;
    public double BaselineDb { get; init; } = -120;
    public int TonesHeard { get; init; }
    public int TonesPlayed { get; init; }
    public string? Microphone { get; init; }
    public List<Finding> Findings { get; init; } = new();
    public string MetricsText { get; init; } = "";

    public Severity Verdict => Findings.Count == 0 ? Severity.Pass : Findings.Max(f => f.Severity);
    public string Summary => Findings.Where(f => f.Severity == Verdict).Select(f => f.Text).FirstOrDefault() ?? "";
}

/// <summary>
/// Tests speakers and headphones. The quick check plays a soft tone and listens to the same device in
/// loopback, which proves Windows really delivers audio to the driver. The hearing check plays tones and
/// listens with a microphone, which proves sound physically comes out of the speakers.
/// </summary>
public static class OutputTester
{
    private static readonly string[] SpeakerNames =
    {
        "Front left", "Front right", "Center", "Subwoofer", "Rear left", "Rear right",
        "Front left of center", "Front right of center", "Rear center", "Side left", "Side right",
        "Top center", "Top front left", "Top front center", "Top front right", "Top rear left",
        "Top rear center", "Top rear right"
    };

    private const int SubwooferBit = 3;

    public static OutputInfo? Inspect(string endpointId)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDevice(endpointId);
            if (device.State != DeviceState.Active) return null;
            var format = device.AudioClient.MixFormat;
            var mask = ChannelMaskOf(format);
            var volume = device.AudioEndpointVolume;
            return new OutputInfo
            {
                SampleRate = format.SampleRate,
                Channels = format.Channels,
                ChannelMask = mask,
                FormatText = MicTester.Describe(format),
                Volume = volume.MasterVolumeLevelScalar,
                Muted = volume.Mute,
                ChannelNames = NamesFor(format.Channels, mask)
            };
        }
        catch
        {
            return null;
        }
    }

    // ---------------------------------------------------------------- quick check (loopback)

    public static Task<OutputTestResult> QuickCheckAsync(string endpointId, Action<float>? onLevel = null, CancellationToken cancel = default) =>
        Task.Run(async () =>
        {
            using var enumerator = new MMDeviceEnumerator();
            MMDevice device;
            try { device = enumerator.GetDevice(endpointId); }
            catch (Exception ex) { return Failed(DescribeError(ex)); }
            using var _ = device;
            if (device.State != DeviceState.Active) return Failed("The device is not connected or is disabled.");

            const double freq = 1000;
            WasapiLoopbackCapture capture;
            try { capture = new WasapiLoopbackCapture(device); }
            catch (Exception ex) { return Failed(DescribeError(ex)); }

            using var tap = new MonoTap(capture.WaveFormat, onLevel);
            capture.DataAvailable += (_, e) => tap.Add(e.Buffer, e.BytesRecorded);
            try
            {
                capture.StartRecording();
                await Task.Delay(120, cancel);
                var rate = device.AudioClient.MixFormat.SampleRate;
                var signal = Signal.Sequence(rate,
                    Signal.Silence(0.1),
                    Signal.Tone(freq, 0.7, 0.25),
                    Signal.Silence(0.35));
                await RenderAsync(device, signal, cancel);
                await Task.Delay(250, cancel);
            }
            catch (OperationCanceledException) { return Failed("Cancelled."); }
            catch (Exception ex) { return Failed(DescribeError(ex)); }
            finally
            {
                try { capture.StopRecording(); } catch { }
                capture.Dispose();
            }

            var samples = tap.ToArray();
            var findings = new List<Finding>();
            double toneDb = -120;
            if (samples.Length == 0)
            {
                findings.Add(new Finding(Severity.Fail,
                    "The tone was sent but no audio came back from the device. The driver or an audio enhancement is swallowing the sound: restart the driver or turn off enhancements."));
            }
            else
            {
                toneDb = MaxToneDb(samples, tap.SampleRate, freq, 0, samples.Length);
                if (toneDb > -60)
                    findings.Add(new Finding(Severity.Pass, "Windows delivers sound to this device."));
                else
                    findings.Add(new Finding(Severity.Fail,
                        "Windows played the test tone but it never reached the device (silent in loopback). An audio enhancement or a broken driver is the usual cause."));
            }
            return new OutputTestResult
            {
                Started = true,
                ToneDb = toneDb,
                Findings = findings,
                MetricsText = $"Loopback: tone {toneDb:0} dBFS · {samples.Length / (double)Math.Max(1, tap.SampleRate):0.00} s received"
            };
        }, CancellationToken.None);

    // ---------------------------------------------------------------- hearing check (microphone)

    /// <summary>Plays three tones on the output and checks whether the microphone hears them.</summary>
    public static Task<OutputTestResult> HearingCheckAsync(string endpointId, string micId, Action<float>? onLevel = null, CancellationToken cancel = default) =>
        Task.Run(async () =>
        {
            double[] freqs = { 700, 1400, 2800 };
            using var enumerator = new MMDeviceEnumerator();
            MMDevice output, mic;
            try
            {
                output = enumerator.GetDevice(endpointId);
                mic = enumerator.GetDevice(micId);
            }
            catch (Exception ex) { return Failed(DescribeError(ex)); }
            using var _o = output;
            using var _m = mic;
            var micName = mic.FriendlyName;

            WasapiCapture capture;
            try { capture = new WasapiCapture(mic, true, 40); }
            catch (Exception ex) { return Failed("Could not open the microphone: " + DescribeError(ex)); }

            using var tap = new MonoTap(capture.WaveFormat, onLevel);
            capture.DataAvailable += (_, e) => tap.Add(e.Buffer, e.BytesRecorded);
            int baselineEnd;
            try
            {
                capture.StartRecording();
                // Some mics (Bluetooth, Remote Desktop) need a moment before audio flows: wait for
                // 0.5 s of real room sound to use as the baseline, up to 3 s.
                var deadline = DateTime.UtcNow.AddSeconds(3);
                while (tap.Count < tap.SampleRate / 2 && DateTime.UtcNow < deadline)
                    await Task.Delay(50, cancel);
                baselineEnd = tap.Count;
                var rate = output.AudioClient.MixFormat.SampleRate;
                var parts = new List<Signal.Part>();
                foreach (var f in freqs)
                {
                    parts.Add(Signal.Tone(f, 0.4, 0.3));
                    parts.Add(Signal.Silence(0.12));
                }
                parts.Add(Signal.Silence(0.3));
                await RenderAsync(output, Signal.Sequence(rate, parts.ToArray()), cancel);
                await Task.Delay(500, cancel); // Bluetooth latency
            }
            catch (OperationCanceledException) { return Failed("Cancelled."); }
            catch (Exception ex) { return Failed(DescribeError(ex)); }
            finally
            {
                try { capture.StopRecording(); } catch { }
                capture.Dispose();
            }

            var samples = tap.ToArray();
            int sr = tap.SampleRate;
            if (baselineEnd < sr / 10 || samples.Length - baselineEnd < sr / 2)
                return Failed($"The microphone '{micName}' delivered no audio, so it cannot listen. Test it on the Mic test tab.");

            int heard = 0;
            double bestTone = -120, bestBase = -120;
            foreach (var f in freqs)
            {
                var baseDb = MaxToneDb(samples, sr, f, 0, baselineEnd);
                var toneDb = MaxToneDb(samples, sr, f, baselineEnd, samples.Length);
                if (toneDb - baseDb >= 10 && toneDb > -75) heard++;
                if (toneDb - baseDb > bestTone - bestBase) { bestTone = toneDb; bestBase = baseDb; }
            }

            var findings = new List<Finding>();
            if (heard >= 2)
                findings.Add(new Finding(Severity.Pass, $"The microphone heard the speakers ({heard}/3 tones): sound really comes out."));
            else if (heard == 1)
                findings.Add(new Finding(Severity.Warning, "The microphone barely heard the speakers (1/3 tones). The volume is very low or the speakers are far away."));
            else
                findings.Add(new Finding(Severity.Warning,
                    "The microphone heard nothing. That is normal for headphones; for speakers check power, cable, and the volume knob on the speakers."));
            return new OutputTestResult
            {
                Started = true,
                TonesHeard = heard,
                TonesPlayed = freqs.Length,
                ToneDb = bestTone,
                BaselineDb = bestBase,
                Microphone = micName,
                Findings = findings,
                MetricsText = $"Listened with '{micName}' · best tone {bestTone:0} dB vs. room {bestBase:0} dB"
            };
        }, CancellationToken.None);

    // ---------------------------------------------------------------- channel test and sweep

    /// <summary>Plays each speaker on its own and names it (spoken where Windows has a voice).</summary>
    public static Task PlayChannelsAsync(string endpointId, Action<int>? onChannel, CancellationToken cancel) =>
        Task.Run(async () =>
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDevice(endpointId);
            var format = device.AudioClient.MixFormat;
            var names = NamesFor(format.Channels, ChannelMaskOf(format));
            for (int ch = 0; ch < format.Channels; ch++)
            {
                cancel.ThrowIfCancellationRequested();
                onChannel?.Invoke(ch);
                bool isSub = names[ch] == SpeakerNames[SubwooferBit];
                float[]? voice = isSub ? null : await Speech.SynthesizeAsync(names[ch], format.SampleRate);
                Signal signal;
                if (voice != null)
                    signal = Signal.Sequence(format.SampleRate, Signal.Clip(voice, 0.9, format.SampleRate), Signal.Silence(0.25), Signal.Noise(0.6, 0.12), Signal.Silence(0.3));
                else if (isSub)
                    signal = Signal.Sequence(format.SampleRate, Signal.Tone(50, 1.4, 0.35), Signal.Silence(0.3));
                else
                    signal = Signal.Sequence(format.SampleRate, Signal.Noise(1.2, 0.15), Signal.Silence(0.3));
                await RenderAsync(device, signal.OnChannel(ch), cancel);
            }
            onChannel?.Invoke(-1);
        }, CancellationToken.None);

    /// <summary>A logarithmic sweep from 20 Hz to 20 kHz: shows where bass fades and treble ends, and reveals rattles.</summary>
    public static Task PlaySweepAsync(string endpointId, Action<double>? onFrequency, CancellationToken cancel) =>
        Task.Run(async () =>
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDevice(endpointId);
            var rate = device.AudioClient.MixFormat.SampleRate;
            const double seconds = 10, f0 = 20, f1 = 20000;
            var sweep = Signal.Sequence(rate, Signal.Sweep(f0, Math.Min(f1, rate * 0.45), seconds, 0.2), Signal.Silence(0.3));
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
            var start = DateTime.UtcNow;
            var render = RenderAsync(device, sweep, cancel);
            while (!render.IsCompleted)
            {
                var t = (DateTime.UtcNow - start).TotalSeconds;
                if (t <= seconds) onFrequency?.Invoke(f0 * Math.Pow(f1 / f0, t / seconds));
                await Task.WhenAny(render, timer.WaitForNextTickAsync().AsTask());
            }
            onFrequency?.Invoke(0);
            await render;
        }, CancellationToken.None);

    // ---------------------------------------------------------------- rendering

    private static async Task RenderAsync(MMDevice device, Signal signal, CancellationToken cancel)
    {
        var format = device.AudioClient.MixFormat;
        var provider = new SignalWaveProvider(format, signal);
        using var output = new WasapiOut(device, AudioClientShareMode.Shared, true, 60);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        output.PlaybackStopped += (_, e) =>
        {
            if (e.Exception != null) done.TrySetException(e.Exception);
            else done.TrySetResult();
        };
        output.Init(provider);
        output.Play();
        using (cancel.Register(() => { try { output.Stop(); } catch { } }))
        {
            var timeout = Task.Delay(TimeSpan.FromSeconds(signal.Seconds + 5));
            if (await Task.WhenAny(done.Task, timeout) == timeout)
                throw new TimeoutException("The device stopped accepting audio (the driver hangs). Restart the driver.");
            await done.Task;
        }
        cancel.ThrowIfCancellationRequested();
    }

    private static OutputTestResult Failed(string message) => new()
    {
        Started = false,
        Error = message,
        Findings = { new Finding(Severity.Fail, message) }
    };

    public static string DescribeError(Exception ex) => unchecked((uint)ex.HResult) switch
    {
        0x8889000A => "Another app has exclusive control of this device. Close it, or turn off 'Allow applications to take exclusive control' in the device's Advanced properties.",
        0x80070005 => "Access denied by Windows privacy settings.",
        _ => ex is TimeoutException ? ex.Message : MicTester.DescribeError(ex)
    };

    // ---------------------------------------------------------------- helpers

    private static int ChannelMaskOf(WaveFormat format)
    {
        if (format is WaveFormatExtensible ext)
        {
            var field = typeof(WaveFormatExtensible).GetField("dwChannelMask", BindingFlags.NonPublic | BindingFlags.Instance);
            if (field?.GetValue(ext) is int mask && mask != 0) return mask;
        }
        return format.Channels switch
        {
            1 => 0x4,
            2 => 0x3,
            4 => 0x33,
            6 => 0x3F,
            8 => 0x63F,
            _ => (1 << format.Channels) - 1
        };
    }

    private static string[] NamesFor(int channels, int mask)
    {
        var names = new List<string>();
        for (int bit = 0; bit < 18 && names.Count < channels; bit++)
            if ((mask & (1 << bit)) != 0) names.Add(SpeakerNames[bit]);
        if (channels == 1) return new[] { "Mono" };
        while (names.Count < channels) names.Add($"Channel {names.Count + 1}");
        return names.ToArray();
    }

    /// <summary>Strongest amplitude of one frequency in 40 ms windows, in dBFS.</summary>
    private static double MaxToneDb(float[] x, int rate, double freq, int from, int to)
    {
        int n = Math.Max(64, rate / 25);
        double best = 0;
        for (int start = from; start + n <= to; start += n / 2)
            best = Math.Max(best, Goertzel(x, start, n, freq, rate));
        return SignalAnalyzer.ToDb(best);
    }

    private static double Goertzel(float[] x, int start, int n, double freq, int rate)
    {
        double w = 2 * Math.PI * freq / rate, coeff = 2 * Math.Cos(w), s1 = 0, s2 = 0;
        for (int i = 0; i < n; i++)
        {
            // Hann window keeps neighbouring frequencies out.
            double win = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (n - 1));
            double s = x[start + i] * win + coeff * s1 - s2;
            s2 = s1;
            s1 = s;
        }
        double power = s1 * s1 + s2 * s2 - coeff * s1 * s2;
        return 2 * Math.Sqrt(Math.Max(0, power)) / (n * 0.5);
    }
}

/// <summary>Collects a capture stream as mono float and reports peaks.</summary>
internal sealed class MonoTap : IDisposable
{
    private readonly List<float> _samples = new();
    private readonly WaveFormat _format;
    private readonly Action<float>? _onLevel;
    private readonly object _lock = new();

    public MonoTap(WaveFormat format, Action<float>? onLevel)
    {
        _format = format;
        _onLevel = onLevel;
        SampleRate = format.SampleRate;
    }

    public int SampleRate { get; }
    public int Count { get { lock (_lock) return _samples.Count; } }

    public void Add(byte[] buffer, int bytes)
    {
        int ch = _format.Channels;
        bool isFloat = _format.BitsPerSample == 32 && (_format.Encoding == WaveFormatEncoding.IeeeFloat || MicTester.IsFloatExtensible(_format));
        int bps = _format.BitsPerSample / 8;
        int frames = bytes / (bps * ch);
        float peak = 0;
        lock (_lock)
        {
            for (int f = 0; f < frames; f++)
            {
                double sum = 0;
                for (int c = 0; c < ch; c++)
                {
                    int o = (f * ch + c) * bps;
                    sum += bps switch
                    {
                        4 when isFloat => BitConverter.ToSingle(buffer, o),
                        4 => BitConverter.ToInt32(buffer, o) / 2147483648.0,
                        3 => ((buffer[o] << 8 | buffer[o + 1] << 16 | buffer[o + 2] << 24) >> 8) / 8388608.0,
                        2 => BitConverter.ToInt16(buffer, o) / 32768.0,
                        _ => 0
                    };
                }
                var v = (float)(sum / ch);
                _samples.Add(v);
                peak = Math.Max(peak, Math.Abs(v));
            }
        }
        _onLevel?.Invoke(peak);
    }

    public float[] ToArray() { lock (_lock) return _samples.ToArray(); }
    public void Dispose() { }
}

/// <summary>A generated test signal: a list of parts, played on all channels or only one.</summary>
internal sealed class Signal
{
    public abstract class Part
    {
        public abstract double Seconds { get; }
        /// <summary>Sample at time t (seconds from the part's start), t in [0, Seconds).</summary>
        public abstract float At(double t, ref double phase, int rate);
    }

    private readonly Part[] _parts;
    private readonly long[] _ends;
    private double _phase;
    private int _currentPart = -1;

    private Signal(int rate, Part[] parts)
    {
        Rate = rate;
        _parts = parts;
        _ends = new long[parts.Length];
        long total = 0;
        for (int i = 0; i < parts.Length; i++)
        {
            total += (long)Math.Round(parts[i].Seconds * rate);
            _ends[i] = total;
        }
        Frames = total;
    }

    public int Rate { get; }
    public long Frames { get; }
    public double Seconds => Frames / (double)Rate;
    public int Channel { get; private set; } = -1;

    public static Signal Sequence(int rate, params Part[] parts) => new(rate, parts);

    public Signal OnChannel(int channel)
    {
        Channel = channel;
        return this;
    }

    public float Sample(long frame)
    {
        int i = Math.Max(0, _currentPart);
        if (i < _ends.Length && i > 0 && frame < _ends[i - 1]) i = 0; // rewound
        while (i < _ends.Length && frame >= _ends[i]) i++;
        if (i >= _ends.Length) return 0;
        if (i != _currentPart)
        {
            _currentPart = i;
            _phase = 0;
        }
        long start = i == 0 ? 0 : _ends[i - 1];
        return _parts[i].At((frame - start) / (double)Rate, ref _phase, Rate);
    }

    public static Part Silence(double seconds) => new SilencePart(seconds);
    public static Part Tone(double freq, double seconds, double amplitude) => new TonePart(freq, seconds, amplitude);
    public static Part Noise(double seconds, double amplitude) => new NoisePart(seconds, amplitude);
    public static Part Sweep(double f0, double f1, double seconds, double amplitude) => new SweepPart(f0, f1, seconds, amplitude);
    public static Part Clip(float[] samples, double gain, int rate) => new ClipPart(samples, gain, rate);

    private static double Fade(double t, double length, double fade = 0.02) =>
        Math.Min(1, Math.Min(t / fade, (length - t) / fade));

    private sealed class SilencePart(double seconds) : Part
    {
        public override double Seconds => seconds;
        public override float At(double t, ref double phase, int rate) => 0;
    }

    private sealed class TonePart(double freq, double seconds, double amplitude) : Part
    {
        public override double Seconds => seconds;
        public override float At(double t, ref double phase, int rate) =>
            (float)(amplitude * Fade(t, seconds) * Math.Sin(2 * Math.PI * freq * t));
    }

    private sealed class SweepPart(double f0, double f1, double seconds, double amplitude) : Part
    {
        public override double Seconds => seconds;
        public override float At(double t, ref double phase, int rate)
        {
            var f = f0 * Math.Pow(f1 / f0, t / seconds);
            phase += 2 * Math.PI * f / rate;
            if (phase > 2 * Math.PI) phase -= 2 * Math.PI;
            return (float)(amplitude * Fade(t, seconds, 0.05) * Math.Sin(phase));
        }
    }

    /// <summary>Pink-ish noise (filtered white noise): the standard sound for identifying speakers.</summary>
    private sealed class NoisePart(double seconds, double amplitude) : Part
    {
        private readonly Random _random = new(7);
        private double _b0, _b1, _b2;
        public override double Seconds => seconds;
        public override float At(double t, ref double phase, int rate)
        {
            double white = _random.NextDouble() * 2 - 1;
            _b0 = 0.99765 * _b0 + white * 0.0990460;
            _b1 = 0.96300 * _b1 + white * 0.2965164;
            _b2 = 0.57000 * _b2 + white * 1.0526913;
            double pink = (_b0 + _b1 + _b2 + white * 0.1848) * 0.25;
            return (float)(amplitude * Fade(t, seconds) * pink);
        }
    }

    /// <summary>Pre-rendered audio at the signal's sample rate.</summary>
    private sealed class ClipPart(float[] samples, double gain, int sampleRate) : Part
    {
        public override double Seconds => samples.Length / (double)sampleRate;
        public override float At(double t, ref double phase, int rate)
        {
            int i = (int)(t * rate);
            return i < samples.Length ? (float)(samples[i] * gain) : 0;
        }
    }
}

/// <summary>Feeds a <see cref="Signal"/> to WASAPI in the device's own mix format, so no conversion is needed.</summary>
internal sealed class SignalWaveProvider : IWaveProvider
{
    private readonly Signal _signal;
    private readonly int _channels;
    private readonly bool _float;
    private long _frame;

    public SignalWaveProvider(WaveFormat mixFormat, Signal signal)
    {
        WaveFormat = mixFormat;
        _signal = signal;
        _channels = mixFormat.Channels;
        _float = mixFormat.BitsPerSample == 32 && (mixFormat.Encoding == WaveFormatEncoding.IeeeFloat || MicTester.IsFloatExtensible(mixFormat));
        if (!_float && mixFormat.BitsPerSample != 16)
            throw new NotSupportedException($"Unsupported device format: {MicTester.Describe(mixFormat)}.");
    }

    public WaveFormat WaveFormat { get; }

    public int Read(byte[] buffer, int offset, int count)
    {
        int bps = _float ? 4 : 2;
        int frames = count / (bps * _channels);
        int written = 0;
        for (int f = 0; f < frames && _frame < _signal.Frames; f++, _frame++)
        {
            float v = _signal.Sample(_frame);
            for (int c = 0; c < _channels; c++)
            {
                float s = _signal.Channel < 0 || _signal.Channel == c ? v : 0;
                int o = offset + (f * _channels + c) * bps;
                if (_float) BitConverter.TryWriteBytes(buffer.AsSpan(o, 4), s);
                else BitConverter.TryWriteBytes(buffer.AsSpan(o, 2), (short)Math.Clamp(s * 32767, -32768, 32767));
            }
            written += bps * _channels;
        }
        return written;
    }
}

/// <summary>Windows' built-in text-to-speech, used to name the speakers in the channel test.</summary>
internal static class Speech
{
    public static async Task<float[]?> SynthesizeAsync(string text, int sampleRate)
    {
        try
        {
            using var synth = new Windows.Media.SpeechSynthesis.SpeechSynthesizer();
            using var stream = await synth.SynthesizeTextToStreamAsync(text);
            using var net = stream.AsStreamForRead();
            var copy = new MemoryStream();
            await net.CopyToAsync(copy);
            copy.Position = 0;
            using var reader = new WaveFileReader(copy);
            ISampleProvider source = reader.ToSampleProvider();
            if (source.WaveFormat.Channels == 2) source = new StereoToMonoSampleProvider(source);
            if (source.WaveFormat.SampleRate != sampleRate) source = new WdlResamplingSampleProvider(source, sampleRate);
            var samples = new List<float>();
            var buffer = new float[4096];
            int read;
            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                samples.AddRange(buffer.AsSpan(0, read).ToArray());
            return samples.Count > 0 ? samples.ToArray() : null;
        }
        catch
        {
            return null;
        }
    }
}
