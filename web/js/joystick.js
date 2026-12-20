import {
  encodeGamepadEnable,
  encodeGamepadState,
  encodeKey,
  encodeMouseButton,
  encodeMouseMove
} from './transport-ws.js';

const STORAGE_KEY = 'mobkey.joystick.v1';

export const XUSB_BUTTON = Object.freeze({
  DPAD_UP: 0x0001,
  DPAD_DOWN: 0x0002,
  DPAD_LEFT: 0x0004,
  DPAD_RIGHT: 0x0008,
  START: 0x0010,
  BACK: 0x0020,
  LEFT_THUMB: 0x0040,
  RIGHT_THUMB: 0x0080,
  LEFT_SHOULDER: 0x0100,
  RIGHT_SHOULDER: 0x0200,
  GUIDE: 0x0400,
  A: 0x1000,
  B: 0x2000,
  X: 0x4000,
  Y: 0x8000
});

export const KEY_CHOICES = [
  { id: 'mouse:0', label: 'Mouse Left' },
  { id: 'mouse:1', label: 'Mouse Right' },
  { id: 'mouse:2', label: 'Mouse Mid' },
  { id: 'vk:0x20', label: 'Space' },
  { id: 'vk:0xA0', label: 'Shift' },
  { id: 'vk:0xA2', label: 'Ctrl' },
  { id: 'vk:0xA4', label: 'Alt' },
  { id: 'vk:0x1B', label: 'Esc' },
  { id: 'vk:0x09', label: 'Tab' },
  { id: 'vk:0x0D', label: 'Enter' },
  { id: 'vk:0x45', label: 'E' },
  { id: 'vk:0x51', label: 'Q' },
  { id: 'vk:0x52', label: 'R' },
  { id: 'vk:0x46', label: 'F' },
  { id: 'vk:0x47', label: 'G' },
  { id: 'vk:0x43', label: 'C' },
  { id: 'vk:0x56', label: 'V' },
  { id: 'vk:0x58', label: 'X' },
  { id: 'vk:0x5A', label: 'Z' },
  { id: 'vk:0x31', label: '1' },
  { id: 'vk:0x32', label: '2' },
  { id: 'vk:0x33', label: '3' },
  { id: 'vk:0x34', label: '4' },
  { id: 'vk:0x26', label: 'Up' },
  { id: 'vk:0x28', label: 'Down' },
  { id: 'vk:0x25', label: 'Left' },
  { id: 'vk:0x27', label: 'Right' }
];

export const DEFAULT_BINDINGS = Object.freeze({
  A: 'vk:0x20',
  B: 'vk:0xA2',
  X: 'vk:0x52',
  Y: 'vk:0x45',
  LB: 'vk:0x51',
  RB: 'vk:0x46',
  LT: 'mouse:1',
  RT: 'mouse:0',
  L3: 'vk:0xA0',
  R3: 'vk:0x56',
  START: 'vk:0x1B',
  BACK: 'vk:0x09',
  DPAD_UP: 'vk:0x31',
  DPAD_DOWN: 'vk:0x32',
  DPAD_LEFT: 'vk:0x33',
  DPAD_RIGHT: 'vk:0x34'
});

const DEFAULT_CONFIG = Object.freeze({
  mode: 'kbm', // 'kbm' | 'xbox'
  leftStickMode: 'wasd', // 'wasd' | 'arrows'
  rightStickMode: 'mouse', // 'mouse' | 'arrows'
  deadzone: 0.15,
  aimSpeed: 16,
  bindings: { ...DEFAULT_BINDINGS }
});

function loadConfig() {
  try {
    const raw = localStorage.getItem(STORAGE_KEY);
    if (!raw) return { ...DEFAULT_CONFIG, bindings: { ...DEFAULT_BINDINGS } };
    const parsed = JSON.parse(raw);
    return {
      mode: parsed.mode === 'xbox' ? 'xbox' : 'kbm',
      leftStickMode: parsed.leftStickMode === 'arrows' ? 'arrows' : 'wasd',
      rightStickMode: parsed.rightStickMode === 'arrows' ? 'arrows' : 'mouse',
      deadzone: Math.max(0.05, Math.min(0.4, Number(parsed.deadzone) || DEFAULT_CONFIG.deadzone)),
      aimSpeed: Math.max(4, Math.min(40, Number(parsed.aimSpeed) || DEFAULT_CONFIG.aimSpeed)),
      bindings: { ...DEFAULT_BINDINGS, ...(parsed.bindings || {}) }
    };
  } catch {
    return { ...DEFAULT_CONFIG, bindings: { ...DEFAULT_BINDINGS } };
  }
}

