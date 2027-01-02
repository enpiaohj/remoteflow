// Web Worker: receives raw binary H.264 / HEVC Annex-B frames from loopback WebSocket,
// renders zero-copy GPU VideoFrames via WebGL2 (D3D11/ANGLE) -> Canvas2D,
// locked to VSync via requestAnimationFrame, and forwards control JSON over the same WebSocket.

let canvas = null;
let gl = null;
let glProgram = null;
let glTex = null;
let glVao = null;
let glTexelSizeLoc = null;
let glSharpnessLoc = null;
let glTexW = 0;
let glTexH = 0;
let lastUniformW = 0;
let lastUniformH = 0;
let lastSharpness = -1;
let ctx2d = null;
let rendererName = '2D';

let decoder = null;
let ws = null;
let waitingForKey = true;
let decodedFrames = 0;
let framesThisWindow = 0;
let lastFpsReportMs = performance.now();
let currentCodec = '';
let lastDetectedKey = '';
let currentIsHevc = false;
let usingHardware = true;
let forceSoftwareMode = false;
let hwErrorCount = 0;
let glContextLost = false;
let glEventsBound = false;
let initializing = false;
let initEpoch = 0;
let pendingInitReq = null;
let pendingKeyframe = null;
let intelMac = false;
let intelSpsAdjusted = null;
let lastIntelFrameUs = 0;
let lastIntelReceiveMs = 0;
let lastIntelGapLogMs = -Infinity;
let intelPeakQueue = 0;
let presentTimer = 0;
let keyRetryTimer = 0;
let keyRetryCount = 0;
const startupDeltas = [];
// 网易 UU 远程同款零队列最新帧优先渲染（Zero-Queue Latest-Frame-Wins on VSync）：
// 仅保留 1 帧待呈槽位，若 VSync 前到达更新的解码帧则立刻丢弃旧未呈现帧直接画最新帧；
// 彻底杜绝多帧 FIFO 缓冲与人工推迟 VSync 带来的操作粘滞、跟手延迟与节奏抖动。
let pendingFrame = null;
let rafPending = false;
let rafId = 0;
let rafWatchdogTimer = 0;
let rafStallCount = 0;
let lastRafProbeMs = 0;
let hevcFallbackSent = false;
let rejectHevc = false;
let expectedW = 0;
let expectedH = 0;
let activeTargetW = 0;
let activeTargetH = 0;
let viewportW = 0;
let viewportH = 0;
let lastVideoW = 0;
let lastVideoH = 0;
let hasUploadedTexture = false;
let lastPresentMs = 0;
let lastDecodeOutputMs = 0;
let framesFedSinceOutput = 0;
let stallLogSent = false;
const frameArrivalMs = new Map();
let decodeMsSum = 0;
let decodeMsCount = 0;

function clearPendingFrame() {
  if (presentTimer) {
    clearTimeout(presentTimer);
    presentTimer = 0;
  }
  if (rafId && typeof self.cancelAnimationFrame === 'function') {
    self.cancelAnimationFrame(rafId);
    rafId = 0;
  }
  rafPending = false;
  if (rafWatchdogTimer) {
    clearTimeout(rafWatchdogTimer);
    rafWatchdogTimer = 0;
  }
  if (pendingFrame) {
    try { pendingFrame.close(); } catch {}
    pendingFrame = null;
  }
}

async function initRenderer(offscreen) {
  canvas = offscreen;

  // 监听 WebGL2 上下文丢失与恢复（显卡驱动 TDR 重置 / 系统休眠唤醒 / 双显卡 MUX 切换）：
  // 防止恢复后永久黑屏，自动重建着色器/纹理并请求远端重发关键帧自愈。
  if (canvas && !glEventsBound && typeof canvas.addEventListener === 'function') {
    glEventsBound = true;
    canvas.addEventListener('webglcontextlost', (ev) => {
      if (ev && typeof ev.preventDefault === 'function') ev.preventDefault();
      glContextLost = true;
      hasUploadedTexture = false;
      glTexW = 0;
      glTexH = 0;
      lastUniformW = 0;
      lastUniformH = 0;
      lastSharpness = -1;
      self.postMessage({ type: 'decoderLog', message: 'WebGL2 渲染上下文丢失（可能发生显卡重置或休眠唤醒），等待自动恢复…' });
    }, false);
    canvas.addEventListener('webglcontextrestored', () => {
      glContextLost = false;
      initWebGlResources();
      self.postMessage({ type: 'decoderLog', message: 'WebGL2 渲染上下文已恢复，重新请求关键帧刷新画面' });
      waitingForKey = true;
      requestIdrDebounced();
    }, false);
  }

  if (initWebGlResources()) return;
  ctx2d = canvas.getContext('2d', { alpha: false, desynchronized: false });
  rendererName = '2D';
}

function initWebGlResources() {
  if (!canvas) return false;
  gl = null;
  glProgram = null;
  glTex = null;
  glVao = null;
  glTexelSizeLoc = null;
  glSharpnessLoc = null;
  glTexW = 0;
  glTexH = 0;
  lastUniformW = 0;
  lastUniformH = 0;
  lastSharpness = -1;

  // 优先使用 WebGL2（Windows Chromium ANGLE/D3D11 与 macOS Metal 零拷贝 GPU 纹理）：
  // 顶点着色器直接翻转 V 轴并关闭 UNPACK_FLIP_Y_WEBGL，避免每帧触发额外 GPU 翻转拷贝。
  try {
    const context = canvas.getContext('webgl2', {
      alpha: false,
      antialias: false,
      depth: false,
      stencil: false,
      desynchronized: false,
      powerPreference: 'high-performance',
      preserveDrawingBuffer: true,
    });
    if (context && !context.isContextLost()) {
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
        uniform float uSharpness;
        in vec2 vUv;
        out vec4 fragColor;
        void main() {
          vec3 c = texture(uTex, vUv).rgb;
          if (uSharpness <= 0.001) {
            fragColor = vec4(c, 1.0);
            return;
          }
          // 轻量级单通道对比度自适应锐化（CAS 简化版）：零 CPU 开销增强文字与 UI 边缘锐度，抑制振铃效应。
          vec3 n = texture(uTex, vUv + vec2(0.0, -uTexelSize.y)).rgb;
          vec3 s = texture(uTex, vUv + vec2(0.0,  uTexelSize.y)).rgb;
          vec3 e = texture(uTex, vUv + vec2( uTexelSize.x, 0.0)).rgb;
          vec3 w = texture(uTex, vUv + vec2(-uTexelSize.x, 0.0)).rgb;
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
      const vs = context.createShader(context.VERTEX_SHADER);
      context.shaderSource(vs, vsSrc);
      context.compileShader(vs);
      const fs = context.createShader(context.FRAGMENT_SHADER);
      context.shaderSource(fs, fsSrc);
      context.compileShader(fs);
      const prog = context.createProgram();
      context.attachShader(prog, vs);
      context.attachShader(prog, fs);
      context.linkProgram(prog);
      if (context.getProgramParameter(prog, context.LINK_STATUS)) {
        gl = context;
        glProgram = prog;
        glVao = gl.createVertexArray();
        gl.bindVertexArray(glVao);
        glTex = gl.createTexture();
        gl.bindTexture(gl.TEXTURE_2D, glTex);
        gl.pixelStorei(gl.UNPACK_FLIP_Y_WEBGL, false);
        gl.pixelStorei(gl.UNPACK_PREMULTIPLY_ALPHA_WEBGL, false);
        gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
        gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
        gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR);
        gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.LINEAR);
        gl.useProgram(glProgram);
        glTexelSizeLoc = gl.getUniformLocation(glProgram, 'uTexelSize');
        glSharpnessLoc = gl.getUniformLocation(glProgram, 'uSharpness');
        rendererName = 'WebGL2';
        return true;
      }
    }
  } catch {
    gl = null;
  }
  return false;
}

