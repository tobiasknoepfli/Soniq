using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Soniq.Audio;

public enum TestMode
{
    /// <summary>User is asked to speak: we expect a clear signal above the background.</summary>
    Speech,
    /// <summary>Quick check without user input: does the device deliver real audio at all?</summary>
    Ambient
}

public enum Severity { Pass = 0, Info = 1, Warning = 2, Fail = 3 }

public sealed record Finding(Severity Severity, string Text);

public sealed class MicTestResult
{
    public bool Started { get; init; }
    public string? Error { get; init; }
    public int ErrorCode { get; init; }
    public string FormatText { get; init; } = "";
    public int SampleRate { get; init; }
    public int Channels { get; init; }
    public double PeakDb { get; init; } = -120;
    public double SpeechDb { get; init; } = -120;
    public double NoiseDb { get; init; } = -120;
    public double ClipPercent { get; init; }
    public double DcOffset { get; init; }
    public int Dropouts { get; init; }
    public double DataRatio { get; init; }
    public double FirstDataMs { get; init; }
    public bool DigitalSilence { get; init; }
    public int BestChannel { get; init; }
    public float[]? Recording { get; init; }
    public List<Finding> Findings { get; init; } = new();

    public double SignalToNoise => SpeechDb - NoiseDb;
    public Severity Verdict => Findings.Count == 0 ? Severity.Pass : Findings.Max(f => f.Severity);
    public string Summary => Findings.Where(f => f.Severity == Verdict).Select(f => f.Text).FirstOrDefault()
                             ?? "Microphone works: clear signal, no problems detected.";

    public string MetricsText => !Started
        ? ""
        : $"Peak {Db(PeakDb)} · Voice {Db(SpeechDb)} · Noise floor {Db(NoiseDb)} · S/N {Math.Max(0, SignalToNoise):0} dB · Clipping {ClipPercent:0.##}% · {FormatText}";

    private static string Db(double v) => v <= -119 ? "—" : $"{v:0} dB";
}

/// <summary>Records from a capture endpoint through WASAPI shared mode (exactly what apps get) and analyses the signal.</summary>
public static class MicTester
{
    public static Task<MicTestResult> RunAsync(string endpointId, TimeSpan duration, TestMode mode,
        Action<float>? onLevel = null, bool keepRecording = true, CancellationToken cancel = default)
    {
        return Task.Run(async () =>
        {
            MMDeviceEnumerator? enumerator = null;
            MMDevice? device = null;
            WasapiCapture? capture = null;
            try
            {
                enumerator = new MMDeviceEnumerator();
                device = enumerator.GetDevice(endpointId);
                if (device.State != DeviceState.Active)
                    return Failed($"The device is {device.State.ToString().ToLowerInvariant()}, so it cannot record.", 0);

                capture = new WasapiCapture(device, true, 50);
                var format = capture.WaveFormat;
                var collector = SampleCollector.TryCreate(format, keepRecording && duration != Timeout.InfiniteTimeSpan);
                if (collector == null)
                    return Failed($"Unsupported capture format: {Describe(format)}", 0);

                var stopped = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
                var clock = new Stopwatch();
                double firstDataMs = -1;
                capture.DataAvailable += (_, e) =>
                {
                    if (firstDataMs < 0) firstDataMs = clock.Elapsed.TotalMilliseconds;
                    collector.Add(e.Buffer, e.BytesRecorded);
                    onLevel?.Invoke(collector.LastPeak);
                };
                capture.RecordingStopped += (_, e) => stopped.TrySetResult(e.Exception);

                clock.Start();
                capture.StartRecording();
                try
                {
                    await Task.Delay(duration, cancel).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Stop early (monitor mode or user cancel) and analyse what we have.
                }
                var elapsed = clock.Elapsed;
                capture.StopRecording();
                var stopError = await Task.WhenAny(stopped.Task, Task.Delay(2000)).ConfigureAwait(false) == stopped.Task
                    ? stopped.Task.Result
                    : null;
                if (stopError != null && collector.Frames == 0)
                    return Failed(DescribeError(stopError), stopError.HResult);

                return SignalAnalyzer.Analyze(collector, format, elapsed, firstDataMs, mode);
            }
            catch (Exception ex)
            {
                return Failed(DescribeError(ex), ex.HResult);
            }
            finally
            {
                capture?.Dispose();
                device?.Dispose();
                enumerator?.Dispose();
            }
        });
    }

