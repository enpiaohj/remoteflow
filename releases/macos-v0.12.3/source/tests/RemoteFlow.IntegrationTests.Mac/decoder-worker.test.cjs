// node --test tests/RemoteFlow.IntegrationTests.Mac/decoder-worker.test.cjs
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { readFileSync } = require('node:fs');
const { join } = require('node:path');
const vm = require('node:vm');

const source = readFileSync(join(__dirname, '../../src/RemoteFlow.App/Assets/MacStream/decoder-worker.js'), 'utf8');

function worker() {
  const context = vm.createContext({
    self: { postMessage() {} }, performance: { now: () => 2000 },
    Uint8Array, clearTimeout, setTimeout,
    EncodedVideoChunk: class { constructor(data) { Object.assign(this, data); } },
  });
  vm.runInContext(source, context);
  return context;
}

test('Intel Mac 补足 H.264 重排信息，保留 BT.709 和后续 NAL', () => {
  const { withIntelMacLowDelaySps } = worker();
  // 轻代理对合成色块编码生成的 2880×1514 SPS / PPS。
  const input = Buffer.from('0000000127640034ac56802d00bff926a0202020400000000128ee3cb0', 'hex');
  const output = withIntelMacLowDelaySps(input);
  assert.equal(Buffer.from(output).toString('hex'), '0000000127640034ac56802d00bff926a0202020da08846a0000000128ee3cb0');
  assert.equal(withIntelMacLowDelaySps(output), output);
  const truncated = input.subarray(0, 15);
  assert.equal(withIntelMacLowDelaySps(truncated), truncated);
});

test('Intel Mac 迟到的 IDR 与后继帧均进入解码器', () => {
  const context = worker();
  const decoded = [];
  context.mockDecoder = { state: 'configured', decodeQueueSize: 0, decode: chunk => decoded.push(chunk.type) };
  vm.runInContext(`
    intelMac = true;
    decoder = mockDecoder;
    decodedFrames = 1;
    lastDecodeOutputMs = 100;
    framesFedSinceOutput = 12;
    waitingForKey = true;
  `, context);
  context.feedFrame(true, 1, new Uint8Array(1));
  context.feedFrame(false, 2, new Uint8Array(1));
  assert.deepEqual(decoded, ['key', 'delta']);
});

test('Intel Mac 在静屏前仅绘制最新解码帧，关闭时取消待绘制帧', async () => {
  const context = worker();
  let callback;
  context.setTimeout = fn => { callback = fn; return 1; };
  context.clearTimeout = () => { callback = null; };
  const closed = [];
  const drawn = [];
  context.drawVideoFrame = frame => drawn.push(frame.timestamp);
  vm.runInContext('intelMac = true', context);
  const enqueue = timestamp => context.enqueueRenderFrame({ timestamp, close: () => closed.push(timestamp) });
  enqueue(1);
  enqueue(2);
  callback();
  assert.deepEqual(drawn, [2]);
  enqueue(3);
  await context.self.onmessage({ data: { type: 'stop' } });
  assert.equal(callback, null);
  assert.deepEqual(closed, [1, 2, 3]);
});

test('Intel Mac 帧间隔日志排除静屏，只记录额外延迟并限制频率', () => {
  const context = worker();
  const logs = [];
  context.self.postMessage = ({ message }) => logs.push(message);
  const present = (tsUs, arrival, now) => {
    context.traceIntelFrameGap(tsUs, arrival, now);
    vm.runInContext(`lastPresentMs = ${now}`, context);
  };
  present(1000000, 1000, 1020);
  present(3000000, 3000, 3020);
  assert.equal(logs.length, 0);
  present(3020000, 3020, 3300);
  present(3040000, 3040, 3510);
  assert.equal(logs.length, 1);
  assert.match(logs[0], /源=20ms 收=20ms 画=280ms/);
});

test('非 Intel 平台队列过载丢 P 帧后进入 waitingForKey，不向解码器喂后续依赖帧', () => {
  const context = worker();
  const decoded = [];
  const msgs = [];
  context.self.postMessage = m => msgs.push(m);
  context.mockDecoder = { state: 'configured', decodeQueueSize: 13, decode: chunk => decoded.push(chunk.type) };
  vm.runInContext(`
    intelMac = false;
    decoder = mockDecoder;
    waitingForKey = false;
  `, context);
  context.feedFrame(false, 1, new Uint8Array(1));
  context.mockDecoder.decodeQueueSize = 1;
  context.feedFrame(false, 2, new Uint8Array(1));
  assert.deepEqual(decoded, []);
  assert.equal(vm.runInContext('waitingForKey', context), true);
  assert.ok(msgs.some(m => m.type === 'requestIdr'));
});

test('Worker rAF 停滞进入兜底后，定期探测恢复 VSync 且取消过期 rAF', () => {
  let nowMs = 1000;
  let nextRafId = 1;
  const rafs = new Map();
  let watchdogCb = null;
  const cancelled = [];
  const drawn = [];
  const context = vm.createContext({
    self: {
      postMessage() {},
      requestAnimationFrame(fn) { const id = nextRafId++; rafs.set(id, fn); return id; },
      cancelAnimationFrame(id) { cancelled.push(id); rafs.delete(id); },
    },
    performance: { now: () => nowMs },
    Uint8Array,
    setTimeout(fn) { watchdogCb = fn; return 99; },
    clearTimeout() { watchdogCb = null; },
    EncodedVideoChunk: class { constructor(data) { Object.assign(this, data); } },
  });
  vm.runInContext(source, context);
  context.drawVideoFrame = frame => drawn.push(frame.timestamp);
  const mk = ts => ({ timestamp: ts, close() {} });

  // 连续 2 次 watchdog 超时进入兜底模式，并取消过期的 rAF 回调
  context.enqueueRenderFrame(mk(1));
  watchdogCb();
  context.enqueueRenderFrame(mk(2));
  watchdogCb();
  assert.equal(vm.runInContext('rafStallCount', context), 2);
  assert.deepEqual(cancelled, [1, 2]);
  assert.deepEqual(drawn, [1, 2]);

  // 3 秒后触发探测 rAF，当浏览器恢复 rAF 回调时清零 rafStallCount 恢复 VSync
  nowMs += 3100;
  context.enqueueRenderFrame(mk(3));
  assert.equal(rafs.size, 1);
  const probeFn = [...rafs.values()][0];
  probeFn();
  assert.equal(vm.runInContext('rafStallCount', context), 0);
});
