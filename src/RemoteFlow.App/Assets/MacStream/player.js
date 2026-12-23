(() => {
  const stage = document.getElementById('stage');
  const canvas = document.getElementById('screen');
  const placeholder = document.getElementById('placeholder');
  const placeholderText = document.getElementById('placeholder-text');
  const imeSink = document.getElementById('ime-sink');

  let viewOnly = false;
  let hasFirstFrame = false;
  let scaleMode = 'fit';
  let ctrlToCmd = true;
  let viewportReportTimer = 0;
  let lastReportedMaxW = -1;
  let lastReportedMaxH = -1;

  function updateCursorVisibility() {
    // Mac v1.4+ 已设置 showsCursor=false（画面不含光标），客户端保留 0ms 原生硬件光标并同步 Mac 形状；
    // 若仅查看模式则恢复默认箭头。
    if (viewOnly || !hasFirstFrame) {
      canvas.style.cursor = 'default';
    }
  }
  let videoW = 1440;
  let videoH = 900;
  let worker = null;
  let wsReady = false;
  let lastMoveSentMs = 0;
  let pendingMove = null;
  let moveTimer = 0;
  let composing = false;

  // PointerEvent.detail 在 Chromium 中恒为 0，必须自行统计连续点击次数以正确触发 macOS 双击/三击。
  let lastClickTime = 0;
  let lastClickBtn = -1;
  let lastClickX = 0;
  let lastClickY = 0;
  let clickCount = 0;
  const activeButtonClicks = new Map();
  const modifierCodes = new Set([
    'ControlLeft', 'ControlRight', 'MetaLeft', 'MetaRight',
    'AltLeft', 'AltRight', 'ShiftLeft', 'ShiftRight'
  ]);
  const pressedModifierCodes = new Set();

  function releaseAllModifiers() {
    if (viewOnly) return;
    if (pressedModifierCodes.size > 0) {
      for (const mappedCode of pressedModifierCodes) {
        sendControl({ t: 'key', a: 'up', code: mappedCode, key: '', mods: 0 });
      }
      pressedModifierCodes.clear();
    }
    sendControl({ t: 'mods_reset' });
  }

  function postHost(obj) {
    if (window.chrome && window.chrome.webview) {
      window.chrome.webview.postMessage(JSON.stringify(obj));
    }
  }

  function sendControl(ctrl) {
    if (viewOnly && ctrl.t !== 'idr' && ctrl.t !== 'cfg') return;
    if (worker && wsReady) {
      // 极速路径：直连本机回环 WebSocket，完全绕过 WPF UI 线程与 COM 编组（< 0.2ms）。
      worker.postMessage({ type: 'ctrl', json: JSON.stringify(ctrl) });
    } else {
      postHost({ type: 'ctrl', data: ctrl });
    }
  }

  function layoutCanvas() {
    const sw = Math.max(1, stage.clientWidth);
    const sh = Math.max(1, stage.clientHeight);
    let cssW = sw, cssH = sh;
    if (scaleMode === 'original' && videoW > 0 && videoH > 0) {
      cssW = videoW;
      cssH = videoH;
    } else if (scaleMode !== 'stretch' && videoW > 0 && videoH > 0) {
      const videoAspect = videoW / videoH;
      const boxAspect = sw / sh;
      if (boxAspect > videoAspect) {
        cssH = sh;
        cssW = Math.max(1, Math.round(sh * videoAspect));
      } else {
        cssW = sw;
        cssH = Math.max(1, Math.round(sw / videoAspect));
      }
    }
    canvas.style.width = `${cssW}px`;
    canvas.style.height = `${cssH}px`;

    if (worker) {
      const dpr = Math.min(window.devicePixelRatio || 1, 2);
      const physW = Math.max(1, Math.round(cssW * dpr));
      const physH = Math.max(1, Math.round(cssH * dpr));
      worker.postMessage({ type: 'viewport', width: physW, height: physH });

      // 将物理视口上限回报给宿主与 Mac 轻代理（1:1 原始尺寸模式传 0 表示不限制）。
      const limW = scaleMode === 'original' ? 0 : physW;
      const limH = scaleMode === 'original' ? 0 : physH;
      if (limW !== lastReportedMaxW || limH !== lastReportedMaxH) {
        if (viewportReportTimer) clearTimeout(viewportReportTimer);
        viewportReportTimer = setTimeout(() => {
          viewportReportTimer = 0;
          if (Math.abs(limW - lastReportedMaxW) >= 64 || Math.abs(limH - lastReportedMaxH) >= 48 || (limW === 0) !== (lastReportedMaxW === 0)) {
            lastReportedMaxW = limW;
            lastReportedMaxH = limH;
            postHost({ type: 'viewportLimit', width: limW, height: limH });
          }
        }, 350);
      }
    }
  }

  function mapClientToNorm(clientX, clientY) {
    const r = canvas.getBoundingClientRect();
    const nx = Math.max(0, Math.min(1, (clientX - r.left) / Math.max(1, r.width)));
    const ny = Math.max(0, Math.min(1, (clientY - r.top) / Math.max(1, r.height)));
    return { nx, ny };
  }

  window.addEventListener('resize', layoutCanvas);
  if (typeof ResizeObserver !== 'undefined') {
    new ResizeObserver(layoutCanvas).observe(stage);
  }

  function getModifiers(e) {
    let m = 0;
    if (e.shiftKey) m |= 1;
    if (ctrlToCmd) {
      // Windows 控 Mac：Ctrl 映射为 Mac Command (⌘)，Win/Meta 保持 Command，Alt 保持 Option (⌥)。
      if (e.ctrlKey || e.metaKey) m |= 8;
    } else {
      if (e.ctrlKey) m |= 2;
      if (e.metaKey) m |= 8;
    }
    if (e.altKey) m |= 4;
    return m;
  }

  function mapKeyCode(code) {
    if (ctrlToCmd) {
      if (code === 'ControlLeft') return 'MetaLeft';
      if (code === 'ControlRight') return 'MetaRight';
    }
    return code;
  }

  function flushPendingMove() {
    moveTimer = 0;
    if (!pendingMove) return;
    const m = pendingMove;
    pendingMove = null;
    lastMoveSentMs = performance.now();
    sendControl({ t: 'mouse', a: 'move', x: m.nx, y: m.ny });
  }

  canvas.addEventListener('pointermove', (e) => {
    if (viewOnly) return;
    const pos = mapClientToNorm(e.clientX, e.clientY);
    const now = performance.now();
    if (now - lastMoveSentMs >= 4) {
      lastMoveSentMs = now;
      pendingMove = null;
      if (moveTimer) { clearTimeout(moveTimer); moveTimer = 0; }
      sendControl({ t: 'mouse', a: 'move', x: pos.nx, y: pos.ny });
    } else {
      pendingMove = pos;
      if (!moveTimer) moveTimer = setTimeout(flushPendingMove, 4 - (now - lastMoveSentMs));
    }
  });

  canvas.addEventListener('pointerdown', (e) => {
    stage.focus();
    if (viewOnly) return;
    e.preventDefault();
    try { canvas.setPointerCapture(e.pointerId); } catch {}
    pendingMove = null;
    if (moveTimer) { clearTimeout(moveTimer); moveTimer = 0; }
    const now = performance.now();
    const dist = Math.hypot(e.clientX - lastClickX, e.clientY - lastClickY);
    if (e.button === lastClickBtn && (now - lastClickTime) <= 500 && dist <= 10) {
      clickCount = Math.min(clickCount + 1, 3);
    } else {
      clickCount = 1;
    }
    lastClickTime = now;
    lastClickBtn = e.button;
    lastClickX = e.clientX;
    lastClickY = e.clientY;
    activeButtonClicks.set(e.button, clickCount);
    const { nx, ny } = mapClientToNorm(e.clientX, e.clientY);
    const mods = getModifiers(e);
    if (mods === 0 && pressedModifierCodes.size > 0) {
      releaseAllModifiers();
    }
    lastMoveSentMs = now;
    sendControl({ t: 'mouse', a: 'move', x: nx, y: ny });
    sendControl({ t: 'mouse', a: 'down', x: nx, y: ny, b: e.button, clicks: clickCount, mods });
  });

  canvas.addEventListener('pointerup', (e) => {
    if (viewOnly) return;
    e.preventDefault();
    try { if (canvas.hasPointerCapture(e.pointerId)) canvas.releasePointerCapture(e.pointerId); } catch {}
    const upClicks = activeButtonClicks.get(e.button) || 1;
    activeButtonClicks.delete(e.button);
    const { nx, ny } = mapClientToNorm(e.clientX, e.clientY);
    sendControl({ t: 'mouse', a: 'up', x: nx, y: ny, b: e.button, clicks: upClicks, mods: getModifiers(e) });
  });

  canvas.addEventListener('contextmenu', (e) => e.preventDefault());

  canvas.addEventListener('wheel', (e) => {
    if (viewOnly) return;
    e.preventDefault();
    if (pendingMove) {
      pendingMove = null;
      if (moveTimer) { clearTimeout(moveTimer); moveTimer = 0; }
    }
    const { nx, ny } = mapClientToNorm(e.clientX, e.clientY);
    // 归一化不同滚轮模式（像素 / 行 / 页）并施加平滑阻尼，避免在 macOS 上滚轮步幅过大飞页。
    const unitScale = e.deltaMode === 1 ? 24 : (e.deltaMode === 2 ? 320 : 1);
    const rawY = e.deltaY * unitScale * 0.65;
    const rawX = e.deltaX * unitScale * 0.65;
    const clamp = (v) => Math.max(-180, Math.min(180, Math.round(v)));
    const dy = clamp(-rawY);
    const dx = clamp(-rawX);
    if (dx === 0 && dy === 0) return;
    sendControl({ t: 'wheel', x: nx, y: ny, dx, dy });
  }, { passive: false });

  window.addEventListener('keydown', (e) => {
    if (viewOnly || composing || e.isComposing || e.keyCode === 229) return;
    e.preventDefault();
    const mapped = mapKeyCode(e.code);
    if (modifierCodes.has(e.code) || modifierCodes.has(mapped)) {
      pressedModifierCodes.add(mapped);
    }
    sendControl({ t: 'key', a: 'down', code: mapped, key: e.key, mods: getModifiers(e) });
  });

  window.addEventListener('keyup', (e) => {
    if (viewOnly || composing || e.isComposing || e.keyCode === 229) return;
    e.preventDefault();
    const mapped = mapKeyCode(e.code);
    pressedModifierCodes.delete(mapped);
    pressedModifierCodes.delete(e.code);
    sendControl({ t: 'key', a: 'up', code: mapped, key: e.key, mods: getModifiers(e) });
  });

  // 窗口失焦或标签切走时强制释放所有修饰键（避免 Windows Ctrl+Tab / Alt+Tab / 切窗导致 Mac 端 Command 卡死变 ⌘+单击）。
  window.addEventListener('blur', () => {
    releaseAllModifiers();
  });
  document.addEventListener('visibilitychange', () => {
    if (document.hidden) releaseAllModifiers();
  });

  imeSink.addEventListener('compositionstart', () => { composing = true; });
  imeSink.addEventListener('compositionend', (e) => {
    composing = false;
    if (e.data && !viewOnly) sendControl({ t: 'text', s: e.data });
    imeSink.value = '';
  });

  function applyScaleMode(mode) {
    scaleMode = mode || 'fit';
    stage.classList.remove('stretch', 'original');
    if (scaleMode === 'stretch') stage.classList.add('stretch');
    else if (scaleMode === 'original') stage.classList.add('original');
    layoutCanvas();
  }

  function startWorker(wsUrl, expectedWidth, expectedHeight) {
    if (expectedWidth > 0 && expectedHeight > 0) {
      videoW = expectedWidth;
      videoH = expectedHeight;
    }
    if (!worker) {
      worker = new Worker('decoder-worker.js');
      worker.onmessage = (ev) => {
        const m = ev.data;
        if (!m) return;
        if (m.type === 'wsOpen') {
          wsReady = true;
        } else if (m.type === 'firstFrame') {
          hasFirstFrame = true;
          videoW = m.width || videoW;
          videoH = m.height || videoH;
          placeholder.style.display = 'none';
          layoutCanvas();
          updateCursorVisibility();
          const r = canvas.getBoundingClientRect();
          postHost({
            type: 'firstFrame',
            width: videoW,
            height: videoH,
            codedW: m.codedW || 0,
            codedH: m.codedH || 0,
            expectedW: m.expectedW || 0,
            expectedH: m.expectedH || 0,
            codec: m.codec || '',
            scaleMode,
            stageW: stage.clientWidth,
            stageH: stage.clientHeight,
            cssW: Math.round(r.width),
            cssH: Math.round(r.height),
            dpr: window.devicePixelRatio || 1
          });
        } else if (m.type === 'size') {
          videoW = m.width || videoW;
          videoH = m.height || videoH;
          layoutCanvas();
        } else if (m.type === 'decoderInfo') {
          postHost({ type: 'decoderInfo', hw: !!m.hw, fps: m.fps || 0, decMs: m.decMs || 0, codec: m.codec || '', isHevc: !!m.isHevc, renderer: m.renderer || '' });
        } else if (m.type === 'decoderLog') {
          postHost({ type: 'decoderLog', message: m.message || '' });
        } else if (m.type === 'fallbackH264') {
          postHost({ type: 'fallbackH264', reason: m.reason || '' });
        } else if (m.type === 'requestIdr') {
          sendControl({ t: 'idr' });
        } else if (m.type === 'error') {
          hasFirstFrame = false;
          updateCursorVisibility();
          if (placeholderText) placeholderText.textContent = m.message || '解码器初始化失败';
          placeholder.style.display = 'flex';
          postHost({ type: 'error', message: m.message });
        }
      };
      const offscreen = canvas.transferControlToOffscreen();
      worker.postMessage({ type: 'init', canvas: offscreen, wsUrl, expectedWidth, expectedHeight }, [offscreen]);
      layoutCanvas();
    } else if (wsUrl) {
      wsReady = false;
      worker.postMessage({ type: 'connect', wsUrl, expectedWidth, expectedHeight });
    }
  }

  if (window.chrome && window.chrome.webview) {
    window.chrome.webview.addEventListener('message', (ev) => {
      try {
        const msg = typeof ev.data === 'string' ? JSON.parse(ev.data) : ev.data;
        if (!msg) return;
        if (msg.type === 'start') {
          viewOnly = !!msg.viewOnly;
          if (typeof msg.ctrlToCmd === 'boolean') ctrlToCmd = msg.ctrlToCmd;
          updateCursorVisibility();
          applyScaleMode(msg.scaleMode);
          startWorker(msg.wsUrl, msg.expectedWidth || 0, msg.expectedHeight || 0);
        } else if (msg.type === 'ctrlToCmd') {
          releaseAllModifiers();
          ctrlToCmd = !!msg.enabled;
        } else if (msg.type === 'shortcut' && !viewOnly && msg.code) {
          const mods = msg.mods | 0;
          sendControl({ t: 'key', a: 'down', code: msg.code, key: msg.key || '', mods });
          setTimeout(() => sendControl({ t: 'key', a: 'up', code: msg.code, key: msg.key || '', mods }), 45);
        } else if (msg.type === 'expectedSize') {
          if (worker && msg.width > 0 && msg.height > 0) {
            worker.postMessage({ type: 'expectedSize', width: msg.width, height: msg.height });
          }
        } else if (msg.type === 'cursor') {
          if (!viewOnly && msg.b64) {
            const hx = Math.max(0, msg.hx | 0);
            const hy = Math.max(0, msg.hy | 0);
            canvas.style.cursor = `url("data:image/png;base64,${msg.b64}") ${hx} ${hy}, default`;
          }
        } else if (msg.type === 'scale') {
          applyScaleMode(msg.scaleMode);
        } else if (msg.type === 'placeholder') {
          if (placeholderText) placeholderText.textContent = msg.text || '';
          placeholder.style.display = msg.visible ? 'flex' : 'none';
          if (msg.visible) {
            hasFirstFrame = false;
            updateCursorVisibility();
          }
        } else if (msg.type === 'stop' && worker) {
          wsReady = false;
          hasFirstFrame = false;
          updateCursorVisibility();
          worker.postMessage({ type: 'stop' });
        }
      } catch {}
    });
  }

  (async () => {
    let supportsHevc = false;
    try {
      if (typeof VideoDecoder !== 'undefined') {
        const res = await VideoDecoder.isConfigSupported({
          codec: 'hev1.1.6.L150.90',
          codedWidth: 1920,
          codedHeight: 1200,
          hardwareAcceleration: 'prefer-hardware',
          optimizeForLatency: true
        });
        supportsHevc = !!(res && res.supported);
      }
    } catch {}
    const dpr = Math.min(window.devicePixelRatio || 1, 2);
    const initPhysW = Math.max(0, Math.round(stage.clientWidth * dpr));
    const initPhysH = Math.max(0, Math.round(stage.clientHeight * dpr));
    postHost({ type: 'ready', supportsHevc, viewportW: initPhysW, viewportH: initPhysH });
  })();
})();
