using NAudio.Wave;

namespace SubGain.Audio;

/// <summary>
/// Generates a clean, musical low-frequency acoustic reference groove (deep kick + warm sub notes)
/// so the user can immediately audition bass boost adjustments on their headphones or speakers.
/// </summary>
public sealed class BassTestSignalProvider : ISampleProvider
{
    private const int SampleRate = 48000;
    private const double Bpm = 108.0;
    private static readonly double[] BassNotesHz = { 49.00, 49.00, 43.65, 55.00 }; // G1, G1, F1, A1

    private long _sampleIndex;
    private double _subPhase;
    private double _kickPhase;
    private double _harmPhase;

    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 2);

    public int Read(float[] buffer, int offset, int count)
    {
        double samplesPerBeat = SampleRate * 60.0 / Bpm;
        int frames = count / 2;

        for (int f = 0; f < frames; f++)
        {
            double beatPos = (_sampleIndex % (long)(samplesPerBeat * 4)) / samplesPerBeat;
            int beatIndex = (int)Math.Floor(beatPos) % 4;
            double beatFrac = beatPos - Math.Floor(beatPos);

            // 1. Punchy 808-style kick transient on every beat
            double kickEnv = Math.Exp(-beatFrac * 9.5);
            double kickFreq = 44.0 + 95.0 * Math.Exp(-beatFrac * 28.0);
            _kickPhase += 2.0 * Math.PI * kickFreq / SampleRate;
            if (_kickPhase > 2.0 * Math.PI) _kickPhase -= 2.0 * Math.PI;
            double kick = Math.Sin(_kickPhase) * kickEnv * 0.42;

            // 2. Warm sustained sub-bass tone with gentle attack/release
            double noteHz = BassNotesHz[beatIndex];
            double attack = Math.Min(1.0, beatFrac / 0.035);
            double release = beatFrac > 0.78 ? Math.Max(0.0, (1.0 - beatFrac) / 0.22) : 1.0;
            double subEnv = attack * release;

            _subPhase += 2.0 * Math.PI * noteHz / SampleRate;
            if (_subPhase > 2.0 * Math.PI) _subPhase -= 2.0 * Math.PI;
            double sub = Math.Sin(_subPhase) * subEnv * 0.26;

            // 3. Soft upper harmonic reference (220-330 Hz) so mids stay audible for comparison
            double harmHz = noteHz * 4.0;
            _harmPhase += 2.0 * Math.PI * harmHz / SampleRate;
            if (_harmPhase > 2.0 * Math.PI) _harmPhase -= 2.0 * Math.PI;
            double harmEnv = Math.Exp(-beatFrac * 4.5);
            double harm = Math.Sin(_harmPhase) * harmEnv * 0.07;

            float sample = (float)(kick + sub + harm);
            buffer[offset + f * 2] = sample;
            buffer[offset + f * 2 + 1] = sample;

            _sampleIndex++;
        }

        return count;
    }
}