    private static MicTestResult Failed(string message, int code) => new()
    {
        Started = false,
        Error = message,
        ErrorCode = code,
        Findings = { new Finding(Severity.Fail, message) }
    };

    public static string Describe(WaveFormat f)
    {
        var kind = f.Encoding == WaveFormatEncoding.IeeeFloat || IsFloatExtensible(f) ? "float" : "PCM";
        return $"{f.SampleRate / 1000.0:0.#} kHz · {f.Channels} ch · {f.BitsPerSample}-bit {kind}";
    }

    internal static bool IsFloatExtensible(WaveFormat f) =>
        f is WaveFormatExtensible ext && ext.SubFormat == new Guid("00000003-0000-0010-8000-00AA00389B71");

    public static string DescribeError(Exception ex)
    {
        uint code = unchecked((uint)ex.HResult);
        return code switch
        {
            0x8889000A => "Another app has taken exclusive control of this microphone. Close apps that use it (or turn off 'Allow applications to take exclusive control' in the device's Advanced properties).",
            0x88890004 => "The device was removed or disabled while opening it.",
            0x88890026 => "The audio resources were invalidated; the audio service probably restarted. Try again.",
            0x88890008 => "The device does not accept the requested audio format.",
            0x80070005 => "Access denied: Windows privacy settings block microphone access for desktop apps.",
            0x80070490 => "The device could not be found any more.",
            0x80070015 => "The device is not ready.",
            _ when ex is COMException => $"{ex.Message.Trim()} (0x{code:X8})",
            _ => ex.Message
        };
    }
}

internal enum SampleKind { Float32, Pcm16, Pcm24, Pcm32 }

/// <summary>Streams raw capture buffers into running statistics (and optionally keeps the audio).</summary>
internal sealed class SampleCollector
{
    private const int MaxKeptSeconds = 30;

    private readonly SampleKind _kind;
    private readonly int _bytesPerSample;
    private readonly int _blockFrames;
    private readonly double[] _blockSumSq;
    private int _blockPos;
    private readonly int _minDropoutFrames;
    private readonly int _maxDropoutFrames;
    private long _zeroRun;
    private bool _seenSignal;
    private readonly List<float>? _kept;
    private readonly long _maxKeptSamples;

    public int Channels { get; }
    public int SampleRate { get; }
    public long Frames { get; private set; }
    public double[] SumSq { get; }
    public double[] Sum { get; }
    public double[] Peak { get; }
    public long[] Clipped { get; }
    public List<double>[] BlockRms { get; }
    public int Dropouts { get; private set; }
    public bool AnyNonZero { get; private set; }
    public float LastPeak { get; private set; }
    public IReadOnlyList<float>? Kept => _kept;

    private SampleCollector(SampleKind kind, int bytesPerSample, int channels, int sampleRate, bool keep)
    {
        _kind = kind;
        _bytesPerSample = bytesPerSample;
        Channels = channels;
        SampleRate = sampleRate;
        _blockFrames = Math.Max(1, sampleRate / 20); // 50 ms blocks
        _blockSumSq = new double[channels];
        _minDropoutFrames = Math.Max(1, sampleRate / 500); // 2 ms
        _maxDropoutFrames = sampleRate / 20;                // 50 ms (longer runs are gates/mutes, not glitches)
        SumSq = new double[channels];
        Sum = new double[channels];
        Peak = new double[channels];
        Clipped = new long[channels];
        BlockRms = Enumerable.Range(0, channels).Select(_ => new List<double>()).ToArray();
        if (keep)
        {
            _kept = new List<float>(sampleRate * channels * 6);
            _maxKeptSamples = (long)sampleRate * channels * MaxKeptSeconds;
        }
    }

