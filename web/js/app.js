import { AUTH_STATUS, WsTransport, buildWssUrl, bytesToHex, hexToBytes } from './transport-ws.js';
import { BleTransport } from './transport-ble.js';
import { TrackpadController } from './trackpad.js';
import { KeyboardController } from './keyboard.js';
import { JoystickController, KEY_CHOICES } from './joystick.js';

const SETTINGS_KEY = 'mobkey.settings.v1';
const ENDPOINT_KEY = 'mobkey.endpoint.v1';
const BTPAN_ENDPOINT_KEY = 'mobkey.btpan.v1';
const KNOWN_IPS_KEY = 'mobkey.knownIps.v1';
const TRANSPORT_KEY = 'mobkey.transport.v1';
const DEVICE_NAME_KEY = 'mobkey.deviceName.v1';
const TRUSTED_SERVERS_KEY = 'mobkey.trustedServers.v1';

const DEFAULT_SETTINGS = Object.freeze({
  sensitivity: 1.3,
  acceleration: 0.7,
  smoothing: 0.55,
  scrollSpeed: 1.2,
  naturalScroll: true,
  inertialScroll: true,
  tapToClick: true,
  haptics: true,
  wakeLock: true,
  autoConnect: true,
  keyboardOpen: true,
  joystickMode: false,
  fnOpen: false
});

function loadSettings() {
  let fnOpenFallback = DEFAULT_SETTINGS.fnOpen;
  try {
    const rawFn = localStorage.getItem('fnOpen');
    if (rawFn === 'true') fnOpenFallback = true;
    else if (rawFn === 'false') fnOpenFallback = false;
  } catch {}

  try {
    const raw = localStorage.getItem(SETTINGS_KEY);
    if (!raw) return { ...DEFAULT_SETTINGS, fnOpen: fnOpenFallback };
    const parsed = JSON.parse(raw);
    return {
      sensitivity: clampNum(parsed.sensitivity, 0.4, 3.0, DEFAULT_SETTINGS.sensitivity),
      acceleration: clampNum(parsed.acceleration, 0.0, 1.5, DEFAULT_SETTINGS.acceleration),
      smoothing: clampNum(parsed.smoothing, 0.0, 1.0, DEFAULT_SETTINGS.smoothing),
      scrollSpeed: clampNum(parsed.scrollSpeed, 0.4, 3.0, DEFAULT_SETTINGS.scrollSpeed),
      naturalScroll: typeof parsed.naturalScroll === 'boolean' ? parsed.naturalScroll : DEFAULT_SETTINGS.naturalScroll,
      inertialScroll: typeof parsed.inertialScroll === 'boolean' ? parsed.inertialScroll : DEFAULT_SETTINGS.inertialScroll,
      tapToClick: typeof parsed.tapToClick === 'boolean' ? parsed.tapToClick : DEFAULT_SETTINGS.tapToClick,
      haptics: typeof parsed.haptics === 'boolean' ? parsed.haptics : DEFAULT_SETTINGS.haptics,
      wakeLock: typeof parsed.wakeLock === 'boolean' ? parsed.wakeLock : DEFAULT_SETTINGS.wakeLock,
      autoConnect: typeof parsed.autoConnect === 'boolean' ? parsed.autoConnect : DEFAULT_SETTINGS.autoConnect,
      keyboardOpen: typeof parsed.keyboardOpen === 'boolean' ? parsed.keyboardOpen : DEFAULT_SETTINGS.keyboardOpen,
      joystickMode: typeof parsed.joystickMode === 'boolean' ? parsed.joystickMode : DEFAULT_SETTINGS.joystickMode,
      fnOpen: typeof parsed.fnOpen === 'boolean' ? parsed.fnOpen : fnOpenFallback
    };
  } catch {
    return { ...DEFAULT_SETTINGS, fnOpen: fnOpenFallback };
  }
}

function clampNum(v, min, max, fallback) {
  const n = Number(v);
  if (!Number.isFinite(n)) return fallback;
  return Math.max(min, Math.min(max, n));
}

function saveSettings(settings) {
  try {
    localStorage.setItem(SETTINGS_KEY, JSON.stringify(settings));
    localStorage.setItem('fnOpen', settings.fnOpen ? 'true' : 'false');
  } catch {}
}

function getDefaultEndpoint() {
  const saved = localStorage.getItem(ENDPOINT_KEY);
  if (saved && saved.trim()) return saved.trim();
  const host = location.hostname || '192.168.1.50';
  const port = location.port || '8443';
  return `${host}:${port}`;
}

function getDefaultBtPanEndpoint() {
  try {
    const saved = localStorage.getItem(BTPAN_ENDPOINT_KEY);
    if (saved && saved.trim()) return saved.trim();
    const host = location.hostname || '';
    if (host.startsWith('192.168.44.')) {
      return `${host}:${location.port || '8443'}`;
    }
  } catch {}
  return '';
}

function loadKnownIps() {
  try {
    const raw = localStorage.getItem(KNOWN_IPS_KEY);
    if (!raw) return { wifi: [], btpan: [] };
    const parsed = JSON.parse(raw);
    return {
      wifi: Array.isArray(parsed.wifi) ? parsed.wifi : [],
      btpan: Array.isArray(parsed.btpan) ? parsed.btpan : []
    };
  } catch {
    return { wifi: [], btpan: [] };
  }
}

function saveKnownIps(known) {
  try {
    localStorage.setItem(KNOWN_IPS_KEY, JSON.stringify(known));
  } catch {}
}

function loadTrustedServers() {
  try {
    const raw = localStorage.getItem(TRUSTED_SERVERS_KEY);
    if (!raw) return {};
    const parsed = JSON.parse(raw);
    if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) return {};
    const clean = {};
    for (const [sid, entry] of Object.entries(parsed)) {
      if (!/^[0-9a-f]{16}$/i.test(sid) || !entry || typeof entry !== 'object') continue;
      if (typeof entry.tokenHex !== 'string' || !/^[0-9a-f]{32}$/i.test(entry.tokenHex)) continue;
      clean[sid.toLowerCase()] = {
        tokenHex: entry.tokenHex.toLowerCase(),
        deviceName: typeof entry.deviceName === 'string' ? entry.deviceName : 'Phone',
        savedAt: typeof entry.savedAt === 'number' ? entry.savedAt : Date.now()
      };
    }
    return clean;
  } catch {
    return {};
  }
}

function saveTrustedServers(map) {
  try {
    localStorage.setItem(TRUSTED_SERVERS_KEY, JSON.stringify(map || {}));
  } catch {}
}

