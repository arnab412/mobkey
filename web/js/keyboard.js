const SENTINEL = ' ';
const DOUBLE_TAP_LOCK_MS = 340;
const LONG_PRESS_LOCK_MS = 380;
const REPEAT_DELAY_MS = 380;
const REPEAT_INTERVAL_MS = 65;

const VK = Object.freeze({
  BACK: 0x08,
  TAB: 0x09,
  RETURN: 0x0d,
  ESCAPE: 0x1b,
  SPACE: 0x20,
  PRIOR: 0x21,
  NEXT: 0x22,
  END: 0x23,
  HOME: 0x24,
  LEFT: 0x25,
  UP: 0x26,
  RIGHT: 0x27,
  DOWN: 0x28,
  INSERT: 0x2d,
  DELETE: 0x2e,
  F1: 0x70,
  F2: 0x71,
  F3: 0x72,
  F4: 0x73,
  F5: 0x74,
  F6: 0x75,
  F7: 0x76,
  F8: 0x77,
  F9: 0x78,
  F10: 0x79,
  F11: 0x7a,
  F12: 0x7b
});

const CHAR_TO_VK = new Map([
  [' ', 0x20],
  ['!', 0x31], ['@', 0x32], ['#', 0x33], ['$', 0x34], ['%', 0x35],
  ['^', 0x36], ['&', 0x37], ['*', 0x38], ['(', 0x39], [')', 0x30],
  ['-', 0xbd], ['_', 0xbd],
  ['=', 0xbb], ['+', 0xbb],
  ['[', 0xdb], ['{', 0xdb],
  [']', 0xdd], ['}', 0xdd],
  ['\\', 0xdc], ['|', 0xdc],
  [';', 0xba], [':', 0xba],
  ["'", 0xde], ['"', 0xde],
  [',', 0xbc], ['<', 0xbc],
  ['.', 0xbe], ['>', 0xbe],
  ['/', 0xbf], ['?', 0xbf],
  ['`', 0xc0], ['~', 0xc0]
]);

function charToVk(ch) {
  if (!ch || ch.length !== 1) return 0;
  const code = ch.charCodeAt(0);
  if (code >= 97 && code <= 122) return code - 32; // a-z -> A-Z
  if (code >= 65 && code <= 90) return code;       // A-Z
  if (code >= 48 && code <= 57) return code;       // 0-9
  return CHAR_TO_VK.get(ch) || 0;
}

function commonPrefixIndex(a, b) {
  const minLen = Math.min(a.length, b.length);
  let i = 0;
  while (i < minLen && a.charCodeAt(i) === b.charCodeAt(i)) {
    i++;
  }
  // Avoid splitting a UTF-16 surrogate pair
  if (i > 0) {
    const prevCode = a.charCodeAt(i - 1);
    if (prevCode >= 0xd800 && prevCode <= 0xdbff) {
      i--;
    }
  }
  return i;
}

export class KeyboardController {
  constructor({ dock, kbInput, btnBksp, btnEnter, modButtons, tabs, views, getTransport, isAuthenticated, vibrate }) {
    this._dock = dock;
    this._kbInput = kbInput;
    this._btnBksp = btnBksp;
    this._btnEnter = btnEnter;
    this._modButtons = modButtons;
    this._tabs = tabs;
    this._views = views;
    this._getTransport = getTransport;
    this._isAuthenticated = isAuthenticated;
    this._vibrate = vibrate;

    // Bitmask state: 'off' | 'armed' | 'locked'
    this._modState = new Map([
      [1, 'off'],
      [2, 'off'],
      [4, 'off'],
      [8, 'off']
    ]);
    this._modLastTap = new Map();
    this._modHoldTimers = new Map();

    this._shadowValue = '';
    this._isComposing = false;
    this._suppressedComposingChars = 0;
    this._pendingEmptyBackspace = false;
    this._repeatDelayTimer = null;
    this._repeatIntervalTimer = null;

    this._resetInputField();
    this._bindEvents();
  }

  _canSend() {
    const t = this._getTransport();
    return Boolean(t && t.isConnected() && this._isAuthenticated());
  }

  _getActiveModMask() {
    let mask = 0;
    for (const [bit, state] of this._modState.entries()) {
      if (state !== 'off') mask |= bit;
    }
    return mask;
  }

