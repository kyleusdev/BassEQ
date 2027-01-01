using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;
using BassEQ.Audio;
using Forms = System.Windows.Forms;

namespace BassEQ;

public partial class MainWindow : Window
{
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_ROUND = 2;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private readonly AudioEngine _audio = new();
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private Forms.NotifyIcon? _trayIcon;
    private System.Windows.Threading.DispatcherTimer? _apoPollTimer;
    private bool _webViewReady;
    private bool _isExiting;
    private bool _installingApo;

    public MainWindow()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Closing += OnClosing;
        SourceInitialized += OnSourceInitialized;
        SetupTrayIcon();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        int pref = DWMWCP_ROUND;
        _ = DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(int));
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _audio.StateChanged += snapshot => PostToWeb("state", snapshot);
        _audio.SpectrumUpdated += frame => PostToWeb("spectrum", frame);

        string userDataFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BassEQ",
            "WebView2"
        );
        Directory.CreateDirectory(userDataFolder);

        var env = await CoreWebView2Environment.CreateAsync(null, userDataFolder);
        await WebView.EnsureCoreWebView2Async(env);

        var core = WebView.CoreWebView2;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsZoomControlEnabled = true;

        string uiFolder = Path.Combine(AppContext.BaseDirectory, "ui");
        core.SetVirtualHostNameToFolderMapping(
            "basseq.local",
            uiFolder,
            CoreWebView2HostResourceAccessKind.Allow
        );

        core.WebMessageReceived += OnWebMessageReceived;
        core.NavigationCompleted += (_, _) =>
        {
            _webViewReady = true;
            PostToWeb("state", _audio.GetSnapshot());
            StartApoWatchIfNeeded();
        };

        core.Navigate("https://basseq.local/index.html");
    }

    private void StartApoWatchIfNeeded()
    {
        var snap = _audio.GetSnapshot();
        if (snap.Apo.Installed && snap.Apo.Writable && snap.Apo.DeviceHooked) return;

        if (_apoPollTimer == null)
        {
            _apoPollTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(2.5)
            };
            _apoPollTimer.Tick += (_, _) =>
            {
                var current = _audio.GetSnapshot();
                if (current.Apo.Installed && current.Apo.Writable && current.Apo.DeviceHooked)
                {
                    _audio.RefreshDevicesAndApo();
                    _apoPollTimer?.Stop();
                }
                else
                {
                    PostToWeb("state", current);
                }
            };
        }
        _apoPollTimer.Start();
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            string? action = root.TryGetProperty("action", out var a) ? a.GetString() : null;
            if (string.IsNullOrEmpty(action)) return;

            switch (action)
            {
                case "getState":
                    PostToWeb("state", _audio.GetSnapshot());
                    break;

                case "setBoost":
                    float boost = root.GetProperty("value").GetSingle();
                    _audio.SetBoostParameters(boostDb: boost);
                    break;

                case "setCutoff":
                    float cutoff = root.GetProperty("value").GetSingle();
                    _audio.SetBoostParameters(cutoffHz: cutoff);
                    break;

                case "setEnabled":
                    bool enabled = root.GetProperty("value").GetBoolean();
                    _audio.SetBoostParameters(enabled: enabled);
                    break;

                case "setLimiter":
                    bool limiter = root.GetProperty("value").GetBoolean();
                    _audio.SetBoostParameters(limiterEnabled: limiter);
                    break;

                case "applyPreset":
                    float pBoost = root.GetProperty("boostDb").GetSingle();
                    float pCutoff = root.GetProperty("cutoffHz").GetSingle();
                    bool pEnabled = pBoost > 0.05f;
                    _audio.SetBoostParameters(enabled: pEnabled, boostDb: pBoost, cutoffHz: pCutoff);
                    break;

                case "setVolume":
                    int vol = root.GetProperty("value").GetInt32();
                    _audio.SetVolume(vol);
                    break;

                case "toggleMute":
                    _audio.ToggleMute();
                    break;

                case "selectDevice":
                    string? devId = root.GetProperty("deviceId").GetString();
                    _audio.SelectDevice(devId);
                    break;

                case "toggleRouting":
                    string? srcId = root.TryGetProperty("sourceDeviceId", out var sProp) ? sProp.GetString() : null;
                    _audio.ToggleWasapiRouting(srcId);
                    break;

                case "toggleTestTone":
                    _audio.ToggleTestTone();
                    break;

                case "pickAudioFile":
                    Dispatcher.Invoke(OpenAudioFileDialog);
                    break;

                case "stopAudition":
                    _audio.StopAudition();
                    break;

                case "refreshSystem":
                    _audio.RefreshDevicesAndApo();
                    break;

                case "installApo":
                    if (_installingApo) break;
                    _installingApo = true;
                    StartApoWatchIfNeeded();
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            var res = await _audio.InstallApoAsync((pct, text) =>
                            {
                                PostToWeb("apoProgress", new { percent = pct, text, done = false, error = false });
                            });
                            PostToWeb("apoProgress", new { percent = res.Success ? 100 : 0, text = res.Message, done = true, error = !res.Success });
                            _audio.RefreshDevicesAndApo();
                        }
                        finally
                        {
                            _installingApo = false;
                        }
                    });
                    break;

                case "openConfigurator":
                    {
                        StartApoWatchIfNeeded();
                        var res = _audio.LaunchApoConfigurator();
                        PostToWeb("apoProgress", new { percent = 100, text = res.Message, done = true, error = !res.Success });
                    }
                    break;

                case "restartAudio":
                    {
                        StartApoWatchIfNeeded();
                        var res = _audio.RestartWindowsAudio();
                        PostToWeb("apoProgress", new { percent = 100, text = res.Message, done = true, error = !res.Success });
                        _ = Task.Run(async () =>
                        {
                            await Task.Delay(3500);
                            _audio.SelectDevice(null);
                            _audio.RefreshDevicesAndApo();
                        });
                    }
                    break;

                case "openApoDownload":
                    Process.Start(new ProcessStartInfo("https://sourceforge.net/projects/equalizerapo/") { UseShellExecute = true });
                    break;

                case "setTheme":
                    string theme = root.GetProperty("value").GetString() ?? "dark";
                    _audio.SetTheme(theme);
                    Dispatcher.Invoke(() =>
                    {
                        var bg = theme == "light" ? Color.FromArgb(244, 243, 239) : Color.FromArgb(17, 18, 20);
                        WebView.DefaultBackgroundColor = bg;
                        Background = new System.Windows.Media.SolidColorBrush(
                            System.Windows.Media.Color.FromRgb(bg.R, bg.G, bg.B)
                        );
                    });
                    break;

                case "dragWindow":
                    Dispatcher.Invoke(() =>
                    {
                        try { DragMove(); } catch { }
                    });
                    break;

                case "minimizeToTray":
                    Dispatcher.Invoke(() => Hide());
                    break;

                case "minimizeWindow":
                    Dispatcher.Invoke(() => WindowState = WindowState.Minimized);
                    break;

                case "closeApp":
                    Dispatcher.Invoke(ExitApplication);
                    break;
            }
        }
        catch
        {
            // Ignore malformed messages
        }
    }

    private void OpenAudioFileDialog()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Выберите аудиофайл для проверки баса",
            Filter = "Аудиофайлы|*.mp3;*.wav;*.flac;*.m4a;*.aac;*.ogg|Все файлы|*.*"
        };

        if (dialog.ShowDialog(this) == true)
        {
            _audio.PlayAudioFile(dialog.FileName);
        }
    }

    private void PostToWeb(string type, object payload)
    {
        if (!_webViewReady || _isExiting) return;

        string json = JsonSerializer.Serialize(new { type, payload }, _jsonOptions);
        Dispatcher.BeginInvoke(() =>
        {
            try
            {
                WebView.CoreWebView2?.PostWebMessageAsJson(json);
            }
            catch
            {
                // Window closing
            }
        });
    }

    private void SetupTrayIcon()
    {
        _trayIcon = new Forms.NotifyIcon
        {
            Text = "BassEQ — Басс-буст эквалайзер",
            Icon = CreateHardwareTrayIcon(),
            Visible = true
        };

        _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(ShowFromTray);

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Открыть BassEQ", null, (_, _) => Dispatcher.Invoke(ShowFromTray));
        menu.Items.Add("Вкл / Выкл бас", null, (_, _) =>
        {
            var snap = _audio.GetSnapshot();
            _audio.SetBoostParameters(enabled: !snap.Enabled);
        });
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Выход", null, (_, _) => Dispatcher.Invoke(ExitApplication));
        _trayIcon.ContextMenuStrip = menu;
    }

    private void ShowFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private static System.Drawing.Icon CreateHardwareTrayIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        using var bgBrush = new SolidBrush(Color.FromArgb(20, 21, 24));
        g.FillEllipse(bgBrush, 1, 1, 30, 30);

        using var ringPen = new Pen(Color.FromArgb(229, 77, 46), 3.0f);
        g.DrawArc(ringPen, 6, 6, 20, 20, 140, 260);

        using var dotBrush = new SolidBrush(Color.FromArgb(240, 241, 243));
        g.FillEllipse(dotBrush, 13, 13, 6, 6);

        IntPtr hIcon = bmp.GetHicon();
        return System.Drawing.Icon.FromHandle(hIcon);
    }

    private void ExitApplication()
    {
        _isExiting = true;
        Close();
        System.Windows.Application.Current.Shutdown();
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_isExiting)
        {
            _isExiting = true;
        }
        _apoPollTimer?.Stop();
        _audio.Dispose();
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
    }
}
