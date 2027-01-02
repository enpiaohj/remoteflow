using System.Diagnostics;
using System.Runtime.InteropServices;
using RemoteFlow.Infrastructure.Windows.WinStream;
using Xunit;
using Xunit.Abstractions;

namespace RemoteFlow.IntegrationTests;

public sealed class WinStreamWindowsTests(ITestOutputHelper output)
{
    [Fact]
    public void Nv12_scaled_bilinear_keeps_corners_and_interpolates_all_channels()
    {
        byte[] bgra = [0, 0, 0, 255, 0, 0, 255, 255, 0, 255, 0, 255, 255, 255, 255, 255];
        var nv12 = new byte[8 * 8 * 3 / 2];
        MediaFoundationH264Encoder.ConvertBgraToNv12(bgra, 2, 2, 8, nv12, 8, 8);
        Assert.Equal(16, nv12[0]);
        Assert.Equal(63, nv12[7]);
        Assert.Equal(172, nv12[56]);
        Assert.Equal(235, nv12[63]);
        Assert.Equal(128, nv12[64]);
        Assert.Equal(128, nv12[65]);
        Assert.Equal(127, nv12[94]); // 现有 BT.709 整数 U 系数和为 -1，与原尺寸白色一致。
        Assert.Equal(128, nv12[95]);
        // (3,3) 对应原图 (0.375,0.375)，RGB 为 (96,96,36)。
        Assert.Equal(95, nv12[27]);
    }

    [Fact]
    public void Deferred_display_retries_use_uptime_even_in_a_new_session()
    {
        long uptime = 432_000_000;
        var retry = new WinStreamHostSessionFactory.DisplayRetry(() => uptime);
        Assert.True(retry.IsDue);
        for (var i = 0; i < 3; i++)
        {
            retry.Defer();
            uptime += 1999;
            Assert.False(retry.IsDue);
            uptime++;
            Assert.True(retry.IsDue);
        }
        retry.Defer();
        retry.Reset();
        Assert.True(retry.IsDue);
    }

    [Theory]
    [InlineData(2880, 1514, 2880, 1514)]
    [InlineData(2881, 1515, 2880, 1514)]
    [InlineData(1440, 900, 1440, 810)]
    [InlineData(1080, 1920, 1080, 608)]
    [InlineData(7680, 4320, 3840, 2160)]
    public void Secure_video_fills_nearby_aspects_but_preserves_wide_differences(int w, int h, int ew, int eh)
    {
        Assert.Equal((ew, eh), WinStreamHostSessionFactory.SecureVideoSize(2560, 1440, w, h));
    }

    [Fact]
    public void DxgiOutputDesc_layout_matches_native_x64_and_has_no_managed_references()
    {
        // 回归（v2.0 审查）：函数指针调用不走封送，该结构必须 blittable 且与原生 96 字节一致，
        // 含 string 引用字段的 32 字节布局会让 GetDesc 越界破坏内存。
        Assert.False(DxgiScreenCapture.OutputDescHasNoManagedReferencesForTests());
        if (IntPtr.Size == 8)
        {
            Assert.Equal(96, DxgiScreenCapture.OutputDescNativeSizeForTests());
        }
    }

    [Fact]
    public void Win32InputInjector_relative_mouse_input_struct_is_40_bytes_on_x64_and_omits_absolute_flag()
    {
        if (IntPtr.Size == 8)
        {
            Assert.Equal(40, Marshal.SizeOf<Win32InputInjector.INPUT>());
        }

        var inputs = Win32InputInjector.BuildRelativeMouseInputs(
            dx: -42, dy: 19,
            buttonMask: 0x01, buttonEdge: 0x01,
            wheelDelta: 120,
            hasMove: true);

        Assert.Equal(3, inputs.Count); // move + left down + wheel
        Assert.Equal(Win32InputInjector.InputMouse, inputs[0].Type);
        Assert.Equal(-42, inputs[0].Union.Mouse.Dx);
        Assert.Equal(19, inputs[0].Union.Mouse.Dy);
        Assert.Equal(Win32InputInjector.MouseEventFMove, inputs[0].Union.Mouse.Flags);
        Assert.Equal(0u, inputs[0].Union.Mouse.Flags & Win32InputInjector.MouseEventFAbsolute);
        Assert.Equal(Win32InputInjector.MouseEventFLeftDown, inputs[1].Union.Mouse.Flags);
        Assert.Equal(Win32InputInjector.MouseEventFWheel, inputs[2].Union.Mouse.Flags);

        // 中文输入法标点符号（如 ，。！？@#）Unicode 注入结构校验：成对 KEYEVENTF_UNICODE down + up，VirtualKey=0
        var uni = Win32InputInjector.BuildUnicodeTextInputs("，!@");
        Assert.Equal(6, uni.Count);
        Assert.Equal(Win32InputInjector.InputKeyboard, uni[0].Type);
        Assert.Equal((ushort)0, uni[0].Union.Keyboard.VirtualKey);
        Assert.Equal((ushort)'，', uni[0].Union.Keyboard.ScanCode);
        Assert.Equal(Win32InputInjector.KeyEventFUnicode, uni[0].Union.Keyboard.Flags);
        Assert.Equal(Win32InputInjector.KeyEventFUnicode | Win32InputInjector.KeyEventFKeyUp, uni[1].Union.Keyboard.Flags);
    }

    [Fact]
    public void Win32RawInputCapture_button_state_machine_tracks_press_and_release_edges()
    {
        using var cap = new Win32RawInputCapture();
        var (m1, e1) = cap.UpdateMouseButtons(0x0001); // Left down
        Assert.Equal((byte)0x01, m1);
        Assert.Equal((byte)0x01, e1);

        var (m2, e2) = cap.UpdateMouseButtons(0x0004); // Right down while left held
        Assert.Equal((byte)0x03, m2);
        Assert.Equal((byte)0x02, e2);

        var (m3, e3) = cap.UpdateMouseButtons(0x0002); // Left up
        Assert.Equal((byte)0x02, m3);
        Assert.Equal((byte)0x01, e3);
    }

    [Fact]
    public void DxgiScreenCapture_enumerates_at_least_one_monitor()
    {
        var monitors = DxgiScreenCapture.EnumerateMonitors();
        Assert.NotEmpty(monitors);
        Assert.All(monitors, m =>
        {
            Assert.True(m.Width > 0);
            Assert.True(m.Height > 0);
        });
    }

    [Fact]
    public void Nv12_chroma_uses_both_scanlines_of_each_block()
    {
        byte[] bgra = [0, 0, 0, 255, 0, 0, 0, 255, 255, 0, 0, 255, 255, 0, 0, 255];
        var nv12 = new byte[6];
        MediaFoundationH264Encoder.ConvertBgraToNv12(bgra, 2, 2, 8, nv12, 2, 2);
        Assert.Equal(new byte[] { 16, 16, 32, 32, 184, 123 }, nv12);
    }