    public static SampleCollector? TryCreate(WaveFormat format, bool keep)
    {
        bool isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat || MicTester.IsFloatExtensible(format);
        SampleKind? kind = (isFloat, format.BitsPerSample) switch
        {
            (true, 32) => SampleKind.Float32,
            (false, 16) => SampleKind.Pcm16,
            (false, 24) => SampleKind.Pcm24,
            (false, 32) => SampleKind.Pcm32,
            _ => null
        };
        if (kind == null || format.Channels < 1) return null;
        return new SampleCollector(kind.Value, format.BitsPerSample / 8, format.Channels, format.SampleRate, keep);
    }

    public void Add(byte[] buffer, int count)
    {
        int frameBytes = _bytesPerSample * Channels;
        int frames = count / frameBytes;
        float bufferPeak = 0;
        int offset = 0;
        for (int f = 0; f < frames; f++)
        {
            bool allZero = true;
            for (int c = 0; c < Channels; c++)
            {
                float s = Read(buffer, offset);
                offset += _bytesPerSample;
                if (s != 0f) allZero = false;
                double a = Math.Abs(s);
                SumSq[c] += (double)s * s;
                Sum[c] += s;
                _blockSumSq[c] += (double)s * s;
                if (a > Peak[c]) Peak[c] = a;
                if (a > bufferPeak) bufferPeak = (float)a;
                if (a >= 0.999) Clipped[c]++;
                if (_kept != null && _kept.Count < _maxKeptSamples) _kept.Add(s);
            }

            if (allZero)
            {
                _zeroRun++;
            }
            else
            {
                if (_seenSignal && _zeroRun >= _minDropoutFrames && _zeroRun <= _maxDropoutFrames) Dropouts++;
                _zeroRun = 0;
                _seenSignal = true;
                AnyNonZero = true;
            }

            if (++_blockPos >= _blockFrames)
            {
                for (int c = 0; c < Channels; c++)
                {
                    BlockRms[c].Add(Math.Sqrt(_blockSumSq[c] / _blockPos));
                    _blockSumSq[c] = 0;
                }
                _blockPos = 0;
            }
        }
        Frames += frames;
        LastPeak = bufferPeak;
    }

    private float Read(byte[] b, int o) => _kind switch
    {
        SampleKind.Float32 => BitConverter.ToSingle(b, o),
        SampleKind.Pcm16 => BitConverter.ToInt16(b, o) / 32768f,
        SampleKind.Pcm24 => (b[o] | (b[o + 1] << 8) | ((sbyte)b[o + 2] << 16)) / 8388608f,
        _ => BitConverter.ToInt32(b, o) / 2147483648f
    };
}

internal static class SignalAnalyzer
{
    public static double ToDb(double amplitude) => amplitude <= 1e-6 ? -120 : Math.Max(-120, 20 * Math.Log10(amplitude));

