(() => {
  const stage = document.getElementById('stage');
  const viewportBox = document.getElementById('viewport-box');
  const canvas = document.getElementById('screen');
  const patchOverlay = document.getElementById('patch-overlay');
  const remoteCursorEl = document.getElementById('remote-cursor');
  const FALLBACK_GAME_CURSOR_SRC = 'data:image/svg+xml;utf8,' + encodeURIComponent(
    '<svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24">'
    + '<path d="M2 2 L2 19 L7 14.5 L10.5 22 L13.2 20.8 L9.8 13.5 L16.5 13.5 Z" fill="#ffffff" stroke="#000000" stroke-width="1.6" stroke-linejoin="round"/>'
    + '</svg>');
  let remoteCursorState = { hasShape: false, w: 24, h: 24, hx: 2, hy: 2, x: 0.5, y: 0.5, v: false };

  function renderRemoteCursor() {
    if (!remoteCursorEl) return;
    if (!gameMouseMode || !remoteCursorState.v || !viewportBox) {
      remoteCursorEl.style.display = 'none';
      return;
    }
    if (!remoteCursorState.hasShape && remoteCursorEl.src !== FALLBACK_GAME_CURSOR_SRC) {
      remoteCursorEl.src = FALLBACK_GAME_CURSOR_SRC;
    }
    const bw = viewportBox.clientWidth || 1;
    const bh = viewportBox.clientHeight || 1;
    const scaleX = videoW > 0 ? bw / videoW : 1;
    const scaleY = videoH > 0 ? bh / videoH : 1;
    const drawW = Math.max(12, Math.round(remoteCursorState.w * scaleX));
    const drawH = Math.max(12, Math.round(remoteCursorState.h * scaleY));
    const px = remoteCursorState.x * bw - remoteCursorState.hx * scaleX;
    const py = remoteCursorState.y * bh - remoteCursorState.hy * scaleY;
    if (remoteCursorEl.style.width !== `${drawW}px`) remoteCursorEl.style.width = `${drawW}px`;
    if (remoteCursorEl.style.height !== `${drawH}px`) remoteCursorEl.style.height = `${drawH}px`;
    remoteCursorEl.style.transform = `translate3d(${px.toFixed(1)}px, ${py.toFixed(1)}px, 0)`;
    remoteCursorEl.style.display = 'block';
  }
  const patchSourceCanvas = document.createElement('canvas');
  const patchSourceCtx = patchSourceCanvas.getContext('2d', { alpha: true });
  let patchGl = null;
  let patchGlTex = null;
  let patchGlVao = null;
  let patchGlTexelLoc = null;
  let patchGlSrcTexelLoc = null;
  let patchGlSharpLoc = null;
  let patchCtxFallback = null;
  let patchRafPending = false;
  let patchDirty = false;
  let patchSrcW = 0;
  let patchSrcH = 0;
  let lastPhysW = 0;
  let lastPhysH = 0;

  function initPatchRenderer() {
    if (!patchOverlay) return;
    try {
      const gl = patchOverlay.getContext('webgl2', {
        alpha: true,
        antialias: false,
        depth: false,
        stencil: false,
        premultipliedAlpha: true,
        preserveDrawingBuffer: true,
        powerPreference: 'high-performance',
      });
      if (gl) {
        const vsSrc = `#version 300 es
          const vec2 pos[4] = vec2[4](vec2(-1.0,-1.0), vec2(1.0,-1.0), vec2(-1.0,1.0), vec2(1.0,1.0));
          const vec2 uv[4]  = vec2[4](vec2(0.0,0.0),   vec2(1.0,0.0),  vec2(0.0,1.0),  vec2(1.0,1.0));
          out vec2 vUv;
          void main() {
            vUv = uv[gl_VertexID];
            gl_Position = vec4(pos[gl_VertexID], 0.0, 1.0);
          }`;
        const fsSrc = `#version 300 es
          precision mediump float;
          uniform sampler2D uTex;
          uniform vec2 uTexelSize;
          uniform vec2 uSrcTexelSize;
          uniform float uSharpness;
          in vec2 vUv;
          out vec4 fragColor;
          void main() {
            vec4 center = texture(uTex, vUv);
            if (center.a <= 0.001) {
              fragColor = vec4(0.0);
              return;
            }
            // 检测当前像素是否靠近「已补丁瓦片 ↔ 透明未补丁区」外边界（仅在局部瓦片边界 < 1.0；
            // 相邻已补丁瓦片内部全为 1.0，绝不柔化菜单文字与界面主体）。
            // 对外边界做 16px 平滑羽化并跳过 CAS 锐化，彻底消除：
            // 1) 非预乘/锐化导致的 1px 亮白边框；2) 局部 256×256 PNG 与底图 YUV 4:2:0 的硬矩形拼接框。
            vec2 s1 = uSrcTexelSize * 4.0;
            vec2 s2 = uSrcTexelSize * 10.0;
            vec2 s3 = uSrcTexelSize * 16.0;
            float aNear = min(
              min(texture(uTex, vUv + vec2( s1.x, 0.0)).a, texture(uTex, vUv + vec2(-s1.x, 0.0)).a),
              min(texture(uTex, vUv + vec2(0.0,  s1.y)).a, texture(uTex, vUv + vec2(0.0, -s1.y)).a)
            );
            float aMid = min(
              min(texture(uTex, vUv + vec2( s2.x, 0.0)).a, texture(uTex, vUv + vec2(-s2.x, 0.0)).a),
              min(texture(uTex, vUv + vec2(0.0,  s2.y)).a, texture(uTex, vUv + vec2(0.0, -s2.y)).a)
            );
            float aFar = min(
              min(texture(uTex, vUv + vec2( s3.x, 0.0)).a, texture(uTex, vUv + vec2(-s3.x, 0.0)).a),
              min(texture(uTex, vUv + vec2(0.0,  s3.y)).a, texture(uTex, vUv + vec2(0.0, -s3.y)).a)
            );
            float aDiag = min(
              min(texture(uTex, vUv + vec2( s2.x,  s2.y)).a, texture(uTex, vUv + vec2(-s2.x,  s2.y)).a),
              min(texture(uTex, vUv + vec2( s2.x, -s2.y)).a, texture(uTex, vUv + vec2(-s2.x, -s2.y)).a)
            );
            float edgeCov = (center.a + aNear + aMid + aFar + aDiag) * 0.2;
            if (center.a < 0.995 || aNear < 0.995 || aMid < 0.995 || aFar < 0.995 || aDiag < 0.995) {
              float fade = smoothstep(0.15, 0.98, edgeCov);
              // uTex 已启用 UNPACK_PREMULTIPLY_ALPHA_WEBGL=true，直接整体乘 fade 保持预乘不变式。
              fragColor = center * fade;
              return;
            }
            if (uSharpness <= 0.001) {
              fragColor = center;
              return;
            }
            vec4 n4 = texture(uTex, vUv + vec2(0.0, -uTexelSize.y));
            vec4 s4 = texture(uTex, vUv + vec2(0.0,  uTexelSize.y));
            vec4 e4 = texture(uTex, vUv + vec2( uTexelSize.x, 0.0));
            vec4 w4 = texture(uTex, vUv + vec2(-uTexelSize.x, 0.0));
            if (n4.a < 0.995 || s4.a < 0.995 || e4.a < 0.995 || w4.a < 0.995) {
              fragColor = center;
              return;
            }
            vec3 c = center.rgb;
            vec3 n = n4.rgb;
            vec3 s = s4.rgb;
            vec3 e = e4.rgb;
            vec3 w = w4.rgb;
            vec3 mn = min(min(n, s), min(e, w));
            vec3 mx = max(max(n, s), max(e, w));
            vec3 minC = min(c, mn);
            vec3 maxC = max(c, mx);
            vec3 amp = clamp(min(minC, 1.0 - maxC) / max(maxC, vec3(0.0001)), 0.0, 1.0);
            float peak = -1.0 / mix(8.0, 5.0, uSharpness);
            vec3 wt = sqrt(amp) * peak;
            vec3 outRgb = clamp((c + (n + s + e + w) * wt) / (1.0 + 4.0 * wt), 0.0, 1.0);
            fragColor = vec4(outRgb, 1.0);
          }`;
        const vs = gl.createShader(gl.VERTEX_SHADER);
        gl.shaderSource(vs, vsSrc);
        gl.compileShader(vs);
        const fs = gl.createShader(gl.FRAGMENT_SHADER);
        gl.shaderSource(fs, fsSrc);
        gl.compileShader(fs);
        const prog = gl.createProgram();
        gl.attachShader(prog, vs);
        gl.attachShader(prog, fs);
        gl.linkProgram(prog);
        if (gl.getProgramParameter(prog, gl.LINK_STATUS)) {
          patchGl = gl;
          patchGlVao = gl.createVertexArray();
          gl.bindVertexArray(patchGlVao);
          patchGlTex = gl.createTexture();
          gl.bindTexture(gl.TEXTURE_2D, patchGlTex);
          gl.pixelStorei(gl.UNPACK_FLIP_Y_WEBGL, true);
          // 必须开启预乘上传以匹配 WebGL2 画布 premultipliedAlpha:true，彻底杜绝局部瓦片边缘 1px 亮白光晕。
          gl.pixelStorei(gl.UNPACK_PREMULTIPLY_ALPHA_WEBGL, true);
          gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
          gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
          gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR);
          gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.LINEAR);
          gl.useProgram(prog);
          patchGlTexelLoc = gl.getUniformLocation(prog, 'uTexelSize');
          patchGlSrcTexelLoc = gl.getUniformLocation(prog, 'uSrcTexelSize');
          patchGlSharpLoc = gl.getUniformLocation(prog, 'uSharpness');
          return;
        }
      }
    } catch {
      patchGl = null;
    }
    patchCtxFallback = patchOverlay.getContext('2d', { alpha: true });
  }
  initPatchRenderer();

  function renderPatchOverlay() {
    patchRafPending = false;
    if (!patchOverlay || !patchVisible || patchSrcW <= 0 || patchSrcH <= 0) return;
    if (patchGl && patchGlTex) {
      // 缩小显示（fit 模式）时直接在物理输出像素网格上单次采样 + 轻度 CAS 锐化；
      // 1:1 或放大时保持原始像素尺寸且锐化归零（逐位无损 RGB 直出）。
      const downscale = lastPhysW > 0 && lastPhysH > 0 && (lastPhysW < patchSrcW || lastPhysH < patchSrcH);
      const outW = downscale ? lastPhysW : patchSrcW;
      const outH = downscale ? lastPhysH : patchSrcH;
      if (patchOverlay.width !== outW || patchOverlay.height !== outH) {
        patchOverlay.width = outW;
        patchOverlay.height = outH;
      }
      patchGl.viewport(0, 0, outW, outH);
      if (patchDirty) {
        patchDirty = false;
        patchGl.bindTexture(patchGl.TEXTURE_2D, patchGlTex);
        patchGl.texImage2D(patchGl.TEXTURE_2D, 0, patchGl.RGBA, patchGl.RGBA, patchGl.UNSIGNED_BYTE, patchSourceCanvas);
      }
      const isNative = lastPhysW > 0 && lastPhysH > 0
        && Math.abs(lastPhysW - patchSrcW) <= 2 && Math.abs(lastPhysH - patchSrcH) <= 2;
      patchGl.uniform2f(patchGlTexelLoc, 1.0 / Math.max(1, outW), 1.0 / Math.max(1, outH));
      if (patchGlSrcTexelLoc) {
        patchGl.uniform2f(patchGlSrcTexelLoc, 1.0 / Math.max(1, patchSrcW), 1.0 / Math.max(1, patchSrcH));
      }
      patchGl.uniform1f(patchGlSharpLoc, isNative ? 0.0 : 0.35);
      patchGl.clearColor(0, 0, 0, 0);
      patchGl.clear(patchGl.COLOR_BUFFER_BIT);
      patchGl.drawArrays(patchGl.TRIANGLE_STRIP, 0, 4);
    } else if (patchCtxFallback) {
      if (patchOverlay.width !== patchSrcW || patchOverlay.height !== patchSrcH) {
        patchOverlay.width = patchSrcW;
        patchOverlay.height = patchSrcH;
      }
      patchCtxFallback.clearRect(0, 0, patchSrcW, patchSrcH);
      patchCtxFallback.drawImage(patchSourceCanvas, 0, 0);
      patchDirty = false;
    }
  }

  function schedulePatchRender() {
    if (!patchRafPending) {
      patchRafPending = true;
      requestAnimationFrame(renderPatchOverlay);
    }
  }

  const placeholder = document.getElementById('placeholder');
  const placeholderText = document.getElementById('placeholder-text');
  const overflowToast = document.getElementById('overflow-toast');
  const overflowFitBtn = document.getElementById('overflow-fit-btn');
  const overflowCloseBtn = document.getElementById('overflow-close-btn');
  const dropOverlay = document.getElementById('drop-overlay');
  const imeSink = document.getElementById('ime-sink');

  // 会话内拖拽传文件：支持直接将本地文件拖到高速画面窗口发送到远端桌面。
  let dragDepth = 0;
  window.addEventListener('dragenter', (e) => {
    if (viewOnly || !e.dataTransfer || !Array.from(e.dataTransfer.types || []).includes('Files')) return;
    e.preventDefault();
    dragDepth++;
    if (dropOverlay) dropOverlay.classList.add('show');
  });
  window.addEventListener('dragover', (e) => {
    if (viewOnly || !e.dataTransfer || !Array.from(e.dataTransfer.types || []).includes('Files')) return;
    e.preventDefault();
    e.dataTransfer.dropEffect = 'copy';
  });
  window.addEventListener('dragleave', () => {
    dragDepth = Math.max(0, dragDepth - 1);
    if (dragDepth === 0 && dropOverlay) dropOverlay.classList.remove('show');
  });
  window.addEventListener('drop', (e) => {
    dragDepth = 0;
    if (dropOverlay) dropOverlay.classList.remove('show');
    if (viewOnly || !e.dataTransfer || !e.dataTransfer.files || e.dataTransfer.files.length === 0) return;
    e.preventDefault();
    const files = Array.from(e.dataTransfer.files);
    if (window.chrome && window.chrome.webview && typeof window.chrome.webview.postMessageWithAdditionalObjects === 'function') {
      window.chrome.webview.postMessageWithAdditionalObjects(JSON.stringify({ type: 'dropFiles', count: files.length }), files);
    }
  });
  let overflowToastDismissed = false;
  let currentPatchSeq = 0;
  let patchVisible = false;
  let lastLoggedPatchSeq = -1;
  let patchTilesInSeq = 0;

  function clearPatchOverlay(minSeq) {
    currentPatchSeq = Math.max(currentPatchSeq + 1, minSeq | 0);
    patchVisible = false;
    patchDirty = false;
    if (patchOverlay) patchOverlay.style.opacity = '0';
    if (patchSourceCtx && patchSourceCanvas.width > 0 && patchSourceCanvas.height > 0) {
      patchSourceCtx.clearRect(0, 0, patchSourceCanvas.width, patchSourceCanvas.height);
    }
    if (patchGl) {
      patchGl.clearColor(0, 0, 0, 0);
      patchGl.clear(patchGl.COLOR_BUFFER_BIT);
    } else if (patchCtxFallback && patchOverlay) {
      patchCtxFallback.clearRect(0, 0, patchOverlay.width, patchOverlay.height);
    }
  }

  function erasePatchRects(msg) {
    if (!patchOverlay || !patchSourceCtx || !Array.isArray(msg.rects)) return;
    const seq = msg.seq | 0;
    if (seq < currentPatchSeq) return;
    for (const r of msg.rects) {
      if (Array.isArray(r) && r.length >= 4) {
        patchSourceCtx.clearRect(r[0] | 0, r[1] | 0, r[2] | 0, r[3] | 0);
      }
    }
    patchDirty = true;
    if (patchVisible) schedulePatchRender();
  }

  function applyPatchTile(msg) {
    if (!patchOverlay || !patchSourceCtx || !msg.d) return;
    const seq = msg.seq | 0;
    if (seq < currentPatchSeq) return;
    const fw = msg.fw | 0;
    const fh = msg.fh | 0;
    const x = msg.x | 0;
    const y = msg.y | 0;
    const w = msg.w | 0;
    const h = msg.h | 0;
    if (fw <= 0 || fh <= 0 || w <= 0 || h <= 0) return;

    const binStr = atob(msg.d);
    const bytes = new Uint8Array(binStr.length);
    for (let i = 0; i < binStr.length; i++) bytes[i] = binStr.charCodeAt(i);
    const blob = new Blob([bytes], { type: 'image/png' });
    const decodeBmp = () => createImageBitmap(blob, { colorSpaceConversion: 'none' }).catch(() => createImageBitmap(blob));
    decodeBmp().then((bmp) => {
      if (seq < currentPatchSeq) {
        bmp.close();
        return;
      }
      if (seq > currentPatchSeq) {
        currentPatchSeq = seq;
      }
      if (patchSourceCanvas.width !== fw || patchSourceCanvas.height !== fh) {
        patchSourceCanvas.width = fw;
        patchSourceCanvas.height = fh;
        patchSrcW = fw;
        patchSrcH = fh;
      }
      patchSourceCtx.drawImage(bmp, x, y, w, h);
      bmp.close();
      patchDirty = true;
      if (seq !== lastLoggedPatchSeq) {
        lastLoggedPatchSeq = seq;
        patchTilesInSeq = 1;
        postHost({ type: 'decoderLog', message: `无损补丁已绘制：seq=${seq} ${fw}x${fh} tile=${x},${y} ${w}x${h}` });
      } else {
        patchTilesInSeq++;
      }
      if (!patchVisible) {
        patchVisible = true;
        patchOverlay.style.opacity = '1';
      }
      schedulePatchRender();
    }).catch((err) => {
      postHost({ type: 'decoderLog', message: `无损补丁绘制失败：${err?.message || err}` });
    });
  }

  let viewOnly = false;
  let gameMouseMode = false;
  let nativeKeyboard = false;
  let hasFirstFrame = false;
  let scaleMode = 'original';
  let physicalOriginal = false;
  let ctrlToCmd = true;
  let viewportReportTimer = 0;
  let lastReportedMaxW = -1;
  let lastReportedMaxH = -1;

  function updateCursorVisibility() {
    if (gameMouseMode) {
      canvas.style.cursor = 'none';
      return;
    }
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
      // Windows 高速画面 1:1：一个视频像素对应一个本机物理像素，而不是一个 CSS 像素。
      const scale = physicalOriginal ? window.devicePixelRatio || 1 : 1;
      cssW = videoW / scale;
      cssH = videoH / scale;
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
    if (viewportBox) {
      viewportBox.style.width = `${cssW}px`;
      viewportBox.style.height = `${cssH}px`;
    } else {
      canvas.style.width = `${cssW}px`;
      canvas.style.height = `${cssH}px`;
    }

    // 注意：canvas 已通过 transferControlToOffscreen() 转移给 decoder-worker，
    // 物理尺寸（canvas.width/height）只能在 worker 内的 OffscreenCanvas 上设置；
    // 在这里设置会抛 InvalidStateError 并中断前端脚本（v0.51.0-rc.8/rc.9 教训）。

    const stageDpr = physicalOriginal ? window.devicePixelRatio || 1 : Math.min(window.devicePixelRatio || 1, 2);
    const stagePhysW = Math.round(sw * stageDpr);
    const stagePhysH = Math.round(sh * stageDpr);
    const isOverflow = scaleMode === 'original' && hasFirstFrame && (videoW > stagePhysW + 2 || videoH > stagePhysH + 2);
    if (overflowToast) {
      overflowToast.classList.toggle('show', isOverflow && !overflowToastDismissed);
    }

    if (worker) {
      const dpr = physicalOriginal ? window.devicePixelRatio || 1 : Math.min(window.devicePixelRatio || 1, 2);
      const physW = Math.max(1, Math.round(cssW * dpr));
      const physH = Math.max(1, Math.round(cssH * dpr));
      lastPhysW = physW;
      lastPhysH = physH;
      if (patchVisible) schedulePatchRender();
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
            postHost({ type: 'decoderLog', message: `视口变更：mode=${scaleMode} video=${videoW}x${videoH} css=${Math.round(cssW)}x${Math.round(cssH)} phys=${physW}x${physH} dpr=${dpr}` });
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
    if (viewOnly || gameMouseMode) return;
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
    postHost({ type: 'focus', focused: true });
    if (viewOnly || gameMouseMode) return;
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
    if (viewOnly || gameMouseMode) return;
    e.preventDefault();
    try { if (canvas.hasPointerCapture(e.pointerId)) canvas.releasePointerCapture(e.pointerId); } catch {}
    const upClicks = activeButtonClicks.get(e.button) || 1;
    activeButtonClicks.delete(e.button);
    const { nx, ny } = mapClientToNorm(e.clientX, e.clientY);
    sendControl({ t: 'mouse', a: 'up', x: nx, y: ny, b: e.button, clicks: upClicks, mods: getModifiers(e) });
  });

  canvas.addEventListener('contextmenu', (e) => e.preventDefault());

  canvas.addEventListener('wheel', (e) => {
    if (viewOnly || gameMouseMode) return;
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

  const imeReleaseTimers = new Map();

  function reconcileModifiersFromEvent(e) {
    if (viewOnly) return;
    const metaDown = ctrlToCmd ? (e.ctrlKey || e.metaKey) : e.metaKey;
    const ctrlDown = ctrlToCmd ? false : e.ctrlKey;
    const checks = [
      ['ShiftLeft', e.shiftKey], ['ShiftRight', e.shiftKey],
      ['ControlLeft', ctrlDown], ['ControlRight', ctrlDown],
      ['AltLeft', e.altKey], ['AltRight', e.altKey],
      ['MetaLeft', metaDown], ['MetaRight', metaDown],
    ];
    for (const [code, stillDown] of checks) {
      if (!stillDown && pressedModifierCodes.has(code)) {
        pressedModifierCodes.delete(code);
        sendControl({ t: 'key', a: 'up', code, key: '', mods: 0 });
      }
    }
  }

  window.addEventListener('keydown', (e) => {
    if (!viewOnly && !ctrlToCmd && e.ctrlKey && e.altKey && e.code === 'KeyG') {
      e.preventDefault();
      postHost({ type: 'toggleGameMouse' });
      return;
    }
    if (viewOnly || gameMouseMode || nativeKeyboard) return;
    // Windows 目标（!ctrlToCmd）：直接转发物理扫描码（e.code），不因本机中文输入法（keyCode===229）吞掉游戏 WASD 按键！
    if (ctrlToCmd && (composing || e.isComposing || e.keyCode === 229)) return;
    e.preventDefault();
    const mapped = mapKeyCode(e.code);
    if (!modifierCodes.has(e.code) && !modifierCodes.has(mapped)) {
      // 自愈：若此前中文输入法吞掉了 Shift/Ctrl/Alt 的 keyup，下一次按键前立刻补发抬起，防止卡键导致符号失效。
      reconcileModifiersFromEvent(e);
    }
    // 中文输入法（百度/微软拼音/搜狗中状态）在标点与符号键上常通过 VK_PACKET 发出空的 e.code 与符号 e.key：
    // 无物理扫描码时直走 Unicode 文本注入通道，免切英文输入法也能正常打出全部中英文符号。
    if (!ctrlToCmd && (!mapped || mapped === 'Unidentified')) {
      if (e.key && e.key !== 'Process' && e.key !== 'Dead' && e.key !== 'Unidentified' && !e.ctrlKey && !e.altKey && !e.metaKey) {
        sendControl({ t: 'text', s: e.key });
      }
      return;
    }
    if (modifierCodes.has(e.code) || modifierCodes.has(mapped)) {
      pressedModifierCodes.add(mapped);
    }
    sendControl({ t: 'key', a: 'down', code: mapped, key: e.key, mods: getModifiers(e) });

    // 若本机中文输入法拦截了标点/符号键（keyCode===229）且吞掉随后的 keyup，60ms 后自动补发 keyup 防止远端卡键。
    if (!ctrlToCmd && e.keyCode === 229 && !modifierCodes.has(mapped)) {
      const prevTimer = imeReleaseTimers.get(mapped);
      if (prevTimer) clearTimeout(prevTimer);
      imeReleaseTimers.set(mapped, setTimeout(() => {
        imeReleaseTimers.delete(mapped);
        sendControl({ t: 'key', a: 'up', code: mapped, key: '', mods: 0 });
      }, 60));
    }
  });

  window.addEventListener('keyup', (e) => {
    if (viewOnly || gameMouseMode || nativeKeyboard) return;
    if (ctrlToCmd && (composing || e.isComposing || e.keyCode === 229)) return;
    e.preventDefault();
    const mapped = mapKeyCode(e.code);
    if (!mapped || mapped === 'Unidentified') return;
    const pendingRel = imeReleaseTimers.get(mapped);
    if (pendingRel) {
      clearTimeout(pendingRel);
      imeReleaseTimers.delete(mapped);
    }
    pressedModifierCodes.delete(mapped);
    pressedModifierCodes.delete(e.code);
    sendControl({ t: 'key', a: 'up', code: mapped, key: e.key, mods: getModifiers(e) });
  });

  // 窗口失焦或标签切走时强制释放所有修饰键（避免 Windows Ctrl+Tab / Alt+Tab / 切窗导致 Mac 端 Command 卡死变 ⌘+单击）。
  window.addEventListener('blur', () => {
    postHost({ type: 'focus', focused: false });
    releaseAllModifiers();
  });
  stage.addEventListener('focus', () => {
    postHost({ type: 'focus', focused: true });
  });
  document.addEventListener('visibilitychange', () => {
    if (document.hidden) {
      postHost({ type: 'focus', focused: false });
      releaseAllModifiers();
    }
  });

  let lastImeTextSent = '';
  let lastImeTextMs = 0;

  function sendImeTextDeduped(text) {
    if (!text || viewOnly || gameMouseMode || nativeKeyboard) return;
    const now = performance.now();
    if (text === lastImeTextSent && now - lastImeTextMs < 60) return;
    lastImeTextSent = text;
    lastImeTextMs = now;
    sendControl({ t: 'text', s: text });
  }

  imeSink.addEventListener('compositionstart', () => { composing = true; });
  imeSink.addEventListener('compositionend', (e) => {
    composing = false;
    if (e.data) sendImeTextDeduped(e.data);
    imeSink.value = '';
  });
  window.addEventListener('compositionend', (e) => {
    composing = false;
    if (!ctrlToCmd && e.data) sendImeTextDeduped(e.data);
  });
  window.addEventListener('beforeinput', (e) => {
    if (ctrlToCmd || viewOnly || gameMouseMode || nativeKeyboard) return;
    if ((e.inputType === 'insertText' || e.inputType === 'insertFromComposition') && e.data) {
      e.preventDefault();
      sendImeTextDeduped(e.data);
    }
  });

  if (overflowFitBtn) {
    overflowFitBtn.addEventListener('click', () => {
      overflowToastDismissed = true;
      applyScaleMode('fit');
      postHost({ type: 'switchScale', scaleMode: 'fit' });
    });
  }
  if (overflowCloseBtn) {
    overflowCloseBtn.addEventListener('click', () => {
      overflowToastDismissed = true;
      if (overflowToast) overflowToast.classList.remove('show');
    });
  }

  let scaleIdrTimer = 0;

  function applyScaleMode(mode) {
    const next = mode || 'original';
    const changed = next !== scaleMode;
    scaleMode = next;
    if (scaleMode === 'original') overflowToastDismissed = false;
    stage.classList.remove('stretch', 'original');
    if (scaleMode === 'stretch') stage.classList.add('stretch');
    else if (scaleMode === 'original') stage.classList.add('original');
    layoutCanvas();
    // 切换缩放模式时立即重绘无损补丁层，并请求一帧关键帧让底层视频画布无缝切换物理网格（零黑屏闪烁）。
    if (changed && hasFirstFrame) {
      if (patchVisible) schedulePatchRender();
      if (scaleIdrTimer) clearTimeout(scaleIdrTimer);
      scaleIdrTimer = setTimeout(() => {
        scaleIdrTimer = 0;
        sendControl({ t: 'idr' });
      }, 120);
    }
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
          try { stage.focus(); } catch {}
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
          const nextW = m.width || videoW;
          const nextH = m.height || videoH;
          if (nextW !== videoW || nextH !== videoH) {
            clearPatchOverlay(currentPatchSeq + 1);
          }
          videoW = nextW;
          videoH = nextH;
          layoutCanvas();
        } else if (m.type === 'decoderInfo') {
          postHost({ type: 'decoderInfo', hw: !!m.hw, fps: m.fps || 0, decMs: m.decMs || 0, codec: m.codec || '', isHevc: !!m.isHevc, renderer: m.renderer || '' });
        } else if (m.type === 'decoderLog') {
          postHost({ type: 'decoderLog', message: m.message || '' });
        } else if (m.type === 'fallbackH264') {
          postHost({ type: 'fallbackH264', reason: m.reason || '' });
        } else if (m.type === 'wsError') {
          postHost({ type: 'error', message: '回环 WebSocket 连接失败（播放器与本地桥断开）' });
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
        const kind = msg.type || msg.t;
        if (kind === 'patch') {
          applyPatchTile(msg);
          return;
        }
        if (kind === 'patch_clear') {
          clearPatchOverlay(msg.seq | 0);
          return;
        }
        if (kind === 'patch_erase') {
          erasePatchRects(msg);
          return;
        }
        if (kind === 'cur' && msg.b64) {
          remoteCursorState.w = msg.w > 0 ? msg.w : 32;
          remoteCursorState.h = msg.h > 0 ? msg.h : 32;
          remoteCursorState.hx = Math.max(0, msg.hx | 0);
          remoteCursorState.hy = Math.max(0, msg.hy | 0);
          if (remoteCursorEl) {
            remoteCursorEl.src = `data:image/png;base64,${msg.b64}`;
            remoteCursorState.hasShape = true;
            renderRemoteCursor();
          }
          // Mac 桌面模式下保持原生光标形状同步；Windows 游戏模式则由 #remote-cursor 在隐藏本地指针时合成显示。
          if (ctrlToCmd && !viewOnly) {
            canvas.style.cursor = `url("data:image/png;base64,${msg.b64}") ${remoteCursorState.hx} ${remoteCursorState.hy}, default`;
          }
          return;
        }
        if (kind === 'cur_pos') {
          if (typeof msg.x === 'number') remoteCursorState.x = Math.max(0, Math.min(1, msg.x));
          if (typeof msg.y === 'number') remoteCursorState.y = Math.max(0, Math.min(1, msg.y));
          if (typeof msg.v === 'boolean') remoteCursorState.v = msg.v;
          renderRemoteCursor();
          return;
        }
        if (kind === 'start') {
          currentPatchSeq = 0;
          clearPatchOverlay(0);
          viewOnly = !!msg.viewOnly;
          physicalOriginal = !!msg.physicalOriginal;
          if (typeof msg.nativeKeyboard === 'boolean') nativeKeyboard = msg.nativeKeyboard;
          if (typeof msg.ctrlToCmd === 'boolean') ctrlToCmd = msg.ctrlToCmd;
          updateCursorVisibility();
          applyScaleMode(msg.scaleMode);
          startWorker(msg.wsUrl, msg.expectedWidth || 0, msg.expectedHeight || 0);
        } else if (msg.type === 'nativeKeyboard') {
          nativeKeyboard = !!msg.enabled;
        } else if (msg.type === 'ctrlToCmd') {
          releaseAllModifiers();
          ctrlToCmd = !!msg.enabled;
        } else if (msg.type === 'gameMouse') {
          gameMouseMode = !!msg.enabled;
          pendingMove = null;
          if (moveTimer) { clearTimeout(moveTimer); moveTimer = 0; }
          if (gameMouseMode) releaseAllModifiers();
          canvas.style.cursor = gameMouseMode ? 'none' : 'default';
          renderRemoteCursor();
        } else if (msg.type === 'shortcut' && !viewOnly && msg.code) {
          const mods = msg.mods | 0;
          sendControl({ t: 'key', a: 'down', code: msg.code, key: msg.key || '', mods });
          setTimeout(() => sendControl({ t: 'key', a: 'up', code: msg.code, key: msg.key || '', mods }), 45);
        } else if (msg.type === 'expectedSize') {
          if (msg.width > 0 && msg.height > 0) {
            if (msg.width !== videoW || msg.height !== videoH) {
              clearPatchOverlay(currentPatchSeq + 1);
              videoW = msg.width;
              videoH = msg.height;
              layoutCanvas();
            }
            if (worker) {
              worker.postMessage({ type: 'expectedSize', width: msg.width, height: msg.height });
            }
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
          currentPatchSeq = 0;
          clearPatchOverlay(0);
          updateCursorVisibility();
          worker.postMessage({ type: 'stop' });
        }
      } catch {}
    });
  }

  (async () => {
    let supportsHevc = false;
    const hevcProbe = [];
    try {
      if (typeof VideoDecoder !== 'undefined') {
        const probes = [
          { codec: 'hev1.1.6.L150.90', codedWidth: 1920, codedHeight: 1200, hardwareAcceleration: 'prefer-hardware', optimizeForLatency: true },
          { codec: 'hev1.1.6.L150.90', hardwareAcceleration: 'prefer-hardware', optimizeForLatency: true },
          { codec: 'hvc1.1.6.L150.90', hardwareAcceleration: 'prefer-hardware', optimizeForLatency: true },
          { codec: 'hev1.1.6.L120.90', hardwareAcceleration: 'prefer-hardware', optimizeForLatency: true },
          { codec: 'hev1.1.6.L150.90', hardwareAcceleration: 'no-preference', optimizeForLatency: true },
        ];
        for (const cfg of probes) {
          try {
            const res = await VideoDecoder.isConfigSupported(cfg);
            const ok = !!(res && res.supported);
            hevcProbe.push(`${cfg.codec}/${cfg.hardwareAcceleration}=${ok}`);
            if (ok && cfg.hardwareAcceleration === 'prefer-hardware') {
              supportsHevc = true;
              break;
            }
          } catch {
            hevcProbe.push(`${cfg.codec}/${cfg.hardwareAcceleration}=err`);
          }
        }
      } else {
        hevcProbe.push('VideoDecoder=undefined');
      }
    } catch {}
    const dpr = Math.min(window.devicePixelRatio || 1, 2);
    const initPhysW = Math.max(0, Math.round(stage.clientWidth * dpr));
    const initPhysH = Math.max(0, Math.round(stage.clientHeight * dpr));
    postHost({ type: 'ready', supportsHevc, hevcProbe: hevcProbe.join(', '), viewportW: initPhysW, viewportH: initPhysH });
  })();
})();