function extractHostOnly(endpoint) {
  let raw = String(endpoint || '').trim()
    .replace(/^wss?:\/\//i, '')
    .replace(/^https?:\/\//i, '')
    .replace(/\/.*$/, '');
  if (raw.startsWith('[')) {
    const closeIdx = raw.indexOf(']');
    return closeIdx >= 0 ? raw.slice(0, closeIdx + 1) : raw;
  }
  const colonIdx = raw.lastIndexOf(':');
  return colonIdx > 0 ? raw.slice(0, colonIdx) : (raw || location.hostname || 'localhost');
}

class MobKeyApp {
  constructor() {
    this.settings = loadSettings();
    if (new URLSearchParams(window.location.search).get('view') === 'keyboard') {
      this.settings.keyboardOpen = true;
    }
    const savedTransport = localStorage.getItem(TRANSPORT_KEY);
    this.selectedTransportId = (savedTransport === 'ble' || savedTransport === 'btpan') ? savedTransport : 'ws';
    this._knownIps = loadKnownIps();
    this._trustedServers = loadTrustedServers();
    this._currentServerId = '';
    this._awaitingServerHello = false;
    this._triedTokenAuth = false;
    this._helloFallbackTimer = null;
    this._tokenAuthFallbackTimer = null;
    this._isAutoConnecting = false;
    this._userDisconnected = false;
    this._reconnectTimer = null;
    this._reconnectAttempt = 0;
    this._wasAuthedDrop = false;
    this.transport = null;
    this.authenticated = false;
    this.connecting = false;

    this._pingSeq = 1;
    this._pingTimes = new Map();
    this._pingInterval = null;
    this._lockoutTimer = null;
    this._wakeLockSentinel = null;
    this._kickedNotice = '';
    this._deferredInstallPrompt = window.__mobkeyInstallPrompt || null;
    this._appInstalled = Boolean(window.__mobkeyAppInstalled);
    this._installVerifyTimer = null;
    this._installVerifyTimedOut = false;
    this._swStatus = 'serviceWorker' in navigator ? 'checking' : 'unsupported';

    this._cacheDom();
    this._initControllers();
    this._bindUi();
    this._applySettingsToUi();
    this._renderIpChips();
    this._syncTransportTabs();
    this._updateSetupLinks();
    this._updateInstallUi();
    this._updateTrustUi();
    this._updateConnectionUi();
    this._registerServiceWorker();
    this._discoverEndpoints();
    this._tryAutoConnectOnLaunch();
  }

  _cacheDom() {
    this.el = {
      appShell: document.getElementById('app-shell'),
      statusPill: document.getElementById('btn-status-pill'),
      statusText: document.getElementById('status-text'),
      pingBadge: document.getElementById('ping-badge'),
      btnWakeLock: document.getElementById('btn-wakelock'),
      btnToggleJoystick: document.getElementById('btn-toggle-joystick'),
      btnToggleKb: document.getElementById('btn-toggle-kb'),
      btnInstallShortcut: document.getElementById('btn-install-shortcut'),
      btnSettings: document.getElementById('btn-settings'),

      trackpadSection: document.querySelector('.trackpad-section'),
      trackpadSurface: document.getElementById('trackpad-surface'),
      joystickDeck: document.getElementById('joystick-deck'),
      joyLeftStick: document.getElementById('joy-left-stick'),
      joyLeftKnob: document.getElementById('joy-left-knob'),
      joyRightStick: document.getElementById('joy-right-stick'),
      joyRightKnob: document.getElementById('joy-right-knob'),
      joyButtons: Array.from(document.querySelectorAll('[data-pad-btn]')),
      btnJoyModeKbm: document.getElementById('btn-joy-mode-kbm'),
      btnJoyModeXbox: document.getElementById('btn-joy-mode-xbox'),
      joyDriverPill: document.getElementById('joy-driver-pill'),
      btnJoystickConfig: document.getElementById('btn-joystick-config'),
      joystickModal: document.getElementById('joystick-modal'),
      btnCloseJoystickModal: document.getElementById('btn-close-joystick-modal'),
      joyCfgLeftStick: document.getElementById('joy-cfg-left-stick'),
      joyCfgRightStick: document.getElementById('joy-cfg-right-stick'),
      joyCfgDeadzone: document.getElementById('joy-cfg-deadzone'),
      joyValDeadzone: document.getElementById('joy-val-deadzone'),
      joyCfgAimSpeed: document.getElementById('joy-cfg-aim-speed'),
      joyValAimSpeed: document.getElementById('joy-val-aim-speed'),
      joyBindingsGrid: document.getElementById('joy-bindings-grid'),
      btnJoyResetBindings: document.getElementById('btn-joy-reset-bindings'),
      btnJoyDone: document.getElementById('btn-joy-done'),
      touchRipple: document.getElementById('touch-ripple'),
      dragBadge: document.getElementById('drag-badge'),
      lockedBanner: document.getElementById('locked-banner'),
      btnBannerConnect: document.getElementById('btn-banner-connect'),
      mouseButtons: Array.from(document.querySelectorAll('.mouse-btn')),

      keyboardDock: document.getElementById('keyboard-dock'),
      kbInput: document.getElementById('kb-input'),
      btnKbBksp: document.getElementById('btn-kb-bksp'),
      btnKbEnter: document.getElementById('btn-kb-enter'),
      modButtons: Array.from(document.querySelectorAll('.mod-btn')),
      kbTabs: Array.from(document.querySelectorAll('.kb-tab')),
      kbViews: Array.from(document.querySelectorAll('.kb-view')),

      connectModal: document.getElementById('connect-modal'),
      btnCloseModal: document.getElementById('btn-close-modal'),
      stepTransport: document.getElementById('connect-step-transport'),
      stepPin: document.getElementById('connect-step-pin'),
      tabWs: document.getElementById('tab-transport-ws'),
      tabBtPan: document.getElementById('tab-transport-btpan'),
      tabBle: document.getElementById('tab-transport-ble'),
      panelWs: document.getElementById('panel-ws'),
      panelBtPan: document.getElementById('panel-btpan'),
      panelBle: document.getElementById('panel-ble'),
      bleSupportMsg: document.getElementById('ble-support-msg'),
      wsEndpoint: document.getElementById('ws-endpoint'),
      btpanEndpoint: document.getElementById('btpan-endpoint'),
      wsIpChips: document.getElementById('ws-ip-chips'),
      btpanIpChips: document.getElementById('btpan-ip-chips'),
      deviceName: document.getElementById('device-name'),
      linkOpenSetup: document.getElementById('link-open-setup'),
      connectError: document.getElementById('connect-error'),
      btnConnect: document.getElementById('btn-connect'),
      btnModalShortcut: document.getElementById('btn-modal-shortcut'),

      pinInput: document.getElementById('pin-input'),
      pinPromptLabel: document.getElementById('pin-prompt-label'),
      pinStatus: document.getElementById('pin-status'),
      chkRememberDevice: document.getElementById('chk-remember-device'),
      btnCancelPin: document.getElementById('btn-cancel-pin'),
      btnVerifyPin: document.getElementById('btn-verify-pin'),

      settingsBackdrop: document.getElementById('settings-backdrop'),
      settingsDrawer: document.getElementById('settings-drawer'),
      btnCloseSettings: document.getElementById('btn-close-settings'),
      drawerConnInfo: document.getElementById('drawer-conn-info'),
      drawerTrustInfo: document.getElementById('drawer-trust-info'),
      btnDrawerConnect: document.getElementById('btn-drawer-connect'),
      btnDrawerDisconnect: document.getElementById('btn-drawer-disconnect'),
      setAutoConnect: document.getElementById('set-auto-connect'),
      btnDrawerForgetTrust: document.getElementById('btn-drawer-forget-trust'),
      btnDrawerSetup: document.getElementById('btn-drawer-setup'),
      btnDrawerShortcut: document.getElementById('btn-drawer-shortcut'),
      shortcutStatusText: document.getElementById('shortcut-status-text'),

      shortcutModal: document.getElementById('shortcut-modal'),
      shortcutDiagMsg: document.getElementById('shortcut-diag-msg'),
      btnShortcutInstallNow: document.getElementById('btn-shortcut-install-now'),
      btnCloseShortcutModal: document.getElementById('btn-close-shortcut-modal'),
      btnShortcutDismiss: document.getElementById('btn-shortcut-dismiss'),
      linkShortcutSetup: document.getElementById('link-shortcut-setup'),

      setSensitivity: document.getElementById('set-sensitivity'),
      valSensitivity: document.getElementById('val-sensitivity'),
      setAccel: document.getElementById('set-accel'),
      valAccel: document.getElementById('val-accel'),
      setSmoothing: document.getElementById('set-smoothing'),
      valSmoothing: document.getElementById('val-smoothing'),
      setScrollSpeed: document.getElementById('set-scroll-speed'),
      valScrollSpeed: document.getElementById('val-scroll-speed'),
      setNaturalScroll: document.getElementById('set-natural-scroll'),
      setInertialScroll: document.getElementById('set-inertial-scroll'),
      setTapClick: document.getElementById('set-tap-click'),
      setHaptics: document.getElementById('set-haptics'),
      setWakeLock: document.getElementById('set-wakelock')
    };

    this._drawerShortcutDefaultLabel = this.el.btnDrawerShortcut?.textContent?.trim() || 'Create Home Screen Shortcut';
    this.el.wsEndpoint.value = getDefaultEndpoint();
    if (this.el.btpanEndpoint) {
      this.el.btpanEndpoint.value = getDefaultBtPanEndpoint();
    }
    this.el.deviceName.value = localStorage.getItem(DEVICE_NAME_KEY) || 'Phone';
    this._clearPinMemory();
  }

  _initControllers() {
    this.trackpad = new TrackpadController({
      surface: this.el.trackpadSurface,
      touchRipple: this.el.touchRipple,
      dragBadge: this.el.dragBadge,
      mouseButtons: this.el.mouseButtons,
      getTransport: () => this.transport,
      isAuthenticated: () => this.authenticated,
      getSettings: () => this.settings,
      getModMask: () => this.keyboard?.getActiveModMask() || 0,
      consumeMods: () => this.keyboard?.consumeOneShotMods() || 0,
      vibrate: (ms) => this.vibrate(ms)
    });

    this.keyboard = new KeyboardController({
      dock: this.el.keyboardDock,
      kbInput: this.el.kbInput,
      btnBksp: this.el.btnKbBksp,
      btnEnter: this.el.btnKbEnter,
      modButtons: this.el.modButtons,
      tabs: this.el.kbTabs,
      views: this.el.kbViews,
      getTransport: () => this.transport,
      isAuthenticated: () => this.authenticated,
      vibrate: (ms) => this.vibrate(ms)
    });

    this.joystick = new JoystickController({
      deck: this.el.joystickDeck,
      leftStickEl: this.el.joyLeftStick,
      leftKnobEl: this.el.joyLeftKnob,
      rightStickEl: this.el.joyRightStick,
      rightKnobEl: this.el.joyRightKnob,
      buttons: this.el.joyButtons,
      getTransport: () => this.transport,
      isAuthenticated: () => this.authenticated,
      vibrate: (ms) => this.vibrate(ms),
      onConfigChange: (cfg, vigem) => this._syncJoystickUi(cfg, vigem)
    });
  }

  _bindUi() {
    this.el.statusPill.addEventListener('click', () => this.openConnectModal());
    this.el.btnBannerConnect.addEventListener('click', () => this.openConnectModal());
    this.el.btnCloseModal.addEventListener('click', () => this.closeConnectModal());

    this.el.btnToggleJoystick?.addEventListener('click', () => {
      this.settings.joystickMode = !this.settings.joystickMode;
      saveSettings(this.settings);
      this._applyKeyboardVisibility();
      this.vibrate(8);
    });

    this.el.btnToggleKb.addEventListener('click', () => {
      if (this.settings.joystickMode) {
        this.settings.joystickMode = false;
        this.settings.keyboardOpen = true;
      } else {
        this.settings.keyboardOpen = !this.settings.keyboardOpen;
      }
      saveSettings(this.settings);
      this._applyKeyboardVisibility();
      this.vibrate(6);
    });

    this.el.btnJoyModeKbm?.addEventListener('click', () => {
      this.joystick.setMode('kbm');
      this.vibrate(6);
    });
    this.el.btnJoyModeXbox?.addEventListener('click', () => {
      this.joystick.setMode('xbox');
      this.vibrate(6);
    });
    this.el.btnJoystickConfig?.addEventListener('click', () => {
      this._renderJoystickBindingsModal();
      if (this.el.joystickModal) this.el.joystickModal.hidden = false;
    });
    this.el.btnCloseJoystickModal?.addEventListener('click', () => {
      if (this.el.joystickModal) this.el.joystickModal.hidden = true;
    });
    this.el.btnJoyDone?.addEventListener('click', () => {
      if (this.el.joystickModal) this.el.joystickModal.hidden = true;
    });
    this.el.joystickModal?.addEventListener('click', (e) => {
      if (e.target === this.el.joystickModal) {
        this.el.joystickModal.hidden = true;
      }
    });
    this.el.joyCfgLeftStick?.addEventListener('change', (e) => {
      this.joystick.updateConfig({ leftStickMode: e.target.value });
    });
    this.el.joyCfgRightStick?.addEventListener('change', (e) => {
      this.joystick.updateConfig({ rightStickMode: e.target.value });
    });
    this.el.joyCfgDeadzone?.addEventListener('input', (e) => {
      const pct = Number(e.target.value);
      if (this.el.joyValDeadzone) this.el.joyValDeadzone.textContent = `${pct}%`;
      this.joystick.updateConfig({ deadzone: pct / 100 });
    });
    this.el.joyCfgAimSpeed?.addEventListener('input', (e) => {
      const val = Number(e.target.value);
      if (this.el.joyValAimSpeed) this.el.joyValAimSpeed.textContent = String(val);
      this.joystick.updateConfig({ aimSpeed: val });
    });
    this.el.btnJoyResetBindings?.addEventListener('click', () => {
      this.joystick.resetBindings();
      this._renderJoystickBindingsModal();
      this.vibrate(10);
    });

    this.el.btnInstallShortcut?.addEventListener('click', () => this.triggerInstallOrShortcut());
    this.el.btnModalShortcut?.addEventListener('click', () => this.triggerInstallOrShortcut());
    this.el.btnDrawerShortcut?.addEventListener('click', () => this.triggerInstallOrShortcut());
    this.el.btnShortcutInstallNow?.addEventListener('click', () => this.triggerInstallOrShortcut());
    this.el.btnCloseShortcutModal?.addEventListener('click', () => this.closeShortcutModal());
    this.el.btnShortcutDismiss?.addEventListener('click', () => this.closeShortcutModal());
    this.el.shortcutModal?.addEventListener('click', (e) => {
      if (e.target === this.el.shortcutModal) {
        this.closeShortcutModal();
      }
    });

    window.addEventListener('beforeinstallprompt', (e) => {
      e.preventDefault();
      window.__mobkeyInstallPrompt = e;
      this._deferredInstallPrompt = e;
      this._updateInstallUi();
    });

    window.addEventListener('appinstalled', () => {
      window.__mobkeyInstallPrompt = null;
      window.__mobkeyAppInstalled = true;
      this._deferredInstallPrompt = null;
      this._appInstalled = true;
      this._installVerifyTimedOut = false;
      if (this._installVerifyTimer) {
        clearTimeout(this._installVerifyTimer);
        this._installVerifyTimer = null;
      }
      this.closeShortcutModal();
      this._updateInstallUi();
    });

    const standaloneMq = window.matchMedia?.('(display-mode: standalone)');
    standaloneMq?.addEventListener?.('change', () => this._updateInstallUi());

    this.el.btnWakeLock.addEventListener('click', () => {
      this.settings.wakeLock = !this.settings.wakeLock;
      saveSettings(this.settings);
      this.el.setWakeLock.checked = this.settings.wakeLock;
      this._syncWakeLock();
      this.vibrate(6);
    });

    this.el.btnSettings.addEventListener('click', () => this.openSettings());
    this.el.btnCloseSettings.addEventListener('click', () => this.closeSettings());
    this.el.settingsBackdrop.addEventListener('click', () => this.closeSettings());

    this.el.btnDrawerConnect.addEventListener('click', () => {
      this.closeSettings();
      this.openConnectModal();
    });
    this.el.btnDrawerDisconnect.addEventListener('click', () => {
      this._userDisconnected = true;
      this._cancelReconnect();
      this.disconnect('Disconnected');
      this.closeSettings();
      this.openConnectModal();
    });
    this.el.setAutoConnect?.addEventListener('change', () => {
      this.settings.autoConnect = this.el.setAutoConnect.checked;
      saveSettings(this.settings);
    });
    this.el.btnDrawerForgetTrust?.addEventListener('click', () => {
      this._userDisconnected = true;
      this._cancelReconnect();
      if (this._currentServerId && this._trustedServers[this._currentServerId]) {
        this._removeTrustedToken(this._currentServerId);
      } else {
        this._clearAllTrustedTokens();
      }
      if (this.authenticated) {
        this.disconnect();
        this.closeSettings();
        this.openConnectModal();
        this._showTransportStep();
        this._showConnectError('Saved PC trust cleared on this phone.', 'warn');
      }
    });

    // Transport selector tabs
    this.el.tabWs.addEventListener('click', () => this._selectTransport('ws'));
    this.el.tabBtPan?.addEventListener('click', () => this._selectTransport('btpan'));
    this.el.tabBle.addEventListener('click', () => this._selectTransport('ble'));

    this.el.wsEndpoint.addEventListener('input', () => {
      this._cancelAutoConnect();
      this._updateSetupLinks();
      this._renderIpChips();
    });
    this.el.btpanEndpoint?.addEventListener('input', () => {
      this._cancelAutoConnect();
      this._updateSetupLinks();
      this._renderIpChips();
    });
    this.el.btpanEndpoint?.addEventListener('keydown', (e) => {
      if (e.key === 'Enter') {
        e.preventDefault();
        this._startConnect();
      }
    });

    this.el.deviceName.addEventListener('change', () => {
      try {
        localStorage.setItem(DEVICE_NAME_KEY, this.el.deviceName.value.trim() || 'Phone');
      } catch {}
    });

    this.el.btnConnect.addEventListener('click', () => this._startConnect());
    this.el.wsEndpoint.addEventListener('keydown', (e) => {
      if (e.key === 'Enter') {
        e.preventDefault();
        this._startConnect();
      }
    });

    // PIN input handling (never saved/cached!)
    this.el.pinInput.addEventListener('input', () => {
      this.el.pinInput.value = this.el.pinInput.value.replace(/\D/g, '').slice(0, 6);
    });
    this.el.pinInput.addEventListener('keydown', (e) => {
      if (e.key === 'Enter') {
        e.preventDefault();
        this._submitPin();
      }
    });
    this.el.btnVerifyPin.addEventListener('click', () => this._submitPin());
    this.el.btnCancelPin.addEventListener('click', () => {
      this._userDisconnected = true;
      this._cancelReconnect();
      this.disconnect('Cancelled');
      this._showTransportStep();
    });

    // Settings bindings
    this.el.setSensitivity.addEventListener('input', () => {
      this.settings.sensitivity = Number(this.el.setSensitivity.value);
      this.el.valSensitivity.textContent = `${this.settings.sensitivity.toFixed(1)}x`;
      saveSettings(this.settings);
    });
    this.el.setAccel.addEventListener('input', () => {
      this.settings.acceleration = Number(this.el.setAccel.value);
      this.el.valAccel.textContent = this.settings.acceleration.toFixed(1);
      saveSettings(this.settings);
    });
    this.el.setSmoothing.addEventListener('input', () => {
      const pct = clampNum(this.el.setSmoothing.value, 0, 100, 55);
      this.settings.smoothing = pct / 100;
      this.el.valSmoothing.textContent = `${Math.round(pct)}%`;
      saveSettings(this.settings);
      if (this.authenticated) {
        this.transport?.sendConfig(Math.round(this.settings.smoothing * 100));
      }
    });
    this.el.setScrollSpeed.addEventListener('input', () => {
      this.settings.scrollSpeed = Number(this.el.setScrollSpeed.value);
      this.el.valScrollSpeed.textContent = `${this.settings.scrollSpeed.toFixed(1)}x`;
      saveSettings(this.settings);
    });
    this.el.setNaturalScroll.addEventListener('change', () => {
      this.settings.naturalScroll = this.el.setNaturalScroll.checked;
      saveSettings(this.settings);
    });
    this.el.setInertialScroll.addEventListener('change', () => {
      this.settings.inertialScroll = this.el.setInertialScroll.checked;
      saveSettings(this.settings);
    });
    this.el.setTapClick.addEventListener('change', () => {
      this.settings.tapToClick = this.el.setTapClick.checked;
      saveSettings(this.settings);
    });
    this.el.setHaptics.addEventListener('change', () => {
      this.settings.haptics = this.el.setHaptics.checked;
      saveSettings(this.settings);
    });
    this.el.setWakeLock.addEventListener('change', () => {
      this.settings.wakeLock = this.el.setWakeLock.checked;
      saveSettings(this.settings);
      this._syncWakeLock();
    });

    document.addEventListener('visibilitychange', () => {
      if (document.visibilityState === 'visible') {
        this._syncWakeLock();
        if (!this.authenticated && !this.connecting && !this._userDisconnected && this._wasAuthedDrop) {
          this._tryAutoConnectOnLaunch();
        }
      }
    });

    const syncTypingLayout = () => {
      if (!this.el.appShell) return;
      const focused = document.activeElement === this.el.kbInput;
      const isPortrait = window.matchMedia?.('(orientation: portrait)')?.matches ?? (window.innerHeight >= window.innerWidth);
      const vv = window.visualViewport;
      const compactHeight = vv ? vv.height < 580 : window.innerHeight < 580;
      this.el.appShell.classList.toggle('kb-typing', Boolean(focused && isPortrait && compactHeight));
    };

    this.el.kbInput?.addEventListener('focus', () => {
      syncTypingLayout();
      setTimeout(syncTypingLayout, 180);
    });
    this.el.kbInput?.addEventListener('blur', () => {
      setTimeout(syncTypingLayout, 60);
    });
    window.visualViewport?.addEventListener('resize', syncTypingLayout);
    window.addEventListener('resize', syncTypingLayout);
  }

  _applySettingsToUi() {
    this.el.setSensitivity.value = String(this.settings.sensitivity);
    this.el.valSensitivity.textContent = `${this.settings.sensitivity.toFixed(1)}x`;
    this.el.setAccel.value = String(this.settings.acceleration);
    this.el.valAccel.textContent = this.settings.acceleration.toFixed(1);
    const smoothingPct = Math.round(this.settings.smoothing * 100);
    this.el.setSmoothing.value = String(smoothingPct);
    this.el.valSmoothing.textContent = `${smoothingPct}%`;
    this.el.setScrollSpeed.value = String(this.settings.scrollSpeed);
    this.el.valScrollSpeed.textContent = `${this.settings.scrollSpeed.toFixed(1)}x`;
    this.el.setNaturalScroll.checked = this.settings.naturalScroll;
    this.el.setInertialScroll.checked = this.settings.inertialScroll;
    this.el.setTapClick.checked = this.settings.tapToClick;
    this.el.setHaptics.checked = this.settings.haptics;
    this.el.setWakeLock.checked = this.settings.wakeLock;
    if (this.el.setAutoConnect) {
      this.el.setAutoConnect.checked = this.settings.autoConnect;
    }
    this._applyKeyboardVisibility();
    this._syncJoystickUi(this.joystick.config, this.joystick.vigemInstalled);
    this._updateWakeLockIcon();
  }

  _applyKeyboardVisibility() {
    const joy = Boolean(this.settings.joystickMode);
    const open = !joy && this.settings.keyboardOpen;
    if (this.el.joystickDeck) this.el.joystickDeck.hidden = !joy;
    if (this.el.trackpadSection) this.el.trackpadSection.hidden = joy;
    this.el.keyboardDock.hidden = !open;
    this.el.btnToggleKb.classList.toggle('active', open);
    this.el.btnToggleKb.setAttribute('aria-pressed', open ? 'true' : 'false');
    if (this.el.btnToggleJoystick) {
      this.el.btnToggleJoystick.classList.toggle('active', joy);
      this.el.btnToggleJoystick.setAttribute('aria-pressed', joy ? 'true' : 'false');
    }
    this.joystick?.setActive(joy);
  }

  _syncJoystickUi(cfg, vigemInstalled) {
    if (!cfg) return;
    const isXbox = cfg.mode === 'xbox';
    if (this.el.btnJoyModeKbm) {
      this.el.btnJoyModeKbm.classList.toggle('active', !isXbox);
      this.el.btnJoyModeKbm.setAttribute('aria-selected', !isXbox ? 'true' : 'false');
    }
    if (this.el.btnJoyModeXbox) {
      this.el.btnJoyModeXbox.classList.toggle('active', isXbox);
      this.el.btnJoyModeXbox.setAttribute('aria-selected', isXbox ? 'true' : 'false');
    }
    if (this.el.joyDriverPill) {
      this.el.joyDriverPill.hidden = !(isXbox && vigemInstalled === false);
    }
  }

  _renderJoystickBindingsModal() {
    const cfg = this.joystick.config;
    if (this.el.joyCfgLeftStick) this.el.joyCfgLeftStick.value = cfg.leftStickMode;
    if (this.el.joyCfgRightStick) this.el.joyCfgRightStick.value = cfg.rightStickMode;
    const dzPct = Math.round(cfg.deadzone * 100);
    if (this.el.joyCfgDeadzone) this.el.joyCfgDeadzone.value = String(dzPct);
    if (this.el.joyValDeadzone) this.el.joyValDeadzone.textContent = `${dzPct}%`;
    if (this.el.joyCfgAimSpeed) this.el.joyCfgAimSpeed.value = String(cfg.aimSpeed);
    if (this.el.joyValAimSpeed) this.el.joyValAimSpeed.textContent = String(cfg.aimSpeed);

    const grid = this.el.joyBindingsGrid;
    if (!grid) return;
    grid.innerHTML = '';
    const order = ['A', 'B', 'X', 'Y', 'LB', 'RB', 'LT', 'RT', 'L3', 'R3', 'START', 'BACK', 'DPAD_UP', 'DPAD_DOWN', 'DPAD_LEFT', 'DPAD_RIGHT'];
    for (const name of order) {
      const row = document.createElement('div');
      row.className = 'joy-bind-item';
      const label = document.createElement('span');
      label.className = 'joy-bind-label';
      label.textContent = name.replace('DPAD_', 'D-');
      const sel = document.createElement('select');
      sel.className = 'joy-select';
      for (const ch of KEY_CHOICES) {
        const opt = document.createElement('option');
        opt.value = ch.id;
        opt.textContent = ch.label;
        if (cfg.bindings[name] === ch.id) opt.selected = true;
        sel.appendChild(opt);
      }
      sel.addEventListener('change', (e) => {
        const nextBindings = { ...this.joystick.config.bindings, [name]: e.target.value };
        this.joystick.updateConfig({ bindings: nextBindings });
      });
      row.appendChild(label);
      row.appendChild(sel);
      grid.appendChild(row);
    }
  }

  _isStandalone() {
    return Boolean(
      this._appInstalled ||
      window.matchMedia?.('(display-mode: standalone)')?.matches ||
      window.navigator.standalone === true
    );
  }

  _updateInstallUi() {
    const standalone = this._isStandalone();
    if (this.el.btnInstallShortcut) {
      this.el.btnInstallShortcut.hidden = standalone;
    }
    if (this.el.btnModalShortcut) {
      this.el.btnModalShortcut.hidden = standalone;
    }
    if (this.el.btnDrawerShortcut) {
      this.el.btnDrawerShortcut.disabled = standalone;
      this.el.btnDrawerShortcut.textContent = standalone
        ? 'Installed on Home Screen'
        : this._drawerShortcutDefaultLabel;
    }
    if (this.el.shortcutStatusText) {
      if (standalone) {
        this.el.shortcutStatusText.textContent = 'Installed on Home Screen (Standalone mode)';
      } else if (this._deferredInstallPrompt) {
        this.el.shortcutStatusText.textContent = '1-tap install ready — add MobKey to your Android Home Screen';
      } else if (this._swStatus === 'ssl-error') {
        this.el.shortcutStatusText.textContent = 'Install the Root CA on :8440/setup first so Chrome can install the app';
      } else {
        this.el.shortcutStatusText.textContent = 'Tap below to install or use Chrome (⋮ → Add to home screen)';
      }
    }
    if (this.el.btnShortcutInstallNow) {
      this.el.btnShortcutInstallNow.hidden = standalone || !this._deferredInstallPrompt;
    }
    if (this.el.shortcutDiagMsg) {
      const diag = this.el.shortcutDiagMsg;
      diag.classList.remove('warn', 'error');
      if (!standalone && this._swStatus === 'ssl-error') {
        diag.hidden = false;
        diag.classList.add('warn');
        diag.textContent =
          'Chrome blocked PWA app install because this HTTPS certificate is not yet trusted. ' +
          'Install the Root CA below (:8440/setup) and reopen Chrome, OR use Chrome ⋮ → Add to home screen → Create shortcut.';
      } else if (!standalone && this._installVerifyTimedOut) {
        diag.hidden = false;
        diag.classList.add('warn');
        diag.textContent =
          'Android did not finish the WebAPK install (common on local Wi-Fi IPs or custom CA). ' +
          'Tap Chrome ⋮ → Add to home screen → Create shortcut instead — it creates the icon immediately.';
      } else if (!standalone && !this._deferredInstallPrompt) {
        diag.hidden = false;
        diag.classList.add('warn');
        diag.textContent =
          'Tap Chrome ⋮ → Add to home screen → Create shortcut to pin MobKey directly to your Home Screen.';
      } else {
        diag.hidden = true;
        diag.textContent = '';
      }
    }
  }

  async triggerInstallOrShortcut() {
    if (this._isStandalone()) {
      this._updateInstallUi();
      return;
    }
    const promptEvt = this._deferredInstallPrompt || window.__mobkeyInstallPrompt;
    if (promptEvt) {
      this._deferredInstallPrompt = null;
      window.__mobkeyInstallPrompt = null;
      this._installVerifyTimedOut = false;
      if (this._installVerifyTimer) {
        clearTimeout(this._installVerifyTimer);
        this._installVerifyTimer = null;
      }
      try {
        await promptEvt.prompt();
        const choice = await promptEvt.userChoice;
        if (choice?.outcome === 'accepted') {
          this.closeShortcutModal();
          this._installVerifyTimer = setTimeout(() => {
            this._installVerifyTimer = null;
            if (!this._isStandalone()) {
              this._installVerifyTimedOut = true;
              this._openShortcutModal();
            }
          }, 3500);
        }
      } catch {}
      this._updateInstallUi();
      return;
    }
    this.closeSettings();
    this._openShortcutModal();
  }

  _openShortcutModal() {
    this._updateSetupLinks();
    this._updateInstallUi();
    if (this.el.shortcutModal) {
      this.el.shortcutModal.hidden = false;
    }
  }

  closeShortcutModal() {
    if (this.el.shortcutModal) {
      this.el.shortcutModal.hidden = true;
    }
  }

  _selectTransport(id) {
    this._cancelAutoConnect();
    this.selectedTransportId = (id === 'ble' || id === 'btpan') ? id : 'ws';
    try { localStorage.setItem(TRANSPORT_KEY, this.selectedTransportId); } catch {}
    this._syncTransportTabs();
    this._updateSetupLinks();
    this._hideConnectError();
  }

  _syncTransportTabs() {
    const mode = this.selectedTransportId;
    const isWs = mode === 'ws';
    const isBtPan = mode === 'btpan';
    const isBle = mode === 'ble';

    this.el.tabWs.classList.toggle('active', isWs);
    this.el.tabWs.setAttribute('aria-selected', isWs ? 'true' : 'false');
    if (this.el.tabBtPan) {
      this.el.tabBtPan.classList.toggle('active', isBtPan);
      this.el.tabBtPan.setAttribute('aria-selected', isBtPan ? 'true' : 'false');
    }
    this.el.tabBle.classList.toggle('active', isBle);
    this.el.tabBle.setAttribute('aria-selected', isBle ? 'true' : 'false');

    this.el.panelWs.hidden = !isWs;
    if (this.el.panelBtPan) {
      this.el.panelBtPan.hidden = !isBtPan;
    }
    this.el.panelBle.hidden = !isBle;

    if (isBle && !BleTransport.isSupported()) {
      this.el.bleSupportMsg.classList.add('warn');
      this.el.bleSupportMsg.textContent =
        'Web Bluetooth is unavailable in this browser. Switch to Bluetooth PAN or Wi-Fi instead.';
    } else {
      this.el.bleSupportMsg.classList.remove('warn');
      this.el.bleSupportMsg.innerHTML =
        'Direct Web Bluetooth GATT works only if your PC Bluetooth adapter supports the <strong>BLE Peripheral</strong> role. ' +
        'If no device appears when scanning, switch to the <strong>Bluetooth PAN</strong> tab instead.';
    }

    if (isBle) {
      this.el.btnConnect.textContent = 'Scan & Pair BLE GATT';
    } else if (isBtPan) {
      this.el.btnConnect.textContent = 'Connect via Bluetooth PAN';
    } else {
      this.el.btnConnect.textContent = 'Connect via Wi-Fi';
    }
  }

  _getActiveHostForLinks() {
    if (this.selectedTransportId === 'btpan' && this.el.btpanEndpoint?.value?.trim()) {
      return extractHostOnly(this.el.btpanEndpoint.value);
    }
    return extractHostOnly(this.el.wsEndpoint.value);
  }

  _updateSetupLinks() {
    const host = this._getActiveHostForLinks();
    const setupUrl = `http://${host}:8440/setup`;
    if (this.el.linkOpenSetup) {
      this.el.linkOpenSetup.href = setupUrl;
      this.el.linkOpenSetup.target = '_blank';
      this.el.linkOpenSetup.rel = 'noopener';
    }
    if (this.el.btnDrawerSetup) {
      this.el.btnDrawerSetup.href = setupUrl;
    }
    if (this.el.linkShortcutSetup) {
      this.el.linkShortcutSetup.href = setupUrl;
      this.el.linkShortcutSetup.target = '_blank';
      this.el.linkShortcutSetup.rel = 'noopener';
    }
  }

  async _discoverEndpoints() {
    try {
      const res = await fetch('/api/info', { cache: 'no-store' });
      if (!res.ok) return;
      const info = await res.json();
      if (typeof info?.vigemInstalled === 'boolean') {
        this.joystick?.setVigemInstalled(info.vigemInstalled);
      }
      const port = info?.httpsPort || 8443;
      const list = Array.isArray(info?.interfaces) ? info.interfaces : [];

      const wifi = [];
      const btpan = [];
      for (const item of list) {
        if (!item?.ip) continue;
        const addr = `${item.ip}:${port}`;
        if (item.kind === 'bluetooth-pan') {
          if (!btpan.includes(addr)) btpan.push(addr);
        } else {
          if (!wifi.includes(addr)) wifi.push(addr);
        }
      }

      if (wifi.length > 0 || btpan.length > 0) {
        this._knownIps = {
          wifi: wifi.length > 0 ? wifi : this._knownIps.wifi,
          btpan: btpan.length > 0 ? btpan : this._knownIps.btpan
        };
        saveKnownIps(this._knownIps);
        if (btpan.length > 0 && this.el.btpanEndpoint && !this.el.btpanEndpoint.value.trim()) {
          this.el.btpanEndpoint.value = btpan[0];
          try { localStorage.setItem(BTPAN_ENDPOINT_KEY, btpan[0]); } catch {}
        }
        this._renderIpChips();
      }
    } catch {}
  }

  _renderIpChips() {
    this._renderChipGroup(this.el.wsIpChips, this._knownIps.wifi, this.el.wsEndpoint);
    this._renderChipGroup(this.el.btpanIpChips, this._knownIps.btpan, this.el.btpanEndpoint);
  }

  _renderChipGroup(container, list, inputEl) {
    if (!container || !inputEl) return;
    const items = Array.isArray(list) ? list : [];
    container.innerHTML = '';
    if (items.length === 0) {
      container.hidden = true;
      return;
    }
    container.hidden = false;
    const current = inputEl.value.trim();
    for (const addr of items) {
      const btn = document.createElement('button');
      btn.type = 'button';
      btn.className = `ip-chip${addr === current ? ' active' : ''}`;
      btn.textContent = addr;
      btn.addEventListener('click', () => {
        this._cancelAutoConnect();
        inputEl.value = addr;
        this._updateSetupLinks();
        this._renderIpChips();
      });
      container.appendChild(btn);
    }
  }

  vibrate(ms = 8) {
    if (!this.settings.haptics || typeof navigator.vibrate !== 'function') return;
    try { navigator.vibrate(ms); } catch {}
  }

  openConnectModal() {
    this.el.connectModal.hidden = false;
    if (this.transport?.isConnected() && !this.authenticated && !this._awaitingServerHello && !this._triedTokenAuth) {
      this._showPinStep();
    } else {
      this._showTransportStep();
    }
  }

  closeConnectModal() {
    this.el.connectModal.hidden = true;
  }

  openSettings() {
    this.el.settingsBackdrop.hidden = false;
    this.el.settingsDrawer.hidden = false;
  }

  closeSettings() {
    this.el.settingsBackdrop.hidden = true;
    this.el.settingsDrawer.hidden = true;
  }

  _showTransportStep() {
    this.el.stepTransport.hidden = false;
    this.el.stepPin.hidden = true;
    this._clearPinMemory();
    this._stopLockoutCountdown();
    this.el.btnConnect.disabled = false;
    this._syncTransportTabs();
  }

  _showPinStep() {
    this.el.stepTransport.hidden = true;
    this.el.stepPin.hidden = false;
    this._clearPinMemory();
    this.el.pinStatus.hidden = true;
    this.el.btnVerifyPin.disabled = false;
    this.el.pinPromptLabel.textContent = 'Enter the 6-digit PIN shown on your PC Companion window:';
    requestAnimationFrame(() => this.el.pinInput.focus());
  }

  _clearPinMemory() {
    this.el.pinInput.value = '';
  }

  _showConnectError(msg, kind = 'error') {
    this.el.connectError.textContent = msg;
    this.el.connectError.className = `modal-msg${kind ? ` ${kind}` : ''}`;
    this.el.connectError.hidden = false;
  }

  _hideConnectError() {
    this.el.connectError.hidden = true;
    this.el.connectError.textContent = '';
    this.el.connectError.className = 'modal-msg error';
  }

  _showPinStatus(msg, kind = '') {
    this.el.pinStatus.textContent = msg;
    this.el.pinStatus.className = `modal-msg${kind ? ` ${kind}` : ''}`;
    this.el.pinStatus.hidden = false;
  }

  _getTrustedTokenBytes(serverId) {
    if (!serverId) return null;
    const entry = this._trustedServers[serverId.toLowerCase()];
    if (!entry || !entry.tokenHex) return null;
    return hexToBytes(entry.tokenHex);
  }

  _saveTrustedToken(serverId, tokenBytes) {
    if (!serverId || !(tokenBytes instanceof Uint8Array) || tokenBytes.length !== 16) return;
    const sid = serverId.toLowerCase();
    const devName = this.el.deviceName?.value?.trim() || 'Phone';
    this._trustedServers[sid] = {
      tokenHex: bytesToHex(tokenBytes),
      deviceName: devName,
      savedAt: Date.now()
    };
    saveTrustedServers(this._trustedServers);
    this._updateTrustUi();
  }

  _removeTrustedToken(serverId) {
    if (!serverId) return;
    const sid = serverId.toLowerCase();
    if (Object.prototype.hasOwnProperty.call(this._trustedServers, sid)) {
      delete this._trustedServers[sid];
      saveTrustedServers(this._trustedServers);
      this._updateTrustUi();
    }
  }

  _clearAllTrustedTokens() {
    this._trustedServers = {};
    saveTrustedServers(this._trustedServers);
    this._updateTrustUi();
  }

  _hasAnyTrustedServer() {
    return Object.keys(this._trustedServers).length > 0;
  }

  _updateTrustUi() {
    if (!this.el.drawerTrustInfo || !this.el.btnDrawerForgetTrust) return;
    const count = Object.keys(this._trustedServers).length;
    const hasCurrent = Boolean(this._currentServerId && this._trustedServers[this._currentServerId.toLowerCase()]);
    if (this.authenticated && hasCurrent) {
      this.el.drawerTrustInfo.textContent = 'Trusted (PIN skipped)';
      this.el.btnDrawerForgetTrust.textContent = 'Forget This PC Trust';
      this.el.btnDrawerForgetTrust.hidden = false;
    } else if (this.authenticated) {
      this.el.drawerTrustInfo.textContent = 'This session only';
      this.el.btnDrawerForgetTrust.hidden = count === 0;
      this.el.btnDrawerForgetTrust.textContent = `Forget Saved PCs (${count})`;
    } else if (count > 0) {
      this.el.drawerTrustInfo.textContent = `${count} trusted PC${count === 1 ? '' : 's'} saved`;
      this.el.btnDrawerForgetTrust.textContent = count === 1 ? 'Forget Saved PC Trust' : `Forget All Saved PCs (${count})`;
      this.el.btnDrawerForgetTrust.hidden = false;
    } else {
      this.el.drawerTrustInfo.textContent = 'Not saved';
      this.el.btnDrawerForgetTrust.hidden = true;
    }
  }

  _cancelReconnect() {
    if (this._reconnectTimer) {
      clearTimeout(this._reconnectTimer);
      this._reconnectTimer = null;
    }
    this._reconnectAttempt = 0;
    this._wasAuthedDrop = false;
  }

  _cancelAutoConnect() {
    this._cancelReconnect();
    if (!this._isAutoConnecting) return;
    this.disconnect();
    this._syncTransportTabs();
    this.el.btnConnect.disabled = false;
  }

  _tryAutoConnectOnLaunch() {
    if (!this.settings.autoConnect) return;
    if (this.selectedTransportId !== 'ws' && this.selectedTransportId !== 'btpan') return;
    if (!this._hasAnyTrustedServer()) return;
    const endpoint = this.selectedTransportId === 'btpan'
      ? (this.el.btpanEndpoint?.value || '').trim()
      : (this.el.wsEndpoint?.value || '').trim();
    if (!endpoint) return;
    this._startConnect({ isAuto: true });
  }

  async _startConnect({ isAuto = false, isReconnect = false } = {}) {
    if (this.connecting) {
      if (this._isAutoConnecting && !isAuto) {
        this.disconnect();
      } else {
        return;
      }
    }
    if (!isReconnect) {
      this._cancelReconnect();
    }
    this._userDisconnected = false;
    this._hideConnectError();

    const devName = this.el.deviceName.value.trim() || 'Phone';
    try { localStorage.setItem(DEVICE_NAME_KEY, devName); } catch {}

    this.disconnect();
    this._kickedNotice = '';
    this._isAutoConnecting = isAuto;

    let transport = null;
    const handlers = {
      onOpen: () => {
        if (this.transport !== transport) return;
        this._onTransportOpen();
      },
      onPacket: (pkt) => {
        if (this.transport !== transport) return;
        this._onServerPacket(pkt);
      },
      onClose: (info) => {
        if (this.transport !== transport) return;
        this._onTransportClose(info);
      },
      onError: (msg) => {
        if (this.transport !== transport) return;
        if (!this.authenticated) {
          this._showConnectError(
            isAuto ? 'Could not reach last PC automatically. Tap Connect to retry.' : msg,
            isAuto ? 'warn' : 'error'
          );
        }
      }
    };

    let targetEndpoint = '';
    if (this.selectedTransportId === 'ble') {
      transport = new BleTransport(handlers);
    } else if (this.selectedTransportId === 'btpan') {
      targetEndpoint = (this.el.btpanEndpoint?.value || '').trim();
      try {
        buildWssUrl(targetEndpoint);
        localStorage.setItem(BTPAN_ENDPOINT_KEY, targetEndpoint);
      } catch (err) {
        this._isAutoConnecting = false;
        this._showConnectError('Enter the PC Bluetooth PAN IP shown in MobKey Companion (e.g. 192.168.44.x:8443).');
        return;
      }
      transport = new WsTransport(handlers);
      transport.label = 'Bluetooth PAN';
    } else {
      targetEndpoint = this.el.wsEndpoint.value.trim();
      try {
        buildWssUrl(targetEndpoint);
        localStorage.setItem(ENDPOINT_KEY, targetEndpoint);
      } catch (err) {
        this._isAutoConnecting = false;
        this._showConnectError(err.message);
        return;
      }
      transport = new WsTransport(handlers);
    }

    this.transport = transport;
    this.connecting = true;
    this.el.btnConnect.disabled = true;
    this.el.btnConnect.textContent = isAuto ? 'Auto-connecting...' : 'Connecting...';
    this._updateConnectionUi();

    try {
      await transport.connect({ endpoint: targetEndpoint });
    } catch {
      if (this.transport !== transport) return;
      this.connecting = false;
      this._isAutoConnecting = false;
      this.transport = null;
      this._syncTransportTabs();
      this.el.btnConnect.disabled = false;
      this._updateConnectionUi();
      if (isReconnect) {
        this._scheduleReconnect();
      }
    }
  }

  _onTransportOpen() {
    this.connecting = false;
    this.authenticated = false;
    this._triedTokenAuth = false;
    this._awaitingServerHello = true;
    this._clearPinMemory();
    this._updateConnectionUi();
    if (this._helloFallbackTimer) {
      clearTimeout(this._helloFallbackTimer);
    }
    this._helloFallbackTimer = setTimeout(() => {
      this._helloFallbackTimer = null;
      if (this._awaitingServerHello && this.transport?.isConnected() && !this.authenticated) {
        this._awaitingServerHello = false;
        this.openConnectModal();
        this._showPinStep();
      }
    }, 2000);
  }

  _submitPin() {
    if (this.el.btnVerifyPin.disabled) return;
    if (!this.transport?.isConnected()) {
      this._showTransportStep();
      this._showConnectError('Connection lost. Please reconnect.');
      return;
    }

    const pin = this.el.pinInput.value.replace(/\D/g, '');
    if (pin.length !== 6) {
      this._showPinStatus('Please enter the full 6-digit PIN.', 'warn');
      this.vibrate(25);
      this.el.pinInput.focus();
      return;
    }

    const devName = this.el.deviceName.value.trim() || 'Phone';
    this.el.btnVerifyPin.disabled = true;
    this._showPinStatus('Verifying PIN...');
    this.transport.sendAuth(pin, devName);
  }

  _onServerPacket(pkt) {
    if (pkt.type === 'auth') {
      this._handleAuthStatus(pkt.status, pkt.detail, pkt.serverId);
    } else if (pkt.type === 'trustToken') {
      if (this._currentServerId && pkt.token instanceof Uint8Array && pkt.token.length === 16) {
        this._saveTrustedToken(this._currentServerId, pkt.token);
      }
    } else if (pkt.type === 'pong') {
      const sentAt = this._pingTimes.get(pkt.seq);
      if (typeof sentAt === 'number') {
        this._pingTimes.delete(pkt.seq);
        const rtt = Math.max(1, Math.round(performance.now() - sentAt));
        this._updatePingBadge(rtt);
      }
    } else if (pkt.type === 'notice') {
      if (pkt.code === 1) {
        this._kickedNotice = 'Disconnected by PC host.';
        this.disconnect('Disconnected by host');
        this.openConnectModal();
        this._showTransportStep();
        this._showConnectError(this._kickedNotice);
        this.vibrate(35);
      }
    }
  }

  _handleAuthStatus(status, detail, serverId = '') {
    if (this._helloFallbackTimer) {
      clearTimeout(this._helloFallbackTimer);
      this._helloFallbackTimer = null;
    }
    if (this._tokenAuthFallbackTimer) {
      clearTimeout(this._tokenAuthFallbackTimer);
      this._tokenAuthFallbackTimer = null;
    }
    this._awaitingServerHello = false;
    if (serverId) {
      this._currentServerId = serverId.toLowerCase();
    }

    if (status === AUTH_STATUS.NEED_PIN) {
      this.authenticated = false;
      this._stopPingLoop();
      this._updateConnectionUi();
      if (detail === 1) {
        if (this._currentServerId) {
          this._removeTrustedToken(this._currentServerId);
        }
        this._isAutoConnecting = false;
        this.openConnectModal();
        this._showPinStep();
        this._showPinStatus('Device trust was forgotten on PC or expired. Enter PIN to pair again.', 'warn');
        return;
      }

      const savedToken = this._currentServerId ? this._getTrustedTokenBytes(this._currentServerId) : null;
      if (savedToken && !this._triedTokenAuth) {
        this._triedTokenAuth = true;
        this._updateConnectionUi();
        const devName = this.el.deviceName.value.trim() || 'Phone';
        this.transport?.sendTokenAuth(savedToken, devName);
        this._tokenAuthFallbackTimer = setTimeout(() => {
          this._tokenAuthFallbackTimer = null;
          if (!this.authenticated && this.transport?.isConnected()) {
            this._isAutoConnecting = false;
            this.openConnectModal();
            this._showPinStep();
          }
        }, 3000);
        return;
      }

      this._isAutoConnecting = false;
      if (this.el.connectModal.hidden) {
        this.openConnectModal();
      } else if (this.el.stepPin.hidden) {
        this._showPinStep();
      }
      return;
    }

    if (status === AUTH_STATUS.OK) {
      this._stopLockoutCountdown();
      this._isAutoConnecting = false;
      this._cancelReconnect();
      this.authenticated = true;
      this._clearPinMemory();
      this.el.btnVerifyPin.disabled = false;
      this.closeConnectModal();
      this._updateConnectionUi();
      this.transport?.sendConfig(Math.round(this.settings.smoothing * 100));
      if (detail === 0 && this.el.chkRememberDevice?.checked !== false && this._currentServerId) {
        const devName = this.el.deviceName.value.trim() || 'Phone';
        this.transport?.sendTrustRequest(devName);
      }
      this._updateTrustUi();
      this._discoverEndpoints();
      this._startPingLoop();
      this._syncWakeLock();
      this.joystick?.onAuthenticated();
      this.vibrate(15);
      return;
    }

    if (status === AUTH_STATUS.BAD_PIN) {
      this.authenticated = false;
      this._isAutoConnecting = false;
      this._clearPinMemory();
      this.el.btnVerifyPin.disabled = false;
      if (this.el.connectModal.hidden || this.el.stepPin.hidden) {
        this.openConnectModal();
        this._showPinStep();
      }
      const msg = detail > 0
        ? `Wrong PIN — ${detail} attempt${detail === 1 ? '' : 's'} remaining.`
        : 'Wrong PIN. Try again.';
      this._showPinStatus(msg, 'error');
      this.vibrate([25, 40, 25]);
      this.el.pinInput.focus();
      return;
    }

    if (status === AUTH_STATUS.LOCKED_OUT) {
      this.authenticated = false;
      this._isAutoConnecting = false;
      this._clearPinMemory();
      if (this.el.connectModal.hidden || this.el.stepPin.hidden) {
        this.openConnectModal();
        this._showPinStep();
      }
      this._startLockoutCountdown(Math.max(1, detail || 30));
      this.vibrate([40, 50, 40]);
    }
  }

  _startLockoutCountdown(seconds) {
    this._stopLockoutCountdown();
    let remaining = seconds;
    this.el.btnVerifyPin.disabled = true;

    const tick = () => {
      if (remaining <= 0) {
        this._stopLockoutCountdown();
        this.el.btnVerifyPin.disabled = false;
        this._showPinStatus('Lockout expired. Enter the 6-digit PIN.', 'warn');
        this.el.pinInput.focus();
        return;
      }
      this._showPinStatus(`Too many wrong PINs. Wait ${remaining}s before retrying.`, 'error');
      remaining--;
    };

    tick();
    this._lockoutTimer = setInterval(tick, 1000);
  }

  _stopLockoutCountdown() {
    if (this._lockoutTimer) {
      clearInterval(this._lockoutTimer);
      this._lockoutTimer = null;
    }
  }

  _scheduleReconnect() {
    const delays = [600, 1500, 3000, 5000];
    if (this._reconnectAttempt >= delays.length) {
      this._wasAuthedDrop = false;
      this._reconnectAttempt = 0;
      this.openConnectModal();
      this._showTransportStep();
      const hint = this.selectedTransportId === 'btpan'
        ? 'Bluetooth PAN disconnected. Keep Android Bluetooth Tethering ON & PC PAN connected, then tap Connect.'
        : 'Connection lost. Tap Connect to retry.';
      this._showConnectError(hint, 'warn');
      return;
    }
    const waitMs = delays[this._reconnectAttempt++];
    this._updateConnectionUi();
    this._reconnectTimer = setTimeout(() => {
      this._reconnectTimer = null;
      if (!this.authenticated && !this.connecting && !this._userDisconnected) {
        this._startConnect({ isAuto: true, isReconnect: true });
      }
    }, waitMs);
  }

  _onTransportClose(info) {
    const wasAuthed = this.authenticated;
    this.disconnect();

    const canSilentReconnect = Boolean(
      wasAuthed &&
      !this._kickedNotice &&
      !this._userDisconnected &&
      this.settings.autoConnect &&
      (this.selectedTransportId === 'ws' || this.selectedTransportId === 'btpan') &&
      this._hasAnyTrustedServer()
    );

    if (canSilentReconnect) {
      this._wasAuthedDrop = true;
      this._reconnectAttempt = 0;
      this._scheduleReconnect();
      return;
    }

    this.openConnectModal();
    this._showTransportStep();
    if (this._kickedNotice) {
      this._showConnectError(this._kickedNotice);
      this._kickedNotice = '';
    } else if (wasAuthed) {
      this._showConnectError(info?.reason ? `Disconnected: ${info.reason}` : 'Connection lost. Enter PIN to reconnect.');
    }
  }

  disconnect() {
    if (this._helloFallbackTimer) {
      clearTimeout(this._helloFallbackTimer);
      this._helloFallbackTimer = null;
    }
    if (this._tokenAuthFallbackTimer) {
      clearTimeout(this._tokenAuthFallbackTimer);
      this._tokenAuthFallbackTimer = null;
    }
    this.connecting = false;
    this._isAutoConnecting = false;
    this._awaitingServerHello = false;
    this._triedTokenAuth = false;
    this._currentServerId = '';
    this.authenticated = false;
    this._stopPingLoop();
    this._stopLockoutCountdown();
    this._clearPinMemory();
    this.trackpad.reset();
    this.keyboard.reset();
    this.joystick?.releaseAll();

    if (this.transport) {
      const t = this.transport;
      this.transport = null;
      t.disconnect();
    }

    this._syncWakeLock();
    this._updatePingBadge(null);
    this._updateTrustUi();
    this._updateConnectionUi();
  }

  _startPingLoop() {
    this._stopPingLoop();
    const sendOne = () => {
      if (!this.transport?.isConnected() || !this.authenticated) return;
      const seq = this._pingSeq++ >>> 0;
      if (this._pingTimes.size > 16) {
        const oldestKey = this._pingTimes.keys().next().value;
        this._pingTimes.delete(oldestKey);
      }
      this._pingTimes.set(seq, performance.now());
      this.transport.sendPing(seq);
    };
    sendOne();
    const intervalMs = this.selectedTransportId === 'btpan' ? 1500 : 2000;
    this._pingInterval = setInterval(sendOne, intervalMs);
  }

  _stopPingLoop() {
    if (this._pingInterval) {
      clearInterval(this._pingInterval);
      this._pingInterval = null;
    }
    this._pingTimes.clear();
  }

  _updatePingBadge(rttMs) {
    const badge = this.el.pingBadge;
    badge.classList.remove('good', 'warn', 'bad');
    if (rttMs === null || !this.authenticated) {
      badge.textContent = '-- ms';
      return;
    }
    badge.textContent = `${rttMs} ms`;
    if (rttMs < 40) badge.classList.add('good');
    else if (rttMs < 120) badge.classList.add('warn');
    else badge.classList.add('bad');
  }

  _updateConnectionUi() {
    const pill = this.el.statusPill;
    pill.classList.remove('connected', 'connecting');

    if (this.authenticated && this.transport?.isConnected()) {
      pill.classList.add('connected');
      this.el.statusText.textContent = this.transport.label;
      this.el.drawerConnInfo.textContent = `Connected (${this.transport.label})`;
      this.el.btnDrawerDisconnect.disabled = false;
      this.el.lockedBanner.hidden = true;
    } else if (this.connecting || this.transport?.isConnected()) {
      pill.classList.add('connecting');
      let label = 'Connecting...';
      if (this.transport?.isConnected()) {
        label = (this._awaitingServerHello || this._triedTokenAuth) ? 'Signing in...' : 'PIN Required';
      } else if (this._isAutoConnecting || this._reconnectTimer) {
        label = this._reconnectTimer ? 'Reconnecting...' : 'Auto-connecting...';
      }
      this.el.statusText.textContent = label;
      this.el.drawerConnInfo.textContent = label;
      this.el.btnDrawerDisconnect.disabled = false;
      this.el.lockedBanner.hidden = false;
    } else {
      this.el.statusText.textContent = 'Disconnected';
      this.el.drawerConnInfo.textContent = 'Disconnected';
      this.el.btnDrawerDisconnect.disabled = true;
      this.el.lockedBanner.hidden = false;
    }
  }

  async _syncWakeLock() {
    const shouldHold = this.settings.wakeLock && this.authenticated && document.visibilityState === 'visible';
    if (!shouldHold) {
      if (this._wakeLockSentinel) {
        try { await this._wakeLockSentinel.release(); } catch {}
        this._wakeLockSentinel = null;
      }
      this._updateWakeLockIcon();
      return;
    }

    if (!this._wakeLockSentinel && 'wakeLock' in navigator && typeof navigator.wakeLock.request === 'function') {
      try {
        const sentinel = await navigator.wakeLock.request('screen');
        this._wakeLockSentinel = sentinel;
        sentinel.addEventListener('release', () => {
          if (this._wakeLockSentinel === sentinel) {
            this._wakeLockSentinel = null;
            this._updateWakeLockIcon();
          }
        });
      } catch {}
    }
    this._updateWakeLockIcon();
  }

  _updateWakeLockIcon() {
    this.el.btnWakeLock.classList.toggle('active', this.settings.wakeLock);
    this.el.btnWakeLock.setAttribute('aria-pressed', this.settings.wakeLock ? 'true' : 'false');
    this.el.btnWakeLock.title = this._wakeLockSentinel
      ? 'Screen Wake Lock active'
      : (this.settings.wakeLock ? 'Wake Lock enabled (activates when connected)' : 'Wake Lock disabled');
  }

  async _registerServiceWorker() {
    if (!('serviceWorker' in navigator)) {
      this._swStatus = 'unsupported';
      this._updateInstallUi();
      return;
    }
    try {
      const reg = await navigator.serviceWorker.register('/sw.js', { scope: '/' });
      reg.update?.().catch(() => {});
      this._swStatus = 'ready';
    } catch (err) {
      const msg = String(err?.name || '') + ' ' + String(err?.message || '');
      this._swStatus = /security|ssl|cert/i.test(msg) ? 'ssl-error' : 'failed';
    }
    this._updateInstallUi();
  }
}

window.addEventListener('DOMContentLoaded', () => {
  new MobKeyApp();
});
