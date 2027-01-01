using System.Diagnostics;
using System.IO;
using NAudio.CoreAudioApi;
using NAudio.Dsp;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace SubGain.Audio;

public sealed record AudioDeviceInfo(string Id, string Name, bool IsDefault);

public sealed record EngineStateSnapshot(
    bool Enabled,
    float BoostDb,
    float CutoffHz,
    bool LimiterEnabled,
    int VolumePercent,
    bool Muted,
    string Theme,
    string ActiveDeviceId,
    string ActiveDeviceName,
    List<AudioDeviceInfo> Devices,
    ApoStatus Apo,
    bool RoutingActive,
    string? RoutingSourceId,
    string? RoutingError,
    bool TestTonePlaying,
    bool FilePlaying,
    string? PlayingFileName,
    string? PlaybackError
);

public sealed record SpectrumFrame(
    float[] Bands,
    float BassRms,
    float FullRms,
    bool Clipping
);

/// <summary>
/// Coordinates Windows Core Audio volume, real-time WASAPI loopback FFT metering,
/// Equalizer APO live synchronization, WASAPI DSP routing, and local bass audition playback.
/// </summary>
public sealed class AudioEngine : IDisposable
{
    private const int FftSize = 4096;
    private const int FftLog2 = 12;
    private const int BandCount = 32;

    private readonly MMDeviceEnumerator _enumerator = new();
    private readonly EqualizerApoService _apo = new();
    private readonly AppSettings _settings;
    private readonly object _stateLock = new();

    private MMDevice? _activeDevice;
    private WasapiLoopbackCapture? _meterCapture;
    private readonly float[] _fftRing = new float[FftSize];
    private int _fftRingPos;
    private readonly Complex[] _fftBuffer = new Complex[FftSize];
    private readonly float[] _hannWindow = new float[FftSize];
    private readonly float[] _smoothedBands = new float[BandCount];
    private readonly Stopwatch _meterWatch = Stopwatch.StartNew();
    private int _meterSampleRate = 48000;
    private bool _sentSilenceFrame;

    // Live WASAPI routing (Loopback Source -> BiquadBassBoost -> Selected Output)
    private WasapiLoopbackCapture? _routingCapture;
    private BufferedWaveProvider? _routingBuffer;
    private BiquadBassBoost? _routingDsp;
    private WasapiOut? _routingOut;
    private string? _routingSourceId;
    private string? _routingError;

    // Direct audition playback (Bass Test Groove or Local Audio File -> BiquadBassBoost -> Selected Output)
    private IWavePlayer? _auditionOut;
    private AudioFileReader? _auditionFileReader;
    private BiquadBassBoost? _auditionDsp;
    private bool _testTonePlaying;
    private bool _filePlaying;
    private string? _playingFileName;
    private string? _playbackError;

    private bool _suppressVolumeEvent;
    private bool _disposed;

    public event Action<EngineStateSnapshot>? StateChanged;
    public event Action<SpectrumFrame>? SpectrumUpdated;

    public AudioEngine()
    {
        for (int i = 0; i < FftSize; i++)
        {
            _hannWindow[i] = 0.5f * (1.0f - MathF.Cos(2.0f * MathF.PI * i / (FftSize - 1)));
        }

        _settings = AppSettings.Load();
        SelectDevice(_settings.SelectedDeviceId, emitState: false);
        SyncApoSilent();
    }

    public EngineStateSnapshot GetSnapshot()
    {
        lock (_stateLock)
        {
            var devices = EnumerateRenderDevices();
            int vol = 50;
            bool muted = false;
            string devId = _activeDevice?.ID ?? string.Empty;
            string devName = _activeDevice?.FriendlyName ?? "Устройство не найдено";

            if (_activeDevice != null)
            {
                try
                {
                    vol = (int)Math.Round(_activeDevice.AudioEndpointVolume.MasterVolumeLevelScalar * 100f);
                    muted = _activeDevice.AudioEndpointVolume.Mute;
                }
                catch
                {
                    // Device may have been unplugged
                }
            }

            return new EngineStateSnapshot(
                Enabled: _settings.Enabled,
                BoostDb: _settings.BoostDb,
                CutoffHz: _settings.CutoffHz,
                LimiterEnabled: _settings.LimiterEnabled,
                VolumePercent: vol,
                Muted: muted,
                Theme: _settings.Theme,
                ActiveDeviceId: devId,
                ActiveDeviceName: devName,
                Devices: devices,
                Apo: _apo.Detect(devId, devName),
                RoutingActive: _routingOut != null,
                RoutingSourceId: _routingSourceId ?? _settings.LoopbackSourceDeviceId,
                RoutingError: _routingError,
                TestTonePlaying: _testTonePlaying,
                FilePlaying: _filePlaying,
                PlayingFileName: _playingFileName,
                PlaybackError: _playbackError
            );
        }
    }