function triggerHevcFallback(reason) {
  if (hevcFallbackSent) return;
  hevcFallbackSent = true;
  rejectHevc = true;
  waitingForKey = true;
  decodedFrames = 0;
  lastDetectedKey = '';
  pendingKeyframe = null;
  clearPendingFrame();
  hasUploadedTexture = false;
  if (decoder) {
    try { decoder.close(); } catch {}
    decoder = null;
  }
  self.postMessage({ type: 'fallbackH264', reason: reason || 'HEVC 解码不兼容' });
}

function syncCanvasBackingSize(fw, fh) {
  if (!canvas) return;
  if (fw > 0 && fh > 0 && (fw !== lastVideoW || fh !== lastVideoH)) {
    lastVideoW = fw;
    lastVideoH = fh;
    self.postMessage({ type: 'size', width: fw, height: fh });
  }
  // 非 1:1 缩放（无论缩小还是放大，如 2558×1288→2280×1148 或 1920×1080→2291×1289）均让离屏画布直接匹配物理视口尺寸，
  // 由 WebGL2 单次采样 + 自适应锐化直接输出到物理像素网格，避免先在源分辨率锐化后再被浏览器二次双线性拉伸发糊。
  // 1:1 像素对齐时保持原始视频分辨率（fw × fh）。
  const isNativeScale = fw > 0 && fh > 0 && viewportW > 0 && viewportH > 0
    && Math.abs(viewportW - fw) <= 1 && Math.abs(viewportH - fh) <= 1;
  const useViewportGrid = fw > 0 && fh > 0 && viewportW > 0 && viewportH > 0 && !isNativeScale;
  const targetW = useViewportGrid ? viewportW : (fw > 0 ? fw : canvas.width);
  const targetH = useViewportGrid ? viewportH : (fh > 0 ? fh : canvas.height);
  if (targetW > 0 && targetH > 0 && (canvas.width !== targetW || canvas.height !== targetH)) {
    canvas.width = targetW;
    canvas.height = targetH;
    if (gl) {
      gl.viewport(0, 0, targetW, targetH);
    }
  }
}

function applyGlUniformsIfChanged(fw, fh) {
  if (!glTexelSizeLoc || !glSharpnessLoc) return;
  const cw = Math.max(1, canvas.width);
  const ch = Math.max(1, canvas.height);
  if (cw !== lastUniformW || ch !== lastUniformH) {
    lastUniformW = cw;
    lastUniformH = ch;
    gl.uniform2f(glTexelSizeLoc, 1.0 / cw, 1.0 / ch);
  }
  const isNativeScale = viewportW > 0 && viewportH > 0
    && Math.abs(viewportW - fw) <= 1 && Math.abs(viewportH - fh) <= 1;
  const sharp = isNativeScale ? 0.0 : 0.32;
  if (sharp !== lastSharpness) {
    lastSharpness = sharp;
    gl.uniform1f(glSharpnessLoc, sharp);
  }
}

function drawVideoFrame(frame, fw, fh) {
  if (!canvas || glContextLost) return;
  syncCanvasBackingSize(fw, fh);

  if (gl && glTex && !gl.isContextLost()) {
    // 同尺寸稳态帧走 texSubImage2D 复用显存存储，避免每帧 texImage2D 重新分配 15~33MB 纹理。
    if (fw > 0 && fh > 0 && fw === glTexW && fh === glTexH) {
      gl.texSubImage2D(gl.TEXTURE_2D, 0, 0, 0, gl.RGBA, gl.UNSIGNED_BYTE, frame);
    } else {
      gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, gl.RGBA, gl.UNSIGNED_BYTE, frame);
      glTexW = fw;
      glTexH = fh;
    }
    hasUploadedTexture = true;
    applyGlUniformsIfChanged(fw, fh);
    gl.drawArrays(gl.TRIANGLE_STRIP, 0, 4);
  } else if (ctx2d) {
    ctx2d.drawImage(frame, 0, 0, canvas.width, canvas.height);
  }
}

function redrawLastTexture() {
  if (!canvas || glContextLost || !gl || !glTex || gl.isContextLost() || !hasUploadedTexture || lastVideoW <= 0 || lastVideoH <= 0) return;
  syncCanvasBackingSize(lastVideoW, lastVideoH);
  gl.viewport(0, 0, canvas.width, canvas.height);
  applyGlUniformsIfChanged(lastVideoW, lastVideoH);
  gl.drawArrays(gl.TRIANGLE_STRIP, 0, 4);
}

function presentPendingFrame() {
  if (rafWatchdogTimer) {
    clearTimeout(rafWatchdogTimer);
    rafWatchdogTimer = 0;
  }
  rafPending = false;
  const frame = pendingFrame;
  pendingFrame = null;
  if (!frame) return;
  renderOneFrame(frame);
}

