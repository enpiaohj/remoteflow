(() => {
  const stage = document.getElementById('stage');
  const viewportBox = document.getElementById('viewport-box');
  let canvas = document.getElementById('screen');
  const patchOverlay = document.getElementById('patch-overlay');
  let activeWsUrl = '';
  let prefer2dVideo = false;
  let rendererFallbackTriggered = false;
  const remoteCursorEl = document.getElementById('remote-cursor');
  const FALLBACK_GAME_CURSOR_SRC = 'data:image/svg+xml;utf8,' + encodeURIComponent(
    '<svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24">'
    + '<path d="M2 2 L2 19 L7 14.5 L10.5 22 L13.2 20.8 L9.8 13.5 L16.5 13.5 Z" fill="#ffffff" stroke="#000000" stroke-width="1.6" stroke-linejoin="round"/>'
    + '</svg>');
  let remoteCursorState = { hasShape: false, w: 24, h: 24, hx: 2, hy: 2, x: 0.5, y: 0.5, v: false };
  const cssCursorCache = new Map();
  let cssCursorApplySeq = 0;

  // 统一桌面 CSS 光标渲染：
  // 1) 兼容 MacStream 与 WinStream 非游戏桌面模式，悬停输入框/链接/窗口边框实时呈现远端真实指针；
  // 2) Chromium / WebView2 要求 CSS cursor 位图 <= 32x32 且热点 0<=hx<w, 0<=hy<h，
  //    对 Windows 150%/200% DPI 发来的 48x48/64x64 高分光标自动同比缩放到 32x32 逻辑像素并缓存，彻底消除巨型模糊指针或热点偏移。
  function applyRemoteCssCursor(b64, rawHx, rawHy, rawW, rawH) {
    if (!b64 || viewOnly || gameMouseMode) return;
    const mySeq = ++cssCursorApplySeq;
    const w = (rawW | 0) > 0 ? (rawW | 0) : 0;
    const h = (rawH | 0) > 0 ? (rawH | 0) : 0;
    const hx0 = Math.max(0, rawHx | 0);
    const hy0 = Math.max(0, rawHy | 0);
    const cacheKey = `${w}x${h}:${hx0},${hy0}:${b64.length}:${b64.slice(0, 24)}:${b64.slice(-16)}`;
    const cached = cssCursorCache.get(cacheKey);
    if (cached) {
      canvas.style.cursor = cached;
      return;
    }

    if (w > 0 && h > 0 && w <= 32 && h <= 32) {
      const chx = Math.min(w - 1, hx0);
      const chy = Math.min(h - 1, hy0);
      const val = `url("data:image/png;base64,${b64}") ${chx} ${chy}, default`;
      if (cssCursorCache.size > 32) cssCursorCache.clear();
      cssCursorCache.set(cacheKey, val);
      canvas.style.cursor = val;
      return;
    }

    const img = new Image();
    img.onload = () => {
      if (mySeq !== cssCursorApplySeq || viewOnly || gameMouseMode) return;
      const iw = img.naturalWidth || w || 32;
      const ih = img.naturalHeight || h || 32;
      if (iw <= 0 || ih <= 0) return;
      let val;
      if (iw <= 32 && ih <= 32) {
        const chx = Math.min(iw - 1, hx0);
        const chy = Math.min(ih - 1, hy0);
        val = `url("data:image/png;base64,${b64}") ${chx} ${chy}, default`;
      } else {
        const scale = Math.min(1, 32 / Math.max(iw, ih));
        const dw = Math.max(8, Math.min(32, Math.round(iw * scale)));
        const dh = Math.max(8, Math.min(32, Math.round(ih * scale)));
        const c = document.createElement('canvas');
        c.width = dw;
        c.height = dh;
        const cctx = c.getContext('2d');
        if (!cctx) return;
        cctx.imageSmoothingEnabled = true;
        cctx.imageSmoothingQuality = 'high';
        cctx.drawImage(img, 0, 0, dw, dh);
        const chx = Math.max(0, Math.min(dw - 1, Math.round(hx0 * dw / iw)));
        const chy = Math.max(0, Math.min(dh - 1, Math.round(hy0 * dh / ih)));
        val = `url("${c.toDataURL('image/png')}") ${chx} ${chy}, default`;
      }
      if (cssCursorCache.size > 32) cssCursorCache.clear();
      cssCursorCache.set(cacheKey, val);
      canvas.style.cursor = val;
    };
    img.src = `data:image/png;base64,${b64}`;
  }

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
  let patchGlEventsBound = false;
  let patchGlContextLost = false;
  let patchCtxFallback = null;
  let currentDecoderMode = 'auto';
  let patchRafPending = false;
  let patchDirty = false;
  let patchFullUploadNeeded = true;
  let patchTexW = 0;
  let patchTexH = 0;
  const patchDirtyTiles = [];
  let patchSrcW = 0;
  let patchSrcH = 0;
  let lastPhysW = 0;
  let lastPhysH = 0;

  function initPatchRenderer() {
    if (!patchOverlay) return;
    if (!patchGlEventsBound) {
      patchGlEventsBound = true;
      patchOverlay.addEventListener('webglcontextlost', (ev) => {
        if (ev && typeof ev.preventDefault === 'function') ev.preventDefault();
        patchGlContextLost = true;
        patchFullUploadNeeded = true;
      }, false);
      patchOverlay.addEventListener('webglcontextrestored', () => {
        patchGlContextLost = false;
        patchFullUploadNeeded = true;
        patchTexW = 0;
        patchTexH = 0;
        initPatchRenderer();
        if (patchVisible && patchSrcW > 0 && patchSrcH > 0) {
          patchDirty = true;
          schedulePatchRender();
        }
      }, false);
    }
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
        // 使用顶向下 UV 坐标 + UNPACK_FLIP_Y_WEBGL=false，支持 256×256 脏瓦片零全屏拷贝 texSubImage2D 增量直传（带宽降 50×）。
        const vsSrc = `#version 300 es
          const vec2 pos[4] = vec2[4](vec2(-1.0,-1.0), vec2(1.0,-1.0), vec2(-1.0,1.0), vec2(1.0,1.0));
          const vec2 uv[4]  = vec2[4](vec2(0.0,1.0),   vec2(1.0,1.0),  vec2(0.0,0.0),  vec2(1.0,0.0));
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
            // 对外边界做 6px 紧凑羽化并跳过 CAS 锐化（既消除 1px 拼接边又绝不柔化邻近文字）。
            vec2 s1 = uSrcTexelSize * 2.0;
            vec2 s2 = uSrcTexelSize * 4.0;
            vec2 s3 = uSrcTexelSize * 6.0;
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
          gl.pixelStorei(gl.UNPACK_FLIP_Y_WEBGL, false);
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
    if (!patchOverlay || patchGlContextLost || !patchVisible || patchSrcW <= 0 || patchSrcH <= 0) return;
    if (patchGl && patchGlTex && !patchGl.isContextLost()) {
      // 1:1 原生像素对齐时保持原始尺寸且锐化归零（逐位无损 RGB 直出）；
      // 非 1:1（无论缩小还是放大，如 1920×1080 放大到 2291×1289）均直接在物理输出像素网格上单次采样 + CAS 锐化，
      // 彻底避免浏览器二次 CSS 双线性拉伸发糊。
      const isNative = lastPhysW > 0 && lastPhysH > 0
        && Math.abs(lastPhysW - patchSrcW) <= 1 && Math.abs(lastPhysH - patchSrcH) <= 1;
      const usePhysGrid = lastPhysW > 0 && lastPhysH > 0 && !isNative;
      const outW = usePhysGrid ? lastPhysW : patchSrcW;
      const outH = usePhysGrid ? lastPhysH : patchSrcH;
      if (patchOverlay.width !== outW || patchOverlay.height !== outH) {
        patchOverlay.width = outW;
        patchOverlay.height = outH;
      }
      patchGl.viewport(0, 0, outW, outH);
      if (patchDirty) {
        patchDirty = false;
        patchGl.bindTexture(patchGl.TEXTURE_2D, patchGlTex);
        if (patchFullUploadNeeded || patchTexW !== patchSrcW || patchTexH !== patchSrcH) {
          patchFullUploadNeeded = false;
          patchTexW = patchSrcW;
          patchTexH = patchSrcH;
          patchGl.texImage2D(patchGl.TEXTURE_2D, 0, patchGl.RGBA, patchGl.RGBA, patchGl.UNSIGNED_BYTE, patchSourceCanvas);
          while (patchDirtyTiles.length > 0) {
            const t = patchDirtyTiles.shift();
            if (t.bmp) { try { t.bmp.close(); } catch {} }
          }
        } else if (patchDirtyTiles.length > 0) {
          // 仅增量上传真正变化的 256×256 脏瓦片（~256KB 而非整屏 13MB），消除 WebView2 主线程纹理拷贝卡顿！
          while (patchDirtyTiles.length > 0) {
            const t = patchDirtyTiles.shift();
            if (t.bmp) {
              patchGl.texSubImage2D(patchGl.TEXTURE_2D, 0, t.x, t.y, patchGl.RGBA, patchGl.UNSIGNED_BYTE, t.bmp);
              try { t.bmp.close(); } catch {}
            }
          }
        }
      }
      patchGl.uniform2f(patchGlTexelLoc, 1.0 / Math.max(1, outW), 1.0 / Math.max(1, outH));
      if (patchGlSrcTexelLoc) {
        patchGl.uniform2f(patchGlSrcTexelLoc, 1.0 / Math.max(1, patchSrcW), 1.0 / Math.max(1, patchSrcH));
      }
      // 锐化强度与视频主画布（decoder-worker.js 0.32）严格对齐，避免静屏补丁上屏时整屏锐度跳变产生“刷两次”观感。
      patchGl.uniform1f(patchGlSharpLoc, isNative ? 0.0 : 0.32);
      patchGl.clearColor(0, 0, 0, 0);
      patchGl.clear(patchGl.COLOR_BUFFER_BIT);
      patchGl.drawArrays(patchGl.TRIANGLE_STRIP, 0, 4);
      // 必须等新纹理上传并完成 WebGL2 绘制后再亮起不透明度，杜绝切换瞬间的 1 帧旧画面闪现（刷屏感）。
      if (patchOverlay.style.visibility !== 'visible') {
        patchOverlay.style.visibility = 'visible';
      }
      if (patchOverlay.style.opacity !== '1') {
        patchOverlay.style.opacity = '1';
      }
    } else if (patchCtxFallback) {
      if (patchOverlay.width !== patchSrcW || patchOverlay.height !== patchSrcH) {
        patchOverlay.width = patchSrcW;
        patchOverlay.height = patchSrcH;
      }
      patchCtxFallback.clearRect(0, 0, patchSrcW, patchSrcH);
      patchCtxFallback.drawImage(patchSourceCanvas, 0, 0);
      patchDirty = false;
      if (patchOverlay.style.visibility !== 'visible') {
        patchOverlay.style.visibility = 'visible';
      }
      if (patchOverlay.style.opacity !== '1') {
        patchOverlay.style.opacity = '1';
      }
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
  // 缓存写入与显示激活解耦：
  // • canvasWipeSeq 仅在明确 wipe:true（全量重置/分辨率变化/重启会话）时推进，严格丢弃擦除前的旧瓦片；
  // • supersededPatchSeq 记录软隐藏/实时视频帧的显示分界线：被其超越的有序控制流瓦片仍静默落盘到离屏
  //   patchSourceCanvas 以维持与服务端 prevHashes 100% 强一致，但不触发 patchOverlay 显现（零残片且零回闪）！
  let canvasWipeSeq = 0;
  let supersededPatchSeq = 0;
  let patchVisible = false;
  let patchHasCache = false;
  let lastLoggedPatchSeq = -1;
  let patchTilesInSeq = 0;
  let patchBatchSeq = 0;
  let patchBatchDecoded = 0;
  let patchBatchExpected = 0;
  let patchBatchHasMore = false;
  let patchBatchFlushTimer = 0;

  function cancelPatchBatchTimer() {
    if (patchBatchFlushTimer) {
      clearTimeout(patchBatchFlushTimer);
      patchBatchFlushTimer = 0;
    }
  }

  function flushPatchBatchAtomically() {
    cancelPatchBatchTimer();
    if (!patchOverlay || !patchDirty) return;
    // 关键防抖修复（多波软隐藏旧缓存回闪根因）：
    // 若无损图层当前处于运动后隐藏态（!patchVisible）且本波仍有后续脏块未送达（patchBatchHasMore=true），
    // 绝不可提前把 opacity 翻为 1（否则 patchSourceCanvas 里尚未被下一波覆盖的区域会闪回运动前的旧画面，产生“刷的都抖动了”回闪感）！
    // 等最后一波（hasMore=false）收齐后再原子上传并同帧显现。
    if (!patchVisible && patchBatchHasMore) return;
    patchVisible = true;
    // 不提前翻 opacity='1'，交由 renderPatchOverlay 在完成 texImage2D/texSubImage2D + drawArrays 后同帧原子显现。
    schedulePatchRender();
  }

  function clearPatchOverlay(minSeq, wipeCache = true) {
    cancelPatchBatchTimer();
    const targetSeq = minSeq | 0;
    currentPatchSeq = Math.max(currentPatchSeq + 1, targetSeq);
    supersededPatchSeq = Math.max(supersededPatchSeq, currentPatchSeq - 1);
    patchBatchSeq = 0;
    patchBatchDecoded = 0;
    patchBatchExpected = 0;
    patchBatchHasMore = false;
    patchVisible = false;
    if (patchOverlay) {
      patchOverlay.style.opacity = '0';
      patchOverlay.style.visibility = 'hidden';
    }
    if (!wipeCache) {
      // 软隐藏：保留客户端 4:4:4 瓦片画布缓存，静屏后服务端只需发 1~5 块真正变化的脏块（省 95% 流量、零全屏扫刷）！
      return;
    }
    canvasWipeSeq = Math.max(canvasWipeSeq, currentPatchSeq);
    patchHasCache = false;
    patchDirty = false;
    patchFullUploadNeeded = true;
    while (patchDirtyTiles.length > 0) {
      const t = patchDirtyTiles.shift();
      if (t.bmp) { try { t.bmp.close(); } catch {} }
    }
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

  // 当静态桌面收到新实时视频帧（如右键弹出菜单）时，0ms 软隐藏旧静态补丁层露出最新画面；
  // 保留 patchSourceCanvas 瓦片缓存且不丢弃可靠控制流中正在异步解码的瓦片，确保离屏缓存与服务端 100% 同步。
  function hidePatchOverlayForLiveVideo() {
    cancelPatchBatchTimer();
    if (!patchVisible) return;
    supersededPatchSeq = Math.max(supersededPatchSeq, currentPatchSeq);
    patchBatchSeq = 0;
    patchBatchDecoded = 0;
    patchBatchExpected = 0;
    patchBatchHasMore = false;
    patchVisible = false;
    if (patchOverlay) {
      patchOverlay.style.opacity = '0';
      patchOverlay.style.visibility = 'hidden';
    }
  }

  function showCachedPatchOverlay(seq) {
    if (!patchOverlay || !patchHasCache) return;
    if (seq < canvasWipeSeq || seq < currentPatchSeq || seq <= supersededPatchSeq) return;
    if (seq > currentPatchSeq) currentPatchSeq = seq;
    patchVisible = true;
    if (patchDirty) {
      schedulePatchRender();
    } else {
      patchOverlay.style.visibility = 'visible';
      patchOverlay.style.opacity = '1';
    }
  }

  function erasePatchRects(msg) {
    if (!patchOverlay || !patchSourceCtx || !Array.isArray(msg.rects)) return;
    const seq = msg.seq | 0;
    if (seq < canvasWipeSeq) return;
    for (const r of msg.rects) {
      if (Array.isArray(r) && r.length >= 4) {
        patchSourceCtx.clearRect(r[0] | 0, r[1] | 0, r[2] | 0, r[3] | 0);
      }
    }
    while (patchDirtyTiles.length > 0) {
      const t = patchDirtyTiles.shift();
      if (t.bmp) { try { t.bmp.close(); } catch {} }
    }
    patchDirty = true;
    patchFullUploadNeeded = true;
    if (patchVisible && seq > supersededPatchSeq) schedulePatchRender();
  }

  function applyPatchTile(msg) {
    if (!patchOverlay || !patchSourceCtx || !msg.d) return;
    const seq = msg.seq | 0;
    if (seq < canvasWipeSeq) return;
    const fw = msg.fw | 0;
    const fh = msg.fh | 0;
    const x = msg.x | 0;
    const y = msg.y | 0;
    const w = msg.w | 0;
    const h = msg.h | 0;
    const expectedCount = (msg.n | 0) > 0 ? (msg.n | 0) : 0;
    const batchHasMore = !!msg.m;
    if (fw <= 0 || fh <= 0 || w <= 0 || h <= 0) return;

    const binStr = atob(msg.d);
    const bytes = new Uint8Array(binStr.length);
    for (let i = 0; i < binStr.length; i++) bytes[i] = binStr.charCodeAt(i);
    const blob = new Blob([bytes], { type: 'image/png' });
    const decodeBmp = () => createImageBitmap(blob, { colorSpaceConversion: 'none' }).catch(() => createImageBitmap(blob));
    decodeBmp().then((bmp) => {
      if (seq < canvasWipeSeq) {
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
        patchFullUploadNeeded = true;
      }
      patchSourceCtx.drawImage(bmp, x, y, w, h);
      if (patchGl && !patchFullUploadNeeded && patchTexW === fw && patchTexH === fh && patchDirtyTiles.length < 32) {
        patchDirtyTiles.push({ x, y, bmp });
      } else {
        bmp.close();
        patchFullUploadNeeded = true;
        while (patchDirtyTiles.length > 0) {
          const old = patchDirtyTiles.shift();
          if (old.bmp) { try { old.bmp.close(); } catch {} }
        }
      }
      patchHasCache = true;
      patchDirty = true;
      // 若本波已被新视频帧或 patch_clear(wipe:false) 超越：仅静默更新离屏画布缓存保持与服务端一致，绝不翻开补丁层！
      if (seq <= supersededPatchSeq || seq < currentPatchSeq) {
        return;
      }
      if (seq !== lastLoggedPatchSeq) {
        lastLoggedPatchSeq = seq;
        patchTilesInSeq = 1;
        postHost({ type: 'decoderLog', message: `无损补丁已绘制：seq=${seq} ${fw}x${fh} tile=${x},${y} ${w}x${h}${expectedCount > 0 ? ` n=${expectedCount}` : ''}` });
      } else {
        patchTilesInSeq++;
      }

      // 原子批次提交：攒齐本波全量瓦片（或最多 32ms 兜底）后仅做 1 次全屏 WebGL2 texImage2D 上传并整批显现，
      // 彻底消除“每块瓦片各传一次 8MB 纹理导致 1G 内网掉帧 + 桌面从上到下逐波刷两次”！
      if (seq !== patchBatchSeq) {
        patchBatchSeq = seq;
        patchBatchDecoded = 1;
        patchBatchExpected = expectedCount;
        patchBatchHasMore = batchHasMore;
      } else {
        patchBatchDecoded++;
        if (expectedCount > patchBatchExpected) patchBatchExpected = expectedCount;
        if (batchHasMore) patchBatchHasMore = true;
      }

      if (patchBatchExpected > 0 && patchBatchDecoded >= patchBatchExpected) {
        flushPatchBatchAtomically();
      } else if (!patchBatchFlushTimer) {
        patchBatchFlushTimer = setTimeout(flushPatchBatchAtomically, 45);
      }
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
  let lastUserInteractionMs = 0;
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
    const stageRect = stage.getBoundingClientRect();
    const sw = Math.max(1, stageRect.width || stage.clientWidth);
    const sh = Math.max(1, stageRect.height || stage.clientHeight);
    const stageDpr = physicalOriginal ? window.devicePixelRatio || 1 : Math.min(window.devicePixelRatio || 1, 2);
    let cssW = sw, cssH = sh;
    let isRealOverflow = false;
    if (scaleMode === 'original' && videoW > 0 && videoH > 0) {
      // 高速画面 1:1：一个视频像素严格对应一个本机物理像素（而非 CSS 像素）。
      const scale = physicalOriginal ? window.devicePixelRatio || 1 : 1;
      cssW = videoW / scale;
      cssH = videoH / scale;
      // 仅当远端画面真正超出容器 > 2px 逻辑像素时才允许出现滚动条；
      // 彻底免疫 125%/150% DPI 亚像素小数（如 2560/1.5=1706.67 vs 1706）或 1~2px 偶像素对齐差误触 17px 滚动条！
      isRealOverflow = (cssW > sw + 2) || (cssH > sh + 2);
      stage.style.overflow = isRealOverflow ? 'auto' : 'hidden';
      stage.style.alignItems = isRealOverflow ? 'flex-start' : 'center';
      stage.style.justifyContent = isRealOverflow ? 'flex-start' : 'center';
    } else {
      stage.style.overflow = 'hidden';
      stage.style.alignItems = 'center';
      stage.style.justifyContent = 'center';
      if (scaleMode !== 'stretch' && videoW > 0 && videoH > 0) {
        const videoAspect = videoW / videoH;
        const boxAspect = sw / sh;
        if (boxAspect > videoAspect) {
          cssH = sh;
          cssW = Math.max(1, Math.round(sh * videoAspect));
        } else {
          cssW = sw;
          cssH = Math.max(1, Math.round(sw / videoAspect));
        }
        // 像素级对齐：若 fit 计算出的物理尺寸与源视频仅差 <= 2px（如 125% DPI 下 2558×1288 vs 2559×1289），
        // 精确吸附到 videoW / dpr × videoH / dpr，消除亚像素双线性重采样导致的字体发虚！
        if (Math.abs(cssW * stageDpr - videoW) <= 2 && Math.abs(cssH * stageDpr - videoH) <= 2) {
          cssW = videoW / stageDpr;
          cssH = videoH / stageDpr;
        }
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

    const isOverflow = scaleMode === 'original' && hasFirstFrame && isRealOverflow;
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

  function bindCanvasEvents(targetCanvas) {
    targetCanvas.addEventListener('pointermove', (e) => {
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

    targetCanvas.addEventListener('pointerdown', (e) => {
      stage.focus();
      postHost({ type: 'focus', focused: true });
      if (viewOnly || gameMouseMode) return;
      e.preventDefault();
      try { targetCanvas.setPointerCapture(e.pointerId); } catch {}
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
      lastUserInteractionMs = now;
      if (e.button === 2) {
        // 右键按下时 0ms 隐藏静态无损补丁层，避免桌面右键菜单被已绘制的静态壁纸补丁短时遮挡。
        hidePatchOverlayForLiveVideo();
      }
      // down 报文已携带精确坐标 (nx, ny)，Mac 侧会在同一 inputQueue 原子对齐光标再点击；
      // 不再额外并发一条走 UDP 的 move，避免 UDP move 与 TCP down 乱序干扰 macOS 桌面右键菜单弹出。
      sendControl({ t: 'mouse', a: 'down', x: nx, y: ny, b: e.button, clicks: clickCount, mods });
    });

    targetCanvas.addEventListener('pointerup', (e) => {
      if (viewOnly || gameMouseMode) return;
      e.preventDefault();
      try { if (targetCanvas.hasPointerCapture(e.pointerId)) targetCanvas.releasePointerCapture(e.pointerId); } catch {}
      const upClicks = activeButtonClicks.get(e.button) || 1;
      activeButtonClicks.delete(e.button);
      const { nx, ny } = mapClientToNorm(e.clientX, e.clientY);
      lastUserInteractionMs = performance.now();
      sendControl({ t: 'mouse', a: 'up', x: nx, y: ny, b: e.button, clicks: upClicks, mods: getModifiers(e) });
    });

    targetCanvas.addEventListener('contextmenu', (e) => e.preventDefault());

    targetCanvas.addEventListener('wheel', (e) => {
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
      lastUserInteractionMs = performance.now();
      sendControl({ t: 'wheel', x: nx, y: ny, dx, dy });
    }, { passive: false });
  }
  bindCanvasEvents(canvas);

  const imeReleaseTimers = new Map();
  const textSwallowedCodes = new Set();

  function flushPendingImeReleases() {
    for (const [code, entry] of imeReleaseTimers.entries()) {
      clearTimeout(entry.timer);
      imeReleaseTimers.delete(code);
      sendControl({ t: 'key', a: 'up', code, key: '', mods: entry.mods });
    }
  }

  function hasNonAscii(s) {
    return typeof s === 'string' && /[^\x00-\x7F]/.test(s);
  }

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
    // 仅在真正处于输入法候选组合（composing / isComposing）时让步；
    // Windows 中文输入法常把普通符号键（如 / , . ; ' [ ]）标为 keyCode===229，绝不能因此丢弃或延迟发送！
    if (composing || e.isComposing) return;
    e.preventDefault();
    const mapped = mapKeyCode(e.code);
    if (!modifierCodes.has(e.code) && !modifierCodes.has(mapped)) {
      // 自愈：若此前中文输入法吞掉了 Shift/Ctrl/Alt 的 keyup，下一次按键前立刻补发抬起，防止卡键导致符号失效。
      reconcileModifiersFromEvent(e);
    }
    // 按下粘贴快捷键（Ctrl+V / Cmd+V）瞬间立即催促宿主推送本机最新剪贴板，消除轮询延迟。
    if ((e.ctrlKey || e.metaKey) && !e.altKey && e.code === 'KeyV') {
      postHost({ type: 'syncClipboardNow' });
    }
    // 中文标点与已上屏非 ASCII 字符（如 ，。！？；：“”‘’（）【】、《》￥……——）：
    // 无论 e.code 是否为空，只要 e.key 是真实非 ASCII 字符就直走 Unicode 文本通道。
    if (!e.ctrlKey && !e.altKey && !e.metaKey
        && e.key && e.key !== 'Process' && e.key !== 'Dead' && e.key !== 'Unidentified'
        && (hasNonAscii(e.key) || !mapped || mapped === 'Unidentified')) {
      if (mapped && mapped !== 'Unidentified') textSwallowedCodes.add(mapped);
      lastUserInteractionMs = performance.now();
      sendImeTextDeduped(e.key);
      return;
    }
    if (!mapped || mapped === 'Unidentified') return;
    const isMod = modifierCodes.has(e.code) || modifierCodes.has(mapped);
    if (isMod) {
      // 忽略 Windows 长按修饰键产生的重复 keydown（真实苹果键盘长按 Shift/Cmd 绝不会重复发出 flagsChanged，避免干扰 Mac 百度输入法）
      if (e.repeat) return;
      pressedModifierCodes.add(mapped);
    }
    lastUserInteractionMs = performance.now();
    const snapMods = getModifiers(e);
    // 立即按真实硬件时序发送（绝不做异步延迟，防止 Shift+标点 快速松手时 Shift up 反超 Slash down 导致 ？/? 失效）。
    sendControl({ t: 'key', a: 'down', code: mapped, key: e.key, mods: snapMods });

    // 若本机中文输入法拦截了标点/符号键（keyCode===229）且吞掉随后的 keyup，55ms 后携带原始 mods 自动补发 keyup；
    // 若期间用户先松开 Shift 等修饰键，会在修饰键 up 之前立即先行 flush，严格保证 Shift down → / down → / up → Shift up 顺序！
    if (e.keyCode === 229 && !modifierCodes.has(mapped)) {
      const prev = imeReleaseTimers.get(mapped);
      if (prev) clearTimeout(prev.timer);
      const timer = setTimeout(() => {
        imeReleaseTimers.delete(mapped);
        sendControl({ t: 'key', a: 'up', code: mapped, key: '', mods: snapMods });
      }, 55);
      imeReleaseTimers.set(mapped, { timer, mods: snapMods });
    }
  });

  window.addEventListener('keyup', (e) => {
    if (viewOnly || gameMouseMode || nativeKeyboard) return;
    if (composing || e.isComposing) return;
    e.preventDefault();
    const mapped = mapKeyCode(e.code);
    if (!mapped || mapped === 'Unidentified') return;
    if (textSwallowedCodes.delete(mapped)) return;
    // 若松开的是修饰键（如 Shift），先冲刷所有待补发抬起的标点键（确保 Slash up 严格早于 Shift up）！
    if (modifierCodes.has(e.code) || modifierCodes.has(mapped)) {
      flushPendingImeReleases();
    } else {
      const pendingRel = imeReleaseTimers.get(mapped);
      if (pendingRel) {
        clearTimeout(pendingRel.timer);
        imeReleaseTimers.delete(mapped);
      }
    }
    pressedModifierCodes.delete(mapped);
    pressedModifierCodes.delete(e.code);
    sendControl({ t: 'key', a: 'up', code: mapped, key: e.key, mods: getModifiers(e) });
  });

  // 窗口失焦或标签切走时强制释放所有修饰键（避免 Windows Ctrl+Tab / Alt+Tab / 切窗导致 Mac 端 Command 卡死变 ⌘+单击）。
  window.addEventListener('blur', () => {
    flushPendingImeReleases();
    postHost({ type: 'focus', focused: false });
    releaseAllModifiers();
  });
  stage.addEventListener('focus', () => {
    postHost({ type: 'focus', focused: true });
  });
  document.addEventListener('visibilitychange', () => {
    if (document.hidden) {
      flushPendingImeReleases();
      postHost({ type: 'focus', focused: false });
      releaseAllModifiers();
    } else if (worker && hasFirstFrame) {
      worker.postMessage({ type: 'redraw' });
    }
  });

  let lastImeTextSent = '';
  let lastImeTextMs = 0;

  function sendImeTextDeduped(text) {
    if (!text || viewOnly || gameMouseMode || nativeKeyboard) return;
    const now = performance.now();
    if (text === lastImeTextSent && now - lastImeTextMs < 40) return;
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
    if (e.data) sendImeTextDeduped(e.data);
  });
  window.addEventListener('beforeinput', (e) => {
    if (viewOnly || gameMouseMode || nativeKeyboard) return;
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

  function recreateCanvasFor2dFallback() {
    const fresh = document.createElement('canvas');
    fresh.id = 'screen';
    fresh.width = canvas.width || 1440;
    fresh.height = canvas.height || 900;
    fresh.style.width = canvas.style.width;
    fresh.style.height = canvas.style.height;
    fresh.style.cursor = canvas.style.cursor;
    canvas.replaceWith(fresh);
    canvas = fresh;
    bindCanvasEvents(canvas);
  }

  function startWorker(wsUrl, expectedWidth, expectedHeight) {
    if (wsUrl) activeWsUrl = wsUrl;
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
        } else if (m.type === 'frameWake') {
          // 仅在近期有键鼠操作（1.2s 内）时才因静屏唤醒秒隐补丁层；后台菜单栏时钟跳动不误清静态 4:4:4 无损文字层。
          if ((performance.now() - lastUserInteractionMs) <= 1200) {
            hidePatchOverlayForLiveVideo();
          }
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
          postHost({
            type: 'decoderInfo',
            hw: !!m.hw,
            fps: m.fps || 0,
            decMs: m.decMs || 0,
            displayHz: m.displayHz || 0,
            jitterMs: m.jitterMs || 0,
            pacedDrops: m.pacedDrops || 0,
            codec: m.codec || '',
            isHevc: !!m.isHevc,
            renderer: m.renderer || ''
          });
        } else if (m.type === 'decoderLog') {
          postHost({ type: 'decoderLog', message: m.message || '' });
        } else if (m.type === 'fallbackH264') {
          postHost({ type: 'fallbackH264', reason: m.reason || '' });
        } else if (m.type === 'wsError') {
          postHost({ type: 'error', message: '回环 WebSocket 连接失败（播放器与本地桥断开）' });
        } else if (m.type === 'rendererSlow') {
          if (!rendererFallbackTriggered && activeWsUrl) {
            rendererFallbackTriggered = true;
            prefer2dVideo = true;
            postHost({ type: 'decoderLog', message: `检测到 WebGL2 单帧渲染偏慢（均耗 ${m.avgDrawMs}ms），自动切换至 Canvas2D 直通渲染` });
            try { worker.terminate(); } catch {}
            worker = null;
            wsReady = false;
            recreateCanvasFor2dFallback();
            startWorker(activeWsUrl, videoW, videoH);
            sendControl({ t: 'idr' });
          }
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
      worker.postMessage({ type: 'init', canvas: offscreen, wsUrl, expectedWidth, expectedHeight, decoderMode: currentDecoderMode, prefer2d: prefer2dVideo }, [offscreen]);
      layoutCanvas();
    } else if (wsUrl) {
      wsReady = false;
      worker.postMessage({ type: 'connect', wsUrl, expectedWidth, expectedHeight, decoderMode: currentDecoderMode, prefer2d: prefer2dVideo });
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
          const wipe = msg.wipe === undefined ? true : !!msg.wipe;
          clearPatchOverlay(msg.seq | 0, wipe);
          return;
        }
        if (kind === 'patch_show') {
          showCachedPatchOverlay(msg.seq | 0);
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
          // 桌面模式下（MacStream 与 WinStream 均支持）同步原生硬件光标形状；游戏模式则由 #remote-cursor 合成。
          if (!viewOnly && !gameMouseMode) {
            applyRemoteCssCursor(msg.b64, remoteCursorState.hx, remoteCursorState.hy, msg.w | 0, msg.h | 0);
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
          canvasWipeSeq = 0;
          supersededPatchSeq = 0;
          clearPatchOverlay(0);
          cssCursorApplySeq++;
          remoteCursorState.hasShape = false;
          remoteCursorState.v = false;
          canvas.style.cursor = 'default';
          renderRemoteCursor();
          viewOnly = !!msg.viewOnly;
          physicalOriginal = !!msg.physicalOriginal;
          if (typeof msg.nativeKeyboard === 'boolean') nativeKeyboard = msg.nativeKeyboard;
          if (typeof msg.ctrlToCmd === 'boolean') ctrlToCmd = msg.ctrlToCmd;
          if (typeof msg.decoderMode === 'string') currentDecoderMode = msg.decoderMode;
          updateCursorVisibility();
          applyScaleMode(msg.scaleMode);
          startWorker(msg.wsUrl, msg.expectedWidth || 0, msg.expectedHeight || 0);
        } else if (msg.type === 'decoderMode' && typeof msg.mode === 'string') {
          currentDecoderMode = msg.mode;
          if (worker) worker.postMessage({ type: 'decoderMode', mode: currentDecoderMode });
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
          if (!viewOnly && !gameMouseMode && msg.b64) {
            applyRemoteCssCursor(msg.b64, msg.hx | 0, msg.hy | 0, msg.w | 0, msg.h | 0);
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
          canvasWipeSeq = 0;
          supersededPatchSeq = 0;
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
          { codec: 'hvc1.1.6.L120.90', hardwareAcceleration: 'prefer-hardware', optimizeForLatency: true },
          { codec: 'hev1.1.6.L120.B0', hardwareAcceleration: 'prefer-hardware', optimizeForLatency: true },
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