    public void SetBoostParameters(bool? enabled = null, float? boostDb = null, float? cutoffHz = null, bool? limiterEnabled = null)
    {
        lock (_stateLock)
        {
            if (enabled.HasValue) _settings.Enabled = enabled.Value;
            if (boostDb.HasValue) _settings.BoostDb = Math.Clamp(MathF.Round(boostDb.Value * 2f) / 2f, 0f, 30f);
            if (cutoffHz.HasValue) _settings.CutoffHz = Math.Clamp(MathF.Round(cutoffHz.Value), 40f, 180f);
            if (limiterEnabled.HasValue) _settings.LimiterEnabled = limiterEnabled.Value;

            _routingDsp?.UpdateParameters(_settings.Enabled, _settings.BoostDb, _settings.CutoffHz, _settings.LimiterEnabled);
            _auditionDsp?.UpdateParameters(_settings.Enabled, _settings.BoostDb, _settings.CutoffHz, _settings.LimiterEnabled);
            SyncApoSilent();
            _settings.Save();
        }
        EmitState();
    }

    public void SetTheme(string theme)
    {
        lock (_stateLock)
        {
            _settings.Theme = theme == "light" ? "light" : "dark";
            _settings.Save();
        }
        EmitState();
    }

    public void SetVolume(int percent)
    {
        float scalar = Math.Clamp(percent, 0, 100) / 100f;
        lock (_stateLock)
        {
            if (_activeDevice != null)
            {
                try
                {
                    _suppressVolumeEvent = true;
                    _activeDevice.AudioEndpointVolume.MasterVolumeLevelScalar = scalar;
                    if (scalar > 0.005f && _activeDevice.AudioEndpointVolume.Mute)
                    {
                        _activeDevice.AudioEndpointVolume.Mute = false;
                    }
                }
                catch
                {
                    // Ignore transient endpoint errors
                }
                finally
                {
                    _suppressVolumeEvent = false;
                }
            }
        }
        EmitState();
    }

    public void ToggleMute()
    {
        lock (_stateLock)
        {
            if (_activeDevice != null)
            {
                try
                {
                    _suppressVolumeEvent = true;
                    _activeDevice.AudioEndpointVolume.Mute = !_activeDevice.AudioEndpointVolume.Mute;
                }
                catch
                {
                    // Ignore transient endpoint errors
                }
                finally
                {
                    _suppressVolumeEvent = false;
                }
            }
        }
        EmitState();
    }

    public void SelectDevice(string? deviceId, bool emitState = true)
    {
        lock (_stateLock)
        {
            bool wasTest = _testTonePlaying;
            StopAuditionInternal();
            StopRoutingInternal();
            StopMeterInternal();

            if (_activeDevice != null)
            {
                try
                {
                    _activeDevice.AudioEndpointVolume.OnVolumeNotification -= OnSystemVolumeNotification;
                }
                catch
                {
                    // Ignore
                }
                _activeDevice.Dispose();
                _activeDevice = null;
            }

            MMDevice? chosen = null;
            if (!string.IsNullOrWhiteSpace(deviceId))
            {
                try
                {
                    var candidate = _enumerator.GetDevice(deviceId);
                    if (candidate.State == DeviceState.Active && candidate.DataFlow == DataFlow.Render)
                    {
                        chosen = candidate;
                    }
                    else
                    {
                        candidate.Dispose();
                    }
                }
                catch
                {
                    // Fallback to default endpoint
                }
            }

            if (chosen == null)
            {
                try
                {
                    chosen = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                }
                catch
                {
                    var all = _enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
                    if (all.Count > 0) chosen = all[0];
                }
            }

            _activeDevice = chosen;
            if (_activeDevice != null)
            {
                _settings.SelectedDeviceId = _activeDevice.ID;
                _settings.Save();
                try
                {
                    _activeDevice.AudioEndpointVolume.OnVolumeNotification += OnSystemVolumeNotification;
                }
                catch
                {
                    // Ignore if endpoint does not support volume notifications
                }
                StartMeterInternal(_activeDevice);
            }

            if (wasTest)
            {
                StartTestToneInternal();
            }
        }

        if (emitState) EmitState();
    }

    public void RefreshDevicesAndApo()
    {
        lock (_stateLock)
        {
            SyncApoSilent();
        }
        EmitState();
    }