function renderOneFrame(frame) {
  try {
    const fw = frame.displayWidth || frame.codedWidth;
    const fh = frame.displayHeight || frame.codedHeight;
    const refW = activeTargetW || expectedW;
    const refH = activeTargetH || expectedH;

    // 关键兜底：部分 Windows D3D11/MFT HEVC 驱动在 WebCodecs Annex-B 下仍会忽略 SPS 尺寸并强行裁切为 1280×720。
    // 若首帧/分辨率切换后检测到解码输出与 SPS/Mac 实际尺寸严重不符（>16px），立即丢弃错帧并无感切换 H.264。
    if (currentIsHevc && !hevcFallbackSent && refW >= 320 && refH >= 240 &&
        (Math.abs(fw - refW) > 16 || Math.abs(fh - refH) > 16)) {
      triggerHevcFallback(`HEVC 解码输出尺寸异常（实际 ${fw}×${fh}，coded=${frame.codedWidth}×${frame.codedHeight}，预期 ${refW}×${refH}）`);
      return;
    }

    drawVideoFrame(frame, fw, fh);
    const presentNow = performance.now();
    // 静屏超过 220ms 后突然收到新视频帧（如桌面右键弹出菜单），立即通知主线程 0ms 隐去旧静态补丁层。
    if (lastPresentMs > 0 && (presentNow - lastPresentMs) >= 220) {
      self.postMessage({ type: 'frameWake' });
    }
    const arrival = frameArrivalMs.get(frame.timestamp);
    if (intelMac && arrival !== undefined) traceIntelFrameGap(frame.timestamp, arrival, presentNow);
    lastPresentMs = presentNow;
    if (arrival !== undefined) {
      frameArrivalMs.delete(frame.timestamp);
      const elapsed = presentNow - arrival;
      if (elapsed >= 0 && elapsed < 1000) {
        decodeMsSum += elapsed;
        decodeMsCount++;
      }
    }
    decodedFrames++;
    framesThisWindow++;
    if (decodedFrames === 1) {
      self.postMessage({
        type: 'firstFrame',
        width: fw,
        height: fh,
        codedW: frame.codedWidth || 0,
        codedH: frame.codedHeight || 0,
        expectedW: refW,
        expectedH: refH,
        codec: currentCodec
      });
    }
    const now = presentNow;
    if (now - lastFpsReportMs >= 1000) {
      const fps = Math.round((framesThisWindow * 1000) / (now - lastFpsReportMs));
      const decMs = decodeMsCount > 0 ? Math.round((decodeMsSum / decodeMsCount) * 10) / 10 : 0;
      framesThisWindow = 0;
      decodeMsSum = 0;
      decodeMsCount = 0;
      lastFpsReportMs = now;
      self.postMessage({
        type: 'decoderInfo',
        hw: usingHardware,
        fps,
        decMs,
        codec: currentCodec,
        isHevc: currentIsHevc,
        renderer: rendererName
      });
    }
  } finally {
    frame.close();
  }
}

function enqueueRenderFrame(frame) {
  if (pendingFrame) {
    frameArrivalMs.delete(pendingFrame.timestamp);
    try { pendingFrame.close(); } catch {}
  }
  pendingFrame = frame;
  // Intel Mac 上连续上传 Retina 纹理会堵塞 WebKit 的 GPU 队列。
  // 完整解码参考帧链，每次仅上传最新帧。静屏后的首帧立即画，尾帧无需等待下一次输入。
  if (intelMac) {
    if (!presentTimer) {
      const delay = lastPresentMs ? Math.max(0, 1000 / 30 - (performance.now() - lastPresentMs)) : 0;
      presentTimer = setTimeout(() => {
        presentTimer = 0;
        presentPendingFrame();
      }, delay);
    }
    return;
  }
  // WebKit (WKWebView) 下 OffscreenCanvas Worker 的 requestAnimationFrame 偶发停止触发导致画面永久冻帧：
  // 1) 若 rAF 超时 50ms 仍未回调，由 watchdog 取消过期 rAF 并立即强制呈帧；
  // 2) 连续触发 2 次超时后暂切同步呈帧，同时每隔 3s 探测一次 rAF，窗口回到前台后自动恢复 VSync。
  if (typeof self.requestAnimationFrame !== 'function') {
    presentPendingFrame();
    return;
  }
  if (rafStallCount >= 2) {
    const now = performance.now();
    if (!rafPending && (now - lastRafProbeMs) >= 3000) {
      lastRafProbeMs = now;
      rafId = self.requestAnimationFrame(() => {
        rafId = 0;
        rafStallCount = 0;
        if (pendingFrame) presentPendingFrame();
      });
    }
    presentPendingFrame();
    return;
  }
  if (!rafPending) {
    rafPending = true;
    rafId = self.requestAnimationFrame(() => {
      rafId = 0;
      rafStallCount = 0;
      presentPendingFrame();
    });
    if (rafWatchdogTimer) clearTimeout(rafWatchdogTimer);
    rafWatchdogTimer = setTimeout(() => {
      rafWatchdogTimer = 0;
      if (rafPending) {
        if (rafId && typeof self.cancelAnimationFrame === 'function') {
          self.cancelAnimationFrame(rafId);
          rafId = 0;
        }
        rafStallCount++;
        lastRafProbeMs = performance.now();
        if (rafStallCount <= 2) {
          self.postMessage({ type: 'decoderLog', message: `Worker rAF 停滞 (${rafStallCount})，启用兜底呈帧` });
        }
        presentPendingFrame();
      }
    }, 50);
  }
}

// Mac 轻代理明确禁用了帧重排，但 VideoToolbox 可能省略 SPS 中的 bitstream_restriction。
// Intel WebKit 此时按级别缓存多帧，桌面停止变化后，最后的菜单等画面会一直留在解码器里。
// 仅为该来源的单参考帧 H.264 补充 VUI，保留原色彩与时序；未知格式直接透传。
let cachedIntelSpsRaw = null;
let cachedIntelSpsRewritten = null;