function saveConfig(cfg) {
  try {
    localStorage.setItem(STORAGE_KEY, JSON.stringify(cfg));
  } catch {}
}

export class JoystickController {
  constructor(opts) {
    this.deck = opts.deck;
    this.leftStickEl = opts.leftStickEl;
    this.leftKnobEl = opts.leftKnobEl;
    this.rightStickEl = opts.rightStickEl;
    this.rightKnobEl = opts.rightKnobEl;
    this.buttons = opts.buttons || [];
    this.getTransport = opts.getTransport;
    this.isAuthenticated = opts.isAuthenticated;
    this.vibrate = opts.vibrate || (() => {});
    this.onConfigChange = opts.onConfigChange || (() => {});

    this.config = loadConfig();
    this.active = false;
    this.vigemInstalled = null; // null = unknown, true/false from /api/info

    this._buttonsMask = 0;
    this._lt = 0;
    this._rt = 0;
    this._lx = 0;
    this._ly = 0;
    this._rx = 0;
    this._ry = 0;

    this._leftNorm = { x: 0, y: 0 };
    this._rightNorm = { x: 0, y: 0 };
    this._leftPointerId = null;
    this._rightPointerId = null;
    this._heldButtons = new Map(); // pointerId -> { btnName, mask, isLt, isRt }
    this._heldVks = new Set();
    this._heldMouse = new Set();
    this._stickHeldVks = new Set();

    this._aimRaf = null;
    this._lastAimTs = 0;
    this._aimCarryX = 0;
    this._aimCarryY = 0;

    this._xboxTimer = null;
    this._xboxDirty = false;
    this._lastXboxSendTs = 0;

    this._bindEvents();
  }

  setVigemInstalled(installed) {
    this.vigemInstalled = Boolean(installed);
    this.onConfigChange(this.config, this.vigemInstalled);
  }

  setActive(active) {
    const next = Boolean(active);
    if (this.active === next) return;
    this.active = next;
    if (!next) {
      this.releaseAll();
      if (this.config.mode === 'xbox') {
        this._sendPacket(encodeGamepadEnable(false));
      }
    } else if (this.config.mode === 'xbox') {
      this._sendPacket(encodeGamepadEnable(true));
      this._sendXboxReportNow();
    }
  }

  setMode(mode) {
    const next = mode === 'xbox' ? 'xbox' : 'kbm';
    if (this.config.mode === next) return;
    this.releaseAll();
    if (this.config.mode === 'xbox') {
      this._sendPacket(encodeGamepadEnable(false));
    }
    this.config.mode = next;
    saveConfig(this.config);
    if (this.active && next === 'xbox') {
      this._sendPacket(encodeGamepadEnable(true));
      this._sendXboxReportNow();
    }
    this.onConfigChange(this.config, this.vigemInstalled);
  }

  updateConfig(patch) {
    this.releaseAll();
    Object.assign(this.config, patch);
    if (patch.bindings) {
      this.config.bindings = { ...DEFAULT_BINDINGS, ...patch.bindings };
    }
    saveConfig(this.config);
    this.onConfigChange(this.config, this.vigemInstalled);
  }

  resetBindings() {
    this.releaseAll();
    this.config.bindings = { ...DEFAULT_BINDINGS };
    this.config.leftStickMode = DEFAULT_CONFIG.leftStickMode;
    this.config.rightStickMode = DEFAULT_CONFIG.rightStickMode;
    this.config.deadzone = DEFAULT_CONFIG.deadzone;
    this.config.aimSpeed = DEFAULT_CONFIG.aimSpeed;
    saveConfig(this.config);
    this.onConfigChange(this.config, this.vigemInstalled);
  }

  onAuthenticated() {
    if (this.active && this.config.mode === 'xbox') {
      this._sendPacket(encodeGamepadEnable(true));
      this._sendXboxReportNow();
    }
  }