    public void ToggleTestTone()
    {
        lock (_stateLock)
        {
            if (_testTonePlaying)
            {
                StopAuditionInternal();
            }
            else
            {
                StartTestToneInternal();
            }
        }
        EmitState();
    }

    public void PlayAudioFile(string filePath)
    {
        lock (_stateLock)
        {
            StopAuditionInternal();
            _playbackError = null;

            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                _playbackError = "Файл не найден.";
            }
            else if (_activeDevice == null)
            {
                _playbackError = "Нет активного аудиоустройства вывода.";
            }
            else
            {
                try
                {
                    var reader = new AudioFileReader(filePath);
                    var dsp = new BiquadBassBoost(reader);
                    dsp.UpdateParameters(_settings.Enabled, _settings.BoostDb, _settings.CutoffHz, _settings.LimiterEnabled);

                    IWavePlayer player;
                    try
                    {
                        var wasapi = new WasapiOut(_activeDevice, AudioClientShareMode.Shared, useEventSync: true, latency: 50);
                        wasapi.Init(dsp);
                        player = wasapi;
                    }
                    catch
                    {
                        // Fallback to WaveOutEvent if sample rate requires OS resampler
                        var waveOut = new WaveOutEvent { DesiredLatency = 80 };
                        waveOut.Init(dsp);
                        player = waveOut;
                    }

                    player.PlaybackStopped += (_, _) =>
                    {
                        lock (_stateLock)
                        {
                            if (_auditionOut == player)
                            {
                                _filePlaying = false;
                                _playingFileName = null;
                            }
                        }
                        EmitState();
                    };

                    _auditionFileReader = reader;
                    _auditionDsp = dsp;
                    _auditionOut = player;
                    _filePlaying = true;
                    _testTonePlaying = false;
                    _playingFileName = Path.GetFileName(filePath);

                    player.Play();
                }
                catch (Exception ex)
                {
                    StopAuditionInternal();
                    _playbackError = $"Не удалось воспроизвести файл: {ex.Message}";
                }
            }
        }
        EmitState();
    }

    public void StopAudition()
    {
        lock (_stateLock)
        {
            StopAuditionInternal();
        }
        EmitState();
    }

    public void ToggleWasapiRouting(string? sourceDeviceId)
    {
        lock (_stateLock)
        {
            _routingError = null;
            if (_routingOut != null)
            {
                StopRoutingInternal();
                EmitState();
                return;
            }

            if (_activeDevice == null)
            {
                _routingError = "Не выбрано устройство вывода.";
                EmitState();
                return;
            }

            if (string.IsNullOrWhiteSpace(sourceDeviceId))
            {
                _routingError = "Выберите виртуальное или дополнительное устройство-источник.";
                EmitState();
                return;
            }

            if (string.Equals(sourceDeviceId, _activeDevice.ID, StringComparison.OrdinalIgnoreCase))
            {
                _routingError = "Источник и вывод не могут совпадать (возникнет акустическая петля).";
                EmitState();
                return;
            }

            try
            {
                using var sourceDev = _enumerator.GetDevice(sourceDeviceId);
                var capture = new WasapiLoopbackCapture(sourceDev);
                var buffer = new BufferedWaveProvider(capture.WaveFormat)
                {
                    DiscardOnBufferOverflow = true,
                    BufferDuration = TimeSpan.FromMilliseconds(160)
                };

                capture.DataAvailable += (_, e) =>
                {
                    if (e.BytesRecorded > 0)
                    {
                        buffer.AddSamples(e.Buffer, 0, e.BytesRecorded);
                    }
                };

                ISampleProvider sampleSource = buffer.ToSampleProvider();
                var dsp = new BiquadBassBoost(sampleSource);
                dsp.UpdateParameters(_settings.Enabled, _settings.BoostDb, _settings.CutoffHz, _settings.LimiterEnabled);

                var output = new WasapiOut(_activeDevice, AudioClientShareMode.Shared, useEventSync: true, latency: 35);
                output.Init(dsp);

                capture.StartRecording();
                output.Play();

                _routingCapture = capture;
                _routingBuffer = buffer;
                _routingDsp = dsp;
                _routingOut = output;
                _routingSourceId = sourceDeviceId;
                _settings.LoopbackSourceDeviceId = sourceDeviceId;
                _settings.Save();
            }
            catch (Exception ex)
            {
                StopRoutingInternal();
                _routingError = $"Ошибка маршрутизации WASAPI: {ex.Message}";
            }
        }
        EmitState();
    }

    private void StartTestToneInternal()
    {
        StopAuditionInternal();
        _playbackError = null;
        if (_activeDevice == null)
        {
            _playbackError = "Нет активного аудиоустройства вывода.";
            return;
        }

        try
        {
            var synth = new BassTestSignalProvider();
            var dsp = new BiquadBassBoost(synth);
            dsp.UpdateParameters(_settings.Enabled, _settings.BoostDb, _settings.CutoffHz, _settings.LimiterEnabled);

            IWavePlayer player;
            try
            {
                var wasapi = new WasapiOut(_activeDevice, AudioClientShareMode.Shared, useEventSync: true, latency: 40);
                wasapi.Init(dsp);
                player = wasapi;
            }
            catch
            {
                var waveOut = new WaveOutEvent { DesiredLatency = 70 };
                waveOut.Init(dsp);
                player = waveOut;
            }

            _auditionDsp = dsp;
            _auditionOut = player;
            _testTonePlaying = true;
            _filePlaying = false;
            _playingFileName = null;
            player.Play();
        }
        catch (Exception ex)
        {
            StopAuditionInternal();
            _playbackError = $"Не удалось запустить тест баса: {ex.Message}";
        }
    }

    private void StopAuditionInternal()
    {
        _testTonePlaying = false;
        _filePlaying = false;
        _playingFileName = null;

        try { _auditionOut?.Stop(); } catch { }
        try { _auditionOut?.Dispose(); } catch { }
        try { _auditionFileReader?.Dispose(); } catch { }

        _auditionOut = null;
        _auditionFileReader = null;
        _auditionDsp = null;
    }

    private void StopRoutingInternal()
    {
        try { _routingCapture?.StopRecording(); } catch { }
        try { _routingCapture?.Dispose(); } catch { }
        try { _routingOut?.Stop(); } catch { }
        try { _routingOut?.Dispose(); } catch { }

        _routingCapture = null;
        _routingBuffer = null;
        _routingDsp = null;
        _routingOut = null;
    }

    private void StartMeterInternal(MMDevice device)
    {
        try
        {
            var capture = new WasapiLoopbackCapture(device);
            _meterSampleRate = capture.WaveFormat.SampleRate;
            int channels = capture.WaveFormat.Channels;

            capture.DataAvailable += (_, e) => ProcessMeterSamples(e.Buffer, e.BytesRecorded, channels);
            capture.StartRecording();
            _meterCapture = capture;
        }
        catch
        {
            // Metering is non-critical if device denies loopback
        }
    }

    private void StopMeterInternal()
    {
        if (_meterCapture != null)
        {
            try { _meterCapture.StopRecording(); } catch { }
            try { _meterCapture.Dispose(); } catch { }
            _meterCapture = null;
        }
    }

    private void ProcessMeterSamples(byte[] buffer, int bytesRecorded, int channels)
    {
        if (_disposed || bytesRecorded < 4 || channels <= 0) return;

        int floatCount = bytesRecorded / 4;
        int frames = floatCount / channels;
        double sumSq = 0;
        float peak = 0;

        for (int f = 0; f < frames; f++)
        {
            float mono = 0;
            for (int c = 0; c < channels; c++)
            {
                float s = BitConverter.ToSingle(buffer, (f * channels + c) * 4);
                mono += s;
                float a = MathF.Abs(s);
                if (a > peak) peak = a;
            }
            mono /= channels;
            sumSq += mono * mono;

            _fftRing[_fftRingPos] = mono;
            _fftRingPos = (_fftRingPos + 1) % FftSize;
        }

        if (_meterWatch.ElapsedMilliseconds < 33) return;
        _meterWatch.Restart();

        float fullRms = frames > 0 ? MathF.Sqrt((float)(sumSq / frames)) : 0f;
        bool isSilent = fullRms < 0.0005f;

        if (isSilent)
        {
            bool anyEnergy = false;
            for (int b = 0; b < BandCount; b++)
            {
                _smoothedBands[b] *= 0.65f;
                if (_smoothedBands[b] < 0.005f) _smoothedBands[b] = 0f;
                else anyEnergy = true;
            }

            if (!anyEnergy && _sentSilenceFrame) return;
            _sentSilenceFrame = !anyEnergy;

            SpectrumUpdated?.Invoke(new SpectrumFrame(
                Bands: (float[])_smoothedBands.Clone(),
                BassRms: 0f,
                FullRms: 0f,
                Clipping: false
            ));
            return;
        }

        _sentSilenceFrame = false;

        // Prepare Hann-windowed FFT frame
        int start = _fftRingPos;
        for (int i = 0; i < FftSize; i++)
        {
            float sample = _fftRing[(start + i) % FftSize] * _hannWindow[i];
            _fftBuffer[i].X = sample;
            _fftBuffer[i].Y = 0f;
        }

        FastFourierTransform.FFT(true, FftLog2, _fftBuffer);

        // Map 20 Hz .. 400 Hz onto 32 logarithmic bands
        double minF = 20.0;
        double maxF = 400.0;
        double binHz = (double)_meterSampleRate / FftSize;
        float bassAccum = 0f;
        int bassBands = 0;

        for (int b = 0; b < BandCount; b++)
        {
            double f0 = minF * Math.Pow(maxF / minF, (double)b / BandCount);
            double f1 = minF * Math.Pow(maxF / minF, (double)(b + 1) / BandCount);
            int k0 = Math.Max(1, (int)Math.Floor(f0 / binHz));
            int k1 = Math.Min(FftSize / 2 - 1, Math.Max(k0, (int)Math.Ceiling(f1 / binHz)));

            float maxMag = 0f;
            for (int k = k0; k <= k1; k++)
            {
                float re = _fftBuffer[k].X;
                float im = _fftBuffer[k].Y;
                float mag = MathF.Sqrt(re * re + im * im) * 2.0f;
                if (mag > maxMag) maxMag = mag;
            }

            // Convert magnitude to perceptually useful 0..1 bar height (-54 dB .. 0 dB)
            float db = 20f * MathF.Log10(MathF.Max(maxMag, 1e-6f));
            float norm = Math.Clamp((db + 54f) / 50f, 0f, 1f);

            // Fast attack, smooth decay
            _smoothedBands[b] = norm > _smoothedBands[b]
                ? _smoothedBands[b] * 0.35f + norm * 0.65f
                : _smoothedBands[b] * 0.78f + norm * 0.22f;

            if (f0 <= 125.0)
            {
                bassAccum += _smoothedBands[b];
                bassBands++;
            }
        }

        float bassRms = bassBands > 0 ? bassAccum / bassBands : 0f;
        SpectrumUpdated?.Invoke(new SpectrumFrame(
            Bands: (float[])_smoothedBands.Clone(),
            BassRms: Math.Clamp(bassRms, 0f, 1f),
            FullRms: Math.Clamp(fullRms * 2.5f, 0f, 1f),
            Clipping: peak >= 0.985f
        ));
    }

    private void OnSystemVolumeNotification(AudioVolumeNotificationData data)
    {
        if (_suppressVolumeEvent || _disposed) return;
        EmitState();
    }

    private List<AudioDeviceInfo> EnumerateRenderDevices()
    {
        var list = new List<AudioDeviceInfo>();
        string? defaultId = null;
        try
        {
            using var def = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            defaultId = def.ID;
        }
        catch { }

        try
        {
            var collection = _enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            foreach (var dev in collection)
            {
                list.Add(new AudioDeviceInfo(dev.ID, dev.FriendlyName, dev.ID == defaultId));
                dev.Dispose();
            }
        }
        catch { }

        return list;
    }

    public Task<(bool Success, string Message)> InstallApoAsync(Action<int, string> onProgress)
        => _apo.DownloadAndLaunchInstallerAsync(onProgress);

    public (bool Success, string Message) LaunchApoConfigurator()
    {
        string? devId;
        string? devName;
        lock (_stateLock)
        {
            devId = _activeDevice?.ID;
            devName = _activeDevice?.FriendlyName;
        }
        return _apo.LaunchConfigurator(devId, devName);
    }

    public (bool Success, string Message) RestartWindowsAudio()
        => _apo.RestartWindowsAudioService();

    private void SyncApoSilent()
    {
        string? devId = _activeDevice?.ID;
        string? devName = _activeDevice?.FriendlyName;
        var status = _apo.Detect(devId, devName);
        if (status.Installed && status.Writable)
        {
            _apo.Apply(_settings.Enabled, _settings.BoostDb, _settings.CutoffHz, _settings.LimiterEnabled, devId, devName);
        }
    }

    private void EmitState()
    {
        if (_disposed) return;
        StateChanged?.Invoke(GetSnapshot());
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        lock (_stateLock)
        {
            StopAuditionInternal();
            StopRoutingInternal();
            StopMeterInternal();

            if (_activeDevice != null)
            {
                try
                {
                    _activeDevice.AudioEndpointVolume.OnVolumeNotification -= OnSystemVolumeNotification;
                }
                catch { }
                _activeDevice.Dispose();
                _activeDevice = null;
            }
        }

        _enumerator.Dispose();
    }
}