function withIntelMacLowDelaySps(bytes) {
  const startCode = i => bytes[i] === 0 && bytes[i + 1] === 0
    ? (bytes[i + 2] === 1 ? 3 : bytes[i + 2] === 0 && bytes[i + 3] === 1 ? 4 : 0) : 0;
  let start = 0;
  for (let i = 0; i < Math.min(256, bytes.length - 4); i++) {
    const n = startCode(i);
    if (n && (bytes[i + n] & 31) === 7) { start = i + n + 1; break; }
  }
  if (!start) return bytes;
  let end = start;
  while (end < bytes.length && end - start < 256 && !startCode(end)) end++;
  if (end >= bytes.length || end - start >= 256) return bytes;
  const spsLen = end - start;
  if (cachedIntelSpsRaw && cachedIntelSpsRaw.length === spsLen) {
    let same = true;
    for (let i = 0; i < spsLen; i++) {
      if (cachedIntelSpsRaw[i] !== bytes[start + i]) { same = false; break; }
    }
    if (same) {
      if (!cachedIntelSpsRewritten) return bytes;
      const out = new Uint8Array(start + cachedIntelSpsRewritten.length + bytes.length - end);
      out.set(bytes.subarray(0, start));
      out.set(cachedIntelSpsRewritten, start);
      out.set(bytes.subarray(end), start + cachedIntelSpsRewritten.length);
      return out;
    }
  }
  let bits = '';
  for (let i = start; i < end; i++) {
    if (i >= start + 2 && bytes[i] === 3 && bytes[i - 1] === 0 && bytes[i - 2] === 0) continue;
    bits += bytes[i].toString(2).padStart(8, '0');
  }
  let pos = 0;
  function read(count = 1) {
    if (pos + count > bits.length) throw new RangeError();
    const value = parseInt(bits.slice(pos, pos + count), 2);
    pos += count;
    return value;
  }
  function ue() {
    const zeros = bits.indexOf('1', pos) - pos;
    if (zeros < 0 || zeros > 16) throw new RangeError();
    pos += zeros;
    return read(zeros + 1) - 1;
  }
  try {
    const profile = read(8);
    read(16); ue(); // constraint flags, level_idc, seq_parameter_set_id
    if (profile === 100) {
      if (ue() !== 1 || ue() || ue() || read(2)) return bytes; // 8-bit 4:2:0，无 scaling matrix
    } else if (profile !== 77 && profile !== 66) return bytes;
    ue();
    const poc = ue();
    if (poc === 0) ue();
    else if (poc !== 2) return bytes;
    if (ue() !== 1) return bytes; // max_num_ref_frames
    read(); ue(); ue();
    if (!read()) return bytes; // 仅逐行
    read();
    if (read()) { ue(); ue(); ue(); ue(); }
    const vui = read();
    if (vui) {
      if (read() && read(8) === 255) read(32);
      if (read()) read();
      if (read()) { read(4); if (read()) read(24); }
      if (read()) { ue(); ue(); }
      if (read()) { read(32); read(32); read(); }
      if (read() || read()) return bytes; // HRD
      read(); // pic_struct_present_flag
      if (read()) return bytes; // 已声明重排限制
    }
    if (!/^10{0,7}$/.test(bits.slice(pos))) return bytes;
    const prefix = bits.slice(0, pos - 1) + (vui ? '' : '100000000');
    const code = n => (n + 1).toString(2).padStart(2 * Math.floor(Math.log2(n + 1)) + 1, '0');
    // motion_vectors_over_pic_boundaries=1, max_num_reorder_frames=0, max_dec_frame_buffering=1
    bits = prefix + '11' + [2, 1, 16, 16, 0, 1].map(code).join('') + '1';
    const escaped = [];
    for (let i = 0; i < bits.length; i += 8) {
      const b = parseInt(bits.slice(i, i + 8).padEnd(8, '0'), 2);
      if (b <= 3 && escaped.at(-1) === 0 && escaped.at(-2) === 0) escaped.push(3);
      escaped.push(b);
    }
    cachedIntelSpsRaw = bytes.slice(start, end);
    cachedIntelSpsRewritten = new Uint8Array(escaped);
    const out = new Uint8Array(start + cachedIntelSpsRewritten.length + bytes.length - end);
    out.set(bytes.subarray(0, start));
    out.set(cachedIntelSpsRewritten, start);
    out.set(bytes.subarray(end), start + cachedIntelSpsRewritten.length);
    return out;
  } catch {
    return bytes;
  }
}

function extractAvcCodecFromAnnexB(bytes) {
  const scanLimit = Math.min(bytes.length - 7, 8192);
  for (let i = 0; i < scanLimit; i++) {
    let startLen = 0;
    if (bytes[i] === 0 && bytes[i + 1] === 0 && bytes[i + 2] === 1) startLen = 3;
    else if (bytes[i] === 0 && bytes[i + 1] === 0 && bytes[i + 2] === 0 && bytes[i + 3] === 1) startLen = 4;
    if (startLen > 0) {
      const nalIdx = i + startLen;
      const nalType = bytes[nalIdx] & 0x1f;
      if (nalType === 7 && nalIdx + 3 < bytes.length) {
        const p = bytes[nalIdx + 1].toString(16).padStart(2, '0');
        const c = bytes[nalIdx + 2].toString(16).padStart(2, '0');
        const l = bytes[nalIdx + 3].toString(16).padStart(2, '0');
        return `avc1.${p}${c}${l}`;
      }
      // 遇到 VCL 图像片说明参数集区域已结束，不必继续扫描整帧 IDR。
      if (nalType >= 1 && nalType <= 5) break;
      i = nalIdx;
    }
  }
  return 'avc1.4d0033';
}

function reverseBits32(v) {
  let r = 0;
  for (let i = 0; i < 32; i++) {
    r = ((r << 1) | ((v >>> i) & 1)) >>> 0;
  }
  return r;
}