  releaseAll() {
    this._leftPointerId = null;
    this._rightPointerId = null;
    this._leftNorm = { x: 0, y: 0 };
    this._rightNorm = { x: 0, y: 0 };
    this._updateKnob(this.leftKnobEl, 0, 0);
    this._updateKnob(this.rightKnobEl, 0, 0);
    this._stopAimLoop();

    for (const el of this.buttons) {
      el.classList.remove('pressed');
    }
    this._heldButtons.clear();

    for (const vk of this._heldVks) {
      this._sendPacket(encodeKey(vk, 0, 0));
    }
    this._heldVks.clear();

    for (const vk of this._stickHeldVks) {
      this._sendPacket(encodeKey(vk, 0, 0));
    }
    this._stickHeldVks.clear();

    for (const mb of this._heldMouse) {
      this._sendPacket(encodeMouseButton(mb, 0));
    }
    this._heldMouse.clear();

    if (this._buttonsMask !== 0 || this._lt !== 0 || this._rt !== 0 ||
        this._lx !== 0 || this._ly !== 0 || this._rx !== 0 || this._ry !== 0) {
      this._buttonsMask = 0;
      this._lt = 0;
      this._rt = 0;
      this._lx = 0;
      this._ly = 0;
      this._rx = 0;
      this._ry = 0;
      if (this.config.mode === 'xbox') {
        this._sendXboxReportNow();
      }
    }
  }

  _bindEvents() {
    this._bindStick(this.leftStickEl, this.leftKnobEl, 'left');
    this._bindStick(this.rightStickEl, this.rightKnobEl, 'right');

    for (const btn of this.buttons) {
      btn.addEventListener('pointerdown', (e) => {
        e.preventDefault();
        if (!this.active) return;
        try { btn.setPointerCapture(e.pointerId); } catch {}
        this._handleButtonDown(btn, e.pointerId);
      });

      const upHandler = (e) => {
        e.preventDefault();
        this._handleButtonUp(btn, e.pointerId);
      };
      btn.addEventListener('pointerup', upHandler);
      btn.addEventListener('pointercancel', upHandler);
      btn.addEventListener('lostpointercapture', upHandler);
    }

    document.addEventListener('visibilitychange', () => {
      if (document.hidden && this.active) {
        this.releaseAll();
      }
    });

    window.addEventListener('blur', () => {
      if (this.active) {
        this.releaseAll();
      }
    });
  }

  _bindStick(stickEl, knobEl, side) {
    if (!stickEl || !knobEl) return;

    const onMove = (e) => {
      const activeId = side === 'left' ? this._leftPointerId : this._rightPointerId;
      if (e.pointerId !== activeId) return;
      e.preventDefault();
      this._updateStickFromPointer(stickEl, knobEl, side, e.clientX, e.clientY);
    };

    const onEnd = (e) => {
      const activeId = side === 'left' ? this._leftPointerId : this._rightPointerId;
      if (e.pointerId !== activeId) return;
      e.preventDefault();
      if (side === 'left') {
        this._leftPointerId = null;
        this._leftNorm = { x: 0, y: 0 };
        this._lx = 0;
        this._ly = 0;
      } else {
        this._rightPointerId = null;
        this._rightNorm = { x: 0, y: 0 };
        this._rx = 0;
        this._ry = 0;
        this._stopAimLoop();
      }
      this._updateKnob(knobEl, 0, 0);
      this._onStickUpdated(side);
    };

    stickEl.addEventListener('pointerdown', (e) => {
      e.preventDefault();
      if (!this.active) return;
      const existing = side === 'left' ? this._leftPointerId : this._rightPointerId;
      if (existing !== null) return;
      if (side === 'left') {
        this._leftPointerId = e.pointerId;
      } else {
        this._rightPointerId = e.pointerId;
      }
      try { stickEl.setPointerCapture(e.pointerId); } catch {}
      this.vibrate(6);
      this._updateStickFromPointer(stickEl, knobEl, side, e.clientX, e.clientY);
    });

    stickEl.addEventListener('pointermove', onMove);
    stickEl.addEventListener('pointerup', onEnd);
    stickEl.addEventListener('pointercancel', onEnd);
    stickEl.addEventListener('lostpointercapture', onEnd);
  }