  _consumeOneShotMods() {
    let mask = 0;
    let changed = false;
    for (const [bit, state] of this._modState.entries()) {
      if (state !== 'off') {
        mask |= bit;
        if (state === 'armed') {
          this._modState.set(bit, 'off');
          changed = true;
        }
      }
    }
    if (changed) this._renderModButtons();
    return mask;
  }

  getActiveModMask() {
    return this._getActiveModMask();
  }

  consumeOneShotMods() {
    return this._consumeOneShotMods();
  }

  clearAllModifiers() {
    for (const bit of this._modState.keys()) {
      this._modState.set(bit, 'off');
    }
    this._renderModButtons();
  }

  reset() {
    this._stopKeyRepeat();
    for (const timer of this._modHoldTimers.values()) {
      clearTimeout(timer);
    }
    this._modHoldTimers.clear();
    this.clearAllModifiers();
    this._isComposing = false;
    this._suppressedComposingChars = 0;
    this._pendingEmptyBackspace = false;
    this._resetInputField();
  }

  _resetInputField() {
    this._shadowValue = '';
    this._suppressedComposingChars = 0;
    this._kbInput.value = SENTINEL;
    if (document.activeElement === this._kbInput) {
      try {
        this._kbInput.setSelectionRange(1, 1);
      } catch {}
    }
  }

  _renderModButtons() {
    let anyActive = false;
    for (const btn of this._modButtons) {
      const bit = Number(btn.dataset.mod);
      const state = this._modState.get(bit) || 'off';
      if (state !== 'off') anyActive = true;
      btn.classList.toggle('armed', state === 'armed');
      btn.classList.toggle('locked', state === 'locked');
      btn.setAttribute('aria-pressed', state !== 'off' ? 'true' : 'false');
    }
    if (this._kbInput) {
      this._kbInput.setAttribute('autocorrect', anyActive ? 'off' : 'on');
    }
  }