// 解析 HEVC Annex-B 关键帧中的 SPS (NAL type 33)，提取精确 codedWidth / codedHeight 与 RFC 6381 codec 字符串，
// 避免 Chromium WebCodecs 在省略 codedWidth/codedHeight 时退回默认的 1280×720 裁剪框。
function parseHevcSps(bytes) {
  // 参数集始终位于关键帧前部（通常 <512 字节）；命中 SPS 结束或 VCL 片即停，避免扫完整帧 2MB IDR。
  const scanLimit = Math.min(bytes.length - 3, 8192);
  let spsStart = -1;
  let spsEnd = -1;
  for (let i = 0; i < scanLimit; i++) {
    let startLen = 0;
    if (bytes[i] === 0 && bytes[i + 1] === 0 && bytes[i + 2] === 1) startLen = 3;
    else if (bytes[i] === 0 && bytes[i + 1] === 0 && bytes[i + 2] === 0 && bytes[i + 3] === 1) startLen = 4;
    if (startLen > 0) {
      if (spsStart >= 0) {
        spsEnd = i;
        break;
      }
      const nalStart = i + startLen;
      if (nalStart >= bytes.length) break;
      const nalType = (bytes[nalStart] >> 1) & 0x3f;
      if (nalType === 33) {
        spsStart = nalStart;
      } else if (nalType < 32) {
        break;
      }
      i = nalStart;
    }
  }
  if (spsStart < 0) return null;
  if (spsEnd < 0) spsEnd = Math.min(bytes.length, spsStart + 1024);
  const nals = [{ start: spsStart, end: spsEnd }];

  for (const nal of nals) {
    if (nal.end - nal.start < 16) continue;
    const nalType = (bytes[nal.start] >> 1) & 0x3f;
    if (nalType !== 33) continue; // SPS_NUT

    // 去模拟竞争字节 00 00 03 -> 00 00（跳过 2 字节 HEVC NAL 头）
    const rbsp = [];
    for (let p = nal.start + 2; p < nal.end; p++) {
      if (p + 2 < nal.end && bytes[p] === 0 && bytes[p + 1] === 0 && bytes[p + 2] === 3) {
        rbsp.push(0, 0);
        p += 2;
      } else {
        rbsp.push(bytes[p]);
      }
    }

    let bitPos = 0;
    const totalBits = rbsp.length * 8;
    const readBits = (n) => {
      let val = 0;
      for (let k = 0; k < n; k++) {
        if (bitPos >= totalBits) return 0;
        const b = (rbsp[bitPos >> 3] >> (7 - (bitPos & 7))) & 1;
        val = (val * 2) + b;
        bitPos++;
      }
      return val;
    };
    const readUE = () => {
      let zeros = 0;
      while (bitPos < totalBits && readBits(1) === 0 && zeros < 31) zeros++;
      if (zeros === 0) return 0;
      return ((1 << zeros) - 1) + readBits(zeros);
    };

    try {
      readBits(4); // sps_video_parameter_set_id
      const maxSubLayersMinus1 = readBits(3);
      readBits(1); // sps_temporal_id_nesting_flag

      const profileSpace = readBits(2);
      const tierFlag = readBits(1);
      const profileIdc = readBits(5);
      const profileCompat = readBits(32) >>> 0;
      const constraints = [readBits(8), readBits(8), readBits(8), readBits(8), readBits(8), readBits(8)];
      const levelIdc = readBits(8);

      const subProf = [];
      const subLvl = [];
      for (let i = 0; i < maxSubLayersMinus1; i++) {
        subProf.push(readBits(1));
        subLvl.push(readBits(1));
      }
      if (maxSubLayersMinus1 > 0) {
        for (let i = maxSubLayersMinus1; i < 8; i++) readBits(2);
      }
      for (let i = 0; i < maxSubLayersMinus1; i++) {
        if (subProf[i]) { readBits(32); readBits(32); readBits(24); }
        if (subLvl[i]) { readBits(8); }
      }

      readUE(); // sps_seq_parameter_set_id
      const chromaFormatIdc = readUE();
      if (chromaFormatIdc === 3) readBits(1); // separate_colour_plane_flag

      const picW = readUE();
      const picH = readUE();
      let cropL = 0, cropR = 0, cropT = 0, cropB = 0;
      if (readBits(1) === 1) {
        cropL = readUE();
        cropR = readUE();
        cropT = readUE();
        cropB = readUE();
      }
      const subW = (chromaFormatIdc === 1 || chromaFormatIdc === 2) ? 2 : 1;
      const subH = (chromaFormatIdc === 1) ? 2 : 1;
      const width = picW - subW * (cropL + cropR);
      const height = picH - subH * (cropT + cropB);

      if (width >= 320 && width <= 8192 && height >= 240 && height <= 8192) {
        const spaceStr = ['', 'A', 'B', 'C'][profileSpace] || '';
        const compatHex = reverseBits32(profileCompat).toString(16).toUpperCase();
        const tierChar = tierFlag ? 'H' : 'L';
        let lastNonZero = constraints.length - 1;
        while (lastNonZero > 0 && constraints[lastNonZero] === 0) lastNonZero--;
        const cStr = constraints.slice(0, lastNonZero + 1).map(b => b.toString(16).toUpperCase()).join('.');
        const codec = `hev1.${spaceStr}${profileIdc}.${compatHex}.${tierChar}${levelIdc}.${cStr}`;
        return { width, height, codec };
      }
    } catch {
      return null;
    }
  }
  return null;
}