  _updateStickFromPointer(stickEl, knobEl, side, clientX, clientY) {
    const rect = stickEl.getBoundingClientRect();
    const cx = rect.left + rect.width / 2;
    const cy = rect.top + rect.height / 2;
    const maxRadius = Math.max(20, rect.width * 0.34);

    let dx = clientX - cx;
    let dy = clientY - cy;
    const dist = Math.hypot(dx, dy);
    if (dist > maxRadius) {
      const scale = maxRadius / dist;
      dx *= scale;
      dy *= scale;
    }

    this._updateKnob(knobEl, dx, dy);

    const rawX = dx / maxRadius;
    const rawY = dy / maxRadius;
    const mag = Math.hypot(rawX, rawY);
    const dz = this.config.deadzone;

    let nx = 0;
    let ny = 0;
    if (mag > dz) {
      const rescaled = Math.min(1, (mag - dz) / (1 - dz));
      nx = (rawX / mag) * rescaled;
      ny = (rawY / mag) * rescaled;
    }

    if (side === 'left') {
      this._leftNorm = { x: nx, y: ny };
      this._lx = Math.round(nx * 32767);
      this._ly = Math.round(-ny * 32767); // XInput +Y is Up
    } else {
      this._rightNorm = { x: nx, y: ny };
      this._rx = Math.round(nx * 32767);
      this._ry = Math.round(-ny * 32767);
    }

    this._onStickUpdated(side);
  }

  _updateKnob(knobEl, dx, dy) {
    if (!knobEl) return;
    knobEl.style.transform = `translate3d(${dx.toFixed(1)}px, ${dy.toFixed(1)}px, 0)`;
  }

  _onStickUpdated(side) {
    if (this.config.mode === 'xbox') {
      this._scheduleXboxReport();
      return;
    }

    // KB/Mouse mode
    if (side === 'left') {
      this._syncDirectionalStickKeys();
    } else {
      if (this.config.rightStickMode === 'arrows') {
        this._syncDirectionalStickKeys();
      } else {
        if (this._rightNorm.x !== 0 || this._rightNorm.y !== 0) {
          this._startAimLoop();
        } else {
          this._stopAimLoop();
        }
      }
    }
  }

  _syncDirectionalStickKeys() {
    const desired = new Set();
    const threshold = 0.32;

    // Left stick
    const lx = this._leftNorm.x;
    const ly = this._leftNorm.y;
    if (this.config.leftStickMode === 'arrows') {
      if (ly < -threshold) desired.add(0x26);
      if (ly > threshold) desired.add(0x28);
      if (lx < -threshold) desired.add(0x25);
      if (lx > threshold) desired.add(0x27);
    } else {
      if (ly < -threshold) desired.add(0x57); // W
      if (ly > threshold) desired.add(0x53);  // S
      if (lx < -threshold) desired.add(0x41); // A
      if (lx > threshold) desired.add(0x44); // D
    }

    // Right stick (if arrows mode)
    if (this.config.rightStickMode === 'arrows') {
      const rx = this._rightNorm.x;
      const ry = this._rightNorm.y;
      if (ry < -threshold) desired.add(0x26);
      if (ry > threshold) desired.add(0x28);
      if (rx < -threshold) desired.add(0x25);
      if (rx > threshold) desired.add(0x27);
    }

    for (const vk of this._stickHeldVks) {
      if (!desired.has(vk)) {
        this._sendPacket(encodeKey(vk, 0, 0));
        this._stickHeldVks.delete(vk);
      }
    }
    for (const vk of desired) {
      if (!this._stickHeldVks.has(vk)) {
        this._sendPacket(encodeKey(vk, 1, 0));
        this._stickHeldVks.add(vk);
      }
    }
  }

  _startAimLoop() {
    if (this._aimRaf !== null) return;
    this._lastAimTs = performance.now();
    const step = (now) => {
      if (!this.active || this.config.mode !== 'kbm' || this.config.rightStickMode !== 'mouse') {
        this._aimRaf = null;
        return;
      }
      const dt = Math.min(0.05, Math.max(0.004, (now - this._lastAimTs) / 1000));
      this._lastAimTs = now;

      const nx = this._rightNorm.x;
      const ny = this._rightNorm.y;
      if (nx === 0 && ny === 0) {
        this._aimRaf = null;
        return;
      }

      // Slight response curve for fine aim + fast turn
      const mag = Math.hypot(nx, ny);
      const curve = Math.pow(mag, 1.35);
      const speedPxPerSec = this.config.aimSpeed * 48;
      this._aimCarryX += (nx / mag) * curve * speedPxPerSec * dt;
      this._aimCarryY += (ny / mag) * curve * speedPxPerSec * dt;

      const dx = Math.trunc(this._aimCarryX);
      const dy = Math.trunc(this._aimCarryY);
      if (dx !== 0 || dy !== 0) {
        this._aimCarryX -= dx;
        this._aimCarryY -= dy;
        this._sendPacket(encodeMouseMove(dx, dy));
      }

      this._aimRaf = requestAnimationFrame(step);
    };
    this._aimRaf = requestAnimationFrame(step);
  }