  _bindEvents() {
    // Sub-view tabs
    for (const tab of this._tabs) {
      tab.addEventListener('click', () => {
        const target = tab.dataset.tab;
        for (const t of this._tabs) {
          const active = t.dataset.tab === target;
          t.classList.toggle('active', active);
          t.setAttribute('aria-selected', active ? 'true' : 'false');
        }
        for (const v of this._views) {
          v.hidden = v.id !== `kb-view-${target}`;
        }
        this._vibrate(6);
      });
    }

    // Sticky Modifiers (tap = armed, double-tap or hold = locked)
    for (const btn of this._modButtons) {
      const bit = Number(btn.dataset.mod);
      let longPressed = false;

      btn.addEventListener('pointerdown', (e) => {
        e.preventDefault();
        longPressed = false;
        try { btn.setPointerCapture(e.pointerId); } catch {}
        btn.classList.add('pressed');

        const timer = setTimeout(() => {
          this._modHoldTimers.delete(bit);
          longPressed = true;
          this._modState.set(bit, 'locked');
          this._renderModButtons();
          this._vibrate(14);
        }, LONG_PRESS_LOCK_MS);
        this._modHoldTimers.set(bit, timer);
      });

      const endMod = (e) => {
        btn.classList.remove('pressed');
        const timer = this._modHoldTimers.get(bit);
        if (timer) {
          clearTimeout(timer);
          this._modHoldTimers.delete(bit);
        }
        if (e.type === 'pointercancel' || longPressed) return;

        const now = performance.now();
        const prevTap = this._modLastTap.get(bit) || 0;
        const curr = this._modState.get(bit) || 'off';

        if (curr === 'off') {
          this._modState.set(bit, 'armed');
          this._modLastTap.set(bit, now);
          this._vibrate(8);
        } else if (curr === 'armed') {
          if (now - prevTap <= DOUBLE_TAP_LOCK_MS) {
            this._modState.set(bit, 'locked');
            this._vibrate(14);
          } else {
            this._modState.set(bit, 'off');
            this._vibrate(6);
          }
        } else {
          this._modState.set(bit, 'off');
          this._vibrate(6);
        }
        this._renderModButtons();
      };

      btn.addEventListener('pointerup', endMod);
      btn.addEventListener('pointercancel', endMod);
    }

    // Quick Backspace & Enter buttons next to input strip
    this._bindHoldableButton(this._btnBksp, () => this._sendVkTap(VK.BACK, 0), true);
    this._bindHoldableButton(this._btnEnter, () => this._sendVkTap(VK.RETURN, 0), false);

    // Virtual key & special shortcut buttons in sub-views
    const allKeyBtns = this._dock.querySelectorAll('[data-vk], [data-special]');
    for (const btn of allKeyBtns) {
      if (btn.dataset.vk) {
        const vk = Number.parseInt(btn.dataset.vk, 16) || Number(btn.dataset.vk);
        const fixedMods = Number(btn.dataset.mods || 0);
        const repeatable = btn.dataset.repeat === '1';
        this._bindHoldableButton(btn, () => this._sendVkTap(vk, fixedMods), repeatable);
      } else if (btn.dataset.special) {
        const code = Number(btn.dataset.special);
        this._bindHoldableButton(btn, () => this._sendSpecialCode(code), false);
      }
    }

    // Mobile native soft keyboard capture (IME / autocorrect / swipe friendly)
    const inp = this._kbInput;
    const moveCaretToEnd = () => {
      if (this._isComposing) return;
      requestAnimationFrame(() => {
        try {
          const len = inp.value.length;
          inp.setSelectionRange(len, len);
        } catch {}
      });
    };

    inp.addEventListener('focus', () => {
      if (inp.value === '') {
        this._resetInputField();
      }
      moveCaretToEnd();
    });
    inp.addEventListener('click', moveCaretToEnd);
    inp.addEventListener('touchend', moveCaretToEnd);

    inp.addEventListener('compositionstart', () => {
      this._isComposing = true;
    });

    inp.addEventListener('compositionend', () => {
      this._isComposing = false;
      const hadSuppressed = this._suppressedComposingChars > 0;
      this._syncFromInput();
      if (hadSuppressed && !this._isComposing) {
        this._resetInputField();
      }
    });

    inp.addEventListener('beforeinput', (e) => {
      if (e.inputType === 'deleteContentBackward' && inp.value.length === 0) {
        this._pendingEmptyBackspace = true;
        setTimeout(() => {
          if (this._pendingEmptyBackspace) {
            this._pendingEmptyBackspace = false;
            this._sendVkTap(VK.BACK, 0);
            this._resetInputField();
          }
        }, 0);
      } else if (e.inputType === 'insertLineBreak') {
        e.preventDefault();
        this._sendVkTap(VK.RETURN, 0);
        this._resetInputField();
      }
    });

    inp.addEventListener('input', () => {
      this._pendingEmptyBackspace = false;
      this._syncFromInput();
    });

    // Support hardware/emulator non-text keys if focused in input strip
    inp.addEventListener('keydown', (e) => {
      if (e.isComposing || e.keyCode === 229) return;
      const hwVk = this._mapDomKeyToVk(e.key);
      if (hwVk) {
        e.preventDefault();
        this._sendVkTap(hwVk, 0);
      }
    });
  }

  _mapDomKeyToVk(key) {
    switch (key) {
      case 'Escape': return VK.ESCAPE;
      case 'Tab': return VK.TAB;
      case 'ArrowLeft': return VK.LEFT;
      case 'ArrowUp': return VK.UP;
      case 'ArrowRight': return VK.RIGHT;
      case 'ArrowDown': return VK.DOWN;
      case 'Home': return VK.HOME;
      case 'End': return VK.END;
      case 'PageUp': return VK.PRIOR;
      case 'PageDown': return VK.NEXT;
      case 'Insert': return VK.INSERT;
      case 'Delete': return VK.DELETE;
      default:
        if (/^F([1-9]|1[0-2])$/.test(key)) {
          return VK.F1 + (Number(key.slice(1)) - 1);
        }
        return 0;
    }
  }

  _bindHoldableButton(btn, actionFn, repeatable) {
    let pointerId = null;
    let downX = 0;
    let downY = 0;

    btn.addEventListener('pointerdown', (e) => {
      e.preventDefault();
      pointerId = e.pointerId;
      downX = e.clientX;
      downY = e.clientY;
      try { btn.setPointerCapture(e.pointerId); } catch {}
      btn.classList.add('pressed');

      if (repeatable) {
        actionFn();
        this._stopKeyRepeat();
        this._repeatDelayTimer = setTimeout(() => {
          this._repeatIntervalTimer = setInterval(actionFn, REPEAT_INTERVAL_MS);
        }, REPEAT_DELAY_MS);
      }
    });

    const release = (e) => {
      if (pointerId !== e.pointerId) return;
      pointerId = null;
      btn.classList.remove('pressed');
      if (repeatable) {
        this._stopKeyRepeat();
      } else if (e.type !== 'pointercancel' && Math.hypot(e.clientX - downX, e.clientY - downY) < 18) {
        actionFn();
      }
    };

    btn.addEventListener('pointerup', release);
    btn.addEventListener('pointercancel', release);
  }