async function initDecoder(isHevc, codecStr, codedW, codedH, preferHardware) {
  if (initializing) {
    pendingInitReq = { isHevc, codecStr, codedW, codedH, preferHardware };
    return false;
  }
  initializing = true;
  const myEpoch = ++initEpoch;
  try {
    if (decoder) {
      try { decoder.close(); } catch {}
      decoder = null;
    }
    if (typeof VideoDecoder === 'undefined') {
      self.postMessage({ type: 'error', message: '当前 WebView2 运行时不支持 WebCodecs 硬件解码。' });
      return false;
    }

    const sizeProps = (codedW >= 320 && codedH >= 240)
      ? { codedWidth: codedW, codedHeight: codedH, displayAspectWidth: codedW, displayAspectHeight: codedH }
      : {};

    const useHw = preferHardware && !forceSoftwareMode;
    if (forceSoftwareMode && isHevc && !hevcFallbackSent) {
      triggerHevcFallback('已启用强制软件解码模式，自动切换 H.264 软解');
      return false;
    }

    const candidates = isHevc
      ? [
          { codec: codecStr || 'hev1.1.6.L150.90', ...sizeProps, hardwareAcceleration: 'prefer-hardware', optimizeForLatency: true },
          { codec: 'hev1.1.6.L153.90', ...sizeProps, hardwareAcceleration: 'prefer-hardware', optimizeForLatency: true },
          { codec: 'hev1.1.6.L150.90', ...sizeProps, hardwareAcceleration: 'prefer-hardware', optimizeForLatency: true },
          { codec: 'hev1.1.6.L120.90', ...sizeProps, hardwareAcceleration: 'prefer-hardware', optimizeForLatency: true },
          { codec: codecStr || 'hev1.1.6.L150.90', ...sizeProps, hardwareAcceleration: 'no-preference', optimizeForLatency: true },
        ]
      : (useHw
          ? [
              { codec: codecStr, ...sizeProps, hardwareAcceleration: 'prefer-hardware', optimizeForLatency: true },
              // 部分 Windows GPU/Chromium 对高分辨率 H.264 显式 codedWidth/L5.2 的 isConfigSupported 过于保守，
              // 去掉 sizeProps 或回退到标准 L5.1/L4.2 声明即可命中真实 D3D11/NVDEC 硬解（H.264 会自动按 SPS 自适应分辨率）。
              { codec: codecStr, hardwareAcceleration: 'prefer-hardware', optimizeForLatency: true },
              { codec: 'avc1.4d0033', ...sizeProps, hardwareAcceleration: 'prefer-hardware', optimizeForLatency: true },
              { codec: 'avc1.4d0033', hardwareAcceleration: 'prefer-hardware', optimizeForLatency: true },
              { codec: 'avc1.640033', hardwareAcceleration: 'prefer-hardware', optimizeForLatency: true },
              { codec: 'avc1.4d002a', hardwareAcceleration: 'prefer-hardware', optimizeForLatency: true },
              { codec: codecStr, ...sizeProps, hardwareAcceleration: 'prefer-software', optimizeForLatency: true },
              { codec: codecStr, hardwareAcceleration: 'prefer-software', optimizeForLatency: true },
              { codec: codecStr, ...sizeProps, hardwareAcceleration: 'no-preference', optimizeForLatency: true },
              { codec: codecStr, hardwareAcceleration: 'no-preference', optimizeForLatency: true },
            ]
          : [
              // 硬解连续报错或用户开启「强制软解」时，优先明确请求 prefer-software，
              // 彻底避免 Chromium 的 no-preference 继续选回同一颗异常 GPU 硬解器造成死循环黑屏！
              { codec: codecStr, ...sizeProps, hardwareAcceleration: 'prefer-software', optimizeForLatency: true },
              { codec: codecStr, hardwareAcceleration: 'prefer-software', optimizeForLatency: true },
              { codec: 'avc1.4d0033', hardwareAcceleration: 'prefer-software', optimizeForLatency: true },
              { codec: codecStr, ...sizeProps, hardwareAcceleration: 'no-preference', optimizeForLatency: true },
              { codec: codecStr, hardwareAcceleration: 'no-preference', optimizeForLatency: true },
              { codec: 'avc1.4d0033', hardwareAcceleration: 'no-preference', optimizeForLatency: true },
            ]);

    let chosen = null;
    const probeLog = [];
    for (const cfg of candidates) {
      if (myEpoch !== initEpoch) return false;
      try {
        const res = await VideoDecoder.isConfigSupported(cfg);
        if (myEpoch !== initEpoch) return false;
        probeLog.push(`${cfg.codec}/${cfg.hardwareAcceleration}${cfg.codedWidth ? `@${cfg.codedWidth}x${cfg.codedHeight}` : ''}=${!!(res && res.supported)}`);
        if (res && res.supported) { chosen = cfg; break; }
      } catch {
        if (myEpoch !== initEpoch) return false;
        probeLog.push(`${cfg.codec}/${cfg.hardwareAcceleration}=err`);
      }
    }
    if (myEpoch !== initEpoch) return false;

    if (!chosen) {
      if (isHevc && !hevcFallbackSent) {
        triggerHevcFallback(`硬件解码不支持 ${codecStr || 'HEVC'} (${codedW}×${codedH})`);
        return false;
      }
      self.postMessage({ type: 'error', message: '未找到可用的硬件解码配置。' });
      return false;
    }

    usingHardware = chosen.hardwareAcceleration === 'prefer-hardware';
    currentCodec = chosen.codec;
    currentIsHevc = isHevc;
    activeTargetW = codedW || expectedW;
    activeTargetH = codedH || expectedH;

    self.postMessage({
      type: 'decoderLog',
      message: `选定解码器：${chosen.codec} (${chosen.hardwareAcceleration}${chosen.codedWidth ? ` ${chosen.codedWidth}x${chosen.codedHeight}` : ''})；探测：${probeLog.join(', ')}`
    });

    decoder = new VideoDecoder({
      output: (frame) => {
        hwErrorCount = 0;
        lastDecodeOutputMs = performance.now();
        framesFedSinceOutput = 0;
        stallLogSent = false;
        enqueueRenderFrame(frame);
      },
      error: (err) => {
        const msg = err?.message || String(err);
        waitingForKey = true;
        clearPendingFrame();
        self.postMessage({ type: 'decoderLog', message: `VideoDecoder 错误（hw=${usingHardware}, errCount=${hwErrorCount + 1}）：${msg}` });
        if (currentIsHevc && !hevcFallbackSent) {
          triggerHevcFallback('HEVC 解码错误：' + msg);
          return;
        }
        self.postMessage({ type: 'requestIdr' });
        if (usingHardware) {
          hwErrorCount++;
          // 单次丢包/花帧导致的瞬时解码错误不应永久降级为软解，先用硬解重试 3 次，连续失败再兜底软解。
          const keepHw = hwErrorCount < 3;
          initDecoder(false, currentCodec || 'avc1.4d0033', activeTargetW, activeTargetH, keepHw);
        } else {
          self.postMessage({ type: 'error', message: '视频解码错误：' + msg });
        }
      }
    });

    decoder.configure(chosen);
    waitingForKey = true;
    lastDecodeOutputMs = performance.now();
    framesFedSinceOutput = 0;
    stallLogSent = false;
    self.postMessage({
      type: 'decoderInfo',
      hw: usingHardware,
      fps: 0,
      codec: currentCodec,
      isHevc: currentIsHevc,
      renderer: rendererName
    });
    return true;
  } finally {
    initializing = false;
    if (myEpoch === initEpoch) {
      if (pendingInitReq) {
        const nextReq = pendingInitReq;
        pendingInitReq = null;
        initDecoder(nextReq.isHevc, nextReq.codecStr, nextReq.codedW, nextReq.codedH, nextReq.preferHardware);
      } else if (pendingKeyframe) {
        const k = pendingKeyframe;
        pendingKeyframe = null;
        feedFrame(true, k.tsUs, k.payload);
        if (intelMac) {
          for (const delta of startupDeltas) feedFrame(false, delta.tsUs, delta.payload);
          startupDeltas.length = 0;
        }
      } else if (decoder?.state === 'configured' && ws?.readyState === WebSocket.OPEN) {
        if (intelMac) waitForIntelKeyframe();
        else requestIdrDebounced();
      }
    }
  }
}

let lastWorkerIdrReqMs = 0;