    [Fact]
    public async Task VideoSender_waits_for_key_after_queue_overflow()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sender = new WinStreamVideoSender((packet, _) =>
        {
            var id = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(packet.Span[1..]);
            if (id == 2) started.TrySetResult();
            if (id == 10) resumed.TrySetResult();
            return ValueTask.CompletedTask;
        }, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        var key = new EncodedVideoFrame([1], true);
        var delta = new EncodedVideoFrame([2], false);
        Assert.False(sender.TryEnqueue(delta, 1, false, 8_000));
        // 队列容量 6 槽：入队 6 帧填满，第 7 帧溢出并置位 NeedsKeyFrame。
        Assert.True(sender.TryEnqueue(key, 2, false, 8_000));
        Assert.True(sender.TryEnqueue(delta, 3, false, 8_000));
        Assert.True(sender.TryEnqueue(delta, 4, false, 8_000));
        Assert.True(sender.TryEnqueue(delta, 5, false, 8_000));
        Assert.True(sender.TryEnqueue(delta, 6, false, 8_000));
        Assert.True(sender.TryEnqueue(delta, 7, false, 8_000));
        Assert.False(sender.TryEnqueue(delta, 8, false, 8_000));
        Assert.True(sender.NeedsKeyFrame);

        using var cts = new CancellationTokenSource();
        var worker = sender.RunAsync(cts.Token);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(sender.TryEnqueue(delta, 9, false, 8_000));
            Assert.True(sender.TryEnqueue(key, 10, false, 8_000));
            await resumed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            cts.Cancel();
            await worker.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public void MediaFoundationH264Encoder_encodes_synthetic_bgra_frames_into_real_annexb_h264()
    {
        const int w = 1280;
        const int h = 720;
        var bgra = new byte[w * h * 4];

        var sw = Stopwatch.StartNew();
        using var encoder = new MediaFoundationH264Encoder(w, h, fps: 60, bitrateKbps: 6000);
        var initMs = sw.ElapsedMilliseconds;
        var encodedFrames = new List<EncodedVideoFrame>();
        sw.Restart();

        for (int f = 0; f < 10; f++)
        {
            // 每帧填入略有变化的彩色渐变图案，触发真实编码输出。
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    var idx = (y * w + x) * 4;
                    bgra[idx] = (byte)((x + f * 17) & 0xFF);
                    bgra[idx + 1] = (byte)((y + f * 9) & 0xFF);
                    bgra[idx + 2] = (byte)((x ^ y ^ (f * 31)) & 0xFF);
                    bgra[idx + 3] = 255;
                }
            }

            var encoded = encoder.EncodeBgra(bgra, w, h, w * 4);
            if (encoded is { AnnexBData.Length: > 0 })
            {
                encodedFrames.Add(encoded.Value);
            }
        }

        output.WriteLine($"Encoder={encoder.EncoderName} IsHardware={encoder.IsHardware} IsHevc={encoder.IsHevc} InitMs={initMs} Enc10FramesMs={sw.ElapsedMilliseconds} Frames={encodedFrames.Count} InHr=0x{encoder.LastProcessInputHr:X8} OutHr=0x{encoder.LastProcessOutputHr:X8} EvHr=0x{encoder.LastEventHr:X8} EvType={encoder.LastEventType} NeedIn={encoder.NeedInputSeen} HaveOut={encoder.HaveOutputSeen}");