  _stopAimLoop() {
    if (this._aimRaf !== null) {
      cancelAnimationFrame(this._aimRaf);
      this._aimRaf = null;
    }
    this._aimCarryX = 0;
    this._aimCarryY = 0;
  }

  _handleButtonDown(btnEl, pointerId) {
    if (this._heldButtons.has(pointerId)) return;
    const btnName = btnEl.dataset.padBtn;
    if (!btnName) return;

    btnEl.classList.add('pressed');
    this.vibrate(10);

    const isLt = btnName === 'LT';
    const isRt = btnName === 'RT';
    const mask = XUSB_BUTTON[btnName] || 0;
    this._heldButtons.set(pointerId, { btnName, btnEl, mask, isLt, isRt });

    if (this.config.mode === 'xbox') {
      if (isLt) this._lt = 255;
      else if (isRt) this._rt = 255;
      else if (mask) this._buttonsMask |= mask;
      this._sendXboxReportNow();
    } else {
      const binding = this.config.bindings[btnName];
      this._sendBindingAction(binding, true);
    }
  }

  _handleButtonUp(btnEl, pointerId) {
    const held = this._heldButtons.get(pointerId);
    if (!held) {
      btnEl.classList.remove('pressed');
      return;
    }
    this._heldButtons.delete(pointerId);
    held.btnEl.classList.remove('pressed');

    if (this.config.mode === 'xbox') {
      if (held.isLt) {
        this._lt = this._hasOtherHeld('LT') ? 255 : 0;
      } else if (held.isRt) {
        this._rt = this._hasOtherHeld('RT') ? 255 : 0;
      } else if (held.mask) {
        if (!this._hasOtherHeld(held.btnName)) {
          this._buttonsMask &= ~held.mask;
        }
      }
      this._sendXboxReportNow();
    } else {
      if (!this._hasOtherHeld(held.btnName)) {
        const binding = this.config.bindings[held.btnName];
        this._sendBindingAction(binding, false);
      }
    }
  }

  _hasOtherHeld(btnName) {
    for (const item of this._heldButtons.values()) {
      if (item.btnName === btnName) return true;
    }
    return false;
  }

  _sendBindingAction(binding, isDown) {
    if (!binding) return;
    if (binding.startsWith('mouse:')) {
      const mb = parseInt(binding.slice(6), 10);
      if (!Number.isFinite(mb)) return;
      if (isDown) {
        if (!this._heldMouse.has(mb)) {
          this._heldMouse.add(mb);
          this._sendPacket(encodeMouseButton(mb, 1));
        }
      } else if (this._heldMouse.has(mb)) {
        this._heldMouse.delete(mb);
        this._sendPacket(encodeMouseButton(mb, 0));
      }
      return;
    }

    if (binding.startsWith('vk:')) {
      const vk = parseInt(binding.slice(3), 16);
      if (!Number.isFinite(vk)) return;
      if (isDown) {
        if (!this._heldVks.has(vk)) {
          this._heldVks.add(vk);
          this._sendPacket(encodeKey(vk, 1, 0));
        }
      } else if (this._heldVks.has(vk)) {
        this._heldVks.delete(vk);
        this._sendPacket(encodeKey(vk, 0, 0));
      }
    }
  }

  _scheduleXboxReport() {
    const now = performance.now();
    if (now - this._lastXboxSendTs >= 16) {
      this._sendXboxReportNow();
      return;
    }
    this._xboxDirty = true;
    if (this._xboxTimer !== null) return;
    const wait = Math.max(4, 16 - (now - this._lastXboxSendTs));
    this._xboxTimer = setTimeout(() => {
      this._xboxTimer = null;
      if (this._xboxDirty) {
        this._xboxDirty = false;
        this._sendXboxReportNow();
      }
    }, wait);
  }

  _sendXboxReportNow() {
    this._lastXboxSendTs = performance.now();
    this._xboxDirty = false;
    this._sendPacket(
      encodeGamepadState(
        this._buttonsMask,
        this._lt,
        this._rt,
        this._lx,
        this._ly,
        this._rx,
        this._ry
      )
    );
  }

  _sendPacket(pkt) {
    const t = this.getTransport();
    if (!t || !this.isAuthenticated()) return;
    t.send(pkt);
  }
}