function requestIdrDebounced() {
  const now = performance.now();
  if (now - lastWorkerIdrReqMs < 180) return;
  lastWorkerIdrReqMs = now;
  self.postMessage({ type: 'requestIdr' });
}

function waitForIntelKeyframe(retry = false) {
  waitingForKey = true;
  requestIdrDebounced();
  // 静止画面没有后续 P 帧来触发检测，补发请求也要能独立恢复；按退避拉长间隔避免权限缺失时刷屏。
  if (!keyRetryTimer) {
    const delayMs = retry ? Math.min(2000, 500 * (1 << Math.min(keyRetryCount, 2))) : 220;
    if (retry) keyRetryCount = Math.min(keyRetryCount + 1, 4);
    keyRetryTimer = setTimeout(() => {
      keyRetryTimer = 0;
      if (waitingForKey && ws?.readyState === WebSocket.OPEN) waitForIntelKeyframe(true);
    }, delayMs);
  }
}

// 比较相邻已绘制帧在采集、接收和呈现三处的间隔，不把静屏或时钟回绕算成卡顿。
function traceIntelFrameGap(tsUs, arrival, now) {
  const source = (tsUs - lastIntelFrameUs) / 1000;
  const received = arrival - lastIntelReceiveMs;
  const shown = now - lastPresentMs;
  if (lastIntelFrameUs && source >= 0 && shown > 160 && shown - source > 100 && now - lastIntelGapLogMs > 1000) {
    lastIntelGapLogMs = now;
    self.postMessage({ type: 'decoderLog',
      message: `Intel Mac 帧间隔：源=${Math.round(source)}ms 收=${Math.round(received)}ms 画=${Math.round(shown)}ms 峰值队列=${intelPeakQueue}` });
  }
  lastIntelFrameUs = tsUs;
  lastIntelReceiveMs = arrival;
  intelPeakQueue = 0;
}

function feedFrame(isKey, tsUs, payload) {
  if (!decoder || decoder.state !== 'configured') return;

  // 静默解码卡死自动检测（必须放在 waitingForKey 早退之前）：
  // • 若 waitKey=true 且 q=0（仅仅是在等关键帧，并非解码器卡死）：绝不盲目销毁重建解码器，而是立即补发 IDR；
  // • 若 q>0 或 waitKey=false 仍长时间无输出：说明解码器真的卡死，才切换 H.264 / 软解兜底。
  const nowFed = performance.now();
  if (intelMac) intelPeakQueue = Math.max(intelPeakQueue, decoder.decodeQueueSize);
  if (!(intelMac && isKey) && decodedFrames >= 1 && framesFedSinceOutput >= 10 && lastDecodeOutputMs > 0 && (nowFed - lastDecodeOutputMs) >= 1200) {
    if (waitingForKey && decoder.decodeQueueSize === 0) {
      requestIdrDebounced();
      lastDecodeOutputMs = nowFed;
      framesFedSinceOutput = 0;
      return;
    }
    if (!stallLogSent) {
      stallLogSent = true;
      self.postMessage({
        type: 'decoderLog',
        message: `检测到解码器静默卡死：${Math.round(nowFed - lastDecodeOutputMs)}ms 无输出（已收 ${framesFedSinceOutput} 帧, waitKey=${waitingForKey}, q=${decoder.decodeQueueSize}, codec=${currentCodec}）`
      });
    }
    if (currentIsHevc && !hevcFallbackSent) {
      triggerHevcFallback(`HEVC 解码器静默卡死（${currentCodec} 无输出）`);
      return;
    }
    if (usingHardware) {
      hwErrorCount++;
      initDecoder(false, currentCodec || 'avc1.4d0033', activeTargetW, activeTargetH, hwErrorCount < 2);
      return;
    }
    // 软解模式下若也静默卡死，重建软解实例并补发 IDR，避免继续把 delta 帧喂给卡死的实例。
    lastDecodeOutputMs = nowFed;
    framesFedSinceOutput = 0;
    initDecoder(false, currentCodec || 'avc1.4d0033', activeTargetW, activeTargetH, false);
    return;
  }

  if (waitingForKey && !isKey) {
    framesFedSinceOutput++;
    return;
  }
  if (isKey) {
    if (intelMac && waitingForKey) {
      // 新参考链从此刻开始计时，不能用等待期间丢弃的 P 帧判定下一帧卡死。
      framesFedSinceOutput = 0;
      lastDecodeOutputMs = nowFed;
    }
    waitingForKey = false;
    keyRetryCount = 0;
    if (keyRetryTimer) {
      clearTimeout(keyRetryTimer);
      keyRetryTimer = 0;
    }
  }

  // 适当放宽硬解排队上限（≤12 帧），避免首帧大 IDR 短暂耗时（300~500ms）误触 waitingForKey 丢光后续 P 帧导致冻帧。
  if (!isKey && decoder.decodeQueueSize > 12) {
    framesFedSinceOutput++;
    // P 帧已经丢失，不能把依赖它的后续 delta 帧继续送给解码器，否则会导致花屏或触发硬解报错降级。
    if (intelMac) {
      self.postMessage({ type: 'decoderLog', message: `Intel Mac 解码队列过载：q=${decoder.decodeQueueSize}，请求关键帧` });
      waitForIntelKeyframe();
    } else {
      waitingForKey = true;
      requestIdrDebounced();
    }
    return;
  }

  framesFedSinceOutput++;
  if (frameArrivalMs.size > 32) frameArrivalMs.clear();
  frameArrivalMs.set(tsUs, nowFed);

  try {
    decoder.decode(new EncodedVideoChunk({
      type: isKey ? 'key' : 'delta',
      timestamp: tsUs,
      data: payload
    }));
  } catch (err) {
    waitingForKey = true;
    clearPendingFrame();
    if (currentIsHevc && !hevcFallbackSent) {
      triggerHevcFallback('HEVC decode 异常：' + (err?.message || err));
    } else if (intelMac) {
      waitForIntelKeyframe();
    } else {
      requestIdrDebounced();
    }
  }
}