        Assert.NotEmpty(encodedFrames);
        Assert.Contains(encodedFrames, f => f.IsKeyFrame);
        // 校验标准 Annex-B 起始码（00 00 01 或 00 00 00 01）
        Assert.All(encodedFrames, f =>
        {
            var d = f.AnnexBData;
            var hasStartCode = d.Length >= 4 && d[0] == 0 && d[1] == 0 && (d[2] == 1 || (d[2] == 0 && d[3] == 1));
            Assert.True(hasStartCode, "输出帧必须包含有效 H.264 Annex-B 起始码");
        });
    }

    [Fact]
    public void MediaFoundationEncoder_prefers_hardware_hevc_and_encodes_valid_annexb()
    {
        const int w = 1280;
        const int h = 720;
        var bgra = new byte[w * h * 4];

        var sw = Stopwatch.StartNew();
        using var encoder = new MediaFoundationH264Encoder(w, h, fps: 60, bitrateKbps: 6000, preferHevc: true);
        var initMs = sw.ElapsedMilliseconds;
        var encodedFrames = new List<EncodedVideoFrame>();
        sw.Restart();

        for (int f = 0; f < 10; f++)
        {
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    var idx = (y * w + x) * 4;
                    bgra[idx] = (byte)((x + f * 17) & 0xFF);
                    bgra[idx + 1] = (byte)((y + f * 9) & 0xFF);
                    bgra[idx + 2] = (byte)((x ^ y ^ (f * 31)) & 0xFF);
                    bgra[idx + 3] = 255;
                }
            }

            var encoded = encoder.EncodeBgra(bgra, w, h, w * 4);
            if (encoded is { AnnexBData.Length: > 0 })
            {
                encodedFrames.Add(encoded.Value);
            }
        }

        output.WriteLine($"Encoder={encoder.EncoderName} IsHardware={encoder.IsHardware} IsHevc={encoder.IsHevc} InitMs={initMs} Enc10FramesMs={sw.ElapsedMilliseconds} Frames={encodedFrames.Count}");

        Assert.NotEmpty(encodedFrames);
        Assert.Contains(encodedFrames, f => f.IsKeyFrame);
        Assert.All(encodedFrames, f =>
        {
            var d = f.AnnexBData;
            var hasStartCode = d.Length >= 4 && d[0] == 0 && d[1] == 0 && (d[2] == 1 || (d[2] == 0 && d[3] == 1));
            Assert.True(hasStartCode, "输出帧必须包含有效 Annex-B 起始码");
        });
        // 同分辨率原地切换画质档位（Balanced -> Ultra -> Balanced）：不销毁 MFT，应成功返回并继续编码
        Assert.True(encoder.UpdateQualityProfile(50_000));
        Assert.True(encoder.UpdateQualityProfile(28_000));
        var postSwitchFrames = 0;
        for (int f = 0; f < 6; f++)
        {
            var encoded = encoder.EncodeBgra(bgra, w, h, w * 4);
            if (encoded is { AnnexBData.Length: > 0 }) postSwitchFrames++;
        }
        Assert.True(postSwitchFrames > 0, "原地更新画质档位后编码器必须继续产出有效视频帧");
    }

    [Fact]
    public void LosslessPatchEncoder_emits_valid_png_and_diffs_only_changed_tiles()
    {
        const int w = 1024;
        const int h = 512;
        var stride = w * 4;
        var bgra = new byte[h * stride];

        // 填入高对比度文字模拟条纹（深底 + 亮绿/白色锐利像素）
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                var i = y * stride + x * 4;
                bgra[i] = 28;      // B
                bgra[i + 1] = 30;  // G
                bgra[i + 2] = 34;  // R
                bgra[i + 3] = 255; // A
                if (x % 32 == 0 && y % 8 < 4)
                {
                    bgra[i] = 90;
                    bgra[i + 1] = 220;
                    bgra[i + 2] = 110;
                }
            }
        }

        var encoder = new LosslessPatchEncoder();
        // 首次全帧应产生 4x2 = 8 个有效 256×256 PNG 瓦片
        var first = encoder.EncodeChangedTiles(bgra, w, h, stride, forceAll: true);
        Assert.Equal(8, first.Count);
        foreach (var tile in first)
        {
            Assert.True(tile.PngBytes.Length > 33 && tile.PngBytes.Length <= LosslessPatchEncoder.MaxTilePngBytes);
            Assert.Equal([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], tile.PngBytes[..8]);
            Assert.Equal("IHDR", System.Text.Encoding.ASCII.GetString(tile.PngBytes, 12, 4));
            Assert.Equal("IEND", System.Text.Encoding.ASCII.GetString(tile.PngBytes, tile.PngBytes.Length - 8, 4));
        }

        // 未变化帧应输出 0 个脏瓦片（仅改变 alpha 字节也应忽略）
        bgra[3] = 128;
        var unchanged = encoder.EncodeChangedTiles(bgra, w, h, stride);
        Assert.Empty(unchanged);

        Assert.True(LosslessPatchEncoder.MaxTilePngBytes <= 64_000, "单瓦片 PNG 上限应控制在 64KB 内以保护控制流");
        Assert.True(LosslessPatchEncoder.MaxWaveTotalBytes <= 300_000, "单波补丁总字节预算应控制在 300KB 内防止阻塞画质切换");

        // 自适应 XOR FEC 策略校验：关键帧 / 大帧 / 丢包恢复窗口始终开启 FEC，零丢包小 P 帧省去冗余校验片
        Assert.True(WinStreamVideoSender.ShouldAddXorParity(isKeyFrame: true, payloadBytes: 1500, recentLossActive: false));
        Assert.True(WinStreamVideoSender.ShouldAddXorParity(isKeyFrame: false, payloadBytes: 1500, recentLossActive: true));
        Assert.True(WinStreamVideoSender.ShouldAddXorParity(isKeyFrame: false, payloadBytes: 15_000, recentLossActive: false));
        Assert.False(WinStreamVideoSender.ShouldAddXorParity(isKeyFrame: false, payloadBytes: 2400, recentLossActive: false));

        // 仅修改 (512, 256) 瓦片中的 1 个 RGB 像素 → 只重编 1 个 256×256 脏瓦片且位置准确
        var pxIdx = (300 * stride) + (700 * 4);
        bgra[pxIdx] = 255;
        bgra[pxIdx + 1] = 10;
        bgra[pxIdx + 2] = 200;
        var dirty = encoder.EncodeChangedTiles(bgra, w, h, stride);
        Assert.Single(dirty);
        Assert.Equal(512, dirty[0].X);
        Assert.Equal(256, dirty[0].Y);
        Assert.Equal(256, dirty[0].Width);
        Assert.Equal(256, dirty[0].Height);

        // 校验首块 PNG 解压并反演 Sub 滤波后 RGB 与源像素逐位无损一致
        var firstTile = first[0];
        var idatLen = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(firstTile.PngBytes.AsSpan(33, 4));
        Assert.Equal("IDAT", System.Text.Encoding.ASCII.GetString(firstTile.PngBytes, 37, 4));
        using var idatStream = new MemoryStream(firstTile.PngBytes, 41, idatLen);
        using var zlib = new System.IO.Compression.ZLibStream(idatStream, System.IO.Compression.CompressionMode.Decompress);
        using var rawOut = new MemoryStream();
        zlib.CopyTo(rawOut);
        var raw = rawOut.ToArray();
        var rowLen = 1 + firstTile.Width * 3;
        Assert.Equal(rowLen * firstTile.Height, raw.Length);
        Assert.Equal(1, raw[0]); // Sub filter

        // 校验第 0 行像素逐位无损（Sub 逆运算）
        byte r = 0, g = 0, b = 0;
        for (int x = 0; x < firstTile.Width; x++)
        {
            r = unchecked((byte)(r + raw[1 + x * 3]));
            g = unchecked((byte)(g + raw[1 + x * 3 + 1]));
            b = unchecked((byte)(b + raw[1 + x * 3 + 2]));
            var si = (firstTile.Y * stride) + (firstTile.X + x) * 4;
            Assert.Equal(bgra[si + 2], r);
            Assert.Equal(bgra[si + 1], g);
            Assert.Equal(bgra[si], b);
        }

        // 当某个已补丁瓦片变为不可压缩随机噪点（> MaxTilePngBytes）时，应产出 EraseRects 通知前端擦除旧缓存，避免局部画面冻住
        var rng = new Random(42);
        for (int y = 0; y < 256; y++)
        {
            for (int x = 0; x < 256; x++)
            {
                var ni = y * stride + x * 4;
                bgra[ni] = (byte)rng.Next(256);
                bgra[ni + 1] = (byte)rng.Next(256);
                bgra[ni + 2] = (byte)rng.Next(256);
                bgra[ni + 3] = 255;
            }
        }
        var batch = encoder.EncodeChangedBatch(bgra, w, h, stride);
        Assert.Empty(batch.Tiles);
        var erased = Assert.Single(batch.EraseRects);
        Assert.Equal(new LosslessPatchRect(0, 0, 256, 256), erased);

        // 纯深灰 UI 留白背景瓦片（无文字锐边但平坦度 >= 85%，PNG 仅几百字节）应判为 3 并补齐，不得跳过挖洞
        var solidBgra = new byte[256 * 256 * 4];
        for (int i = 0; i < solidBgra.Length; i += 4)
        {
            solidBgra[i] = 52;
            solidBgra[i + 1] = 44;
            solidBgra[i + 2] = 40;
            solidBgra[i + 3] = 255;
        }
        Assert.Equal(3, LosslessPatchEncoder.ClassifyTileForLosslessPatch(solidBgra, 256 * 4, 0, 0, 256, 256));
        var solidEncoder = new LosslessPatchEncoder();
        var solidBatch = solidEncoder.EncodeChangedBatch(solidBgra, 256, 256, 256 * 4, forceAll: true);
        var solidTile = Assert.Single(solidBatch.Tiles);
        Assert.True(solidTile.PngBytes.Length <= 8_192);
    }

    [Fact]
    public void LosslessPatchEncoder_multi_wave_completes_all_tiles_without_dropping_budget_overflow()
    {
        const int w = 1024;
        const int h = 512;
        var stride = w * 4;
        var bgra = new byte[h * stride];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                var i = y * stride + x * 4;
                bgra[i] = 24;
                bgra[i + 1] = 26;
                bgra[i + 2] = 30;
                bgra[i + 3] = 255;
                if ((x % 16 == 0 || y % 12 == 0) && ((x / 4 + y / 4) % 3 == 0))
                {
                    bgra[i] = (byte)((x * 7 + y) & 0xFF);
                    bgra[i + 1] = 230;
                    bgra[i + 2] = (byte)((y * 5 + x) & 0xFF);
                }
            }
        }

        var encoder = new LosslessPatchEncoder();
        var covered = new HashSet<(int X, int Y)>();
        var waves = 0;
        var hasMore = true;
        while (hasMore && waves < 16)
        {
            var batch = encoder.EncodeChangedBatch(bgra, w, h, stride, forceAll: waves == 0, ultraMode: true, maxWaveBytesOverride: 3_000);
            waves++;
            foreach (var t in batch.Tiles)
                Assert.True(covered.Add((t.X, t.Y)), $"瓦片 ({t.X},{t.Y}) 不应被重复发送");
            hasMore = batch.HasMore;
        }

        Assert.False(hasMore);
        Assert.True(waves >= 2, $"应通过多波渐进补完，实际 waves={waves}");
        Assert.Equal(8, covered.Count);
        var finalCheck = encoder.EncodeChangedBatch(bgra, w, h, stride, forceAll: false, ultraMode: true);
        Assert.Empty(finalCheck.Tiles);
        Assert.False(finalCheck.HasMore);
    }

    [Fact]
    public void Dxgi_staging_snapshot_and_patch_encode_on_live_gpu()
    {
        using var capture = new DxgiScreenCapture(0);
        output.WriteLine($"UsingDxgi={capture.UsingDxgi} Mon={capture.ActiveMonitor.Width}x{capture.ActiveMonitor.Height}");
        if (!capture.UsingDxgi) return;

        // 测试真实 GPU 采集 -> 异步 DMA 快照 -> 180ms 后无阻塞回读 -> 无损 PNG 编码
        IntPtr tex = IntPtr.Zero;
        int w = 0, h = 0;
        bool ok = false;
        for (int i = 0; i < 10 && !ok; i++)
        {
            ok = capture.TryAcquireGpuTexture(100, out tex, out w, out h, out _);
        }
        output.WriteLine($"TryAcquireGpuTexture ok={ok} {w}x{h}");
        if (!ok) return;

        capture.QueueStagingSnapshot(tex);
        capture.ReleaseGpuTexture(tex);
        Thread.Sleep(50);

        Assert.True(capture.TryReadStagingSnapshot(out var snap));
        var patchEnc = new LosslessPatchEncoder();
        var sw = Stopwatch.StartNew();
        var tiles = patchEnc.EncodeChangedTiles(snap.BgraBuffer, snap.Width, snap.Height, snap.Stride, forceAll: true);
        sw.Stop();
        var totalBytes = tiles.Sum(t => t.PngBytes.Length);
        var maxTile = tiles.Count > 0 ? tiles.Max(t => t.PngBytes.Length) : 0;
        output.WriteLine($"Snap={snap.Width}x{snap.Height} Tiles={tiles.Count} TotalBytes={totalBytes} MaxTile={maxTile} EncodeMs={sw.ElapsedMilliseconds}");
        Assert.NotEmpty(tiles);
    }

    [Fact]
    public void MediaFoundationEncoder_gpu_rapid_quality_switch_dispose_does_not_crash()
    {
        using var capture = new DxgiScreenCapture(0);
        if (!capture.UsingDxgi || capture.D3DDeviceForEncoder == IntPtr.Zero) return;

        int[] bitrates = [12_000, 28_000, 50_000, 28_000, 50_000, 12_000, 50_000, 28_000];
        var w = Math.Max(64, capture.ActiveMonitor.Width & ~1);
        var h = Math.Max(64, capture.ActiveMonitor.Height & ~1);
        var sw = Stopwatch.StartNew();

        foreach (var kbps in bitrates)
        {
            using var encoder = new MediaFoundationH264Encoder(w, h, fps: 60, bitrateKbps: kbps, d3dDeviceForGpu: capture.D3DDeviceForEncoder, preferHevc: false);
            for (int f = 0; f < 3; f++)
            {
                if (capture.TryAcquireGpuTexture(33, out var tex, out var gw, out var gh, out _))
                {
                    try
                    {
                        capture.QueueStagingSnapshot(tex);
                        _ = encoder.EncodeGpuTexture(tex, gw, gh, capture.D3DDeviceForEncoder, capture.D3DContextForEncoder);
                    }
                    finally
                    {
                        capture.ReleaseGpuTexture(tex);
                    }
                }
            }
            _ = capture.TryReadStagingSnapshot(out _);
        }

        output.WriteLine($"Rapid GPU switch+dispose {bitrates.Length}x completed cleanly in {sw.ElapsedMilliseconds}ms ({w}x{h})");
    }

    [Fact]
    public void Inspect_nvidia_h264_mft_profile_and_codecapi_output_bitrate()
    {
        // 对比 6Mbps / 28Mbps / 50Mbps 在真实 RTX 4060 NVIDIA H.264 MFT 下的实际 SPS Profile 与 IDR/P 帧大小
        const int w = 1920;
        const int h = 1080;
        var bgra = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                var i = (y * w + x) * 4;
                bgra[i] = (byte)((x * 7 + y * 3) & 0xFF);
                bgra[i + 1] = (byte)((y * 11 + x * 5) & 0xFF);
                bgra[i + 2] = (byte)(((x ^ y) * 13) & 0xFF);
                bgra[i + 3] = 255;
            }
        }

        foreach (var kbps in new[] { 6_000, 28_000, 50_000 })
        {
            using var enc = new MediaFoundationH264Encoder(w, h, fps: 60, bitrateKbps: kbps, preferHevc: false);
            var idrBytes = 0;
            var spsProfile = -1;
            var totalBytes = 0;
            var frames = 0;
            for (int f = 0; f < 6; f++)
            {
                var fr = enc.EncodeBgra(bgra, w, h, w * 4);
                if (fr is { AnnexBData.Length: > 0 })
                {
                    frames++;
                    totalBytes += fr.Value.AnnexBData.Length;
                    if (fr.Value.IsKeyFrame && idrBytes == 0)
                    {
                        idrBytes = fr.Value.AnnexBData.Length;
                        var d = fr.Value.AnnexBData;
                        for (int k = 0; k + 5 < d.Length; k++)
                        {
                            if (d[k] == 0 && d[k + 1] == 0 && (d[k + 2] == 1 || (d[k + 2] == 0 && d[k + 3] == 1)))
                            {
                                var n = d[k + 2] == 1 ? k + 3 : k + 4;
                                if ((d[n] & 0x1F) == 7) { spsProfile = d[n + 1]; break; }
                            }
                        }
                    }
                }
            }
            output.WriteLine($"kbps={kbps} enc={enc.EncoderName} frames={frames} idrBytes={idrBytes} totalBytes={totalBytes} spsProfile={spsProfile} (100=High,77=Main)");
        }
    }

    [Fact]
    public async Task WinStreamBrokerProtocol_frame_header_shared_memory_and_service_args_work()
    {
        // 1. 帧头编解码与越界保护
        var buf = new byte[27];
        WinStreamBrokerProtocol.WriteFrameHeader(buf, 1920, 1080, 1920 * 4, 2, 1, cursorHidden: true, isSecureDesktop: true, frameSeq: 42);
        Assert.True(WinStreamBrokerProtocol.TryReadFrameHeader(
            buf, out var w, out var h, out var stride, out var disp, out var act, out var cur, out var sec, out var seq));
        Assert.Equal((1920, 1080, 1920 * 4, 2, 1, true, true, 42), (w, h, stride, disp, act, cur, sec, seq));

        // 2. 消息封装与流读取
        var msgBytes = WinStreamBrokerProtocol.BuildMessage(WinStreamBrokerProtocol.MsgSendCtrlAltDel);
        using var ms = new MemoryStream(msgBytes);
        var decoded = await WinStreamBrokerProtocol.ReadMessageAsync(ms, CancellationToken.None);
        Assert.NotNull(decoded);
        Assert.Single(decoded);
        Assert.Equal(WinStreamBrokerProtocol.MsgSendCtrlAltDel, decoded[0]);

        // 3. 共享内存零拷贝读写闭环（Local 命名空间免 SYSTEM 权限）
        var testShmName = $@"Local\RemoteFlow.Test.Shm.{Guid.NewGuid():N}";
        using var writer = WinStreamSharedMemory.CreateWritable(testShmName, capacity: 4096);
        Assert.NotNull(writer);
        using var reader = WinStreamSharedMemory.OpenReadOnly(testShmName, capacity: 4096);
        Assert.NotNull(reader);

        var src = new byte[512];
        new Random(123).NextBytes(src);
        writer.WriteFrameBytes(src);
        var dst = new byte[512];
        reader.ReadFrameBytes(dst, dst.Length);
        Assert.Equal(src, dst);

        // 4. 服务命令参数分流识别
        Assert.True(WinStreamServiceEntry.IsWinStreamServiceCommand([WinStreamServiceEntry.ServiceArgument]));
        Assert.True(WinStreamServiceEntry.IsWinStreamServiceCommand([WinStreamServiceEntry.WorkerArgument]));
        Assert.True(WinStreamServiceEntry.IsWinStreamServiceCommand([WinStreamServiceEntry.InstallArgument]));
        Assert.True(WinStreamServiceEntry.IsWinStreamServiceCommand([WinStreamServiceEntry.UninstallArgument]));
        Assert.False(WinStreamServiceEntry.IsWinStreamServiceCommand(["--startup"]));
        Assert.False(WinStreamServiceEntry.IsWinStreamServiceCommand([]));
    }

    [Fact]
    public void DxgiScreenCapture_dwm_composite_fallback_renders_non_empty_desktop_and_culls_occluded_rects()
    {
        // 1. 遮挡剔除几何逻辑：被上层不透明窗口完全覆盖的底层窗口必须被剔除，未被完全覆盖的任务栏必须保留
        var opaques = new List<DxgiScreenCapture.RECT>
        {
            new() { Left = 0, Top = 0, Right = 1920, Bottom = 870 },
        };
        Assert.True(DxgiScreenCapture.IsRectCoveredByAny(new() { Left = 100, Top = 100, Right = 800, Bottom = 600 }, opaques));
        Assert.False(DxgiScreenCapture.IsRectCoveredByAny(new() { Left = 0, Top = 870, Right = 1920, Bottom = 930 }, opaques));

        // 2. 真实桌面下执行合盖/熄屏 DWM 合成路径，应产出完整非全黑/非纯灰的 BGRA32 帧（含任务栏与窗口）
        using var capture = new DxgiScreenCapture(0);
        var frame = capture.CaptureDwmCompositeFrameForTests();
        Assert.NotNull(frame);
        var f = frame.Value;
        Assert.True(f.Width >= 640 && f.Height >= 480);
        Assert.Equal(f.Width * 4, f.Stride);
        Assert.True(f.BgraBuffer.Length >= f.Stride * f.Height);

        var distinctPixels = 0;
        var b0 = f.BgraBuffer[0];
        var g0 = f.BgraBuffer[1];
        var r0 = f.BgraBuffer[2];
        for (int y = 0; y < f.Height; y += 8)
        {
            for (int x = 0; x < f.Width; x += 16)
            {
                var idx = y * f.Stride + x * 4;
                if (Math.Abs(f.BgraBuffer[idx] - b0) + Math.Abs(f.BgraBuffer[idx + 1] - g0) + Math.Abs(f.BgraBuffer[idx + 2] - r0) > 20)
                    distinctPixels++;
            }
        }
        output.WriteLine($"DwmCompositeFrame={f.Width}x{f.Height} distinctSamples={distinctPixels}");
        Assert.True(distinctPixels > 50, "DWM 窗口合成帧应包含真实桌面/任务栏/应用像素而非纯色画面");
    }

    [Fact]
    public void WinStreamVirtualDisplayManager_embeds_signed_driver_and_builds_valid_settings_xml()
    {
        Assert.True(WinStreamVirtualDisplayManager.HasEmbeddedDriverPayload(), "必须内嵌已签名的 MttVDD 虚拟显示驱动包");

        var xml = WinStreamVirtualDisplayManager.BuildVddSettingsXml(2560, 1600);
        Assert.Contains("<count>1</count>", xml);
        Assert.Contains("<width>1920</width><height>1080</height>", xml);
        Assert.Contains("<width>2560</width><height>1600</height>", xml);
        Assert.Contains("<HardwareCursor>true</HardwareCursor>", xml);

        var xmlCustom = WinStreamVirtualDisplayManager.BuildVddSettingsXml(1920, 930);
        Assert.Contains("<width>1920</width><height>930</height>", xmlCustom);
        // 主控端适配分辨率应置顶首位，实现虚拟屏 1:1 零滚条自适应
        Assert.True(xmlCustom.IndexOf("<width>1920</width><height>930</height>", StringComparison.Ordinal)
            < xmlCustom.IndexOf("<width>1920</width><height>1080</height>", StringComparison.Ordinal));
        Assert.Equal((1920, 930), WinStreamVirtualDisplayManager.NormalizeTargetResolution(1921, 931));
        Assert.Equal((960, 540), WinStreamVirtualDisplayManager.NormalizeTargetResolution(961, 541));
        Assert.Equal((1920, 1080), WinStreamVirtualDisplayManager.NormalizeTargetResolution(0, 0));

        // 锁屏全黑帧快速检测验证
        var blackBuf = new byte[64 * 64 * 4];
        Assert.True(WinStreamConsoleWorker.IsFrameAllBlack(new CapturedFrame(blackBuf, 64, 64, 64 * 4, false, false)));
        for (int y = 28; y < 36; y++)
            for (int x = 28; x < 36; x++)
                blackBuf[(y * 64 + x) * 4 + 2] = 200;
        Assert.False(WinStreamConsoleWorker.IsFrameAllBlack(new CapturedFrame(blackBuf, 64, 64, 64 * 4, false, false)));

        // 真实解压内嵌驱动的 MttVDD.dll 并验证可提取 SignPath Foundation 代码签名证书
        var tmpDir = Path.Combine(Path.GetTempPath(), $"rf-vdd-cert-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            using var res = typeof(WinStreamVirtualDisplayManager).Assembly
                .GetManifestResourceStream(WinStreamVirtualDisplayManager.EmbeddedResourceName);
            Assert.NotNull(res);
            using var zip = new System.IO.Compression.ZipArchive(res!, System.IO.Compression.ZipArchiveMode.Read);
            // 兼容版驱动从 options 读取设置。按随包模板验证，支持 iddcx 的驱动仍需启用 D3D12。
            var templateEntry = zip.GetEntry("vdd_settings.xml");
            Assert.NotNull(templateEntry);
            using var templateStream = templateEntry.Open();
            var template = System.Xml.Linq.XElement.Load(templateStream);
            var generated = System.Xml.Linq.XElement.Parse(xml);
            if (template.Element("iddcx") is not null)
                Assert.Contains("<D3D12SwapChain>true</D3D12SwapChain>", xml);
            else
            {
                var options = Assert.IsType<System.Xml.Linq.XElement>(template.Element("options"));
                foreach (var option in options.Elements())
                    Assert.Equal(option.Value, generated.Element("options")?.Element(option.Name)?.Value);
            }

            var dllEntry = zip.GetEntry("MttVDD.dll");
            Assert.NotNull(dllEntry);
            var dllOut = Path.Combine(tmpDir, "MttVDD.dll");
            using (var s = dllEntry!.Open())
            using (var fs = File.Create(dllOut))
                s.CopyTo(fs);

            using var cert = WinStreamVirtualDisplayManager.TryReadAuthenticodeCertificate(dllOut);
            Assert.NotNull(cert);
            Assert.Contains("SignPath Foundation", cert!.Subject, StringComparison.OrdinalIgnoreCase);
            output.WriteLine($"Verified embedded MttVDD signer: {cert.Subject} ({cert.Thumbprint[..12]}...)");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void WinStreamVirtualDisplayManager_safe_teardown_blocks_disable_when_lid_closed_or_headless()
    {
        // 核心防 LSM 0xD0000001 死锁不变量：
        // 1. 笔记本合盖（lid=0）时即使枚举到历史残留设备名，也绝不允许禁用 MttVDD 抽走唯一显示输出；
        Assert.False(WinStreamVirtualDisplayManager.ShouldAllowSafeDisable(lidState: 0, forceDisable: false, hasActiveNonVirtualDisplay: true));
        Assert.False(WinStreamVirtualDisplayManager.ShouldAllowSafeDisable(lidState: 0, forceDisable: false, hasActiveNonVirtualDisplay: false));
        // 2. 无合盖传感器（台式机 lid=-1）且无任何活动物理显示器（无头主机）：严禁禁用；
        Assert.False(WinStreamVirtualDisplayManager.ShouldAllowSafeDisable(lidState: -1, forceDisable: false, hasActiveNonVirtualDisplay: false));
        // 3. 笔记本已物理开盖（lid=1）或台式机存在活动物理显示器：允许安全休眠；
        Assert.True(WinStreamVirtualDisplayManager.ShouldAllowSafeDisable(lidState: 1, forceDisable: false, hasActiveNonVirtualDisplay: true));
        Assert.True(WinStreamVirtualDisplayManager.ShouldAllowSafeDisable(lidState: -1, forceDisable: false, hasActiveNonVirtualDisplay: true));
        // 4. 虚拟显示适配器名称过滤校验
        Assert.True(WinStreamVirtualDisplayManager.IsVirtualDisplayDeviceString("Virtual Display Driver"));
        Assert.True(WinStreamVirtualDisplayManager.IsVirtualDisplayDeviceString("MttVDD"));
        Assert.True(WinStreamVirtualDisplayManager.IsVirtualDisplayDeviceString("GameViewer Virtual Display"));
        Assert.False(WinStreamVirtualDisplayManager.IsVirtualDisplayDeviceString("NVIDIA GeForce RTX 4060 Laptop GPU"));

        // 5. 内核电源事件 GUID_LIDSWITCH_STATE_CHANGE 实机探测必须返回合法三态 (-1 / 0 / 1)
        var lid = WinStreamVirtualDisplayManager.TryQueryCurrentLidState();
        Assert.InRange(lid, -1, 1);
        output.WriteLine($"Live GUID_LIDSWITCH_STATE_CHANGE = {lid} (0=Closed, 1=Open, -1=Desktop)");
    }

    [Fact]
    public void Win32HardwareKeyboardHook_routes_punctuation_and_system_hotkeys_safely()
    {
        // 1. 标点符号 / Shift / 字母全部由底层钩子直接消费并透传远端，绝不落入本地中文 IME
        Assert.Equal(Win32HardwareKeyboardHook.KeyRouteDecision.ForwardAndConsume,
            Win32HardwareKeyboardHook.EvaluateKeyDown(0xBC /* VK_OEM_COMMA */, ctrlHeld: false, altHeld: false, isFullScreen: false));
        Assert.Equal(Win32HardwareKeyboardHook.KeyRouteDecision.ForwardAndConsume,
            Win32HardwareKeyboardHook.EvaluateKeyDown(0xBF /* VK_OEM_2 / ? */, ctrlHeld: false, altHeld: false, isFullScreen: false));
        Assert.Equal(Win32HardwareKeyboardHook.KeyRouteDecision.ForwardAndConsume,
            Win32HardwareKeyboardHook.EvaluateKeyDown(0xA0 /* VK_LSHIFT */, ctrlHeld: false, altHeld: false, isFullScreen: false));

        // 2. 系统安全热键路由：F11 放行、Alt+Tab 放行并释放远端按键、Ctrl+Alt+G 切游戏鼠标、全屏 Ctrl+Alt+F12/Home 唤出工具栏
        Assert.Equal(Win32HardwareKeyboardHook.KeyRouteDecision.PassThrough,
            Win32HardwareKeyboardHook.EvaluateKeyDown(Win32HardwareKeyboardHook.VkF11, false, false, false));
        Assert.Equal(Win32HardwareKeyboardHook.KeyRouteDecision.PassThroughAndReleaseRemote,
            Win32HardwareKeyboardHook.EvaluateKeyDown(Win32HardwareKeyboardHook.VkTab, false, altHeld: true, false));
        Assert.Equal(Win32HardwareKeyboardHook.KeyRouteDecision.ToggleGameMouse,
            Win32HardwareKeyboardHook.EvaluateKeyDown(Win32HardwareKeyboardHook.VkG, ctrlHeld: true, altHeld: true, false));
        Assert.Equal(Win32HardwareKeyboardHook.KeyRouteDecision.RevealToolbar,
            Win32HardwareKeyboardHook.EvaluateKeyDown(Win32HardwareKeyboardHook.VkF12, ctrlHeld: true, altHeld: true, isFullScreen: true));
        Assert.Equal(Win32HardwareKeyboardHook.KeyRouteDecision.ForwardAndPassThrough,
            Win32HardwareKeyboardHook.EvaluateKeyDown(Win32HardwareKeyboardHook.VkLMenu, false, false, false));

        // 3. 窗口模式 Win 键放行给本地，全屏模式直通远端
        Assert.Equal(Win32HardwareKeyboardHook.KeyRouteDecision.PassThroughAndReleaseRemote,
            Win32HardwareKeyboardHook.EvaluateKeyDown(Win32HardwareKeyboardHook.VkLWin, false, false, isFullScreen: false));
        Assert.Equal(Win32HardwareKeyboardHook.KeyRouteDecision.ForwardAndConsume,
            Win32HardwareKeyboardHook.EvaluateKeyDown(Win32HardwareKeyboardHook.VkLWin, false, false, isFullScreen: true));

        // 4. Right Shift 扫描码归一化不得误带 E0 扩展位
        Assert.Equal((0x36, false), Win32HardwareKeyboardHook.NormalizeScanCode(Win32HardwareKeyboardHook.VkRShift, 0x36, rawExtended: true));
        Assert.Equal((0x33, false), Win32HardwareKeyboardHook.NormalizeScanCode(0xBC, 0x33, rawExtended: false));
    }

    [Fact]
    public void WindowsResidentP2pProtocol_encrypts_bundle_with_dpapi_and_wipes_on_delete()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"rf-resident-p2p-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        var datPath = Path.Combine(tmpDir, "p2p-host.dat");
        try
        {
            var fakeRefresh = "rf_test_refresh_secret_9876543210";
            var fakeVmk = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
            var bundle = new ResidentP2pHostBundle(
                Enabled: true,
                BaseUrl: "https://appscloud.cn/appscloud/",
                UserId: Guid.NewGuid(),
                AppId: "com.appscloud.remoteflow",
                KeyVersion: 2,
                ClientDeviceId: "0123456789abcdef0123456789abcdef",
                RefreshToken: fakeRefresh,
                VaultMasterKeyBase64: fakeVmk,
                AllowWinStream: true,
                AllowRdp: true,
                AllowSsh: false,
                AllowVnc: false,
                CustomStunServers: "stun.cloudflare.com:3478",
                RelayEnabled: true,
                RelayHost: "relay.example.com",
                RelayPort: 15910,
                RelaySecret: "relay_secret_xyz");

            WindowsResidentP2pProtocol.SaveEncryptedBundle(bundle, datPath);
            Assert.True(File.Exists(datPath));

            // 磁盘密文绝不含明文 RefreshToken、VMK 或 RelaySecret
            var diskBytes = File.ReadAllText(datPath);
            Assert.DoesNotContain(fakeRefresh, diskBytes, StringComparison.Ordinal);
            Assert.DoesNotContain(fakeVmk, diskBytes, StringComparison.Ordinal);
            Assert.DoesNotContain("relay_secret_xyz", diskBytes, StringComparison.Ordinal);

            var loaded = WindowsResidentP2pProtocol.LoadEncryptedBundle(datPath);
            Assert.NotNull(loaded);
            Assert.Equal(bundle.UserId, loaded!.UserId);
            Assert.Equal(bundle.RefreshToken, loaded.RefreshToken);
            Assert.Equal(bundle.VaultMasterKeyBase64, loaded.VaultMasterKeyBase64);
            Assert.Equal(bundle.RelaySecret, loaded.RelaySecret);
            Assert.True(loaded.AllowWinStream);

            WindowsResidentP2pProtocol.DeleteEncryptedBundle(datPath);
            Assert.False(File.Exists(datPath));
            Assert.Null(WindowsResidentP2pProtocol.LoadEncryptedBundle(datPath));
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void WinStreamHostFileReceiver_sanitizes_path_traversal_and_rejects_oversized_files()
    {
        Assert.Equal("evil.exe", WinStreamHostFileReceiver.SanitizeFileName(@"..\..\Windows\System32\evil.exe"));
        Assert.Equal("note.txt", WinStreamHostFileReceiver.SanitizeFileName("/etc/passwd/../../note.txt"));
        Assert.Equal(string.Empty, WinStreamHostFileReceiver.SanitizeFileName(".."));
        Assert.Equal(string.Empty, WinStreamHostFileReceiver.SanitizeFileName("   "));

        using var receiver = new WinStreamHostFileReceiver();
        var (okSize, errSize) = receiver.Begin("id1", "big.iso", 2L * 1024 * 1024 * 1024 + 1);
        Assert.False(okSize);
        Assert.Contains("2048", errSize, StringComparison.Ordinal);

        var (okBad, _) = receiver.Begin("id2", "..", 10);
        Assert.False(okBad);
    }

    [Fact]
    public void DxgiCursorEncoder_decodes_monochrome_color_and_masked_color_to_valid_rgba_png()
    {
        // 1. Monochrome 8x8 (AND+XOR 共 16 行)
        var mono = new byte[16];
        mono[0] = 0x7F; // (0,0) AND=0, XOR=0 => 黑实心；其余透明
        mono[8] = 0x00;
        mono[1] = 0x7F; // (0,1) AND=0, XOR=1 => 白实心
        mono[9] = 0x80;
        Assert.True(DxgiCursorEncoder.TryConvertToRgba(
            DxgiCursorEncoder.ShapeTypeMonochrome, 8, 16, 1, mono, out var monoRgba, out var mw, out var mh));
        Assert.Equal(8, mw);
        Assert.Equal(8, mh);
        Assert.Equal([0, 0, 0, 255], monoRgba[..4]);
        Assert.Equal([255, 255, 255, 255], monoRgba[(8 * 4)..(8 * 4 + 4)]);

        var png = DxgiCursorEncoder.EncodeRgbaPng(monoRgba, mw, mh);
        Assert.Equal([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], png[..8]);
        Assert.Equal(6, png[25]); // IHDR color type = 6 (RGBA)

        // 2. Color 32bpp BGRA 2x2
        var color = new byte[]
        {
            10, 20, 30, 255,  0, 0, 0, 0,
            40, 50, 60, 128,  255, 255, 255, 255,
        };
        Assert.True(DxgiCursorEncoder.TryConvertToRgba(
            DxgiCursorEncoder.ShapeTypeColor, 2, 2, 8, color, out var colRgba, out var cw, out var ch));
        Assert.Equal(2, cw);
        Assert.Equal(2, ch);
        Assert.Equal([30, 20, 10, 255], colRgba[..4]); // BGRA -> RGBA

        // 3. 哈希去重
        var h1 = DxgiCursorEncoder.ComputeHash(DxgiCursorEncoder.ShapeTypeColor, 2, 2, 0, 0, color);
        var h2 = DxgiCursorEncoder.ComputeHash(DxgiCursorEncoder.ShapeTypeColor, 2, 2, 1, 0, color);
        Assert.NotEqual(h1, h2);
    }

    [Fact]
    public void Win32InputInjector_keyboard_scancode_sets_zero_vk_and_os_cursor_capture_works()
    {
        // 1. MSDN/DirectInput 规范：KEYEVENTF_SCANCODE 下 wVk 必须为 0
        var downW = Win32InputInjector.BuildKeyboardInput(0x11, isExtended: false, isKeyUp: false);
        Assert.Equal(Win32InputInjector.InputKeyboard, downW.Type);
        Assert.Equal((ushort)0, downW.Union.Keyboard.VirtualKey);
        Assert.Equal((ushort)0x11, downW.Union.Keyboard.ScanCode);
        Assert.Equal(Win32InputInjector.KeyEventFScanCode, downW.Union.Keyboard.Flags);

        var upRight = Win32InputInjector.BuildKeyboardInput(0x4D, isExtended: true, isKeyUp: true);
        Assert.Equal((ushort)0, upRight.Union.Keyboard.VirtualKey);
        Assert.Equal((ushort)0x4D, upRight.Union.Keyboard.ScanCode);
        Assert.Equal(
            Win32InputInjector.KeyEventFScanCode | Win32InputInjector.KeyEventFExtendedKey | Win32InputInjector.KeyEventFKeyUp,
            upRight.Union.Keyboard.Flags);

        // 2. 游戏模式下 Ctrl+Esc 必须由底层钩子消费并透传远端，绝不弹出本地开始菜单打断游戏鼠标锁定
        Assert.Equal(Win32HardwareKeyboardHook.KeyRouteDecision.ForwardAndConsume,
            Win32HardwareKeyboardHook.EvaluateKeyDown(0x1B /* VK_ESCAPE */, ctrlHeld: true, altHeld: false, isFullScreen: false));

        // 3. Win32 OS 光标提取兜底：若当前桌面存在可见光标，应提取出合法透明 RGBA PNG
        if (DxgiCursorEncoder.TryCaptureOsCursor(out var shape, out _, out _, out _, out var visible) && visible)
        {
            Assert.True(shape.Width is >= 8 and <= 128);
            Assert.True(shape.Height is >= 8 and <= 128);
            var bytes = Convert.FromBase64String(shape.PngBase64);
            Assert.Equal([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], bytes[..8]);
            output.WriteLine($"Captured live OS cursor: {shape.Width}x{shape.Height} hot=({shape.HotSpotX},{shape.HotSpotY}) png={bytes.Length}B");
        }
    }

    [Fact]
    public void WinStreamVirtualHid_embeds_signed_fakerinput_driver_and_encodes_hid_reports()
    {
        // 1. 内嵌 EV 签名 FakerInput 0.1.1 驱动包完整性与签名者验证
        Assert.True(WinStreamVirtualHidManager.HasEmbeddedDriverPayload(), "必须内嵌已签名的 FakerInput 虚拟 HID 键鼠驱动包");
        var tmpDir = Path.Combine(Path.GetTempPath(), $"rf-hid-cert-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            using var res = typeof(WinStreamVirtualHidManager).Assembly
                .GetManifestResourceStream(WinStreamVirtualHidManager.EmbeddedResourceName);
            Assert.NotNull(res);
            using var zip = new System.IO.Compression.ZipArchive(res!, System.IO.Compression.ZipArchiveMode.Read);
            var dllEntry = zip.GetEntry("FakerInput.dll");
            Assert.NotNull(dllEntry);
            Assert.NotNull(zip.GetEntry("FakerInput.inf"));
            Assert.NotNull(zip.GetEntry("fakerinput.cat"));

            var dllOut = Path.Combine(tmpDir, "FakerInput.dll");
            using (var s = dllEntry!.Open())
            using (var fs = File.Create(dllOut))
                s.CopyTo(fs);

            using var cert = WinStreamVirtualDisplayManager.TryReadAuthenticodeCertificate(dllOut);
            Assert.NotNull(cert);
            Assert.Contains("Ryodigi Solutions", cert!.Subject, StringComparison.OrdinalIgnoreCase);
            output.WriteLine($"Verified embedded FakerInput signer: {cert.Subject}");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }

        // 2. PS/2 Set 1 扫描码 → USB HID Usage Page 0x07 映射（WASD / Esc / Enter / 方向键 / 修饰键）
        Assert.True(FakerInputHidClient.TryMapScanCodeToHid(0x11, false, out var modW, out var hidW));
        Assert.Equal((byte)0, modW);
        Assert.Equal((byte)0x1A, hidW); // W

        Assert.True(FakerInputHidClient.TryMapScanCodeToHid(0x1D, false, out var modLCtrl, out var hidLCtrl));
        Assert.Equal((byte)0x01, modLCtrl);
        Assert.Equal((byte)0, hidLCtrl);

        Assert.True(FakerInputHidClient.TryMapScanCodeToHid(0x48, true, out var modUp, out var hidUp));
        Assert.Equal((byte)0, modUp);
        Assert.Equal((byte)0x52, hidUp); // Up Arrow

        // 3. Control Report (65B) 与键盘/相对鼠标内部报告封包校验
        Span<byte> kbd = stackalloc byte[9];
        FakerInputHidClient.BuildKeyboardReport(kbd, modifierMask: 0x03, [0x1A, 0x04]);
        var kbdPkt = FakerInputHidClient.BuildControlPacket(kbd);
        Assert.Equal(FakerInputHidClient.ControlReportSize, kbdPkt.Length);
        Assert.Equal(FakerInputHidClient.ReportIdControl, kbdPkt[0]);
        Assert.Equal((byte)9, kbdPkt[1]);
        Assert.Equal(FakerInputHidClient.ReportIdKeyboard, kbdPkt[2]);
        Assert.Equal((byte)0x03, kbdPkt[3]);
        Assert.Equal((byte)0x1A, kbdPkt[5]);
        Assert.Equal((byte)0x04, kbdPkt[6]);

        Span<byte> mouse = stackalloc byte[8];
        FakerInputHidClient.BuildRelativeMouseReport(mouse, buttons: 0x03, dx: -120, dy: 45, wheel: 1, hWheel: -1);
        Assert.Equal(FakerInputHidClient.ReportIdRelativeMouse, mouse[0]);
        Assert.Equal((byte)0x03, mouse[1]);
        Assert.Equal((short)-120, System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(mouse.Slice(2, 2)));
        Assert.Equal((short)45, System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(mouse.Slice(4, 2)));
        Assert.Equal((sbyte)1, FakerInputHidClient.ConvertWheelDeltaToNotches(120));
        Assert.Equal((sbyte)-1, FakerInputHidClient.ConvertWheelDeltaToNotches(-60));

        // 4. 高速画面延迟色与默认画质/HUD 设置克隆校验
        Assert.Equal("Status.Success", RemoteFlow.Presentation.ViewModels.SessionTabViewModel.ResolveLatencyBrushKey(18, isFastUdp: true));
        Assert.Equal("Status.Warning", RemoteFlow.Presentation.ViewModels.SessionTabViewModel.ResolveLatencyBrushKey(55, isFastUdp: true));
        Assert.Equal("Status.Danger", RemoteFlow.Presentation.ViewModels.SessionTabViewModel.ResolveLatencyBrushKey(110, isFastUdp: true));

        var settings = new RemoteFlow.Core.Models.AppSettings
        {
            DefaultWinStreamQuality = RemoteFlow.Core.WinStream.WinStreamQuality.Ultra,
            FullScreenHudExpanded = false,
            FastStreamDeviceQualities = new(StringComparer.OrdinalIgnoreCase) { ["p2p:abc"] = "Ultra" },
        };
        var cloned = settings.Clone();
        Assert.Equal(RemoteFlow.Core.WinStream.WinStreamQuality.Ultra, cloned.DefaultWinStreamQuality);
        Assert.False(cloned.FullScreenHudExpanded);
        Assert.Equal("Ultra", cloned.FastStreamDeviceQualities["p2p:abc"]);
    }
}
