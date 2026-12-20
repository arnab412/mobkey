using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace MobKeyCompanion
{
    public sealed class TrayAppContext : ApplicationContext
    {
        public int HttpsPort { get { return 8443; } }
        public int HttpSetupPort { get { return 8440; } }
        public bool AutoRotatePinOnDisconnect { get; set; }

        private readonly string _certDir;
        private readonly string _selfExePath;
        private readonly SecurityManager _security;
        private readonly BleGattServer _bleServer;
        private readonly LocalWebServer _webServer;
        private readonly NotifyIcon _trayIcon;
        private readonly Icon _appIcon;
        private readonly System.Windows.Forms.Timer _netWatchTimer;

        private StatusForm _statusForm;
        private string _lastSanState = "";
        private volatile bool _exiting;

        public string CurrentPin { get { return _security.CurrentPin; } }
        public bool IsServerReady { get; private set; }
        public string ServerStatusText { get; private set; }
        public bool IsBleAdvertising { get { return _bleServer.IsAdvertising; } }
        public string BleStatusText
        {
            get
            {
                string panIp;
                string baseText = _bleServer.StatusSummary ?? "Unknown";
                if (CertManager.IsBluetoothPanConnected(out panIp))
                {
                    return baseText + " | PAN IP: " + panIp;
                }
                return baseText;
            }
        }
        public bool IsFirewallBlocked { get; private set; }
        public string FirewallStatusText { get; private set; }

        public TrayAppContext(string legacyRootDir)
        {
            _certDir = CertManager.ResolvePortableCertDir(legacyRootDir);
            try { _selfExePath = Process.GetCurrentProcess().MainModule.FileName; } catch { _selfExePath = ""; }
            AutoRotatePinOnDisconnect = true;
            ServerStatusText = "Server: Initializing certificates...";
            FirewallStatusText = "Firewall: Checking...";

            _security = new SecurityManager(Path.Combine(Path.GetDirectoryName(_certDir), "trusted-devices.json"));
            _security.PinChanged += pin => NotifyUiRefresh();
            _security.TrustedDevicesChanged += () => NotifyUiRefresh();

            string fp;
            CertManager.EnsureCertificates(_certDir, out fp);
            string sanFile = Path.Combine(_certDir, "san-state.txt");
            if (File.Exists(sanFile)) _lastSanState = File.ReadAllText(sanFile, Encoding.UTF8).Trim();

            string caCrtPath = Path.Combine(_certDir, "mobkey-ca.crt");
            X509Certificate2 serverCert = CertManager.LoadServerCertificate(_certDir);

            _webServer = new LocalWebServer(HttpsPort, HttpSetupPort, caCrtPath, serverCert, _security);
            _webServer.ClientsChanged += () => NotifyUiRefresh();
            _webServer.AuthenticatedClientDisconnected += () =>
            {
                if (GetConnectedClients().Count == 0)
                {
                    ViGEmGamepad.Unplug();
                    if (AutoRotatePinOnDisconnect)
                    {
                        _security.RotatePin();
                    }
                }
                NotifyUiRefresh();
            };
            _webServer.ServerError += msg =>
            {
                IsServerReady = false;
                ServerStatusText = "Server error: " + msg;
                NotifyUiRefresh();
            };

            _bleServer = new BleGattServer(_security);
            _bleServer.StateChanged += () => NotifyUiRefresh();

            _appIcon = LoadAppIcon();

            var menu = new ContextMenuStrip();
            var itemOpen = new ToolStripMenuItem("Show QR & PIN...", null, (s, e) => ShowStatusForm(false));
            itemOpen.Font = new Font(menu.Font, FontStyle.Bold);
            menu.Items.Add(itemOpen);
            menu.Items.Add(new ToolStripMenuItem("Trusted Devices...", null, (s, e) => ShowStatusForm(true)));
            menu.Items.Add(new ToolStripMenuItem("Generate New PIN", null, (s, e) => RotatePinAndDisconnect()));
            menu.Items.Add(new ToolStripMenuItem("Disconnect All Devices", null, (s, e) => DisconnectAllClients()));
            menu.Items.Add(new ToolStripMenuItem("Forget All Trusted Devices", null, (s, e) => ConfirmAndForgetAllTrustedDevices()));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("Refresh Network & Certs", null, (s, e) => RefreshNetworkAndCerts()));
            menu.Items.Add(new ToolStripMenuItem("Open Bluetooth PAN Connections...", null, (s, e) => OpenBluetoothPanSettings()));
            menu.Items.Add(new ToolStripMenuItem("Check / Fix Windows Firewall...", null, (s, e) => FixFirewallWithUac()));
            menu.Items.Add(new ToolStripMenuItem("Retry Bluetooth LE", null, (s, e) => RetryBluetooth()));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("Exit MobKey", null, (s, e) => ExitApplication()));

            _trayIcon = new NotifyIcon
            {
                Icon = _appIcon,
                Text = "MobKey — Mobile Touchpad & Keyboard",
                ContextMenuStrip = menu,
                Visible = true
            };
            _trayIcon.DoubleClick += (s, e) => ShowStatusForm();

            _webServer.Start();
            if (_webServer.IsRunning)
            {
                IsServerReady = true;
                ServerStatusText = string.Format("HTTPS :{0} (App/WS) | HTTP :{1} (Cert Setup)",
                    _webServer.BoundHttpsPort, _webServer.BoundHttpPort);
            }

            ObserveTask(_bleServer.StartAsync());
            RefreshFirewallStatusAsync();

            NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
            _netWatchTimer = new System.Windows.Forms.Timer { Interval = 4000 };
            _netWatchTimer.Tick += (s, e) => CheckNetworkChanges();
            _netWatchTimer.Start();

            ShowStatusForm();
        }

        public void ShowStatusForm(bool showTrustedTab = false)
        {
            if (_statusForm == null || _statusForm.IsDisposed)
            {
                _statusForm = new StatusForm(this);
                _statusForm.Icon = _appIcon;
            }
            if (showTrustedTab)
            {
                _statusForm.SelectTrustedTab();
            }
            _statusForm.RefreshAll();
            if (!_statusForm.Visible) _statusForm.Show();
            if (_statusForm.WindowState == FormWindowState.Minimized)
                _statusForm.WindowState = FormWindowState.Normal;
            _statusForm.Activate();
        }

        public void RotatePinAndDisconnect()
        {
            DisconnectAllClients();
            _security.RotatePin();
            NotifyUiRefresh();
        }

        public void DisconnectAllClients()
        {
            _webServer.KickAllClients();
            _bleServer.DisconnectAll();
            InputInjector.ReleaseAllHeldInputs();
            NotifyUiRefresh();
        }

        public void RefreshNetworkAndCerts()
        {
            try
            {
                string fp;
                bool changed = CertManager.EnsureCertificates(_certDir, out fp);
                string sanFile = Path.Combine(_certDir, "san-state.txt");
                if (File.Exists(sanFile)) _lastSanState = File.ReadAllText(sanFile, Encoding.UTF8).Trim();
                if (changed)
                {
                    _webServer.ReloadCertificate(CertManager.LoadServerCertificate(_certDir));
                }
            }
            catch
            {
            }
            RefreshFirewallStatusAsync();
            NotifyUiRefresh();
        }

        public void OpenBluetoothPanSettings()
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "control.exe",
                    Arguments = "ncpa.cpl",
                    UseShellExecute = true
                });
            }
            catch
            {
            }
        }

        public void FixFirewallWithUac()
        {
            if (string.IsNullOrEmpty(_selfExePath))
            {
                MessageBox.Show("MobKey executable path was not found.", "MobKey Firewall", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            try
            {
                CertManager.RunFirewallFixUac(_selfExePath);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Firewall update cancelled or failed: " + ex.Message, "MobKey Firewall", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            RefreshFirewallStatusAsync();
        }

        public void RefreshFirewallStatusAsync()
        {
            string exe = _selfExePath;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string summary;
                bool blocked = CertManager.CheckAppFirewallBlocked(exe, out summary);
                IsFirewallBlocked = blocked;
                FirewallStatusText = summary;
                NotifyUiRefresh();
            });
        }

        public void RetryBluetooth()
        {
            ObserveTask(_bleServer.StartAsync());
        }

        private static void ObserveTask(Task task)
        {
            if (task == null) return;
            task.ContinueWith(t =>
            {
                if (t.Exception != null) GC.KeepAlive(t.Exception);
            }, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
        }

        public List<string> GetConnectedClients()
        {
            var list = _webServer.GetConnectedClientNames();
            list.AddRange(_bleServer.GetConnectedClientNames());
            return list;
        }

        public List<TrustedDeviceInfo> GetTrustedDevices()
        {
            return _security.GetTrustedDevices();
        }

        public void ForgetTrustedDevice(string deviceId)
        {
            if (string.IsNullOrWhiteSpace(deviceId)) return;
            _security.RevokeTrustedDevice(deviceId);
            _webServer.KickTrustedDevice(deviceId);
            _bleServer.KickTrustedDevice(deviceId);
            InputInjector.ReleaseAllHeldInputs();
            NotifyUiRefresh();
        }

        public void ForgetAllTrustedDevices()
        {
            var list = _security.GetTrustedDevices();
            _security.RevokeAllTrustedDevices();
            foreach (var d in list)
            {
                _webServer.KickTrustedDevice(d.Id);
                _bleServer.KickTrustedDevice(d.Id);
            }
            InputInjector.ReleaseAllHeldInputs();
            NotifyUiRefresh();
        }

        private void ConfirmAndForgetAllTrustedDevices()
        {
            var list = GetTrustedDevices();
            if (list.Count == 0)
            {
                MessageBox.Show("There are no trusted devices saved.", "MobKey Trusted Devices",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            var res = MessageBox.Show(
                string.Format("Forget all {0} trusted device(s)? They will be disconnected and will require the PIN to reconnect.", list.Count),
                "Forget All Trusted Devices",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question);
            if (res == DialogResult.Yes)
            {
                ForgetAllTrustedDevices();
            }
        }

        private void OnNetworkAddressChanged(object sender, EventArgs e)
        {
            if (_exiting) return;
            if (_statusForm != null && !_statusForm.IsDisposed && _statusForm.IsHandleCreated)
            {
                try { _statusForm.BeginInvoke(new Action(CheckNetworkChanges)); } catch { }
            }
            else
            {
                CheckNetworkChanges();
            }
        }

        private void CheckNetworkChanges()
        {
            try
            {
                var ips = CertManager.GetAllSanIps();
                string sig = string.Join(",", ips) + "|" + Environment.MachineName;
                if (!string.Equals(sig, _lastSanState, StringComparison.Ordinal))
                {
                    RefreshNetworkAndCerts();
                }
            }
            catch
            {
            }
        }

        private void NotifyUiRefresh()
        {
            if (_statusForm != null && !_statusForm.IsDisposed && _statusForm.Visible)
            {
                _statusForm.RefreshAll();
            }
        }

        internal static Icon LoadAppIcon()
        {
            try
            {
                using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("mobkey.ico"))
                {
                    if (s != null)
                    {
                        return new Icon(s);
                    }
                }
            }
            catch
            {
            }
            try
            {
                string exe = Process.GetCurrentProcess().MainModule.FileName;
                if (!string.IsNullOrEmpty(exe) && File.Exists(exe))
                {
                    Icon assoc = Icon.ExtractAssociatedIcon(exe);
                    if (assoc != null) return assoc;
                }
            }
            catch
            {
            }
            return CreateTrayIcon();
        }

        private static Icon CreateTrayIcon()
        {
            using (var bmp = new Bitmap(32, 32))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (var bg = new SolidBrush(Color.FromArgb(14, 165, 233)))
                {
                    g.FillEllipse(bg, 1, 1, 30, 30);
                }
                using (var pen = new Pen(Color.White, 2.2f))
                {
                    g.DrawRectangle(pen, 8, 7, 16, 18);
                    g.DrawLine(pen, 11, 18, 21, 18);
                }
                using (var dot = new SolidBrush(Color.White))
                {
                    g.FillEllipse(dot, 14, 11, 4, 4);
                }
                IntPtr hIcon = bmp.GetHicon();
                return Icon.FromHandle(hIcon);
            }
        }

        private void ExitApplication()
        {
            _exiting = true;
            try { NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged; } catch { }
            _netWatchTimer.Stop();
            InputInjector.ReleaseAllHeldInputs();
            try { _bleServer.Dispose(); } catch { }
            try { _webServer.Dispose(); } catch { }
            InputInjector.ReleaseAllHeldInputs();
            InputInjector.Shutdown();
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            if (_statusForm != null && !_statusForm.IsDisposed) _statusForm.Dispose();
            if (_appIcon != null) _appIcon.Dispose();
            ExitThread();
        }
    }
}
