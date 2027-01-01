(() => {
  const isHost = Boolean(window.chrome && window.chrome.webview);

  const el = {
    topbar: document.getElementById("topbar"),
    engineBadge: document.getElementById("engineBadge"),
    themeBtn: document.getElementById("themeBtn"),
    trayBtn: document.getElementById("trayBtn"),
    minBtn: document.getElementById("minBtn"),
    closeBtn: document.getElementById("closeBtn"),
    deviceSummary: document.getElementById("deviceSummary"),
    plotMetaReadout: document.getElementById("plotMetaReadout"),
    eqCanvas: document.getElementById("eqCanvas"),
    clipFlag: document.getElementById("clipFlag"),
    boostSlider: document.getElementById("boostSlider"),
    boostValue: document.getElementById("boostValue"),
    powerBtn: document.getElementById("powerBtn"),
    powerText: document.getElementById("powerText"),
    volumeSlider: document.getElementById("volumeSlider"),
    volumeValue: document.getElementById("volumeValue"),
    muteBtn: document.getElementById("muteBtn"),
    muteText: document.getElementById("muteText"),
    muteWave1: document.getElementById("muteWave1"),
    muteWave2: document.getElementById("muteWave2"),
    muteSlash: document.getElementById("muteSlash"),
    presetBtns: Array.from(document.querySelectorAll(".preset-btn")),
    testToneBtn: document.getElementById("testToneBtn"),
    testToneLabel: document.getElementById("testToneLabel"),
    pickFileBtn: document.getElementById("pickFileBtn"),
    pickFileLabel: document.getElementById("pickFileLabel"),
    stopAuditionBtn: document.getElementById("stopAuditionBtn"),
    playbackNotice: document.getElementById("playbackNotice"),
    apoBanner: document.getElementById("apoBanner"),
    apoMessage: document.getElementById("apoMessage"),
    apoProgressText: document.getElementById("apoProgressText"),
    installApoBtn: document.getElementById("installApoBtn"),
    openConfiguratorBtn: document.getElementById("openConfiguratorBtn"),
    restartAudioBtn: document.getElementById("restartAudioBtn"),
    refreshSystemBtn: document.getElementById("refreshSystemBtn"),
    cutoffSlider: document.getElementById("cutoffSlider"),
    cutoffValue: document.getElementById("cutoffValue"),
    limiterCheck: document.getElementById("limiterCheck"),
    deviceSelect: document.getElementById("deviceSelect"),
    routingSourceSelect: document.getElementById("routingSourceSelect"),
    routingToggleBtn: document.getElementById("routingToggleBtn"),
    routingNotice: document.getElementById("routingNotice")
  };

  let state = {
    enabled: true,
    boostDb: 12.0,
    cutoffHz: 90,
    limiterEnabled: true,
    volumePercent: 64,
    muted: false,
    theme: "dark",
    activeDeviceId: "",
    activeDeviceName: isHost ? "Подключение..." : "Предпросмотр интерфейса (браузер)",
    devices: [],
    apo: {
      installed: false,
      writable: false,
      deviceHooked: false,
      configDirectory: null,
      configuratorPath: null,
      message: ""
    },
    routingActive: false,
    routingSourceId: "",
    routingError: null,
    testTonePlaying: false,
    filePlaying: false,
    playingFileName: null,
    playbackError: null
  };

  let spectrumBands = new Float32Array(32);
  let isClipping = false;
  let draggingBoost = false;
  let draggingVolume = false;
  let draggingCutoff = false;
  let renderPending = false;

  function send(action, extra = {}) {
    if (isHost) {
      window.chrome.webview.postMessage({ action, ...extra });
    }
  }

  // Exact biquad transfer function |H(e^jw)| matching Audio/BiquadBassBoost.cs & EqualizerApoService.cs
  function evalBiquadGainDb(freqHz, boostDb, cutoffHz, enabled) {
    if (!enabled || boostDb <= 0.05) return 0;
    const fs = 48000;

    const a = Math.pow(10, boostDb / 40);
    const w0 = (2 * Math.PI * cutoffHz) / fs;
    const cosW0 = Math.cos(w0);
    const sinW0 = Math.sin(w0);
    const alpha = (sinW0 / 2) * Math.sqrt((a + 1 / a) * (1 / 0.85 - 1) + 2);
    const twoSqrtAAlpha = 2 * Math.sqrt(a) * alpha;

    const b0 = a * (a + 1 - (a - 1) * cosW0 + twoSqrtAAlpha);
    const b1 = 2 * a * (a - 1 - (a + 1) * cosW0);
    const b2 = a * (a + 1 - (a - 1) * cosW0 - twoSqrtAAlpha);
    const a0 = a + 1 + (a - 1) * cosW0 + twoSqrtAAlpha;
    const a1 = -2 * (a - 1 + (a + 1) * cosW0);
    const a2 = a + 1 + (a - 1) * cosW0 - twoSqrtAAlpha;

    const pkGain = Math.min(9.0, boostDb * 0.28);
    const pkFc = Math.min(95, Math.max(34, cutoffHz * 0.64));
    const pkA = Math.pow(10, pkGain / 40);
    const pkW0 = (2 * Math.PI * pkFc) / fs;
    const pkCos = Math.cos(pkW0);
    const pkAlpha = Math.sin(pkW0) / (2 * 1.05);

    const pb0 = 1 + pkAlpha * pkA;
    const pb1 = -2 * pkCos;
    const pb2 = 1 - pkAlpha * pkA;
    const pa0 = 1 + pkAlpha / pkA;
    const pa1 = -2 * pkCos;
    const pa2 = 1 - pkAlpha / pkA;

    const mag = (nb0, nb1, nb2, na0, na1, na2) => {
      const w = (2 * Math.PI * freqHz) / fs;
      const cw = Math.cos(w);
      const sw = Math.sin(w);
      const c2w = Math.cos(2 * w);
      const s2w = Math.sin(2 * w);

      const numRe = nb0 + nb1 * cw + nb2 * c2w;
      const numIm = -nb1 * sw - nb2 * s2w;
      const denRe = na0 + na1 * cw + na2 * c2w;
      const denIm = -na1 * sw - na2 * s2w;

      return Math.hypot(numRe, numIm) / Math.hypot(denRe, denIm);
    };

    const totalMag = mag(b0, b1, b2, a0, a1, a2) * mag(pb0, pb1, pb2, pa0, pa1, pa2);
    return 20 * Math.log10(Math.max(totalMag, 1e-6));
  }

  function scheduleDraw() {
    if (renderPending) return;
    renderPending = true;
    requestAnimationFrame(() => {
      renderPending = false;
      drawEqCanvas();
    });
  }

  function drawEqCanvas() {
    const canvas = el.eqCanvas;
    const rect = canvas.getBoundingClientRect();
    const dpr = Math.min(window.devicePixelRatio || 1, 2);
    const w = Math.max(240, Math.round(rect.width));
    const h = Math.max(115, Math.round(rect.height));

    if (canvas.width !== Math.round(w * dpr) || canvas.height !== Math.round(h * dpr)) {
      canvas.width = Math.round(w * dpr);
      canvas.height = Math.round(h * dpr);
    }

    const ctx = canvas.getContext("2d");
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);

    const styles = getComputedStyle(document.documentElement);
    const wellColor = styles.getPropertyValue("--well").trim();
    const lineColor = styles.getPropertyValue("--line").trim();
    const mutedColor = styles.getPropertyValue("--ink-muted").trim();
    const accentColor = styles.getPropertyValue("--accent").trim();
    const inkColor = styles.getPropertyValue("--ink").trim();
    const isLight = document.documentElement.dataset.theme === "light";

    ctx.fillStyle = wellColor;
    ctx.fillRect(0, 0, w, h);

    const padLeft = 12;
    const padRight = 12;
    const padTop = 14;
    const padBottom = 22;
    const plotW = w - padLeft - padRight;
    const plotH = h - padTop - padBottom;

    const minF = 20;
    const maxF = 400;
    const maxDb = 36;
    const minDb = -2;

    const freqToX = (f) => padLeft + (Math.log(f / minF) / Math.log(maxF / minF)) * plotW;
    const dbToY = (db) => padTop + ((maxDb - db) / (maxDb - minDb)) * plotH;

    // Horizontal dB gridlines
    const dbTicks = [0, 10, 20, 30];
    ctx.lineWidth = 1;
    ctx.font = '10px "Cascadia Mono", Consolas, monospace';
    ctx.textBaseline = "middle";

    for (const db of dbTicks) {
      const y = Math.round(dbToY(db)) + 0.5;
      ctx.strokeStyle = db === 0 ? (isLight ? "#bdb9ae" : "#353940") : lineColor;
      ctx.beginPath();
      ctx.moveTo(padLeft, y);
      ctx.lineTo(w - padRight, y);
      ctx.stroke();

      if (db === 0 || db === 15 || db === 20 || db === 30) {
        ctx.fillStyle = mutedColor;
        ctx.textAlign = "right";
        ctx.fillText(db === 0 ? "0" : `+${db}`, w - padRight - 2, y - 6);
      }
    }

    // Vertical frequency ticks
    const fTicks = [30, 60, 100, 200];
    ctx.textAlign = "center";
    ctx.textBaseline = "top";
    for (const f of fTicks) {
      const x = Math.round(freqToX(f)) + 0.5;
      ctx.strokeStyle = lineColor;
      ctx.beginPath();
      ctx.moveTo(x, padTop);
      ctx.lineTo(x, h - padBottom);
      ctx.stroke();

      ctx.fillStyle = mutedColor;
      ctx.fillText(`${f} Гц`, x, h - padBottom + 6);
    }

    // Live WASAPI spectrum bars behind EQ curve
    const barGap = 2;
    const barCount = spectrumBands.length;
    const barStep = plotW / barCount;
    const baseY = dbToY(0);
    const barMaxH = baseY - padTop;

    for (let i = 0; i < barCount; i++) {
      const level = spectrumBands[i];
      if (level <= 0.005) continue;
      const bx = padLeft + i * barStep + 1;
      const bw = Math.max(2, barStep - barGap);
      const bh = level * barMaxH * 0.92;
      const by = baseY - bh;

      const bandFreq = minF * Math.pow(maxF / minF, (i + 0.5) / barCount);
      const inBassZone = bandFreq <= state.cutoffHz && state.enabled && state.boostDb > 0.05;
      ctx.fillStyle = inBassZone
        ? (isLight ? "rgba(207, 61, 32, 0.24)" : "rgba(229, 77, 46, 0.28)")
        : (isLight ? "rgba(22, 23, 26, 0.14)" : "rgba(240, 241, 243, 0.13)");
      ctx.fillRect(bx, by, bw, bh);
    }

    // Cutoff vertical guide
    const cutX = Math.round(freqToX(state.cutoffHz)) + 0.5;
    ctx.save();
    ctx.strokeStyle = state.enabled ? accentColor : mutedColor;
    ctx.globalAlpha = 0.45;
    ctx.setLineDash([3, 3]);
    ctx.beginPath();
    ctx.moveTo(cutX, padTop);
    ctx.lineTo(cutX, h - padBottom);
    ctx.stroke();
    ctx.restore();

    // Curve fill
    const steps = 120;
    ctx.beginPath();
    for (let i = 0; i <= steps; i++) {
      const t = i / steps;
      const f = minF * Math.pow(maxF / minF, t);
      const gain = evalBiquadGainDb(f, state.boostDb, state.cutoffHz, state.enabled);
      const x = padLeft + t * plotW;
      const y = dbToY(Math.min(maxDb, Math.max(minDb, gain)));
      if (i === 0) ctx.moveTo(x, y);
      else ctx.lineTo(x, y);
    }

    if (state.enabled && state.boostDb > 0.05) {
      ctx.save();
      ctx.lineTo(padLeft + plotW, baseY);
      ctx.lineTo(padLeft, baseY);
      ctx.closePath();
      ctx.fillStyle = isLight ? "rgba(207, 61, 32, 0.11)" : "rgba(229, 77, 46, 0.13)";
      ctx.fill();
      ctx.restore();
    }

    // Curve stroke
    ctx.beginPath();
    for (let i = 0; i <= steps; i++) {
      const t = i / steps;
      const f = minF * Math.pow(maxF / minF, t);
      const gain = evalBiquadGainDb(f, state.boostDb, state.cutoffHz, state.enabled);
      const x = padLeft + t * plotW;
      const y = dbToY(Math.min(maxDb, Math.max(minDb, gain)));
      if (i === 0) ctx.moveTo(x, y);
      else ctx.lineTo(x, y);
    }
    ctx.strokeStyle = state.enabled && state.boostDb > 0.05 ? accentColor : mutedColor;
    ctx.lineWidth = 2;
    ctx.stroke();

    // Cutoff anchor point
    const cutGain = evalBiquadGainDb(state.cutoffHz, state.boostDb, state.cutoffHz, state.enabled);
    ctx.fillStyle = state.enabled && state.boostDb > 0.05 ? accentColor : inkColor;
    ctx.beginPath();
    ctx.arc(cutX, dbToY(Math.min(maxDb, cutGain)), 3.5, 0, Math.PI * 2);
    ctx.fill();
  }

  function updateFaderFill(slider) {
    const min = Number(slider.min);
    const max = Number(slider.max);
    const val = Number(slider.value);
    const pct = max > min ? ((val - min) / (max - min)) * 100 : 0;
    slider.style.setProperty("--fill", `${pct}%`);
  }

  function syncUiFromState() {
    document.documentElement.dataset.theme = state.theme === "light" ? "light" : "dark";

    const apoReady = Boolean(state.apo && state.apo.installed && state.apo.writable && state.apo.deviceHooked);

    if (!isHost) {
      el.engineBadge.textContent = "Демо";
      el.engineBadge.dataset.mode = "idle";
    } else if (apoReady) {
      el.engineBadge.textContent = state.enabled ? "Системный бас" : "Байпас";
      el.engineBadge.dataset.mode = state.enabled ? "active" : "idle";
    } else if (state.routingActive) {
      el.engineBadge.textContent = "WASAPI DSP";
      el.engineBadge.dataset.mode = "active";
    } else if (state.apo && state.apo.installed && !state.apo.deviceHooked) {
      el.engineBadge.textContent = "Нужна привязка";
      el.engineBadge.dataset.mode = "idle";
    } else {
      el.engineBadge.textContent = "Нет драйвера";
      el.engineBadge.dataset.mode = "idle";
    }

    el.deviceSummary.textContent = state.activeDeviceName || "Устройство вывода не найдено";
    el.plotMetaReadout.textContent = `${Math.round(state.cutoffHz)} Гц, ${state.limiterEnabled ? "лимитер" : "без лимитера"}`;

    // Bass Boost control
    if (!draggingBoost) {
      el.boostSlider.value = String(state.boostDb);
    }
    updateFaderFill(el.boostSlider);
    el.boostSlider.classList.toggle("is-bypassed", !state.enabled);

    const boostFormatted = state.boostDb > 0.05 ? `+${state.boostDb.toFixed(1)}` : "0.0";
    el.boostValue.innerHTML = `${boostFormatted} <span class="unit">дБ</span>`;
    el.boostValue.classList.toggle("is-muted", !state.enabled);

    el.powerBtn.setAttribute("aria-checked", String(Boolean(state.enabled)));
    el.powerText.textContent = state.enabled ? "Вкл" : "Выкл";

    // Master Volume control
    if (!draggingVolume) {
      el.volumeSlider.value = String(state.volumePercent);
    }
    updateFaderFill(el.volumeSlider);
    el.volumeSlider.classList.toggle("is-bypassed", state.muted);
    el.volumeValue.innerHTML = `${state.volumePercent} <span class="unit">%</span>`;
    el.volumeValue.classList.toggle("is-muted", state.muted);

    el.muteBtn.setAttribute("aria-pressed", String(Boolean(state.muted)));
    el.muteText.textContent = state.muted ? "Выкл" : "Звук";
    el.muteWave1.hidden = state.muted;
    el.muteWave2.hidden = state.muted;
    el.muteSlash.hidden = !state.muted;

    // Presets active state
    for (const btn of el.presetBtns) {
      const pb = Number(btn.dataset.boost);
      const isMatch =
        pb === 0
          ? !state.enabled || state.boostDb <= 0.05
          : state.enabled && Math.abs(state.boostDb - pb) < 0.25;
      btn.setAttribute("aria-pressed", String(isMatch));
    }

    // Audition buttons
    el.testToneBtn.setAttribute("aria-pressed", String(Boolean(state.testTonePlaying)));
    el.testToneLabel.textContent = state.testTonePlaying ? "Остановить тест" : "Тест баса";
    el.pickFileLabel.textContent = state.filePlaying && state.playingFileName ? state.playingFileName : "Открыть трек";
    el.stopAuditionBtn.hidden = !state.filePlaying;

    if (state.playbackError) {
      el.playbackNotice.textContent = state.playbackError;
      el.playbackNotice.hidden = false;
    } else {
      el.playbackNotice.hidden = true;
    }

    // Equalizer APO setup banner (shown until APO is installed, writable, and attached to current headphones)
    const showApoBanner = isHost && !apoReady && !state.routingActive;
    el.apoBanner.hidden = !showApoBanner;
    if (showApoBanner && state.apo) {
      el.apoMessage.textContent = state.apo.message;
      const installed = Boolean(state.apo.installed);
      el.installApoBtn.hidden = installed;
      el.openConfiguratorBtn.hidden = !installed || !state.apo.configuratorPath;
      el.restartAudioBtn.hidden = !installed;
    }

    // Fine-tuning drawer controls
    if (!draggingCutoff) {
      el.cutoffSlider.value = String(Math.round(state.cutoffHz));
    }
    updateFaderFill(el.cutoffSlider);
    el.cutoffValue.textContent = `${Math.round(state.cutoffHz)} Гц`;
    el.limiterCheck.checked = Boolean(state.limiterEnabled);

    populateDeviceSelect(el.deviceSelect, state.devices, state.activeDeviceId);
    populateDeviceSelect(
      el.routingSourceSelect,
      state.devices.filter((d) => d.id !== state.activeDeviceId),
      state.routingSourceId,
      "Нет второго устройства"
    );

    el.routingToggleBtn.setAttribute("aria-pressed", String(Boolean(state.routingActive)));
    el.routingToggleBtn.textContent = state.routingActive ? "Остановить" : "Запустить";

    if (state.routingError) {
      el.routingNotice.textContent = state.routingError;
      el.routingNotice.hidden = false;
    } else {
      el.routingNotice.hidden = true;
    }

    el.clipFlag.hidden = !isClipping;
    scheduleDraw();
  }

  function populateDeviceSelect(selectEl, devices, selectedId, emptyLabel = "Устройства не найдены") {
    const signature = devices.map((d) => `${d.id}:${d.name}`).join("|");
    if (selectEl.dataset.sig !== signature) {
      selectEl.innerHTML = "";
      if (devices.length === 0) {
        const opt = document.createElement("option");
        opt.value = "";
        opt.textContent = emptyLabel;
        selectEl.appendChild(opt);
      } else {
        for (const d of devices) {
          const opt = document.createElement("option");
          opt.value = d.id;
          opt.textContent = d.isDefault ? `${d.name} (по умолчанию)` : d.name;
          selectEl.appendChild(opt);
        }
      }
      selectEl.dataset.sig = signature;
    }
    if (selectedId && Array.from(selectEl.options).some((o) => o.value === selectedId)) {
      selectEl.value = selectedId;
    }
  }

  // Event bindings
  el.topbar.addEventListener("mousedown", (e) => {
    if (e.button === 0 && !e.target.closest("button")) {
      send("dragWindow");
    }
  });

  el.themeBtn.addEventListener("click", () => {
    const next = state.theme === "light" ? "dark" : "light";
    state.theme = next;
    syncUiFromState();
    send("setTheme", { value: next });
  });

  el.trayBtn.addEventListener("click", () => send("minimizeToTray"));
  el.minBtn.addEventListener("click", () => send("minimizeWindow"));
  el.closeBtn.addEventListener("click", () => send("closeApp"));

  el.boostSlider.addEventListener("pointerdown", () => { draggingBoost = true; });
  window.addEventListener("pointerup", () => {
    draggingBoost = false;
    draggingVolume = false;
    draggingCutoff = false;
  });

  el.boostSlider.addEventListener("input", () => {
    const v = Number(el.boostSlider.value);
    state.boostDb = v;
    if (!state.enabled && v > 0) {
      state.enabled = true;
      send("setEnabled", { value: true });
    }
    syncUiFromState();
    send("setBoost", { value: v });
  });

  el.boostSlider.addEventListener("wheel", (e) => {
    e.preventDefault();
    const delta = e.deltaY < 0 ? 0.5 : -0.5;
    const next = Math.min(30, Math.max(0, Math.round((state.boostDb + delta) * 2) / 2));
    state.boostDb = next;
    el.boostSlider.value = String(next);
    if (!state.enabled && next > 0) {
      state.enabled = true;
      send("setEnabled", { value: true });
    }
    syncUiFromState();
    send("setBoost", { value: next });
  }, { passive: false });

  el.powerBtn.addEventListener("click", () => {
    state.enabled = !state.enabled;
    syncUiFromState();
    send("setEnabled", { value: state.enabled });
  });

  el.volumeSlider.addEventListener("pointerdown", () => { draggingVolume = true; });
  el.volumeSlider.addEventListener("input", () => {
    const v = Number(el.volumeSlider.value);
    state.volumePercent = v;
    if (v > 0 && state.muted) state.muted = false;
    syncUiFromState();
    send("setVolume", { value: v });
  });

  el.volumeSlider.addEventListener("wheel", (e) => {
    e.preventDefault();
    const delta = e.deltaY < 0 ? 2 : -2;
    const next = Math.min(100, Math.max(0, state.volumePercent + delta));
    state.volumePercent = next;
    el.volumeSlider.value = String(next);
    syncUiFromState();
    send("setVolume", { value: next });
  }, { passive: false });

  el.muteBtn.addEventListener("click", () => {
    state.muted = !state.muted;
    syncUiFromState();
    send("toggleMute");
  });

  for (const btn of el.presetBtns) {
    btn.addEventListener("click", () => {
      const boostDb = Number(btn.dataset.boost);
      const cutoffHz = Number(btn.dataset.cutoff);
      state.boostDb = boostDb;
      state.cutoffHz = cutoffHz;
      state.enabled = boostDb > 0.05;
      syncUiFromState();
      send("applyPreset", { boostDb, cutoffHz });
    });
  }

  el.testToneBtn.addEventListener("click", () => {
    if (!isHost) {
      state.testTonePlaying = !state.testTonePlaying;
      syncUiFromState();
      return;
    }
    send("toggleTestTone");
  });

  el.pickFileBtn.addEventListener("click", () => send("pickAudioFile"));
  el.stopAuditionBtn.addEventListener("click", () => send("stopAudition"));

  el.installApoBtn.addEventListener("click", () => {
    el.installApoBtn.disabled = true;
    el.apoProgressText.textContent = "Подготовка загрузки Equalizer APO…";
    el.apoProgressText.hidden = false;
    send("installApo");
  });

  el.openConfiguratorBtn.addEventListener("click", () => send("openConfigurator"));
  el.restartAudioBtn.addEventListener("click", () => send("restartAudio"));
  el.refreshSystemBtn.addEventListener("click", () => send("refreshSystem"));

  el.cutoffSlider.addEventListener("pointerdown", () => { draggingCutoff = true; });
  el.cutoffSlider.addEventListener("input", () => {
    const v = Number(el.cutoffSlider.value);
    state.cutoffHz = v;
    syncUiFromState();
    send("setCutoff", { value: v });
  });

  el.limiterCheck.addEventListener("change", () => {
    state.limiterEnabled = el.limiterCheck.checked;
    syncUiFromState();
    send("setLimiter", { value: state.limiterEnabled });
  });

  el.deviceSelect.addEventListener("change", () => {
    if (el.deviceSelect.value) {
      send("selectDevice", { deviceId: el.deviceSelect.value });
    }
  });

  el.routingToggleBtn.addEventListener("click", () => {
    send("toggleRouting", { sourceDeviceId: el.routingSourceSelect.value });
  });

  window.addEventListener("keydown", (e) => {
    const tag = document.activeElement?.tagName;
    if (tag === "SELECT" || (tag === "INPUT" && document.activeElement.type !== "range")) return;

    if (e.code === "KeyB" && !e.ctrlKey && !e.altKey) {
      e.preventDefault();
      el.powerBtn.click();
    } else if (e.code === "KeyM" && !e.ctrlKey && !e.altKey) {
      e.preventDefault();
      el.muteBtn.click();
    }
  });

  window.addEventListener("resize", scheduleDraw);

  if (isHost) {
    window.chrome.webview.addEventListener("message", (event) => {
      const msg = event.data;
      if (!msg || !msg.type) return;

      if (msg.type === "state" && msg.payload) {
        state = { ...state, ...msg.payload };
        syncUiFromState();
      } else if (msg.type === "apoProgress" && msg.payload) {
        el.apoProgressText.textContent = msg.payload.text || "";
        el.apoProgressText.hidden = !msg.payload.text;
        if (msg.payload.done) {
          el.installApoBtn.disabled = false;
        }
      } else if (msg.type === "spectrum" && msg.payload) {
        const bands = msg.payload.bands;
        if (Array.isArray(bands) && bands.length === spectrumBands.length) {
          for (let i = 0; i < bands.length; i++) {
            spectrumBands[i] = bands[i];
          }
        }
        isClipping = Boolean(msg.payload.clipping);
        el.clipFlag.hidden = !isClipping;
        scheduleDraw();
      }
    });

    send("getState");
  } else {
    syncUiFromState();
  }
})();
