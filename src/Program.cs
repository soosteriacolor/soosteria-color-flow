using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;

namespace SoosteriaColorFlow
{
    internal static class Program
    {
        private const string MutexName = @"Global\SOOSTERIA_ColorFlow_v1_SingleInstance";
        internal const string PipeName = "SOOSTERIA_ColorFlow_v1_IPC";

        [STAThread]
        static void Main()
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);

            using var mutex = new Mutex(true, MutexName, out bool isNewInstance);
            if (!isNewInstance)
            {
                try
                {
                    using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
                    client.Connect(400);
                    byte[] msg = Encoding.UTF8.GetBytes("OPEN_SETTINGS");
                    client.Write(msg, 0, msg.Length);
                }
                catch { }
                return;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new ColorFlowAppContext());
        }

        internal static string LoadEmbeddedHtmlWithRole(string role)
        {
            var asm = Assembly.GetExecutingAssembly();
            using Stream? stream = asm.GetManifestResourceStream("SoosteriaColorFlow.wallpaper.html");
            if (stream == null)
                throw new FileNotFoundException("Встроенный ресурс wallpaper.html не найден.");
            using var reader = new StreamReader(stream, Encoding.UTF8);
            string html = reader.ReadToEnd();
            string inject = $"<head>\n  <script>window.__SOOSTERIA_HOST_ROLE__ = '{role}';</script>";
            return html.Replace("<head>", inject, StringComparison.OrdinalIgnoreCase);
        }

        internal static Rectangle GetPhysicalVirtualScreen()
        {
            int x = NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN);
            int y = NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN);
            int w = Math.Max(1, NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN));
            int h = Math.Max(1, NativeMethods.GetSystemMetrics(NativeMethods.SM_CYVIRTUALSCREEN));
            return new Rectangle(x, y, w, h);
        }
    }

    internal sealed class ColorFlowAppContext : ApplicationContext
    {
        private readonly WallpaperHostForm _wallpaperForm;
        private readonly SettingsMenuForm _settingsForm;
        private readonly NotifyIcon _trayIcon;
        private readonly System.Windows.Forms.Timer _monitorTimer;
        private readonly System.Windows.Forms.Timer _cursorTimer;
        private readonly CancellationTokenSource _ipcCts = new();
        private readonly Task<CoreWebView2Environment> _sharedEnvTask;

        private long _lastMoveSentTick;
        private int _lastCursorX = int.MinValue;
        private int _lastCursorY = int.MinValue;
        private bool _wasLeftDown;

        private bool _manualPaused;
        private bool _autoPaused;
        private bool _showDesktopOrb = true;
        private bool _isExiting;

        private ToolStripMenuItem _menuToggleSettings = null!;
        private ToolStripMenuItem _menuToggleOrb = null!;
        private ToolStripMenuItem _menuPause = null!;
        private ToolStripMenuItem _menuAutostart = null!;
        private readonly Dictionary<string, ToolStripMenuItem> _presetItems = new();

        private static readonly (string Id, string Title)[] Presets =
        {
            ("signature",  "SOOSTERIA Signature"),
            ("setaprint",  "Setaprint 1:1"),
            ("cyber",      "Кибер-неон"),
            ("apple_mesh", "Apple Mesh"),
            ("gold",       "Жидкое золото"),
            ("ocean",      "Глубокий океан"),
            ("swiss",      "Swiss Grid"),
            ("zen",        "Дзен-поле")
        };

        private const string RunRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string AppRegistryName = "SOOSTERIA_ColorFlow";

        public ColorFlowAppContext()
        {
            string appDataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SOOSTERIA", "ColorFlow");
            Directory.CreateDirectory(appDataDir);

            _sharedEnvTask = CoreWebView2Environment.CreateAsync(null, appDataDir);

            // 1. Окно живых обоев — ВСЕГДА закреплено строго за ярлыками рабочего стола
            _wallpaperForm = new WallpaperHostForm(_sharedEnvTask);
            _wallpaperForm.TelemetryReceived += json => _settingsForm?.SendMessageJson(json);
            _wallpaperForm.ActivePresetReported += presetId => UpdateTrayPresetCheck(presetId);
            _wallpaperForm.SavePngRequested += HandleSavePng;
            _wallpaperForm.WallpaperReady += () =>
            {
                SyncInitialOrbAnchor();
            };
            _wallpaperForm.Show();
            _wallpaperForm.DockBehindDesktopIcons();

            // 2. Компактное плавающее окно меню настроек (374px)
            _settingsForm = new SettingsMenuForm(_sharedEnvTask);
            _settingsForm.ForwardToWallpaper += json => _wallpaperForm.SendMessageJson(json);
            _settingsForm.ActivePresetChanged += presetId => UpdateTrayPresetCheck(presetId);
            _settingsForm.HideRequested += () => SetSettingsVisible(false);

            Icon trayIco = Icon.ExtractAssociatedIcon(Environment.ProcessPath ?? Application.ExecutablePath)
                           ?? SystemIcons.Application;

            _trayIcon = new NotifyIcon
            {
                Icon = trayIco,
                Text = "SOOSTERIA Color Flow 1.0 · www.soosteria.pro",
                Visible = true,
                ContextMenuStrip = BuildTrayMenu()
            };
            _trayIcon.DoubleClick += (_, _) => SetSettingsVisible(!_settingsForm.Visible);

            StartIpcServer(_ipcCts.Token);

            SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
            SystemEvents.SessionSwitch += OnSessionSwitch;

            // Основной 60 Гц трекер курсора (GetCursorPos): никогда не сбрасывается Windows,
            // работает при любом DPI и при любых настройках значков рабочего стола
            _cursorTimer = new System.Windows.Forms.Timer { Interval = 16 };
            _cursorTimer.Tick += (_, _) => PollDesktopCursor();
            _cursorTimer.Start();

            _monitorTimer = new System.Windows.Forms.Timer { Interval = 750 };
            _monitorTimer.Tick += (_, _) => CheckFullscreenAutoPause();
            _monitorTimer.Start();
        }

        private ContextMenuStrip BuildTrayMenu()
        {
            var menu = new ContextMenuStrip();

            menu.Items.Add(new ToolStripMenuItem("SOOSTERIA Color Flow 1.0") { Enabled = false });
            menu.Items.Add(new ToolStripSeparator());

            _menuToggleSettings = new ToolStripMenuItem("Открыть меню настроек", null, (_, _) => SetSettingsVisible(!_settingsForm.Visible));
            menu.Items.Add(_menuToggleSettings);

            var presetsMenu = new ToolStripMenuItem("Пресеты");
            foreach (var (id, title) in Presets)
            {
                string presetId = id;
                var item = new ToolStripMenuItem(title, null, (_, _) => ApplyPresetFromTray(presetId))
                {
                    Checked = presetId == "cyber"
                };
                _presetItems[presetId] = item;
                presetsMenu.DropDownItems.Add(item);
            }
            menu.Items.Add(presetsMenu);

            _menuToggleOrb = new ToolStripMenuItem("Кнопка меню на рабочем столе", null, (_, _) =>
            {
                _showDesktopOrb = !_showDesktopOrb;
                _menuToggleOrb.Checked = _showDesktopOrb;
                if (!_settingsForm.Visible)
                {
                    _wallpaperForm.SendMessageJson($"{{\"type\":\"setOrbVisible\",\"visible\":{(_showDesktopOrb ? "true" : "false")}}}");
                }
            })
            {
                Checked = _showDesktopOrb
            };
            menu.Items.Add(_menuToggleOrb);

            menu.Items.Add(new ToolStripMenuItem("Сделать всплеск краски", null, (_, _) =>
            {
                _wallpaperForm.SendMessageJson("{\"type\":\"splash\",\"x\":0.5,\"y\":0.5}");
            }));

            _menuPause = new ToolStripMenuItem("Пауза", null, (_, _) =>
            {
                _manualPaused = !_manualPaused;
                _menuPause.Checked = _manualPaused;
                UpdateEffectivePause();
            });
            menu.Items.Add(_menuPause);

            menu.Items.Add(new ToolStripSeparator());

            _menuAutostart = new ToolStripMenuItem("Запускать вместе с Windows", null, (_, _) =>
            {
                bool target = !IsAutostartEnabled();
                SetAutostart(target);
                _menuAutostart.Checked = target;
            })
            {
                Checked = IsAutostartEnabled()
            };
            menu.Items.Add(_menuAutostart);

            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("Выход", null, (_, _) => ExitCleanly()));

            return menu;
        }

        private void ApplyPresetFromTray(string presetId)
        {
            UpdateTrayPresetCheck(presetId);
            string json = $"{{\"type\":\"selectPreset\",\"id\":\"{presetId}\"}}";
            _wallpaperForm.SendMessageJson(json);
            _settingsForm.SendMessageJson(json, forceWhenHidden: true);
        }

        private void UpdateTrayPresetCheck(string? presetId)
        {
            foreach (var kv in _presetItems)
            {
                kv.Value.Checked = !string.IsNullOrEmpty(presetId) && kv.Key == presetId;
            }
        }

        private void SyncInitialOrbAnchor()
        {
            var vs = Program.GetPhysicalVirtualScreen();
            var wa = Screen.PrimaryScreen?.WorkingArea ?? vs;
            double normRight = (wa.Right - 22 - vs.Left) / (double)Math.Max(1, vs.Width);
            double normTop = (wa.Top + 22 - vs.Top) / (double)Math.Max(1, vs.Height);
            string anchorJson = string.Format(CultureInfo.InvariantCulture,
                "{{\"type\":\"setOrbAnchor\",\"normRight\":{0:F5},\"normTop\":{1:F5}}}", normRight, normTop);
            _wallpaperForm.SendMessageJson(anchorJson);
            _wallpaperForm.SendMessageJson($"{{\"type\":\"setOrbVisible\",\"visible\":{(_showDesktopOrb && !_settingsForm.Visible ? "true" : "false")}}}");
        }

        private void SetSettingsVisible(bool visible)
        {
            if (_isExiting) return;

            if (visible)
            {
                _wallpaperForm.SendMessageJson("{\"type\":\"setOrbVisible\",\"visible\":false}");
                _wallpaperForm.SendMessageJson("{\"type\":\"setTelemetry\",\"enabled\":true}");
                _settingsForm.ShowMenuPanel();
                _menuToggleSettings.Text = "Свернуть меню настроек";
            }
            else
            {
                var vs = Program.GetPhysicalVirtualScreen();
                double normRight = (_settingsForm.Right - vs.Left) / (double)Math.Max(1, vs.Width);
                double normTop = (_settingsForm.Top - vs.Top) / (double)Math.Max(1, vs.Height);

                _settingsForm.Hide();
                _wallpaperForm.SendMessageJson("{\"type\":\"setTelemetry\",\"enabled\":false}");

                string anchorJson = string.Format(CultureInfo.InvariantCulture,
                    "{{\"type\":\"setOrbAnchor\",\"normRight\":{0:F5},\"normTop\":{1:F5}}}", normRight, normTop);
                _wallpaperForm.SendMessageJson(anchorJson);
                _wallpaperForm.SendMessageJson($"{{\"type\":\"setOrbVisible\",\"visible\":{(_showDesktopOrb ? "true" : "false")}}}");
                _menuToggleSettings.Text = "Открыть меню настроек";
            }
        }

        private void HandleSavePng(string dataUrl)
        {
            try
            {
                int comma = dataUrl.IndexOf(',');
                if (comma < 0) return;
                byte[] bytes = Convert.FromBase64String(dataUrl.Substring(comma + 1));

                using var dlg = new SaveFileDialog
                {
                    Title = "Сохранить кадр SOOSTERIA Color Flow",
                    Filter = "PNG Image (*.png)|*.png",
                    FileName = $"SOOSTERIA-ColorFlow-{DateTime.Now:yyyyMMdd-HHmmss}.png",
                    InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
                };

                if (dlg.ShowDialog(_settingsForm.Visible ? _settingsForm : null) == DialogResult.OK)
                {
                    File.WriteAllBytes(dlg.FileName, bytes);
                    _settingsForm.SendMessageJson("{\"type\":\"toast\",\"text\":\"Изображение сохранено в PNG\"}");
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show("Не удалось сохранить PNG:\n" + ex.Message, "SOOSTERIA Color Flow 1.0",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void StartIpcServer(CancellationToken token)
        {
            Task.Run(async () =>
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        using var server = new NamedPipeServerStream(
                            Program.PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                        await server.WaitForConnectionAsync(token);
                        using var reader = new StreamReader(server, Encoding.UTF8);
                        string cmd = await reader.ReadToEndAsync(token);
                        if (cmd.Contains("OPEN_SETTINGS") && !_wallpaperForm.IsDisposed)
                        {
                            _wallpaperForm.BeginInvoke(() => SetSettingsVisible(true));
                        }
                    }
                    catch (OperationCanceledException) { break; }
                    catch { await Task.Delay(250, token); }
                }
            }, token);
        }

        private bool TryMapScreenPointToWallpaper(int screenX, int screenY, out double nx, out double nyTop, out double nyWebgl)
        {
            Rectangle bounds;
            if (!_wallpaperForm.IsDisposed && NativeMethods.GetWindowRect(_wallpaperForm.Handle, out var r)
                && (r.Right - r.Left) > 100 && (r.Bottom - r.Top) > 100)
            {
                bounds = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
            }
            else
            {
                bounds = Program.GetPhysicalVirtualScreen();
            }

            nx = (screenX - bounds.Left) / (double)Math.Max(1, bounds.Width);
            nyTop = (screenY - bounds.Top) / (double)Math.Max(1, bounds.Height);
            nyWebgl = 1.0 - nyTop;
            return nx >= 0.0 && nx <= 1.0 && nyTop >= 0.0 && nyTop <= 1.0;
        }

        private void PollDesktopCursor()
        {
            if (_isExiting || _manualPaused || _autoPaused) return;
            if (!NativeMethods.GetCursorPos(out var pt)) return;

            bool isLeftDown = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_LBUTTON) & 0x8000) != 0;
            bool leftJustPressed = isLeftDown && !_wasLeftDown;
            _wasLeftDown = isLeftDown;

            if (_settingsForm.Visible && _settingsForm.Bounds.Contains(pt.x, pt.y))
            {
                return;
            }

            bool moved = pt.x != _lastCursorX || pt.y != _lastCursorY;
            if (!moved && !leftJustPressed) return;

            if (!TryMapScreenPointToWallpaper(pt.x, pt.y, out double nx, out double nyTop, out double nyWebgl))
            {
                return;
            }

            if (moved)
            {
                long now = Environment.TickCount64;
                if (now - _lastMoveSentTick >= 15)
                {
                    _lastMoveSentTick = now;
                    _lastCursorX = pt.x;
                    _lastCursorY = pt.y;
                    string json = string.Format(CultureInfo.InvariantCulture,
                        "{{\"type\":\"move\",\"x\":{0:F4},\"y\":{1:F4},\"down\":{2}}}",
                        nx, nyWebgl, isLeftDown ? "true" : "false");
                    _wallpaperForm.SendMessageJson(json);
                }
            }

            if (leftJustPressed && IsCursorOverDesktop(pt))
            {
                _lastCursorX = pt.x;
                _lastCursorY = pt.y;
                if (!_settingsForm.Visible && _showDesktopOrb && _wallpaperForm.HitTestOrbNorm(nx, nyTop))
                {
                    SetSettingsVisible(true);
                }
                else
                {
                    string json = string.Format(CultureInfo.InvariantCulture,
                        "{{\"type\":\"splash\",\"x\":{0:F4},\"y\":{1:F4}}}", nx, nyWebgl);
                    _wallpaperForm.SendMessageJson(json);
                }
            }
        }

        private bool IsCursorOverDesktop(NativeMethods.POINT pt)
        {
            IntPtr hwnd = NativeMethods.WindowFromPoint(pt);
            if (hwnd == IntPtr.Zero) return false;

            if (hwnd == _wallpaperForm.Handle || NativeMethods.IsChild(_wallpaperForm.Handle, hwnd))
                return true;

            var sb = new StringBuilder(64);
            NativeMethods.GetClassName(hwnd, sb, sb.Capacity);
            string cls = sb.ToString();
            return cls == "SysListView32"
                || cls == "SHELLDLL_DefView"
                || cls == "WorkerW"
                || cls == "Progman"
                || cls == "DirectUIHWND";
        }

        private void CheckFullscreenAutoPause()
        {
            bool shouldPause = IsForegroundFullscreen();
            if (shouldPause != _autoPaused)
            {
                _autoPaused = shouldPause;
                UpdateEffectivePause();
            }
        }

        private void UpdateEffectivePause()
        {
            bool paused = _manualPaused || _autoPaused;
            string json = $"{{\"type\":\"pause\",\"value\":{(paused ? "true" : "false")}}}";
            _wallpaperForm.SendMessageJson(json);
            _settingsForm.SendMessageJson(json);
        }

        private static bool IsForegroundFullscreen()
        {
            IntPtr fg = NativeMethods.GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;

            // Никогда не ставим на паузу из-за собственных окон приложения
            NativeMethods.GetWindowThreadProcessId(fg, out uint pid);
            if (pid == (uint)Environment.ProcessId) return false;

            var sb = new StringBuilder(64);
            NativeMethods.GetClassName(fg, sb, sb.Capacity);
            string cls = sb.ToString();
            if (cls == "Progman"
                || cls == "WorkerW"
                || cls == "Shell_TrayWnd"
                || cls == "Shell_SecondaryTrayWnd"
                || cls == "NotifyIconOverflowWindow"
                || cls == "Windows.UI.Core.CoreWindow"
                || cls == "XamlExplorerHostIslandWindow"
                || cls == "TopLevelWindowForOverflowXamlIsland")
            {
                return false;
            }

            if (!NativeMethods.GetWindowRect(fg, out var rect)) return false;
            var screen = Screen.FromHandle(fg).Bounds;
            return rect.Left <= screen.Left && rect.Top <= screen.Top &&
                   rect.Right >= screen.Right && rect.Bottom >= screen.Bottom;
        }

        private void OnDisplayChanged(object? sender, EventArgs e)
        {
            if (!_wallpaperForm.IsDisposed)
            {
                _wallpaperForm.BeginInvoke(() =>
                {
                    _wallpaperForm.DockBehindDesktopIcons();
                    SyncInitialOrbAnchor();
                });
            }
        }

        private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            if (e.Reason == SessionSwitchReason.SessionLock)
            {
                _autoPaused = true;
                UpdateEffectivePause();
            }
            else if (e.Reason == SessionSwitchReason.SessionUnlock)
            {
                _autoPaused = false;
                UpdateEffectivePause();
                _wallpaperForm.DockBehindDesktopIcons();
            }
        }

        private static bool IsAutostartEnabled()
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, false);
            return key?.GetValue(AppRegistryName) != null;
        }

        private static void SetAutostart(bool enable)
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, true);
            if (key == null) return;
            if (enable)
            {
                string exePath = Environment.ProcessPath ?? Application.ExecutablePath;
                key.SetValue(AppRegistryName, $"\"{exePath}\"");
            }
            else
            {
                key.DeleteValue(AppRegistryName, false);
            }
        }

        private void ExitCleanly()
        {
            _isExiting = true;
            _ipcCts.Cancel();
            _cursorTimer.Stop();
            _monitorTimer.Stop();
            SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
            SystemEvents.SessionSwitch -= OnSessionSwitch;

            _trayIcon.Visible = false;
            _trayIcon.Dispose();

            _settingsForm.AllowRealClose = true;
            _settingsForm.Close();
            _wallpaperForm.Close();

            NativeMethods.SystemParametersInfo(NativeMethods.SPI_SETDESKWALLPAPER, 0, null, NativeMethods.SPIF_SENDCHANGE);
            Application.Exit();
        }
    }

    // =========================================================================
    // ОКНО 1: ЖИВЫЕ ОБОИ (ВСЕГДА ПОЗАДИ ЯРЛЫКОВ РАБОЧЕГО СТОЛА)
    // =========================================================================
    internal sealed class WallpaperHostForm : Form
    {
        private readonly WebView2 _webView;
        private readonly Task<CoreWebView2Environment> _envTask;
        private bool _webReady;
        private RectangleF _orbNorm = RectangleF.Empty;

        public event Action<string>? TelemetryReceived;
        public event Action<string?>? ActivePresetReported;
        public event Action<string>? SavePngRequested;
        public event Action? WallpaperReady;

        public WallpaperHostForm(Task<CoreWebView2Environment> envTask)
        {
            _envTask = envTask;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Bounds = Program.GetPhysicalVirtualScreen();
            BackColor = Color.FromArgb(7, 7, 12);

            _webView = new WebView2
            {
                Dock = DockStyle.Fill,
                DefaultBackgroundColor = BackColor
            };
            Controls.Add(_webView);

            Load += async (_, _) => await InitWebViewAsync();
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE;
                return cp;
            }
        }

        public bool HitTestOrbNorm(double nx, double nyTop)
        {
            if (_orbNorm.IsEmpty) return false;
            const float padX = 0.008f;
            const float padY = 0.012f;
            return nx >= _orbNorm.Left - padX && nx <= _orbNorm.Right + padX &&
                   nyTop >= _orbNorm.Top - padY && nyTop <= _orbNorm.Bottom + padY;
        }

        private async Task InitWebViewAsync()
        {
            try
            {
                var env = await _envTask;
                await _webView.EnsureCoreWebView2Async(env);

                var s = _webView.CoreWebView2.Settings;
                s.AreDefaultContextMenusEnabled = false;
                s.AreDevToolsEnabled = false;
                s.IsZoomControlEnabled = false;
                s.IsStatusBarEnabled = false;

                _webView.CoreWebView2.WebMessageReceived += (_, e) =>
                {
                    try
                    {
                        string raw = e.TryGetWebMessageAsString();
                        using var doc = JsonDocument.Parse(raw);
                        if (!doc.RootElement.TryGetProperty("type", out var tp)) return;
                        string? t = tp.GetString();
                        if (t == "orbRectNorm")
                        {
                            float l = (float)doc.RootElement.GetProperty("left").GetDouble();
                            float top = (float)doc.RootElement.GetProperty("top").GetDouble();
                            float r = (float)doc.RootElement.GetProperty("right").GetDouble();
                            float b = (float)doc.RootElement.GetProperty("bottom").GetDouble();
                            _orbNorm = RectangleF.FromLTRB(l, top, r, b);
                        }
                        else if (t == "telemetry")
                        {
                            TelemetryReceived?.Invoke(raw);
                        }
                        else if (t == "activePreset")
                        {
                            string? presetId = doc.RootElement.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
                            BeginInvoke(() => ActivePresetReported?.Invoke(presetId));
                        }
                        else if (t == "savePng")
                        {
                            string? dataUrl = doc.RootElement.GetProperty("dataUrl").GetString();
                            if (!string.IsNullOrEmpty(dataUrl))
                                BeginInvoke(() => SavePngRequested?.Invoke(dataUrl));
                        }
                    }
                    catch { }
                };

                _webView.NavigationCompleted += (_, args) =>
                {
                    if (args.IsSuccess)
                    {
                        _webReady = true;
                        WallpaperReady?.Invoke();
                    }
                };

                _webView.NavigateToString(Program.LoadEmbeddedHtmlWithRole("wallpaper"));
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    "Не удалось запустить WebView2 Runtime:\n" + ex.Message,
                    "SOOSTERIA Color Flow 1.0",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
        }

        public void DockBehindDesktopIcons()
        {
            TopMost = false;
            var vs = Program.GetPhysicalVirtualScreen();

            IntPtr progman = NativeMethods.FindWindow("Progman", null);
            if (progman == IntPtr.Zero) return;

            NativeMethods.SendMessageTimeout(progman, 0x052C, new IntPtr(0xD), new IntPtr(1), 0, 1000, out _);
            NativeMethods.SendMessageTimeout(progman, 0x052C, IntPtr.Zero, IntPtr.Zero, 0, 1000, out _);

            IntPtr defView = FindShellDefView(progman);
            IntPtr host = defView != IntPtr.Zero ? NativeMethods.GetParent(defView) : IntPtr.Zero;
            IntPtr workerW = (host != IntPtr.Zero && host != progman)
                ? NativeMethods.FindWindowEx(IntPtr.Zero, host, "WorkerW", null)
                : IntPtr.Zero;

            IntPtr targetParent = (host == progman && defView != IntPtr.Zero)
                ? progman
                : (workerW != IntPtr.Zero ? workerW : progman);

            int targetW = vs.Width;
            int targetH = vs.Height;
            if (NativeMethods.GetClientRect(targetParent, out var pRect))
            {
                int cw = pRect.Right - pRect.Left;
                int ch = pRect.Bottom - pRect.Top;
                if (cw > 100 && ch > 100)
                {
                    targetW = cw;
                    targetH = ch;
                }
            }

            int exStyle = NativeMethods.GetWindowLong(Handle, NativeMethods.GWL_EXSTYLE);
            exStyle &= ~NativeMethods.WS_EX_TOPMOST;
            exStyle |= NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE;
            NativeMethods.SetWindowLong(Handle, NativeMethods.GWL_EXSTYLE, exStyle);

            int style = NativeMethods.GetWindowLong(Handle, NativeMethods.GWL_STYLE);
            style = (style & ~NativeMethods.WS_POPUP) | NativeMethods.WS_CHILD;
            NativeMethods.SetWindowLong(Handle, NativeMethods.GWL_STYLE, style);

            NativeMethods.SetParent(Handle, targetParent);

            if (targetParent == progman && defView != IntPtr.Zero)
            {
                NativeMethods.SetWindowPos(Handle, defView, 0, 0, targetW, targetH,
                    NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_FRAMECHANGED | NativeMethods.SWP_SHOWWINDOW);
            }
            else
            {
                NativeMethods.SetWindowPos(Handle, IntPtr.Zero, 0, 0, targetW, targetH,
                    NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_FRAMECHANGED | NativeMethods.SWP_SHOWWINDOW);
            }
        }

        private static IntPtr FindShellDefView(IntPtr progman)
        {
            IntPtr defView = NativeMethods.FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (defView != IntPtr.Zero) return defView;

            IntPtr found = IntPtr.Zero;
            NativeMethods.EnumWindows((hwnd, _) =>
            {
                IntPtr child = NativeMethods.FindWindowEx(hwnd, IntPtr.Zero, "SHELLDLL_DefView", null);
                if (child != IntPtr.Zero) { found = child; return false; }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        public void SendMessageJson(string json)
        {
            if (!_webReady || IsDisposed || _webView.CoreWebView2 == null) return;
            try
            {
                _webView.CoreWebView2.PostWebMessageAsString(json);
            }
            catch { }
        }
    }

    // =========================================================================
    // ОКНО 2: КОМПАКТНОЕ ПЛАВАЮЩЕЕ МЕНЮ НАСТРОЕК (НЕ ПЕРЕКРЫВАЕТ ЯРЛЫКИ И ПУСК)
    // =========================================================================
    internal sealed class SettingsMenuForm : Form
    {
        private readonly WebView2 _webView;
        private readonly Task<CoreWebView2Environment> _envTask;
        private bool _webReady;
        private bool _initialized;
        private bool _positionedOnce;

        public bool AllowRealClose { get; set; }
        public event Action<string>? ForwardToWallpaper;
        public event Action<string?>? ActivePresetChanged;
        public event Action? HideRequested;

        public SettingsMenuForm(Task<CoreWebView2Environment> envTask)
        {
            _envTask = envTask;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = false;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.FromArgb(22, 22, 28);
            DoubleBuffered = true;

            _webView = new WebView2
            {
                Dock = DockStyle.Fill,
                DefaultBackgroundColor = BackColor
            };
            Controls.Add(_webView);

            SizeChanged += (_, _) => ApplyRoundedRegion();
            FormClosing += (_, e) =>
            {
                if (!AllowRealClose)
                {
                    e.Cancel = true;
                    HideRequested?.Invoke();
                }
            };
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= NativeMethods.WS_EX_TOOLWINDOW;
                return cp;
            }
        }

        public void ShowMenuPanel()
        {
            if (!_positionedOnce)
            {
                var wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1040);
                float dpiScale = DeviceDpi / 96.0f;
                int w = (int)Math.Round(374 * dpiScale);
                int maxH = Math.Max(420, wa.Height - (int)Math.Round(44 * dpiScale));
                int h = Math.Min((int)Math.Round(780 * dpiScale), maxH);
                int margin = (int)Math.Round(22 * dpiScale);

                Size = new Size(w, h);
                Location = new Point(wa.Right - w - margin, wa.Top + margin);
                _positionedOnce = true;
            }

            ApplyRoundedRegion();
            Show();
            Activate();
            NativeMethods.SetForegroundWindow(Handle);
            _webView.Focus();

            if (!_initialized)
            {
                _initialized = true;
                _ = InitWebViewAsync();
            }
        }

        private void ApplyRoundedRegion()
        {
            if (Width <= 0 || Height <= 0) return;
            float dpiScale = DeviceDpi / 96.0f;
            int radius = (int)Math.Round(22 * dpiScale);
            int d = radius * 2;
            using var path = new GraphicsPath();
            path.AddArc(0, 0, d, d, 180, 90);
            path.AddArc(Width - d, 0, d, d, 270, 90);
            path.AddArc(Width - d, Height - d, d, d, 0, 90);
            path.AddArc(0, Height - d, d, d, 90, 90);
            path.CloseFigure();
            Region?.Dispose();
            Region = new Region(path);
        }

        private async Task InitWebViewAsync()
        {
            try
            {
                var env = await _envTask;
                await _webView.EnsureCoreWebView2Async(env);

                var s = _webView.CoreWebView2.Settings;
                s.AreDefaultContextMenusEnabled = false;
                s.AreDevToolsEnabled = false;
                s.IsZoomControlEnabled = false;
                s.IsStatusBarEnabled = false;

                _webView.CoreWebView2.WebMessageReceived += (_, e) =>
                {
                    try
                    {
                        string raw = e.TryGetWebMessageAsString();
                        using var doc = JsonDocument.Parse(raw);
                        if (!doc.RootElement.TryGetProperty("type", out var tp)) return;
                        string? t = tp.GetString();

                        if (t == "startDrag")
                        {
                            NativeMethods.ReleaseCapture();
                            NativeMethods.SendMessage(Handle, NativeMethods.WM_NCLBUTTONDOWN, (IntPtr)NativeMethods.HTCAPTION, IntPtr.Zero);
                        }
                        else if (t == "hideMenu")
                        {
                            HideRequested?.Invoke();
                        }
                        else if (t == "syncState" || t == "syncCustomLogo" || t == "action")
                        {
                            ForwardToWallpaper?.Invoke(raw);
                            if (t == "syncState"
                                && doc.RootElement.TryGetProperty("state", out var stateEl)
                                && stateEl.TryGetProperty("activePreset", out var presetEl))
                            {
                                string? presetId = presetEl.GetString();
                                BeginInvoke(() => ActivePresetChanged?.Invoke(presetId));
                            }
                        }
                    }
                    catch { }
                };

                _webView.NavigationCompleted += (_, args) =>
                {
                    if (args.IsSuccess)
                    {
                        _webReady = true;
                    }
                };

                _webView.NavigateToString(Program.LoadEmbeddedHtmlWithRole("menu"));
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    "Не удалось открыть меню настроек:\n" + ex.Message,
                    "SOOSTERIA Color Flow 1.0",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
        }

        public void SendMessageJson(string json, bool forceWhenHidden = false)
        {
            if (!_webReady || IsDisposed || (!Visible && !forceWhenHidden) || _webView.CoreWebView2 == null) return;
            try
            {
                _webView.CoreWebView2.PostWebMessageAsString(json);
            }
            catch { }
        }
    }

    internal static class NativeMethods
    {
        public const int WM_NCLBUTTONDOWN = 0x00A1;
        public const int HTCAPTION = 2;
        public const int VK_LBUTTON = 0x01;

        public const int SM_XVIRTUALSCREEN = 76;
        public const int SM_YVIRTUALSCREEN = 77;
        public const int SM_CXVIRTUALSCREEN = 78;
        public const int SM_CYVIRTUALSCREEN = 79;

        public const int GWL_STYLE = -16;
        public const int GWL_EXSTYLE = -20;
        public const int WS_CHILD = 0x40000000;
        public const int WS_POPUP = unchecked((int)0x80000000);
        public const int WS_EX_TOOLWINDOW = 0x00000080;
        public const int WS_EX_NOACTIVATE = 0x08000000;
        public const int WS_EX_TOPMOST = 0x00000008;

        public const uint SWP_NOZORDER = 0x0004;
        public const uint SWP_NOACTIVATE = 0x0010;
        public const uint SWP_FRAMECHANGED = 0x0020;
        public const uint SWP_SHOWWINDOW = 0x0040;

        public const uint SPI_SETDESKWALLPAPER = 0x0014;
        public const uint SPIF_SENDCHANGE = 0x0002;

        public delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT { public int x; public int y; }

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }

        [DllImport("user32.dll")]
        public static extern int GetSystemMetrics(int nIndex);

        [DllImport("user32.dll")]
        public static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll")]
        public static extern bool IsChild(IntPtr hWndParent, IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool ReleaseCapture();

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        public static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr FindWindowEx(IntPtr parentHandle, IntPtr childAfter, string? className, string? windowTitle);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam, uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetParent(IntPtr hWndChild, IntPtr hWndNewParent);

        [DllImport("user32.dll")]
        public static extern IntPtr GetParent(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        public static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll")]
        public static extern IntPtr WindowFromPoint(POINT Point);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        public static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        public static extern bool SystemParametersInfo(uint uiAction, uint uiParam, string? pvParam, uint fWinIni);
    }
}
