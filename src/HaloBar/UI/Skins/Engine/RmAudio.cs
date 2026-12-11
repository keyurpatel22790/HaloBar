using NAudio.CoreAudioApi;
using NAudio.Dsp;
using NAudio.Wave;

namespace HaloBar.UI.Skins.Engine;

/// <summary>
/// The sound the PC is playing, for visualizer skins: captured from the speakers (WASAPI loopback)
/// only while a skin asks for it, with a level (RMS and peak) and a frequency spectrum split into
/// log-spaced bands. Capture stops a few seconds after the last skin stops asking.
/// </summary>
internal static class RmAudio
{
    private const int Ring = 16384;
    private static readonly object Gate = new();
    private static readonly float[] Samples = new float[Ring];
    private static int _write;
    private static long _lastData, _lastUse, _lastStart;
    private static WasapiLoopbackCapture? _capture;
    private static Timer? _idle;
    private static int _rate = 48000;
    private static float _rms, _peak;
    private static bool _failed;
    // Diagnostic gate for the hung-capture watchdog; set false to observe raw loopback resume behaviour.
    internal static bool Watchdog = true;

    // The last spectrum, reused by every band measure in the same moment.
    private static long _fftAt = -1000;
    private static int _fftSize;
    private static float[] _power = [];
    private static readonly Dictionary<string, (long At, float[] Values)> Bands = [];
    // The loudest band lately, per band layout: levels are measured against it (automatic gain),
    // so the visualizer moves with the beat at any volume, and settles slowly after a loud part.
    private static readonly Dictionary<string, double> Loudest = [];
    // And each band's own recent peak: every band moves against its own history, so a quiet bass
    // line rises and falls with its beat as much as loud mids do.
    private static readonly Dictionary<string, double[]> BandPeaks = [];

    /// <summary>Keeps the capture running (or starts it); called by every measure that reads sound.</summary>
    /// <summary>Tests feed sound in directly instead of listening to the speakers.</summary>
    internal static bool Testing;

    /// <summary>For tests: puts mono samples into the ring as if they had just been captured.</summary>
    internal static void Feed(float[] mono, int rate)
    {
        lock (Gate)
        {
            _rate = rate;
            foreach (var v in mono)
            {
                Samples[_write] = v;
                _write = (_write + 1) % Ring;
            }
            _lastData = Environment.TickCount64;
            _fftAt = -1000;
        }
    }

    // Skins step on their own threads: one at a time in here.
    private static readonly object Work = new();

    private static void Touch()
    {
        _lastUse = Environment.TickCount64;
        if (_capture != null || _failed || Testing) return;
        try
        {
            var capture = new WasapiLoopbackCapture();
            _rate = capture.WaveFormat.SampleRate;
            capture.DataAvailable += (_, e) => Take(capture.WaveFormat, e.Buffer, e.BytesRecorded);
            capture.RecordingStopped += (_, a) => OnStopped(capture, a);
            capture.StartRecording();
            _capture = capture;
            _lastStart = Environment.TickCount64;
            _idle ??= new Timer(_ => Tick(), null, 1000, 1000);
            Log.Write("Skins: AUDIO capture started (loopback) for visualizers");
        }
        catch (Exception ex)
        {
            _failed = true;
            Log.Write($"Skins: can't listen to the PC's sound for visualizers: {ex.Message}");
        }
    }

    /// <summary>
    /// The loopback stopped on its own: the audio device was reset or its format changed, or the
    /// render session was torn down when playback paused/stopped. The capture object is now dead,
    /// so drop it — the next measure recreates a fresh one. An unexpected stop is not permanent, so
    /// we do NOT set <see cref="_failed"/>. Without this the dead capture lingered (non-null) and the
    /// visualizer never came back after audio resumed.
    /// </summary>
    private static void OnStopped(WasapiLoopbackCapture cap, StoppedEventArgs a)
    {
        // Log only an unexpected stop (an error from the audio stack); our own idle/watchdog stops are quiet.
        if (a.Exception != null) Log.Write($"Skins: AUDIO capture stopped unexpectedly: {a.Exception.Message}");
        try { cap.Dispose(); } catch { }
        lock (Work)
        {
            if (ReferenceEquals(_capture, cap))
            {
                _capture = null;
                lock (Gate) Array.Clear(Samples);
            }
        }
    }