function resetSessionState() {
  initEpoch++;
  pendingInitReq = null;
  clearPendingFrame();
  if (keyRetryTimer) {
    clearTimeout(keyRetryTimer);
    keyRetryTimer = 0;
  }
  keyRetryCount = 0;
  pendingKeyframe = null;
  startupDeltas.length = 0;
  frameArrivalMs.clear();
  decodedFrames = 0;
  framesThisWindow = 0;
  framesFedSinceOutput = 0;
  lastDecodeOutputMs = 0;
  lastDetectedKey = '';
  hwErrorCount = 0;
  hevcFallbackSent = false;
  rejectHevc = false;
  stallLogSent = false;
  lastIntelFrameUs = 0;
  lastIntelReceiveMs = 0;
  intelPeakQueue = 0;
  rafStallCount = 0;
  lastRafProbeMs = 0;
}

function closeSocketQuietly() {
  if (!ws) return;
  const old = ws;
  ws = null;
  old.onopen = null;
  old.onmessage = null;
  old.onerror = null;
  try { old.close(); } catch {}
}

function connectWs(url) {
  resetSessionState();
  closeSocketQuietly();
  ws = new WebSocket(url);
  ws.binaryType = 'arraybuffer';
  ws.onopen = () => {
    waitingForKey = true;
    self.postMessage({ type: 'wsOpen' });
  };
  ws.onmessage = (ev) => {
    if (!(ev.data instanceof ArrayBuffer) || ev.data.byteLength <= 9) return;

    const hdr = new Uint8Array(ev.data, 0, 9);
    const flags = hdr[0];
    const isKey = (flags & 1) !== 0;
    const isHevc = (flags & 2) !== 0;
    // 无 DataView / BigInt 堆分配解析 64 位大端微秒时间戳
    const hi = (hdr[1] << 24) | (hdr[2] << 16) | (hdr[3] << 8) | hdr[4];
    const lo = ((hdr[5] << 24) | (hdr[6] << 16) | (hdr[7] << 8) | hdr[8]) >>> 0;
    const tsUs = hi * 4294967296 + lo;
    let payload = new Uint8Array(ev.data, 9);

    if (rejectHevc && isHevc) return;
    if (intelMac && isKey) startupDeltas.length = 0;

    if (isKey) {
      if (intelMac && !isHevc) {
        const adjusted = withIntelMacLowDelaySps(payload);
        if (intelSpsAdjusted !== (adjusted !== payload)) {
          intelSpsAdjusted = adjusted !== payload;
          self.postMessage({ type: 'decoderLog', message: intelSpsAdjusted
            ? 'Intel Mac H.264：已补充零重排声明' : 'Intel Mac H.264：沿用原始 SPS' });
        }
        payload = adjusted;
      }
      let codecStr = 'avc1.4d0033';
      let codedW = expectedW;
      let codedH = expectedH;
      if (isHevc) {
        const sps = parseHevcSps(payload);
        if (sps) {
          codecStr = sps.codec;
          codedW = sps.width;
          codedH = sps.height;
        } else {
          codecStr = 'hev1.1.6.L150.90';
        }
      } else {
        codecStr = extractAvcCodecFromAnnexB(payload);
      }

      const keySig = `${isHevc ? 'hevc' : 'h264'}:${codecStr}:${codedW}x${codedH}`;
      if (!decoder || decoder.state !== 'configured' || keySig !== lastDetectedKey) {
        lastDetectedKey = keySig;
        pendingKeyframe = { tsUs, payload };
        initDecoder(isHevc, codecStr, codedW, codedH, !forceSoftwareMode);
        return;
      }
    }

    if (initializing) {
      if (isKey) pendingKeyframe = { tsUs, payload };
      // 异步探测期间也要保留首个 IDR 后的连续参考帧。积压过多时改等新 IDR。
      else if (intelMac && pendingKeyframe) {
        if (startupDeltas.length < 12) startupDeltas.push({ tsUs, payload });
        else {
          pendingKeyframe = null;
          startupDeltas.length = 0;
          waitForIntelKeyframe();
        }
      }
      return;
    }

    feedFrame(isKey, tsUs, payload);
  };
  ws.onerror = () => {
    self.postMessage({ type: 'wsError' });
  };
}

self.onmessage = async (ev) => {
  const msg = ev.data;
  if (!msg) return;
  if (msg.type === 'ctrl') {
    if (ws && ws.readyState === WebSocket.OPEN && msg.json) {
      ws.send(msg.json);
    }
    return;
  }
  if (msg.type === 'expectedSize') {
    if (msg.width > 0 && msg.height > 0) {
      expectedW = msg.width | 0;
      expectedH = msg.height | 0;
    }
    return;
  }
  if (msg.type === 'viewport') {
    if (msg.width > 0 && msg.height > 0) {
      viewportW = msg.width | 0;
      viewportH = msg.height | 0;
      if (hasUploadedTexture && !pendingFrame) {
        redrawLastTexture();
      }
    }
    return;
  }
  if (msg.type === 'redraw') {
    rafStallCount = 0;
    lastRafProbeMs = 0;
    if (hasUploadedTexture && !pendingFrame) {
      redrawLastTexture();
    }
    return;
  }
  if (msg.type === 'decoderMode') {
    const nextSoft = msg.mode === 'software';
    if (nextSoft !== forceSoftwareMode) {
      forceSoftwareMode = nextSoft;
      hwErrorCount = 0;
      if (forceSoftwareMode && currentIsHevc && !hevcFallbackSent) {
        triggerHevcFallback('已切换强制软解模式');
      } else if (decoder) {
        lastDetectedKey = '';
        waitingForKey = true;
        requestIdrDebounced();
      }
    }
    return;
  }
  if (msg.type === 'init') {
    intelMac = msg.intelMac === true;
    forceSoftwareMode = msg.decoderMode === 'software';
    if (msg.expectedWidth > 0 && msg.expectedHeight > 0) {
      expectedW = msg.expectedWidth | 0;
      expectedH = msg.expectedHeight | 0;
    }
    await initRenderer(msg.canvas);
    if (msg.wsUrl) connectWs(msg.wsUrl);
  } else if (msg.type === 'connect' && msg.wsUrl) {
    if (typeof msg.decoderMode === 'string') {
      forceSoftwareMode = msg.decoderMode === 'software';
    }
    if (msg.expectedWidth > 0 && msg.expectedHeight > 0) {
      expectedW = msg.expectedWidth | 0;
      expectedH = msg.expectedHeight | 0;
    }
    connectWs(msg.wsUrl);
  } else if (msg.type === 'stop') {
    resetSessionState();
    hasUploadedTexture = false;
    lastPresentMs = 0;
    closeSocketQuietly();
    if (decoder) { try { decoder.close(); } catch {} decoder = null; }
  }
};