  _stopKeyRepeat() {
    if (this._repeatDelayTimer) {
      clearTimeout(this._repeatDelayTimer);
      this._repeatDelayTimer = null;
    }
    if (this._repeatIntervalTimer) {
      clearInterval(this._repeatIntervalTimer);
      this._repeatIntervalTimer = null;
    }
  }

  _sendVkTap(vk, fixedMods = 0) {
    if (!this._canSend()) return;
    const mods = fixedMods | this._consumeOneShotMods();
    this._getTransport().sendKey(vk, 2, mods);
    this._vibrate(8);
  }

  _sendSpecialCode(code) {
    if (!this._canSend()) return;
    this._getTransport().sendSpecial(code);
    this._vibrate(10);
  }

  _syncFromInput() {
    const inp = this._kbInput;
    const raw = inp.value;

    // Sentinel itself was deleted via Backspace
    if (raw.length === 0) {
      const totalDeletes = [...this._shadowValue].length + 1;
      const absorbed = Math.min(totalDeletes, this._suppressedComposingChars);
      this._suppressedComposingChars -= absorbed;
      const realDeletes = totalDeletes - absorbed;
      if (this._canSend() && realDeletes > 0) {
        for (let i = 0; i < realDeletes; i++) {
          const mods = i === realDeletes - 1 ? this._consumeOneShotMods() : 0;
          this._getTransport().sendKey(VK.BACK, 2, mods);
        }
        this._vibrate(7);
      }
      if (!this._isComposing) {
        this._resetInputField();
      } else {
        this._shadowValue = '';
      }
      return;
    }

    const nextText = raw.startsWith(SENTINEL) ? raw.slice(SENTINEL.length) : raw;
    const prefix = commonPrefixIndex(this._shadowValue, nextText);
    const removedPart = this._shadowValue.slice(prefix);
    const addedPart = nextText.slice(prefix);

    const rawDeletesNeeded = [...removedPart].length;
    const absorbedDeletes = Math.min(rawDeletesNeeded, this._suppressedComposingChars);
    this._suppressedComposingChars -= absorbedDeletes;
    const deletesNeeded = rawDeletesNeeded - absorbedDeletes;
    const activeMods = this._getActiveModMask();

    // If any Ctrl/Alt/Shift/Win modifier is active and user tapped one key, send as VK combination!
    if (activeMods !== 0 && deletesNeeded === 0 && [...addedPart].length === 1) {
      const vk = addedPart === '\n' ? VK.RETURN : charToVk(addedPart);
      if (vk) {
        this._sendVkTap(vk, 0);
        if (!this._isComposing) {
          inp.value = SENTINEL + this._shadowValue;
          const endPos = inp.value.length;
          try { inp.setSelectionRange(endPos, endPos); } catch {}
        } else {
          this._shadowValue = nextText;
          this._suppressedComposingChars += 1;
        }
        return;
      }
    }

    if (this._canSend()) {
      for (let i = 0; i < deletesNeeded; i++) {
        this._getTransport().sendKey(VK.BACK, 2, 0);
      }

      if (addedPart.length > 0) {
        if (addedPart.includes('\n')) {
          const segments = addedPart.split('\n');
          for (let i = 0; i < segments.length; i++) {
            if (segments[i].length > 0) {
              this._getTransport().sendText(segments[i]);
            }
            if (i < segments.length - 1) {
              this._getTransport().sendKey(VK.RETURN, 2, this._consumeOneShotMods());
            }
          }
          this._vibrate(8);
          if (!this._isComposing) {
            this._resetInputField();
            return;
          }
        } else {
          this._getTransport().sendText(addedPart);
          if (activeMods !== 0) {
            this._consumeOneShotMods();
          }
        }
      }
    }

    this._shadowValue = nextText;

    // Keep rolling buffer bounded without interrupting ongoing IME composition
    if (!this._isComposing && this._shadowValue.length > 36 && /\s$/.test(this._shadowValue)) {
      this._resetInputField();
    }
  }
}