    private static void Tick()
    {
        WasapiLoopbackCapture? toStop = null;
        var restart = false;
        lock (Work)
        {
            if (_capture == null) return;
            var now = Environment.TickCount64;
            // Idle: no skin has asked for sound for a while — release the device.
            if (now - _lastUse >= 5000) { toStop = _capture; _capture = null; lock (Gate) Array.Clear(Samples); }
            // Watchdog: a skin is actively asking for sound, the capture has had time to settle, yet
            // no samples have arrived for a while AND the speakers are actually outputting audio. That
            // means the loopback is hung or the default device changed — a known failure after a song is
            // paused and restarted: the event-driven loopback stops firing and never resumes, so the
            // visualizer stays dead. We check the endpoint's own output meter (independent of our
            // capture) so a genuinely paused/silent song does NOT churn the device — only a real hang
            // triggers a fresh capture.
            else if (Watchdog && now - _lastStart > 1500 && now - _lastData > 1500 && EndpointActive())
            {
                toStop = _capture; _capture = null; lock (Gate) Array.Clear(Samples); restart = true;
            }
        }
        if (toStop != null) { try { toStop.StopRecording(); toStop.Dispose(); } catch { } }
        if (restart) Log.Write("Skins: AUDIO capture was hung (speakers active, no capture data) — restarting");
    }

    /// <summary>
    /// True when the default playback device is currently outputting sound, read from the endpoint's
    /// own peak meter — independent of our loopback capture, so it tells us whether audio is really
    /// playing even when the capture has stopped delivering.
    /// </summary>
    private static float _lastPeak;
    private static bool EndpointActive()
    {
        try
        {
            using var en = new MMDeviceEnumerator();
            using var dev = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            // One sample can read 0 between buffers even while playing; remember a recent non-zero peak.
            var p = dev.AudioMeterInformation.MasterPeakValue;
            if (p > _lastPeak) _lastPeak = p; else _lastPeak *= 0.6f;
            return _lastPeak > 0.0005f;
        }
        catch { return false; }
    }

    /// <summary>Mixes a captured block to mono into the ring, and notes its level.</summary>
    private static void Take(WaveFormat format, byte[] buffer, int bytes)
    {
        var channels = Math.Max(1, format.Channels);
        var floats = format.Encoding == WaveFormatEncoding.IeeeFloat || format.BitsPerSample == 32 && format.Encoding == WaveFormatEncoding.Extensible;
        var step = format.BitsPerSample / 8 * channels;
        if (step == 0) return;
        double sum = 0;
        float peak = 0;
        var frames = bytes / step;
        lock (Gate)
        {
            for (var f = 0; f < frames; f++)
            {
                float mono = 0;
                for (var c = 0; c < channels; c++)
                {
                    var at = f * step + c * (format.BitsPerSample / 8);
                    mono += floats ? BitConverter.ToSingle(buffer, at) : format.BitsPerSample == 16 ? BitConverter.ToInt16(buffer, at) / 32768f : 0;
                }
                mono /= channels;
                Samples[_write] = mono;
                _write = (_write + 1) % Ring;
                sum += mono * mono;
                peak = Math.Max(peak, Math.Abs(mono));
            }
        }
        if (frames > 0)
        {
            _rms = (float)Math.Sqrt(sum / frames);
            _peak = peak;
            _lastData = Environment.TickCount64;
        }
    }

    /// <summary>Silence for a while (loopback sends nothing when nothing plays): treat it as zero.</summary>
    private static bool Quiet => Environment.TickCount64 - _lastData > 250;

    public static double Rms(double gain = 1)
    {
        lock (Work) Touch();
        return Quiet ? 0 : Math.Clamp(_rms * gain, 0, 1);
    }

    public static double Peak(double gain = 1)
    {
        lock (Work) Touch();
        return Quiet ? 0 : Math.Clamp(_peak * gain, 0, 1);
    }

    /// <summary>
    /// Band <paramref name="index"/> of <paramref name="count"/> log-spaced bands between the two
    /// frequencies, 0–1: the band's power in decibels over a range of <paramref name="sensitivity"/> dB.
    /// </summary>
    public static double Band(int index, int count, double freqMin, double freqMax, double sensitivity, int fftSize = 4096)
    {
        lock (Work) return BandLocked(index, count, freqMin, freqMax, sensitivity, fftSize);
    }

