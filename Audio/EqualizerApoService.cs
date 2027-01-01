using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using Microsoft.Win32;

namespace SubGain.Audio;

public sealed record ApoStatus(
    bool Installed,
    bool Writable,
    bool DeviceHooked,
    string? ConfigDirectory,
    string? ConfiguratorPath,
    string Message
);

/// <summary>
/// Manages real-time zero-latency system-wide bass boost through Equalizer APO:
/// detects installation, verifies whether APO is actually attached to the selected Windows audio endpoint,
/// writes real-time bass boost filters, and provides a 1-click official installer download/launch.
/// </summary>
public sealed class EqualizerApoService
{
    private const string IncludeFileName = "subgain_bass.txt";
    private const string IncludeLine = $"Include: {IncludeFileName}";
    private const string ApoClsid = "{EACD2258-FCAC-4FF4-B36D-419E924A6D79}";
    private const string OfficialDownloadUrl = "https://sourceforge.net/projects/equalizerapo/files/latest/download";

    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = true };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(3) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Wget/1.21");
        return client;
    }

    public ApoStatus Detect(string? activeDeviceId, string? activeDeviceName)
    {
        string? configDir = FindConfigDirectory();
        if (string.IsNullOrEmpty(configDir) || !Directory.Exists(configDir))
        {
            return new ApoStatus(
                Installed: false,
                Writable: false,
                DeviceHooked: false,
                ConfigDirectory: null,
                ConfiguratorPath: null,
                Message: "Для системного басс-буста на весь Windows нужен бесплатный драйвер Equalizer APO."
            );
        }

        string? installDir = Directory.GetParent(configDir)?.FullName;
        string? configurator = installDir != null ? Path.Combine(installDir, "Configurator.exe") : null;
        if (configurator != null && !File.Exists(configurator))
        {
            configurator = null;
        }

        bool writable = CanWriteToDirectory(configDir);
        bool hooked = IsApoAttachedToDevice(activeDeviceId);

        if (!writable)
        {
            return new ApoStatus(
                Installed: true,
                Writable: false,
                DeviceHooked: hooked,
                ConfigDirectory: configDir,
                ConfiguratorPath: configurator,
                Message: "Equalizer APO найден, но нет прав записи в папку config. Запустите SubGain от имени администратора."
            );
        }

        if (!hooked)
        {
            string target = string.IsNullOrWhiteSpace(activeDeviceName) ? "ваши наушники" : $"«{activeDeviceName}»";
            return new ApoStatus(
                Installed: true,
                Writable: true,
                DeviceHooked: false,
                ConfigDirectory: configDir,
                ConfiguratorPath: configurator,
                Message: $"Equalizer APO установлен, но не подключён к {target}. Откройте Configurator, отметьте это устройство и перезапустите звук."
            );
        }

        return new ApoStatus(
            Installed: true,
            Writable: true,
            DeviceHooked: true,
            ConfigDirectory: configDir,
            ConfiguratorPath: configurator,
            Message: "Системный басс-буст активен на выбранном устройстве."
        );
    }

    public (bool Success, string Message) Apply(
        bool enabled,
        float boostDb,
        float cutoffHz,
        bool limiterEnabled,
        string? activeDeviceId,
        string? activeDeviceName)
    {
        var status = Detect(activeDeviceId, activeDeviceName);
        if (!status.Installed || string.IsNullOrEmpty(status.ConfigDirectory))
        {
            return (false, status.Message);
        }

        if (!status.Writable)
        {
            return (false, status.Message);
        }

        try
        {
            string mainConfig = Path.Combine(status.ConfigDirectory, "config.txt");
            string subConfig = Path.Combine(status.ConfigDirectory, IncludeFileName);

            EnsureIncludeLine(mainConfig);

            var inv = CultureInfo.InvariantCulture;
            string content;
            if (!enabled || boostDb <= 0.05f)
            {
                content = "# SubGain — байпас\nPreamp: 0 dB\n";
            }
            else
            {
                float clampedBoost = Math.Clamp(boostDb, 0f, 30f);
                float clampedCutoff = Math.Clamp(cutoffHz, 40f, 180f);
                // Restrained preamp compensation so bass slams hard without burying mids
                float preampDb = limiterEnabled ? -Math.Min(6.5f, clampedBoost * 0.24f) : 0f;
                float subFreq = Math.Clamp(clampedCutoff * 0.64f, 34f, 95f);
                float subGain = Math.Min(9.0f, clampedBoost * 0.28f);

                content = string.Join('\n',
                    "# Auto-generated by SubGain",
                    string.Format(inv, "Preamp: {0:F1} dB", preampDb),
                    string.Format(inv, "Filter: ON LSC Fc {0:F0} Hz Gain {1:F1} dB Q 0.71", clampedCutoff, clampedBoost),
                    string.Format(inv, "Filter: ON PK Fc {0:F0} Hz Gain {1:F1} dB Q 1.05", subFreq, subGain),
                    ""
                );
            }

            File.WriteAllText(subConfig, content);
            return (true, "Системный басс-буст обновлён");
        }
        catch (Exception ex)
        {
            return (false, $"Ошибка записи конфига APO: {ex.Message}");
        }
    }

    public async Task<(bool Success, string Message)> DownloadAndLaunchInstallerAsync(Action<int, string> onProgress)
    {
        try
        {
            onProgress(5, "Подключение к SourceForge...");
            string tempPath = Path.Combine(Path.GetTempPath(), "EqualizerAPO-x64-Setup.exe");

            using var response = await Http.GetAsync(OfficialDownloadUrl, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();

            long totalBytes = response.Content.Headers.ContentLength ?? -1L;
            await using var stream = await response.Content.ReadAsStreamAsync();
            await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                byte[] buffer = new byte[81920];
                long downloaded = 0;
                int lastPct = 5;
                int read;

                while ((read = await stream.ReadAsync(buffer)) > 0)
                {
                    await fs.WriteAsync(buffer.AsMemory(0, read));
                    downloaded += read;
                    if (totalBytes > 0)
                    {
                        int pct = Math.Clamp((int)(downloaded * 100 / totalBytes), 5, 99);
                        if (pct >= lastPct + 3 || pct == 99)
                        {
                            lastPct = pct;
                            onProgress(pct, $"Скачивание Equalizer APO… {pct}%");
                        }
                    }
                    else
                    {
                        onProgress(50, $"Скачивание Equalizer APO… {downloaded / 1024} КБ");
                    }
                }
            }

            onProgress(100, "Запуск установщика Equalizer APO…");
            Process.Start(new ProcessStartInfo(tempPath)
            {
                UseShellExecute = true,
                Verb = "runas"
            });

            return (true, "Установщик запущен. Отметьте ваши наушники в окне Configurator и завершите установку.");
        }
        catch (Exception ex)
        {
            return (false, $"Не удалось скачать или запустить установщик: {ex.Message}");
        }
    }

    public (bool Success, string Message) LaunchConfigurator(string? activeDeviceId, string? activeDeviceName)
    {
        var status = Detect(activeDeviceId, activeDeviceName);
        if (string.IsNullOrEmpty(status.ConfiguratorPath) || !File.Exists(status.ConfiguratorPath))
        {
            return (false, "Configurator.exe не найден.");
        }

        try
        {
            Process.Start(new ProcessStartInfo(status.ConfiguratorPath)
            {
                UseShellExecute = true,
                Verb = "runas"
            });
            return (true, "Configurator открыт.");
        }
        catch (Exception ex)
        {
            return (false, $"Не удалось открыть Configurator: {ex.Message}");
        }
    }

    public (bool Success, string Message) RestartWindowsAudioService()
    {
        try
        {
            Process.Start(new ProcessStartInfo("cmd.exe", "/c net stop Audiosrv /y && net start Audiosrv")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            });
            return (true, "Перезапуск службы Windows Audio запущен…");
        }
        catch (Exception ex)
        {
            return (false, $"Не удалось перезапустить службу звука: {ex.Message}");
        }
    }

    private static bool IsApoAttachedToDevice(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return false;

        // Device ID format: {0.0.0.00000000}.{GUID}
        int dot = deviceId.LastIndexOf('.');
        string guidPart = dot >= 0 ? deviceId[(dot + 1)..] : deviceId;
        if (string.IsNullOrWhiteSpace(guidPart)) return false;

        try
        {
            string regPath = $@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render\{guidPart}\FxProperties";
            using var key = Registry.LocalMachine.OpenSubKey(regPath);
            if (key == null) return false;

            foreach (string valueName in key.GetValueNames())
            {
                object? val = key.GetValue(valueName);
                if (val is string s && s.Contains(ApoClsid, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                if (val is string[] arr && arr.Any(x => x.Contains(ApoClsid, StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
        }
        catch
        {
            return false;
        }

        return false;
    }

    private static void EnsureIncludeLine(string mainConfigPath)
    {
        if (!File.Exists(mainConfigPath))
        {
            File.WriteAllText(mainConfigPath, IncludeLine + Environment.NewLine);
            return;
        }

        string existing = File.ReadAllText(mainConfigPath);
        if (existing.Contains(IncludeFileName, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        string separator = existing.EndsWith('\n') || existing.Length == 0 ? "" : Environment.NewLine;
        File.AppendAllText(mainConfigPath, $"{separator}{IncludeLine}{Environment.NewLine}");
    }

    private static string? FindConfigDirectory()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\EqualizerAPO");
            if (key?.GetValue("ConfigPath") is string regPath && Directory.Exists(regPath))
            {
                return regPath;
            }
        }
        catch
        {
            // Ignore registry read failure and fall back to standard locations
        }

        string[] candidates =
        {
            @"C:\Program Files\EqualizerAPO\config",
            @"C:\Program Files (x86)\EqualizerAPO\config"
        };

        foreach (string dir in candidates)
        {
            if (Directory.Exists(dir))
            {
                return dir;
            }
        }

        return null;
    }

    private static bool CanWriteToDirectory(string dir)
    {
        try
        {
            string probe = Path.Combine(dir, ".subgain_write_probe");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
