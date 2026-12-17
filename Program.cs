using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using Microsoft.Win32;

namespace Win10MediaOsd;

internal static class Program
{
    private const string MutexName = @"Global\Win10MediaOsd_SingleInstance";

    [STAThread]
    private static void Main()
    {
        using var singleInstance = new Mutex(initiallyOwned: true, name: MutexName, out bool createdNew);
        if (!createdNew)
        {
            return;
        }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        using var context = new OsdApplicationContext();
        Application.Run(context);
    }

    private sealed class OsdApplicationContext : ApplicationContext
    {
        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string AppRegName = "Win10MediaOsd";

        private readonly AudioVolumeService _audioService;
        private readonly MediaSessionService _mediaService;
        private readonly MediaKeyHook _keyHook;
        private readonly OsdOverlayForm _osdForm;
        private readonly NotifyIcon _trayIcon;
        private readonly ToolStripMenuItem _startupItem;
        private readonly IntPtr _trayIconHandle;

        private long _lastMediaKeyTicks;

        public OsdApplicationContext()
        {
            _audioService = new AudioVolumeService();
            _mediaService = new MediaSessionService();
            _osdForm = new OsdOverlayForm(_audioService, _mediaService);
            _keyHook = new MediaKeyHook(_osdForm.Handle);

            _audioService.VolumeChanged += OnVolumeChanged;
            _mediaService.MediaChanged += OnMediaChanged;
            _osdForm.MediaKeyReceived += OnMediaKeyReceived;

            _startupItem = new ToolStripMenuItem("Start with Windows")
            {
                Checked = IsStartupEnabled(),
                CheckOnClick = false
            };
            _startupItem.Click += OnToggleStartup;

            var showItem = new ToolStripMenuItem("Show Widget");
            showItem.Click += (_, _) => _osdForm.TriggerShow();

            var exitItem = new ToolStripMenuItem("Exit");
            exitItem.Click += (_, _) => ExitThread();

            var menu = new ContextMenuStrip();
            menu.Items.Add(showItem);
            menu.Items.Add(_startupItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(exitItem);

            (_trayIconHandle, Icon trayIcon) = CreateTrayIcon();
            _trayIcon = new NotifyIcon
            {
                Icon = trayIcon,
                Text = "Win10 Media OSD",
                ContextMenuStrip = menu,
                Visible = true
            };
            _trayIcon.DoubleClick += (_, _) => _osdForm.TriggerShow();

            _ = _mediaService.InitializeAsync();
        }

        private void OnMediaKeyReceived(int vkCode)
        {
            if (vkCode is
                NativeMethods.VK_MEDIA_NEXT_TRACK or
                NativeMethods.VK_MEDIA_PREV_TRACK or
                NativeMethods.VK_MEDIA_PLAY_PAUSE or
                NativeMethods.VK_MEDIA_STOP)
            {
                Interlocked.Exchange(ref _lastMediaKeyTicks, Environment.TickCount64);
            }
        }

        private void OnVolumeChanged(int percent, bool isMuted)
        {
            InvokeOnUi(() => _osdForm.UpdateVolume(percent, isMuted, showOsd: true));
        }

        private void OnMediaChanged(MediaInfo info)
        {
            bool recentMediaKey = Environment.TickCount64 - Interlocked.Read(ref _lastMediaKeyTicks) < 1500;
            InvokeOnUi(() => _osdForm.UpdateMedia(info, showOsd: recentMediaKey));
        }

        private void InvokeOnUi(Action action)
        {
            if (_osdForm.IsDisposed) return;
            try
            {
                if (_osdForm.InvokeRequired)
                {
                    _osdForm.BeginInvoke(action);
                }
                else
                {
                    action();
                }
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }

        private void OnToggleStartup(object? sender, EventArgs e)
        {
            bool enable = !_startupItem.Checked;
            SetStartupEnabled(enable);
            _startupItem.Checked = IsStartupEnabled();
        }

        private static bool IsStartupEnabled()
        {
            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
                return key?.GetValue(AppRegName) is string val && !string.IsNullOrEmpty(val);
            }
            catch
            {
                return false;
            }
        }

        private static void SetStartupEnabled(bool enable)
        {
            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
                if (key is null) return;

                if (enable)
                {
                    string? exePath = Environment.ProcessPath;
                    if (!string.IsNullOrEmpty(exePath))
                    {
                        key.SetValue(AppRegName, $"\"{exePath}\"");
                    }
                }
                else
                {
                    key.DeleteValue(AppRegName, throwOnMissingValue: false);
                }
            }
            catch { }
        }

        private static (IntPtr hIcon, Icon icon) CreateTrayIcon()
        {
            using var bmp = new Bitmap(16, 16, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);

                using var bg = new SolidBrush(Color.FromArgb(255, 28, 28, 32));
                using var path = new GraphicsPath();
                path.AddArc(1, 1, 5, 5, 180, 90);
                path.AddArc(10, 1, 5, 5, 270, 90);
                path.AddArc(10, 10, 5, 5, 0, 90);
                path.AddArc(1, 10, 5, 5, 90, 90);
                path.CloseFigure();
                g.FillPath(bg, path);

                using var barBrush = new SolidBrush(Color.FromArgb(255, 0, 140, 240));
                g.FillRectangle(barBrush, 4, 8, 2, 4);
                g.FillRectangle(barBrush, 7, 4, 2, 8);
                g.FillRectangle(barBrush, 10, 6, 2, 6);
            }

            IntPtr hIcon = bmp.GetHicon();
            return (hIcon, Icon.FromHandle(hIcon));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _audioService.VolumeChanged -= OnVolumeChanged;
                _mediaService.MediaChanged -= OnMediaChanged;
                _osdForm.MediaKeyReceived -= OnMediaKeyReceived;

                _trayIcon.Visible = false;
                _trayIcon.ContextMenuStrip?.Dispose();
                _trayIcon.Dispose();

                _keyHook.Dispose();
                _audioService.Dispose();
                _mediaService.Dispose();
                _osdForm.Dispose();
            }

            if (_trayIconHandle != IntPtr.Zero)
            {
                NativeMethods.DestroyIcon(_trayIconHandle);
            }

            base.Dispose(disposing);
        }
    }
}