    public static MicTestResult Analyze(SampleCollector c, WaveFormat format, TimeSpan elapsed, double firstDataMs, TestMode mode)
    {
        var findings = new List<Finding>();
        if (c.Frames == 0)
        {
            findings.Add(new Finding(Severity.Fail,
                "The device opened but delivered no audio at all. The driver is stuck: restart the device or the audio service."));
            return new MicTestResult { Started = true, FormatText = MicTester.Describe(format), Findings = findings, FirstDataMs = firstDataMs };
        }

        // Pick the channel carrying the most signal (some mic arrays leave channels empty).
        int best = 0;
        double bestLevel = double.MinValue;
        for (int ch = 0; ch < c.Channels; ch++)
        {
            var level = Percentile(c.BlockRms[ch], 0.95);
            if (level > bestLevel) { bestLevel = level; best = ch; }
        }

        double peakDb = ToDb(c.Peak[best]);
        double speechDb = ToDb(Percentile(c.BlockRms[best], 0.95));
        double noiseDb = ToDb(Percentile(c.BlockRms[best], 0.10));
        double clipPct = 100.0 * c.Clipped[best] / c.Frames;
        double dc = c.Sum[best] / c.Frames;
        double expectedFrames = elapsed.TotalSeconds * c.SampleRate;
        double ratio = expectedFrames > 0 ? Math.Min(1.5, c.Frames / expectedFrames) : 1;
        bool silence = !c.AnyNonZero;

        if (silence)
        {
            findings.Add(new Finding(Severity.Fail,
                "Pure digital silence: Windows receives only zeros. Something blocks the signal before any app sees it: a mute button or switch on the headset/laptop (often a key with a mic LED), the device muted in its driver, or privacy settings."));
        }
        else if (peakDb < -65 || (mode == TestMode.Speech && speechDb < -70))
        {
            // In a voice test judge the sustained level: a single click must not pass for a working mic.
            findings.Add(new Finding(Severity.Fail,
                "Almost no signal. The mic is probably muted in hardware, set to ~0% volume, plugged into the wrong jack, or broken."));
        }
        else
        {
            if (mode == TestMode.Speech)
            {
                if (speechDb < -50)
                    findings.Add(new Finding(Severity.Warning, "Your voice is very quiet. Raise the microphone level (or move closer to the mic)."));
                else if (speechDb - noiseDb < 12)
                    findings.Add(new Finding(Severity.Warning, "Your voice barely stands out from the background. Did you speak during the test? Otherwise reduce noise or move closer to the mic."));
            }
            if (clipPct > 0.1)
                findings.Add(new Finding(Severity.Warning, $"The signal clips ({clipPct:0.##}% of samples hit maximum) and will sound distorted. Lower the microphone level."));
            if (noiseDb > -40)
                findings.Add(new Finding(Severity.Warning, $"High background noise or hum ({noiseDb:0} dB). Check for ground loops, fans, or turn off mic boost."));
            if (Math.Abs(dc) > 0.05)
                findings.Add(new Finding(Severity.Warning, "Strong DC offset: the input hardware or cable is likely faulty."));
            if (c.Dropouts > 3)
                findings.Add(new Finding(Severity.Warning, $"{c.Dropouts} short dropouts detected: audio stutters. Try another USB port, update the driver or close CPU-heavy apps."));
            if (ratio < 0.9 && elapsed.TotalSeconds > 1.5)
                findings.Add(new Finding(Severity.Warning, $"Only {ratio:P0} of the expected audio arrived. The driver or USB connection is losing data."));
            if (firstDataMs > 1000)
                findings.Add(new Finding(Severity.Info, $"The device took {firstDataMs / 1000:0.0} s to start delivering audio (slow wake-up)."));
            if (mode == TestMode.Ambient && peakDb < -85)
                findings.Add(new Finding(Severity.Warning, "The input is unusually quiet even for a silent room; check the level and mute switch."));
        }

        if (c.Channels > 1 && !silence)
        {
            for (int ch = 0; ch < c.Channels; ch++)
            {
                if (ch != best && c.Peak[ch] < 1e-5 && c.Peak[best] > 1e-3)
                    findings.Add(new Finding(Severity.Info, $"Channel {ch + 1} is silent (normal for some headsets and mic arrays)."));
            }
        }

        float[]? mono = null;
        if (c.Kept is { Count: > 0 } kept)
        {
            mono = new float[kept.Count / c.Channels];
            for (int i = 0; i < mono.Length; i++) mono[i] = kept[i * c.Channels + best];
        }

        return new MicTestResult
        {
            Started = true,
            FormatText = MicTester.Describe(format),
            SampleRate = c.SampleRate,
            Channels = c.Channels,
            PeakDb = peakDb,
            SpeechDb = speechDb,
            NoiseDb = noiseDb,
            ClipPercent = clipPct,
            DcOffset = dc,
            Dropouts = c.Dropouts,
            DataRatio = ratio,
            FirstDataMs = firstDataMs,
            DigitalSilence = silence,
            BestChannel = best,
            Recording = mono,
            Findings = findings.OrderByDescending(f => f.Severity).ToList()
        };
    }

    private static double Percentile(List<double> values, double p)
    {
        if (values.Count == 0) return 0;
        var sorted = values.OrderBy(v => v).ToArray();
        int index = (int)Math.Clamp(Math.Round(p * (sorted.Length - 1)), 0, sorted.Length - 1);
        return sorted[index];
    }
}
