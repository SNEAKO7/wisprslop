using NAudio.Wave;

namespace WisprSlop.Core;

/// <summary>
/// Captures the default microphone as 16 kHz mono — the exact format Whisper consumes,
/// so no resampling step is needed afterwards.
/// </summary>
public sealed class AudioCapture : IDisposable
{
    public const int SampleRate = 16000;

    private readonly object _gate = new();
    private readonly List<float> _samples = new(SampleRate * 60);
    private WaveInEvent? _wave;
    private float _level;

    /// <summary>Most recent input loudness, 0..1, for the waveform.</summary>
    public float Level => _level;

    public bool IsRecording => _wave is not null;

    public void Start()
    {
        lock (_gate)
        {
            if (_wave is not null) return;
            _samples.Clear();
            _level = 0;

            _wave = new WaveInEvent
            {
                DeviceNumber = -1, // WAVE_MAPPER: follows the Windows default input device
                WaveFormat = new WaveFormat(SampleRate, 16, 1),
                BufferMilliseconds = 30
            };
            _wave.DataAvailable += OnData;
            _wave.StartRecording();
        }
    }

    /// <summary>Stops capture and returns everything recorded since <see cref="Start"/>.</summary>
    public float[] Stop()
    {
        WaveInEvent? wave;
        lock (_gate)
        {
            wave = _wave;
            _wave = null;
        }

        if (wave is not null)
        {
            wave.DataAvailable -= OnData;
            try { wave.StopRecording(); } catch { /* device may already be gone */ }
            wave.Dispose();
        }

        _level = 0;
        lock (_gate)
        {
            var all = _samples.ToArray();
            // A long hands-free session grows the buffer (10 min of audio = a 61 MB buffer); don't keep that for the app's lifetime.
            if (_samples.Capacity > SampleRate * 60)
            {
                _samples.Clear();
                _samples.Capacity = SampleRate * 60;
            }
            return all;
        }
    }

    private void OnData(object? sender, WaveInEventArgs e)
    {
        var count = e.BytesRecorded / 2;
        float peak = 0;
        double sumSq = 0;

        lock (_gate)
        {
            for (var i = 0; i < count; i++)
            {
                var s = BitConverter.ToInt16(e.Buffer, i * 2) / 32768f;
                _samples.Add(s);
                var a = Math.Abs(s);
                if (a > peak) peak = a;
                sumSq += s * s;
            }
        }

        // RMS reacts to speech; peak keeps plosives visible. Blend for a lively but stable meter.
        var rms = count > 0 ? (float)Math.Sqrt(sumSq / count) : 0f;
        _level = Math.Clamp(rms * 4.5f + peak * 0.35f, 0f, 1f);
    }

    public void Dispose() => Stop();
}
