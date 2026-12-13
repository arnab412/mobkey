using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace MobKeyCompanion
{
    public sealed class StatusForm : Form
    {
        private readonly TrayAppContext _app;

        private Label _lblPin;
        private Button _btnNewPin;
        private Button _btnTabApp;
        private Button _btnTabSetup;
        private PictureBox _picQr;
        private ComboBox _cmbEndpoints;
        private Label _lblUrl;
        private Label _lblServerStatus;
        private Label _lblBleStatus;
        private Label _lblFirewallStatus;
        private ListBox _lstClients;
        private ListBox _lstTrusted;
        private Button _btnTabConnected;
        private Button _btnTabTrusted;
        private Button _btnDisconnectAll;
        private Button _btnForgetSelected;
        private Button _btnForgetAll;
        private Button _btnRefreshNet;
        private Button _btnBtPan;
        private Button _btnRetryBle;
        private Button _btnFixFirewall;
        private Button _btnCopyUrl;
        private CheckBox _chkAutoRotatePin;

        private bool _showSetupQr;
        private bool _showTrustedTab;
        private List<NetworkEndpointInfo> _endpoints = new List<NetworkEndpointInfo>();
        private List<TrustedDeviceInfo> _trustedDevices = new List<TrustedDeviceInfo>();

        private static readonly Color BgDark = Color.FromArgb(15, 23, 42);
        private static readonly Color CardBg = Color.FromArgb(30, 41, 59);
        private static readonly Color BorderCol = Color.FromArgb(51, 65, 85);
        private static readonly Color TextPrimary = Color.FromArgb(248, 250, 252);
        private static readonly Color TextMuted = Color.FromArgb(148, 163, 184);
        private static readonly Color Accent = Color.FromArgb(56, 189, 248);
        private static readonly Color AccentGreen = Color.FromArgb(52, 211, 153);
        private static readonly Color AccentWarn = Color.FromArgb(251, 191, 36);

        public StatusForm(TrayAppContext app)
        {
            _app = app;
            InitializeComponents();
            RefreshAll();
        }

        private void InitializeComponents()
        {
            Text = "MobKey — Mobile Touchpad & Keyboard";
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = BgDark;
            ForeColor = TextPrimary;
            Font = new Font("Segoe UI", 9.5f, FontStyle.Regular);
            ClientSize = new Size(460, 728);

            // Header
            var lblTitle = new Label
            {
                Text = "MobKey Companion",
                Font = new Font("Segoe UI", 14f, FontStyle.Bold),
                ForeColor = TextPrimary,
                Location = new Point(20, 14),
                AutoSize = true
            };
            var lblSub = new Label
            {
                Text = "Wi-Fi + Bluetooth Touchpad & Keyboard Host",
                Font = new Font("Segoe UI", 9f),
                ForeColor = TextMuted,
                Location = new Point(22, 42),
                AutoSize = true
            };

            // PIN Card
            var pnlPin = MakeCard(20, 70, 420, 88);
            var lblPinHeader = new Label
            {
                Text = "SESSION PIN (NEW / UNTRUSTED DEVICES)",
                Font = new Font("Segoe UI", 8f, FontStyle.Bold),
                ForeColor = TextMuted,
                Location = new Point(14, 10),
                AutoSize = true
            };
            _lblPin = new Label
            {
                Text = "000 000",
                Font = new Font("Consolas", 24f, FontStyle.Bold),
                ForeColor = Accent,
                Location = new Point(12, 30),
                Size = new Size(210, 44)
            };
            _btnNewPin = MakeButton("New PIN", 232, 16, 86, 30);
            _btnNewPin.Click += (s, e) => _app.RotatePinAndDisconnect();

            _chkAutoRotatePin = new CheckBox
            {
                Text = "Auto-rotate on disconnect",
                Checked = _app.AutoRotatePinOnDisconnect,
                ForeColor = TextMuted,
                Font = new Font("Segoe UI", 8f),
                Location = new Point(232, 54),
                AutoSize = true
            };
            _chkAutoRotatePin.CheckedChanged += (s, e) => { _app.AutoRotatePinOnDisconnect = _chkAutoRotatePin.Checked; };

            var btnCopyPin = MakeButton("Copy", 326, 16, 78, 30);
            btnCopyPin.Click += (s, e) =>
            {
                try { Clipboard.SetText(_app.CurrentPin); } catch { }
            };

            pnlPin.Controls.AddRange(new Control[] { lblPinHeader, _lblPin, _btnNewPin, btnCopyPin, _chkAutoRotatePin });

            // QR Card
            var pnlQr = MakeCard(20, 166, 420, 304);

            _btnTabApp = MakeButton("2. Connect App (HTTPS)", 14, 10, 192, 30);
            _btnTabSetup = MakeButton("1. Install Cert (1st Time)", 214, 10, 192, 30);
            _btnTabApp.Click += (s, e) => { _showSetupQr = false; UpdateQrDisplay(); };
            _btnTabSetup.Click += (s, e) => { _showSetupQr = true; UpdateQrDisplay(); };

            _picQr = new PictureBox
            {
                Location = new Point(115, 48),
                Size = new Size(190, 190),
                SizeMode = PictureBoxSizeMode.Zoom,
                BackColor = Color.White
            };
            _picQr.Paint += (s, e) =>
            {
                e.Graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
                e.Graphics.PixelOffsetMode = PixelOffsetMode.Half;
            };

            _cmbEndpoints = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Location = new Point(14, 244),
                Size = new Size(300, 26),
                BackColor = BgDark,
                ForeColor = TextPrimary,
                FlatStyle = FlatStyle.Flat
            };
            _cmbEndpoints.SelectedIndexChanged += (s, e) => UpdateQrDisplay();

            _btnRefreshNet = MakeButton("Refresh", 322, 243, 84, 26);
            _btnRefreshNet.Click += (s, e) => _app.RefreshNetworkAndCerts();

            _lblUrl = new Label
            {
                Text = "https://...",
                Font = new Font("Consolas", 8.5f),
                ForeColor = Accent,
                Location = new Point(14, 276),
                Size = new Size(310, 20),
                AutoEllipsis = true
            };
            _btnCopyUrl = MakeButton("Copy URL", 322, 273, 84, 24);
            _btnCopyUrl.Click += (s, e) =>
            {
                if (!string.IsNullOrEmpty(_lblUrl.Text) && _lblUrl.Text.StartsWith("http"))
                {
                    try { Clipboard.SetText(_lblUrl.Text); } catch { }
                }
            };

            pnlQr.Controls.AddRange(new Control[]
            {
                _btnTabApp, _btnTabSetup, _picQr, _cmbEndpoints, _btnRefreshNet, _lblUrl, _btnCopyUrl
            });

            // Status & Clients Card
            var pnlStatus = MakeCard(20, 478, 420, 234);
            _lblServerStatus = new Label
            {
                Text = "Server: Starting...",
                Font = new Font("Segoe UI", 8.5f),
                ForeColor = AccentGreen,
                Location = new Point(14, 10),
                Size = new Size(392, 18)
            };
            _lblBleStatus = new Label
            {
                Text = "Bluetooth: Checking...",
                Font = new Font("Segoe UI", 8.5f),
                ForeColor = AccentWarn,
                Location = new Point(14, 30),
                Size = new Size(254, 34)
            };
            _btnBtPan = MakeButton("BT PAN", 274, 30, 66, 26);
            _btnBtPan.Click += (s, e) => _app.OpenBluetoothPanSettings();

            _btnRetryBle = MakeButton("Retry BT", 344, 30, 62, 26);
            _btnRetryBle.Click += (s, e) => _app.RetryBluetooth();

            _lblFirewallStatus = new Label
            {
                Text = "Firewall: Checking...",
                Font = new Font("Segoe UI", 8.5f),
                ForeColor = TextMuted,
                Location = new Point(14, 66),
                Size = new Size(292, 32)
            };
            _btnFixFirewall = MakeButton("Fix Firewall", 312, 66, 94, 26);
            _btnFixFirewall.Click += (s, e) => _app.FixFirewallWithUac();

            _btnTabConnected = MakeButton("Connected (0)", 14, 104, 146, 26);
            _btnTabTrusted = MakeButton("Trusted (0)", 166, 104, 146, 26);
            _btnTabConnected.Click += (s, e) => { _showTrustedTab = false; UpdateDeviceTabVisibility(); };
            _btnTabTrusted.Click += (s, e) => { _showTrustedTab = true; UpdateDeviceTabVisibility(); };

            _lstClients = new ListBox
            {
                Location = new Point(14, 136),
                Size = new Size(298, 84),
                BackColor = BgDark,
                ForeColor = TextPrimary,
                BorderStyle = BorderStyle.FixedSingle
            };
            _lstTrusted = new ListBox
            {
                Location = new Point(14, 136),
                Size = new Size(298, 84),
                BackColor = BgDark,
                ForeColor = TextPrimary,
                BorderStyle = BorderStyle.FixedSingle,
                Visible = false
            };
            _lstTrusted.SelectedIndexChanged += (s, e) => UpdateTrustedActionButtons();

            _btnDisconnectAll = MakeButton("Disconnect\nAll", 320, 136, 86, 84);
            _btnDisconnectAll.Click += (s, e) => _app.DisconnectAllClients();

            _btnForgetSelected = MakeButton("Forget", 320, 136, 86, 39);
            _btnForgetSelected.Visible = false;
            _btnForgetSelected.Click += (s, e) => ForgetSelectedTrustedDevice();

            _btnForgetAll = MakeButton("Forget All", 320, 181, 86, 39);
            _btnForgetAll.Visible = false;
            _btnForgetAll.Click += (s, e) => ForgetAllTrustedDevices();

            pnlStatus.Controls.AddRange(new Control[]
            {
                _lblServerStatus, _lblBleStatus, _btnBtPan, _btnRetryBle,
                _lblFirewallStatus, _btnFixFirewall,
                _btnTabConnected, _btnTabTrusted,
                _lstClients, _lstTrusted,
                _btnDisconnectAll, _btnForgetSelected, _btnForgetAll
            });

            Controls.AddRange(new Control[] { lblTitle, lblSub, pnlPin, pnlQr, pnlStatus });

            FormClosing += (s, e) =>
            {
                if (e.CloseReason == CloseReason.UserClosing)
                {
                    e.Cancel = true;
                    Hide();
                }
            };
        }

        private Panel MakeCard(int x, int y, int w, int h)
        {
            var p = new Panel
            {
                Location = new Point(x, y),
                Size = new Size(w, h),
                BackColor = CardBg
            };
            p.Paint += (s, e) =>
            {
                using (var pen = new Pen(BorderCol, 1))
                {
                    e.Graphics.DrawRectangle(pen, 0, 0, p.Width - 1, p.Height - 1);
                }
            };
            return p;
        }

        private Button MakeButton(string text, int x, int y, int w, int h)
        {
            var btn = new Button
            {
                Text = text,
                Location = new Point(x, y),
                Size = new Size(w, h),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(51, 65, 85),
                ForeColor = TextPrimary,
                Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            btn.FlatAppearance.BorderColor = Color.FromArgb(71, 85, 105);
            return btn;
        }

        public void SelectTrustedTab()
        {
            if (IsDisposed) return;
            _showTrustedTab = true;
            UpdateDeviceTabVisibility();
        }

        private void UpdateDeviceTabVisibility()
        {
            _btnTabConnected.BackColor = !_showTrustedTab ? Color.FromArgb(14, 116, 144) : Color.FromArgb(51, 65, 85);
            _btnTabTrusted.BackColor = _showTrustedTab ? Color.FromArgb(14, 116, 144) : Color.FromArgb(51, 65, 85);
            _lstClients.Visible = !_showTrustedTab;
            _btnDisconnectAll.Visible = !_showTrustedTab;
            _lstTrusted.Visible = _showTrustedTab;
            _btnForgetSelected.Visible = _showTrustedTab;
            _btnForgetAll.Visible = _showTrustedTab;
            UpdateTrustedActionButtons();
        }

        private void UpdateTrustedActionButtons()
        {
            bool hasAny = _trustedDevices.Count > 0;
            bool hasSel = hasAny && _lstTrusted.SelectedIndex >= 0 && _lstTrusted.SelectedIndex < _trustedDevices.Count;
            _btnForgetSelected.Enabled = hasSel;
            _btnForgetAll.Enabled = hasAny;
        }

        private void ForgetSelectedTrustedDevice()
        {
            int idx = _lstTrusted.SelectedIndex;
            if (idx < 0 || idx >= _trustedDevices.Count) return;
            var dev = _trustedDevices[idx];
            _app.ForgetTrustedDevice(dev.Id);
        }

        private void ForgetAllTrustedDevices()
        {
            if (_trustedDevices.Count == 0) return;
            var res = MessageBox.Show(
                this,
                string.Format("Forget all {0} trusted device(s)? They will be disconnected and will require the PIN to reconnect.", _trustedDevices.Count),
                "Forget All Trusted Devices",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question);
            if (res == DialogResult.Yes)
            {
                _app.ForgetAllTrustedDevices();
            }
        }

        public void RefreshAll()
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action(RefreshAll)); } catch { }
                return;
            }

            string pin = _app.CurrentPin;
            _lblPin.Text = pin.Length == 6 ? pin.Substring(0, 3) + " " + pin.Substring(3, 3) : pin;

            string prevSelectedIp = null;
            if (_cmbEndpoints.SelectedIndex >= 0 && _cmbEndpoints.SelectedIndex < _endpoints.Count)
            {
                prevSelectedIp = _endpoints[_cmbEndpoints.SelectedIndex].IpAddress;
            }

            _endpoints = CertManager.GetLocalEndpoints();
            _cmbEndpoints.BeginUpdate();
            _cmbEndpoints.Items.Clear();
            int restoreIdx = 0;
            for (int i = 0; i < _endpoints.Count; i++)
            {
                _cmbEndpoints.Items.Add(_endpoints[i].DisplayLabel);
                if (prevSelectedIp != null && _endpoints[i].IpAddress == prevSelectedIp)
                {
                    restoreIdx = i;
                }
            }
            if (_endpoints.Count == 0)
            {
                _cmbEndpoints.Items.Add("No active Wi-Fi / Bluetooth PAN network");
            }
            _cmbEndpoints.SelectedIndex = restoreIdx;
            _cmbEndpoints.EndUpdate();

            _lblServerStatus.Text = _app.ServerStatusText;
            _lblServerStatus.ForeColor = _app.IsServerReady ? AccentGreen : AccentWarn;

            _lblBleStatus.Text = "BT: " + _app.BleStatusText;
            _lblBleStatus.ForeColor = (_app.IsBleAdvertising || _app.BleStatusText.Contains("PAN IP:")) ? AccentGreen : AccentWarn;

            _lblFirewallStatus.Text = _app.FirewallStatusText ?? "Firewall: Checking...";
            if (_app.IsFirewallBlocked)
            {
                _lblFirewallStatus.ForeColor = Color.FromArgb(251, 113, 133);
                _btnFixFirewall.BackColor = Color.FromArgb(180, 83, 9);
                _btnFixFirewall.Text = "Allow (Admin)";
            }
            else
            {
                _lblFirewallStatus.ForeColor = AccentGreen;
                _btnFixFirewall.BackColor = Color.FromArgb(51, 65, 85);
                _btnFixFirewall.Text = "Allow (Admin)";
            }

            _lstClients.BeginUpdate();
            _lstClients.Items.Clear();
            var clients = _app.GetConnectedClients();
            _btnTabConnected.Text = string.Format("Connected ({0})", clients.Count);
            if (clients.Count == 0)
            {
                _lstClients.Items.Add("No devices connected");
            }
            else
            {
                foreach (string c in clients) _lstClients.Items.Add(c);
            }
            _lstClients.EndUpdate();

            string prevTrustedId = null;
            if (_lstTrusted.SelectedIndex >= 0 && _lstTrusted.SelectedIndex < _trustedDevices.Count)
            {
                prevTrustedId = _trustedDevices[_lstTrusted.SelectedIndex].Id;
            }
            _trustedDevices = _app.GetTrustedDevices();
            _btnTabTrusted.Text = string.Format("Trusted ({0})", _trustedDevices.Count);
            _lstTrusted.BeginUpdate();
            _lstTrusted.Items.Clear();
            int restoreTrustedIdx = -1;
            if (_trustedDevices.Count == 0)
            {
                _lstTrusted.Items.Add("No trusted devices saved yet");
            }
            else
            {
                for (int i = 0; i < _trustedDevices.Count; i++)
                {
                    _lstTrusted.Items.Add(_trustedDevices[i].FormatDisplayLine());
                    if (prevTrustedId != null && string.Equals(_trustedDevices[i].Id, prevTrustedId, StringComparison.OrdinalIgnoreCase))
                    {
                        restoreTrustedIdx = i;
                    }
                }
            }
            if (restoreTrustedIdx >= 0) _lstTrusted.SelectedIndex = restoreTrustedIdx;
            _lstTrusted.EndUpdate();

            UpdateDeviceTabVisibility();
            UpdateQrDisplay();
        }

        private void UpdateQrDisplay()
        {
            _btnTabApp.BackColor = !_showSetupQr ? Color.FromArgb(14, 116, 144) : Color.FromArgb(51, 65, 85);
            _btnTabSetup.BackColor = _showSetupQr ? Color.FromArgb(14, 116, 144) : Color.FromArgb(51, 65, 85);

            string ip = "127.0.0.1";
            if (_cmbEndpoints.SelectedIndex >= 0 && _cmbEndpoints.SelectedIndex < _endpoints.Count)
            {
                ip = _endpoints[_cmbEndpoints.SelectedIndex].IpAddress;
            }

            string url = _showSetupQr
                ? string.Format("http://{0}:{1}/setup", ip, _app.HttpSetupPort)
                : string.Format("https://{0}:{1}/", ip, _app.HttpsPort);

            _lblUrl.Text = url;

            try
            {
                var old = _picQr.Image;
                _picQr.Image = QrCode.RenderBitmap(url, 190);
                if (old != null) old.Dispose();
            }
            catch
            {
            }
        }
    }
}
