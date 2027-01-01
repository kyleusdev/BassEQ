using NAudio.Wave;

namespace SubGain.Audio;

/// <summary>
/// Real-time 32-bit float Low-Shelf + Sub-Punch Biquad DSP processor with soft-clipping headroom protection.
/// </summary>
public sealed class BiquadBassBoost : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly int _channels;
    private readonly int _sampleRate;

    // Low-shelf filter coefficients
    private float _lsB0 = 1f, _lsB1, _lsB2, _lsA1, _lsA2;
    // Sub-punch peak filter coefficients
    private float _pkB0 = 1f, _pkB1, _pkB2, _pkA1, _pkA2;

    // Direct Form II Transposed filter states per channel
    private readonly float[] _lsZ1;
    private readonly float[] _lsZ2;
    private readonly float[] _pkZ1;
    private readonly float[] _pkZ2;

    private volatile bool _enabled = true;
    private volatile bool _limiterEnabled = true;
    private volatile float _boostDb = 6.0f;
    private volatile float _cutoffHz = 85.0f;
    private volatile float _preampLinear = 1.0f;
    private volatile float _outputGain = 1.0f;
    private readonly object _coeffLock = new();

    public WaveFormat WaveFormat => _source.WaveFormat;

    public BiquadBassBoost(ISampleProvider source)
    {
        _source = source;
        _channels = source.WaveFormat.Channels;
        _sampleRate = source.WaveFormat.SampleRate;

        _lsZ1 = new float[_channels];
        _lsZ2 = new float[_channels];
        _pkZ1 = new float[_channels];
        _pkZ2 = new float[_channels];

        RecalculateCoefficients();
    }

    public void UpdateParameters(bool enabled, float boostDb, float cutoffHz, bool limiterEnabled, float outputGain = 1.0f)
    {
        _enabled = enabled;
        _boostDb = Math.Clamp(boostDb, 0f, 30f);
        _cutoffHz = Math.Clamp(cutoffHz, 40f, 180f);
        _limiterEnabled = limiterEnabled;
        _outputGain = Math.Clamp(outputGain, 0f, 1.5f);
        RecalculateCoefficients();
    }

    public void ResetState()
    {
        lock (_coeffLock)
        {
            Array.Clear(_lsZ1);
            Array.Clear(_lsZ2);
            Array.Clear(_pkZ1);
            Array.Clear(_pkZ2);
        }
    }

    private void RecalculateCoefficients()
    {
        double fs = _sampleRate;
        double boost = _boostDb;
        double fc = Math.Clamp(_cutoffHz, 40.0, Math.Min(180.0, fs * 0.4));

        // 1. Low-shelf biquad (Audio EQ Cookbook, S = 0.85 for tight musical slope)
        double a = Math.Pow(10.0, boost / 40.0);
        double w0 = 2.0 * Math.PI * fc / fs;
        double cosW0 = Math.Cos(w0);
        double sinW0 = Math.Sin(w0);
        double alpha = sinW0 / 2.0 * Math.Sqrt((a + 1.0 / a) * (1.0 / 0.85 - 1.0) + 2.0);
        double twoSqrtAAlpha = 2.0 * Math.Sqrt(a) * alpha;

        double b0 = a * ((a + 1.0) - (a - 1.0) * cosW0 + twoSqrtAAlpha);
        double b1 = 2.0 * a * ((a - 1.0) - (a + 1.0) * cosW0);
        double b2 = a * ((a + 1.0) - (a - 1.0) * cosW0 - twoSqrtAAlpha);
        double a0 = (a + 1.0) + (a - 1.0) * cosW0 + twoSqrtAAlpha;
        double a1 = -2.0 * ((a - 1.0) + (a + 1.0) * cosW0);
        double a2 = (a + 1.0) + (a - 1.0) * cosW0 - twoSqrtAAlpha;

        // 2. Physical sub-punch peaking filter around 0.64 * cutoff
        double pkGain = Math.Min(9.0, boost * 0.28);
        double pkFc = Math.Clamp(fc * 0.64, 34.0, 95.0);
        double pkA = Math.Pow(10.0, pkGain / 40.0);
        double pkW0 = 2.0 * Math.PI * pkFc / fs;
        double pkCos = Math.Cos(pkW0);
        double pkAlpha = Math.Sin(pkW0) / (2.0 * 1.05);

        double pb0 = 1.0 + pkAlpha * pkA;
        double pb1 = -2.0 * pkCos;
        double pb2 = 1.0 - pkAlpha * pkA;
        double pa0 = 1.0 + pkAlpha / pkA;
        double pa1 = -2.0 * pkCos;
        double pa2 = 1.0 - pkAlpha / pkA;

        // Restrained preamp trim when limiter is on so bass hits hard without crushing mids
        double preampDb = _limiterEnabled ? -Math.Min(6.5, boost * 0.24) : 0.0;
        float preampLin = (float)Math.Pow(10.0, preampDb / 20.0);

        lock (_coeffLock)
        {
            _lsB0 = (float)(b0 / a0);
            _lsB1 = (float)(b1 / a0);
            _lsB2 = (float)(b2 / a0);
            _lsA1 = (float)(a1 / a0);
            _lsA2 = (float)(a2 / a0);

            _pkB0 = (float)(pb0 / pa0);
            _pkB1 = (float)(pb1 / pa0);
            _pkB2 = (float)(pb2 / pa0);
            _pkA1 = (float)(pa1 / pa0);
            _pkA2 = (float)(pa2 / pa0);

            _preampLinear = preampLin;
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int read = _source.Read(buffer, offset, count);
        if (read == 0) return 0;

        bool enabled = _enabled;
        bool limiter = _limiterEnabled;
        float outGain = _outputGain;
        float boost = _boostDb;

        if (!enabled || boost <= 0.05f)
        {
            if (Math.Abs(outGain - 1.0f) > 0.001f)
            {
                for (int i = 0; i < read; i++)
                {
                    buffer[offset + i] *= outGain;
                }
            }
            return read;
        }

        float lsB0, lsB1, lsB2, lsA1, lsA2;
        float pkB0, pkB1, pkB2, pkA1, pkA2;
        float preamp;

        lock (_coeffLock)
        {
            lsB0 = _lsB0; lsB1 = _lsB1; lsB2 = _lsB2; lsA1 = _lsA1; lsA2 = _lsA2;
            pkB0 = _pkB0; pkB1 = _pkB1; pkB2 = _pkB2; pkA1 = _pkA1; pkA2 = _pkA2;
            preamp = _preampLinear;
        }

        for (int i = 0; i < read; i++)
        {
            int ch = i % _channels;
            float x = buffer[offset + i] * preamp;

            // Low-shelf biquad (Direct Form II Transposed)
            float y = lsB0 * x + _lsZ1[ch];
            _lsZ1[ch] = lsB1 * x - lsA1 * y + _lsZ2[ch];
            _lsZ2[ch] = lsB2 * x - lsA2 * y;

            // Sub-punch peaking filter
            float y2 = pkB0 * y + _pkZ1[ch];
            _pkZ1[ch] = pkB1 * y - pkA1 * y2 + _pkZ2[ch];
            _pkZ2[ch] = pkB2 * y - pkA2 * y2;

            float sample = y2 * outGain;

            if (limiter)
            {
                // Clean soft-knee saturation above 0.82 to preserve punch without harsh clipping
                float absS = MathF.Abs(sample);
                if (absS > 0.82f)
                {
                    float sign = MathF.Sign(sample);
                    float excess = (absS - 0.82f) / 0.18f;
                    sample = sign * (0.82f + 0.175f * MathF.Tanh(excess));
                }
            }
            else
            {
                sample = Math.Clamp(sample, -1.0f, 1.0f);
            }

            buffer[offset + i] = sample;
        }

        return read;
    }
}