    private static double BandLocked(int index, int count, double freqMin, double freqMax, double sensitivity, int fftSize)
    {
        Touch();
        if (Quiet || count <= 0 || index < 0 || index >= count) return 0;
        Spectrum(fftSize);
        var key = $"{count}|{freqMin}|{freqMax}|{sensitivity}|{_fftSize}";
        if (!Bands.TryGetValue(key, out var cached) || cached.At != _fftAt)
        {
            var values = new float[count];
            var powers = new double[count];
            var binHz = (double)_rate / _fftSize;
            // Music barely reaches below 30 Hz (and speakers less): a visualizer asking for 10 Hz would
            // spend its whole left side on silence, so its bands start where the bass does.
            freqMin = Math.Max(30, freqMin);
            freqMax = Math.Clamp(freqMax, freqMin + 1, _rate / 2.0);
            double loudestNow = 0;
            for (var b = 0; b < count; b++)
            {
                var lo = freqMin * Math.Pow(freqMax / freqMin, (double)b / count);
                var hi = freqMin * Math.Pow(freqMax / freqMin, (double)(b + 1) / count);
                // The band's level: its average power per bin (a band narrower than one bin reads the
                // spectrum at its middle), lifted 3 dB an octave the way listeners hear music. Narrow
                // bass bands then count as much as wide treble ones, so both ends of a visualizer move.
                double power;
                var centre = Math.Sqrt(lo * hi) / binHz;
                if ((hi - lo) / binHz < 1)
                {
                    var k = Math.Clamp((int)Math.Floor(centre), 1, _power.Length - 2);
                    var t = Math.Clamp(centre - k, 0, 1);
                    power = _power[k] * (1 - t) + _power[k + 1] * t;
                }
                else
                {
                    double sum = 0, width = 0;
                    var first = Math.Max(1, (int)Math.Floor(lo / binHz + 0.5));
                    var last = Math.Min(_power.Length - 1, (int)Math.Floor(hi / binHz + 0.5));
                    for (var i = first; i <= last; i++)
                    {
                        var overlap = Math.Min(hi, (i + 0.5) * binHz) - Math.Max(lo, (i - 0.5) * binHz);
                        if (overlap <= 0) continue;
                        sum += _power[i] * overlap;
                        width += overlap;
                    }
                    power = width > 0 ? sum / width : 0;
                }
                powers[b] = power;
                loudestNow = Math.Max(loudestNow, powers[b]);
            }
            // The references fall about 2 dB a second and jump up at once for a louder moment.
            var reference = Math.Max(Loudest.GetValueOrDefault(key) * 0.992, loudestNow);
            Loudest[key] = reference;
            if (!BandPeaks.TryGetValue(key, out var peaks) || peaks.Length != count) BandPeaks[key] = peaks = new double[count];
            // A band never counts as loud unless it is within 45 dB of the loudest: true silence
            // stays still instead of being turned up into noise.
            var floor = reference * Math.Pow(10, -45 / 10.0);
            for (var b = 0; b < count; b++)
            {
                peaks[b] = Math.Max(Math.Max(peaks[b] * 0.992, powers[b]), floor);
                // Mostly against the band's own peak, a little against the loudest band, so loud
                // parts of the music still stand out.
                var own = 10 * Math.Log10(Math.Max(powers[b], 1e-14) / Math.Max(peaks[b], 1e-14));
                var all = 10 * Math.Log10(Math.Max(powers[b], 1e-14) / Math.Max(reference, 1e-14));
                var db = 0.75 * own + 0.25 * all;
                values[b] = reference < 1e-10 ? 0 : (float)Math.Clamp(1 + db / Math.Max(1, sensitivity), 0, 1);
            }
            cached = (_fftAt, values);
            Bands[key] = cached;
        }
        return cached.Values[index];
    }

    /// <summary>One FFT bin's level, 0–1 (Type=FFT measures).</summary>
    public static double Bin(int index, double sensitivity, int fftSize = 4096)
    {
        lock (Work) return BinLocked(index, sensitivity, fftSize);
    }

    private static double BinLocked(int index, double sensitivity, int fftSize)
    {
        Touch();
        if (Quiet) return 0;
        Spectrum(fftSize);
        if (index < 0 || index >= _power.Length) return 0;
        var db = 10 * Math.Log10(Math.Max(_power[index], 1e-12));
        return Math.Clamp(1 + db / Math.Max(1, sensitivity), 0, 1);
    }

    /// <summary>The power spectrum of the latest samples (Hann window), recomputed at most every 15 ms.</summary>
    private static void Spectrum(int size)
    {
        // At most 4096 samples (85 ms at 48 kHz): a longer window smears a beat over a sixth of a
        // second and shows it late; 4096 still splits the bass finely enough.
        size = 1 << (int)Math.Round(Math.Log2(Math.Clamp(size, 256, 4096)));
        var now = Environment.TickCount64;
        if (now - _fftAt < 15 && size == _fftSize) return;
        _fftAt = now;
        _fftSize = size;
        var data = new Complex[size];
        lock (Gate)
        {
            var start = (_write - size + Ring) % Ring;
            for (var i = 0; i < size; i++)
            {
                var window = 0.5f * (1 - MathF.Cos(2 * MathF.PI * i / (size - 1)));
                data[i].X = Samples[(start + i) % Ring] * window;
            }
        }
        FastFourierTransform.FFT(true, (int)Math.Log2(size), data);
        // NAudio scales the forward transform by 1/n; the Hann window halves the amplitude.
        var power = new float[size / 2];
        for (var i = 0; i < power.Length; i++)
        {
            var re = data[i].X * 4;
            var im = data[i].Y * 4;
            power[i] = re * re + im * im;
        }
        _power = power;
    }
}
