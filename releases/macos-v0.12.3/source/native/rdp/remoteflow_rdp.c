/*
 * remoteflow_rdp —— FreeRDP 3.x 的极小 C ABI 封装（方案 v1.3 §8.E / §7.2）。
 *
 * 只暴露 RemoteFlow macOS 端「应用内嵌入式 RDP」所需：连接（带凭据、忽略证书）、
 * BGRX32 帧回调、指针 / 键盘输入、断开。所有 FreeRDP 结构体复杂度留在 C 侧，
 * 托管侧（RemoteFlow.Protocol.Rdp.Mac）只 P/Invoke 这十来个函数。
 */
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <stdint.h>
#include <pthread.h>

#include <freerdp/freerdp.h>
#include <freerdp/client.h>
#include <freerdp/gdi/gdi.h>
#include <freerdp/gdi/gfx.h>
#include <freerdp/graphics.h>
#include <freerdp/pointer.h>
#include <freerdp/input.h>
#include <freerdp/settings.h>
#include <freerdp/codec/color.h>
#include <freerdp/client/channels.h>
#include <freerdp/client/disp.h>
#include <freerdp/client/rdpgfx.h>
#include <freerdp/channels/disp.h>
#include <freerdp/channels/rdpgfx.h>
#include <freerdp/channels/channels.h>
#include <freerdp/addin.h>
#include <winpr/synch.h>
#include <winpr/sysinfo.h>
#include <winpr/thread.h>

/* state: 0=connecting 1=connected 2=disconnected 3=failed */
/* bgrx 是整块 primary_buffer；(dx,dy,dw,dh) 是本次变化的矩形（脏区），托管侧据此
   只回写这一块，避免每帧全拷 8MB。首帧 / resize 时脏区 = 整幅。 */
typedef void (*rf_frame_cb)(void* user, const uint8_t* bgrx, int w, int h, int stride,
                            int dx, int dy, int dw, int dh);
typedef void (*rf_state_cb)(void* user, int state, const char* message);
/* 证书校验：返回 0=拒绝 1=接受并记录 2=仅本次接受。托管侧据「首次记录 / 变化强警告」决策。 */
typedef int (*rf_cert_cb)(void* user, const char* host, int port, const char* common_name,
                          const char* fingerprint, int changed);
/* 光标（本地渲染，零延迟）：
   rgba != NULL       → 设为该图，(hot_x,hot_y) 是热点
   rgba == NULL, w==0  → 隐藏光标
   rgba == NULL, w<0   → 用系统默认箭头 */
typedef void (*rf_cursor_cb)(void* user, const uint8_t* rgba, int w, int h, int hot_x, int hot_y);

typedef struct
{
	rdpContext context; /* 必须第一个 */
	rf_frame_cb frame_cb;
	rf_state_cb state_cb;
	rf_cert_cb cert_cb;
	rf_cursor_cb cursor_cb;
	void* user;
	volatile int running;
	volatile int closing;
	int connected;
	int handoff_free;
	int thread_done;
	pthread_mutex_t life_mu;
	pthread_mutex_t send_mu;
	HANDLE thread;
	/* Display Control 动态通道：真正把新分辨率发给服务端的唯一通路。
	   只改 settings 里的 DesktopWidth/Height 服务端根本收不到。 */
	DispClientContext* disp;
	int pending_w;
	int pending_h;
	int desktop_scale;     /* RDP 逻辑缩放百分比（100..500，默认 100；Retina 屏自动同步 125/150/175/200%） */
	int layout_dirty;      /* UI 线程置位、rf_thread 在事件循环内发送 SendMonitorLayout，杜绝跨线程访问 disp */
	int disp_ready;        /* 收到服务端 DISPLAY_CONTROL_CAPS 才算真正可发 */
	UINT32 disp_max_mon;
	UINT64 last_layout_ms; /* 上次发 monitor layout 的时刻，用于限频 */
	/* RDP8+ 图形管线（rdpgfx）：Progressive / ClearCodec / ZGFX + 帧确认背压。
	   SoftwareGdi 下 FreeRDP 的 gdi 自己解进 primary_buffer，rf_end_paint 照常触发。 */
	RdpgfxClientContext* gfx;
	int gfx_pipeline_up;  /* gdi_graphics_pipeline_init 是否已接上（幂等保护） */
} rfContext;

/* MS-RDPEDISP 的硬约束与实践经验：
   - 宽高必须是 4 的倍数（不是 2）；社区里踩过不少「只对齐到 2 导致服务端忽略」的坑。
   - 取值范围 200..8192。
   - 不能刷得太快：有人在 Windows Server 2012 R2 上因为连发布局把会话发僵，
     公认做法是限到每秒 5 次以内。 */
#define RF_DISP_MIN_DIM 200
#define RF_DISP_MAX_DIM 8192
#define RF_DISP_MIN_INTERVAL_MS 200

static UINT64 rf_now_ms(void)
{
	return GetTickCount64();
}

static int rf_align4(int v)
{
	v -= (v % 4);
	if (v < RF_DISP_MIN_DIM)
		v = RF_DISP_MIN_DIM;
	if (v > RF_DISP_MAX_DIM)
		v = RF_DISP_MAX_DIM;
	return v;
}

static UINT32 rf_normalize_desktop_scale(int scale_percent)
{
	if (scale_percent < 113)
		return 100;
	if (scale_percent < 138)
		return 125;
	if (scale_percent < 163)
		return 150;
	if (scale_percent < 188)
		return 175;
	if (scale_percent <= 500)
		return (UINT32)((scale_percent + 12) / 25 * 25);
	return 200;
}

static UINT32 rf_device_scale_for(UINT32 desktop_scale)
{
	/* MS-RDPBCGR / MS-RDPEDISP 规范：DeviceScaleFactor 仅允许 100 / 140 / 180。 */
	if (desktop_scale >= 175)
		return 180;
	if (desktop_scale >= 140)
		return 140;
	return 100;
}

static int rf_send_monitor_layout(rfContext* rf, int width, int height, int desktop_scale)
{
	if (!rf->disp || !rf->disp->SendMonitorLayout || !rf->disp_ready)
		return 0;

	width = rf_align4(width);
	height = rf_align4(height);
	if (width <= 0 || height <= 0)
		return 0;

	/* 限频：距上次不足 RF_DISP_MIN_INTERVAL_MS 就先不发，保留 layout_dirty 下轮补发。 */
	const UINT64 now = rf_now_ms();
	if (rf->last_layout_ms != 0 && (now - rf->last_layout_ms) < RF_DISP_MIN_INTERVAL_MS)
		return 0;

	rf->last_layout_ms = now;

	const UINT32 dscale = rf_normalize_desktop_scale(desktop_scale > 0 ? desktop_scale : 100);
	DISPLAY_CONTROL_MONITOR_LAYOUT layout = { 0 };
	layout.Flags = DISPLAY_CONTROL_MONITOR_PRIMARY;
	layout.Left = 0;
	layout.Top = 0;
	layout.Width = (UINT32)width;
	layout.Height = (UINT32)height;
	layout.Orientation = ORIENTATION_LANDSCAPE;
	layout.PhysicalWidth = 0;
	layout.PhysicalHeight = 0;
	layout.DesktopScaleFactor = dscale;
	layout.DeviceScaleFactor = rf_device_scale_for(dscale);
	const UINT rc = rf->disp->SendMonitorLayout(rf->disp, 1, &layout);
	fprintf(stderr, "[RDP/native] 发送 monitor layout %dx%d @%u%% → rc=%u\n", width, height, (unsigned)dscale, (unsigned)rc);
	return 1;
}

static void rf_flush_pending_layout(rfContext* rf)
{
	pthread_mutex_lock(&rf->life_mu);
	int ready = rf->disp_ready && rf->disp != NULL;
	int dirty = rf->layout_dirty;
	int w = rf->pending_w;
	int h = rf->pending_h;
	int dscale = rf->desktop_scale;
	if (!ready || !dirty || w <= 0 || h <= 0)
	{
		pthread_mutex_unlock(&rf->life_mu);
		return;
	}
	int sent = rf_send_monitor_layout(rf, w, h, dscale);
	if (sent && rf->pending_w == w && rf->pending_h == h && rf->desktop_scale == dscale)
		rf->layout_dirty = 0;
	pthread_mutex_unlock(&rf->life_mu);
}

/* 服务端 DISPLAY_CONTROL_CAPS：收到才说明通道真正可用；仅置位标记，由 rf_thread 事件循环安全发送，杜绝 DVC 线程与 rf_thread 并发调 SendMonitorLayout。 */
static UINT rf_disp_caps(DispClientContext* ctx, UINT32 maxNumMonitors, UINT32 maxAreaA,
                         UINT32 maxAreaB)
{
	rfContext* rf = (rfContext*)ctx->custom;
	if (!rf)
		return CHANNEL_RC_OK;

	pthread_mutex_lock(&rf->life_mu);
	rf->disp_ready = 1;
	rf->disp_max_mon = maxNumMonitors;
	if (rf->pending_w > 0 && rf->pending_h > 0)
		rf->layout_dirty = 1;
	pthread_mutex_unlock(&rf->life_mu);
	fprintf(stderr, "[RDP/native] DisplayControl 就绪：最多 %u 个显示器（area %ux%u）\n",
	        (unsigned)maxNumMonitors, (unsigned)maxAreaA, (unsigned)maxAreaB);
	return CHANNEL_RC_OK;
}

/* rdpgfx 通道就绪 + gdi 已 init → 把图形管线接上。两个条件哪个后到都在这里补。 */
static void rf_try_init_gfx(rfContext* rf)
{
	pthread_mutex_lock(&rf->life_mu);
	rdpGdi* gdi = ((rdpContext*)rf)->gdi;
	if (rf->gfx && gdi && !rf->gfx_pipeline_up)
	{
		if (gdi_graphics_pipeline_init(gdi, rf->gfx))
		{
			rf->gfx_pipeline_up = 1;
			fprintf(stderr, "[RDP/native] 图形管线已接上（GFX/Progressive）\n");
		}
		else
			fprintf(stderr, "[RDP/native] gdi_graphics_pipeline_init 失败，退化传统位图路径\n");
	}
	pthread_mutex_unlock(&rf->life_mu);
}

static void rf_on_channel_connected(void* ctx, const ChannelConnectedEventArgs* e)
{
	rfContext* rf = (rfContext*)ctx;
	fprintf(stderr, "[RDP/native] 通道已连接: %s\n", e->name);
	if (strcmp(e->name, DISP_DVC_CHANNEL_NAME) == 0)
	{
		pthread_mutex_lock(&rf->life_mu);
		rf->disp = (DispClientContext*)e->pInterface;
		rf->disp->custom = rf;
		rf->disp->DisplayControlCaps = rf_disp_caps;
		pthread_mutex_unlock(&rf->life_mu);
		/* 真正可发要等服务端回 CAPS（见 rf_disp_caps），这里只挂钩子。 */
	}
	else if (strcmp(e->name, RDPGFX_DVC_CHANNEL_NAME) == 0)
	{
		pthread_mutex_lock(&rf->life_mu);
		rf->gfx = (RdpgfxClientContext*)e->pInterface;
		pthread_mutex_unlock(&rf->life_mu);
		rf_try_init_gfx(rf);
	}
}

static void rf_on_channel_disconnected(void* ctx, const ChannelDisconnectedEventArgs* e)
{
	rfContext* rf = (rfContext*)ctx;
	if (strcmp(e->name, DISP_DVC_CHANNEL_NAME) == 0)
	{
		pthread_mutex_lock(&rf->life_mu);
		rf->disp = NULL;
		rf->disp_ready = 0;
		pthread_mutex_unlock(&rf->life_mu);
	}
	else if (strcmp(e->name, RDPGFX_DVC_CHANNEL_NAME) == 0)
	{
		pthread_mutex_lock(&rf->life_mu);
		rdpGdi* gdi = ((rdpContext*)rf)->gdi;
		if (rf->gfx && gdi && rf->gfx_pipeline_up)
			gdi_graphics_pipeline_uninit(gdi, rf->gfx);
		rf->gfx = NULL;
		rf->gfx_pipeline_up = 0;
		pthread_mutex_unlock(&rf->life_mu);
	}
}

/*
 * FreeRDP 3 新增的 LoadChannels 回调 —— 通道**必须**在这里加载。
 * 关键在于 core/utils.c 里的顺序：
 *     context->channels = freerdp_channels_new(instance);   <- 通道对象在这里才创建
 *     IFCALLRET(instance->LoadChannels, rc, instance);       <- 然后才回调我们
 *     freerdp_channels_pre_connect(context->channels, ...);
 * 之前我们在 PreConnect 里调 freerdp_client_load_addins(instance->context->channels, ...)，
 * 那时拿到的根本不是最终那个 channels 对象，于是 addin 灌进了错的地方 ——
 * 表面上 load_addins 返回成功，实际一个通道都没连上，disp 自然发不出 monitor layout。
 * 走标准 freerdp_client_context_new 的客户端由 client common 自动挂好这个回调，
 * 我们是裸 rdpContext，得自己挂。
 */
static BOOL rf_load_channels(freerdp* instance)
{
	rdpSettings* s = instance->context->settings;

	/* 注册静态通道表的查表函数：freerdp_load_channel_addin_entry 靠这个全局函数指针
	   去查 CLIENT_STATIC_ADDIN_TABLE。不注册就只会走 dlopen，而通道是编进
	   libfreerdp-client3 的，磁盘上没有模块文件 —— 一律 "Failed to load channel"。 */
	freerdp_register_addin_provider(freerdp_channels_load_static_addin_entry, 0);

	/* NetworkAutoDetect：让服务端测 RTT / 带宽，据此自适应调图形质量与帧率
	   （微软叫 "adaptive graphics"）。跨 VPN / 公网时它会自动降质而不是硬发导致卡。
	   代价：freerdp_client_load_addins 里这仨 RDP8 特性任一开就强制 DeviceRedirection=TRUE
	   → 拉起 rdpdr 静态通道。rdpdr 已编进库、addin provider 上面也注册了，会空加载
	   （不宣告任何设备），无副作用。
	   Heartbeat（死连接更快发现）也顺带开；Multitransport（UDP）FreeRDP 实现还不稳，保持关。 */
	freerdp_settings_set_bool(s, FreeRDP_NetworkAutoDetect, TRUE);
	freerdp_settings_set_bool(s, FreeRDP_SupportHeartbeatPdu, TRUE);
	freerdp_settings_set_bool(s, FreeRDP_SupportMultitransport, FALSE);

	/* rdpdr 会被 load_addins 强制拉起（见上），但所有具体重定向一律关 ——
	   rdpdr 通道空转，不碰任何本地设备 / 剪贴板 / 打印机。 */
	freerdp_settings_set_bool(s, FreeRDP_RedirectDrives, FALSE);
	freerdp_settings_set_bool(s, FreeRDP_RedirectHomeDrive, FALSE);
	freerdp_settings_set_bool(s, FreeRDP_RedirectPrinters, FALSE);
	freerdp_settings_set_bool(s, FreeRDP_RedirectSmartCards, FALSE);
	freerdp_settings_set_bool(s, FreeRDP_RedirectSerialPorts, FALSE);
	freerdp_settings_set_bool(s, FreeRDP_RedirectParallelPorts, FALSE);
	freerdp_settings_set_bool(s, FreeRDP_RedirectClipboard, FALSE);

	/* 动态通道都跑在 drdynvc 之上；load_addins 见到有动态通道就会自动挂上 drdynvc。
	   - disp   ：Display Control，动态分辨率的唯一通路
	   - rdpgfx ：RDP8+ 图形管线（Progressive / ClearCodec / ZGFX / 帧确认） */
	freerdp_settings_set_bool(s, FreeRDP_SupportDynamicChannels, TRUE);
	const char* disp_args[] = { "disp" };
	const char* gfx_args[] = { "rdpgfx" };
	BOOL added = freerdp_client_add_dynamic_channel(s, 1, disp_args);
	added = freerdp_client_add_dynamic_channel(s, 1, gfx_args) && added;
	BOOL loaded = added ? freerdp_client_load_addins(instance->context->channels, s) : FALSE;
	fprintf(stderr,
	        "[RDP/native] LoadChannels: add=%d load=%d dynRes=%d gfx=%d autoDetect=%d dev=%d(强制)\n",
	        (int)added, (int)loaded,
	        (int)freerdp_settings_get_bool(s, FreeRDP_DynamicResolutionUpdate),
	        (int)freerdp_settings_get_bool(s, FreeRDP_SupportGraphicsPipeline),
	        (int)freerdp_settings_get_bool(s, FreeRDP_NetworkAutoDetect),
	        (int)freerdp_settings_get_bool(s, FreeRDP_DeviceRedirection));

	/* 加载失败也别中止连接：动态分辨率是锦上添花，退化成固定分辨率即可。 */
	return TRUE;
}

/* ── 光标本地渲染 ──────────────────────────────────────────────
   服务端把光标形状经 Pointer PDU 单独下发，我们解成 RGBA 交给 Mac 侧用 NSCursor
   在本地鼠标位置画 —— 光标移动零延迟，且能反映 I 型 / 手型 / 忙等待等各种形状。
   FreeRDP 的 pointer cache 回调在 freerdp_connect 里已挂好，只差 graphics 层的
   Pointer_Prototype，在 rf_post_connect 里 graphics_register_pointer 补上。 */
typedef struct
{
	rdpPointer pointer; /* 必须第一个 */
	BYTE* rgba;
	UINT32 w;
	UINT32 h;
} rfPointer;

static BOOL rf_pointer_new(rdpContext* context, rdpPointer* pointer)
{
	rfPointer* p = (rfPointer*)pointer;
	if (pointer->width == 0 || pointer->height == 0)
		return TRUE;

	size_t n = (size_t)pointer->width * pointer->height * 4;
	p->rgba = (BYTE*)malloc(n);
	if (!p->rgba)
		return FALSE;
	p->w = pointer->width;
	p->h = pointer->height;

	const gdiPalette* pal = context->gdi ? &context->gdi->palette : NULL;
	if (!freerdp_image_copy_from_pointer_data(
	        p->rgba, PIXEL_FORMAT_RGBA32, pointer->width * 4, 0, 0, pointer->width, pointer->height,
	        pointer->xorMaskData, pointer->lengthXorMask, pointer->andMaskData,
	        pointer->lengthAndMask, pointer->xorBpp, pal))
	{
		free(p->rgba);
		p->rgba = NULL;
		return FALSE;
	}
	return TRUE;
}

static void rf_pointer_free(rdpContext* context, rdpPointer* pointer)
{
	(void)context;
	rfPointer* p = (rfPointer*)pointer;
	free(p->rgba);
	p->rgba = NULL;
}

static BOOL rf_pointer_set(rdpContext* context, rdpPointer* pointer)
{
	rfContext* rf = (rfContext*)context;
	rfPointer* p = (rfPointer*)pointer;
	pthread_mutex_lock(&rf->life_mu);
	rf_cursor_cb cb = rf->closing ? NULL : rf->cursor_cb;
	void* user = rf->user;
	pthread_mutex_unlock(&rf->life_mu);
	if (cb && p->rgba)
		cb(user, p->rgba, (int)p->w, (int)p->h, (int)pointer->xPos, (int)pointer->yPos);
	return TRUE;
}

static BOOL rf_pointer_set_null(rdpContext* context)
{
	rfContext* rf = (rfContext*)context;
	pthread_mutex_lock(&rf->life_mu);
	rf_cursor_cb cb = rf->closing ? NULL : rf->cursor_cb;
	void* user = rf->user;
	pthread_mutex_unlock(&rf->life_mu);
	if (cb)
		cb(user, NULL, 0, 0, 0, 0);
	return TRUE;
}

static BOOL rf_pointer_set_default(rdpContext* context)
{
	rfContext* rf = (rfContext*)context;
	pthread_mutex_lock(&rf->life_mu);
	rf_cursor_cb cb = rf->closing ? NULL : rf->cursor_cb;
	void* user = rf->user;
	pthread_mutex_unlock(&rf->life_mu);
	if (cb)
		cb(user, NULL, -1, 0, 0, 0);
	return TRUE;
}

static BOOL rf_pointer_set_position(rdpContext* context, UINT32 x, UINT32 y)
{
	(void)context;
	(void)x;
	(void)y;
	/* 服务端要求把客户端光标挪到 (x,y)：桌面客户端以本地鼠标为准，忽略。 */
	return TRUE;
}

static void rf_register_pointer(rdpContext* context)
{
	rdpPointer proto = { 0 };
	proto.size = sizeof(rfPointer);
	proto.New = rf_pointer_new;
	proto.Free = rf_pointer_free;
	proto.Set = rf_pointer_set;
	proto.SetNull = rf_pointer_set_null;
	proto.SetDefault = rf_pointer_set_default;
	proto.SetPosition = rf_pointer_set_position;
	graphics_register_pointer(context->graphics, &proto);
}

static BOOL rf_pre_connect(freerdp* instance)
{
	rdpSettings* s = instance->context->settings;
	freerdp_settings_set_bool(s, FreeRDP_SoftwareGdi, TRUE);

	/* RDP8+ 图形管线：ZGFX 批压缩、帧确认背压，FreeRDP 内建、无外部依赖。
	   H.264（GfxH264 / GfxAVC444）需要 openh264/ffmpeg 后端，暂不开。
	   Progressive（小波 + 渐进细化）关掉，改走经典 RemoteFX（ThinClient）：
	   Progressive 对「小范围、高频率、持续变化」的内容（典型如菜单项 hover 高亮）有已知的
	   刷新缺陷——服务端在带宽/内容持续变化时会推迟甚至跳过精修帧，导致该区域可能停留在
	   粗糙首帧甚至看不到更新（GitHub FreeRDP#2662 RemoteApp 菜单渲染问题即为同类现象）。
	   我们默认按局域网连接（下方 ConnectionType=LAN），不缺 Progressive 想省的那点带宽，
	   换经典 RemoteFX 的正确性更划算。 */
	freerdp_settings_set_bool(s, FreeRDP_SupportGraphicsPipeline, TRUE);
	freerdp_settings_set_bool(s, FreeRDP_GfxProgressive, FALSE);
	freerdp_settings_set_bool(s, FreeRDP_GfxProgressiveV2, FALSE);
	freerdp_settings_set_bool(s, FreeRDP_GfxThinClient, TRUE);
	freerdp_settings_set_bool(s, FreeRDP_GfxH264, FALSE);
	freerdp_settings_set_bool(s, FreeRDP_GfxAVC444, FALSE);
	freerdp_settings_set_bool(s, FreeRDP_GfxAVC444v2, FALSE);
	freerdp_settings_set_bool(s, FreeRDP_GfxSmallCache, FALSE);
	return TRUE;
}

static void rf_emit_state(rfContext* rf, int state, const char* message)
{
	pthread_mutex_lock(&rf->life_mu);
	rf_state_cb cb = rf->closing ? NULL : rf->state_cb;
	void* user = rf->user;
	pthread_mutex_unlock(&rf->life_mu);
	if (cb)
		cb(user, state, message);
}

static void rf_push_frame(rfContext* rf, rdpGdi* gdi, int x, int y, int w, int h)
{
	if (!gdi || !gdi->primary_buffer || w <= 0 || h <= 0)
		return;
	pthread_mutex_lock(&rf->life_mu);
	rf_frame_cb cb = rf->closing ? NULL : rf->frame_cb;
	void* user = rf->user;
	pthread_mutex_unlock(&rf->life_mu);
	if (cb)
		cb(user, gdi->primary_buffer, gdi->width, gdi->height, (int)gdi->stride, x, y, w, h);
}

static BOOL rf_end_paint(rdpContext* context)
{
	rfContext* rf = (rfContext*)context;
	rdpGdi* gdi = context->gdi;
	if (!gdi || !gdi->primary || !gdi->primary->hdc || !gdi->primary->hdc->hwnd)
		return TRUE;

	HGDI_RGN inv = gdi->primary->hdc->hwnd->invalid;
	if (!inv || inv->null)
		return TRUE; /* 本帧无变化，不推 —— 空闲时不打扰托管侧 */

	int x = inv->x, y = inv->y, w = inv->w, h = inv->h;
	if (x < 0) { w += x; x = 0; }
	if (y < 0) { h += y; y = 0; }
	if (x + w > gdi->width)  w = gdi->width - x;
	if (y + h > gdi->height) h = gdi->height - y;
	rf_push_frame(rf, gdi, x, y, w, h);
	return TRUE;
}

static BOOL rf_desktop_resize(rdpContext* context)
{
	if (!gdi_resize(context->gdi, freerdp_settings_get_uint32(context->settings, FreeRDP_DesktopWidth),
	                freerdp_settings_get_uint32(context->settings, FreeRDP_DesktopHeight)))
		return FALSE;
	rdpGdi* gdi = context->gdi;
	rf_push_frame((rfContext*)context, gdi, 0, 0, gdi->width, gdi->height); /* 尺寸变了，整幅 */
	return TRUE;
}

static BOOL rf_post_connect(freerdp* instance)
{
	rfContext* rf = (rfContext*)instance->context;
	if (rf->closing)
		return FALSE;
	if (!gdi_init(instance, PIXEL_FORMAT_BGRX32))
	{
		rf_emit_state(rf, 3, "gdi_init failed");
		return FALSE;
	}
	rdpUpdate* update = instance->context->update;
	update->EndPaint = rf_end_paint;
	update->DesktopResize = rf_desktop_resize;

	/* 光标本地渲染：pointer cache 回调 freerdp_connect 里已挂，这里补 graphics 层原型。 */
	rf_register_pointer(instance->context);

	/* rdpgfx 通道可能已在 gdi_init 之前就绪，这里补接一次（rf_try_init_gfx 幂等）。 */
	rf_try_init_gfx(rf);

	pthread_mutex_lock(&rf->send_mu);
	rf->connected = 1;
	pthread_mutex_unlock(&rf->send_mu);

	rf_emit_state(rf, 1, NULL);
	rf_push_frame(rf, instance->context->gdi, 0, 0, instance->context->gdi->width,
	              instance->context->gdi->height); /* 首帧整幅 */
	return TRUE;
}

static void rf_post_disconnect(freerdp* instance)
{
	rfContext* rf = (rfContext*)instance->context;
	pthread_mutex_lock(&rf->send_mu);
	rf->connected = 0;
	pthread_mutex_unlock(&rf->send_mu);
	/* 正常情况下通道断开事件已 uninit；这里兜底，避免 gdi_free 时管线还挂着。 */
	pthread_mutex_lock(&rf->life_mu);
	if (rf->gfx && instance->context->gdi && rf->gfx_pipeline_up)
		gdi_graphics_pipeline_uninit(instance->context->gdi, rf->gfx);
	rf->gfx = NULL;
	rf->gfx_pipeline_up = 0;
	pthread_mutex_unlock(&rf->life_mu);
	gdi_free(instance);
}

static DWORD rf_verify_cert_ex(freerdp* instance, const char* host, UINT16 port,
                               const char* common_name, const char* subject, const char* issuer,
                               const char* fingerprint, DWORD flags)
{
	(void)subject; (void)issuer;
	rfContext* rf = (rfContext*)instance->context;
	pthread_mutex_lock(&rf->life_mu);
	int closing = rf->closing;
	rf_cert_cb cb = closing ? NULL : rf->cert_cb;
	void* user = rf->user;
	pthread_mutex_unlock(&rf->life_mu);
	if (closing)
		return 0;
	if (!cb)
		return 2; /* 无回调则仅本次接受，绝不落库 */
	int changed = (flags & VERIFY_CERT_FLAG_CHANGED) ? 1 : 0;
	int r = cb(user, host, (int)port, common_name ? common_name : "",
	           fingerprint ? fingerprint : "", changed);
	return (r == 1) ? 1 : (r == 2) ? 2 : 0; /* 0=拒绝 → freerdp_connect 失败 */
}

static DWORD rf_verify_changed_cert_ex(freerdp* instance, const char* host, UINT16 port,
                                       const char* common_name, const char* subject,
                                       const char* issuer, const char* new_fingerprint,
                                       const char* old_subject, const char* old_issuer,
                                       const char* old_fingerprint, DWORD flags)
{
	(void)subject; (void)issuer; (void)old_subject; (void)old_issuer;
	(void)old_fingerprint; (void)flags;
	rfContext* rf = (rfContext*)instance->context;
	pthread_mutex_lock(&rf->life_mu);
	rf_cert_cb cb = rf->closing ? NULL : rf->cert_cb;
	void* user = rf->user;
	pthread_mutex_unlock(&rf->life_mu);
	if (!cb)
		return 0; /* 证书已变化且无回调 —— 一律拒绝 */
	int r = cb(user, host, (int)port, common_name ? common_name : "",
	           new_fingerprint ? new_fingerprint : "", 1 /* changed */);
	return (r == 1) ? 1 : (r == 2) ? 2 : 0;
}

static DWORD WINAPI rf_thread(LPVOID arg)
{
	freerdp* instance = (freerdp*)arg;
	rfContext* rf = (rfContext*)instance->context;

	if (!freerdp_connect(instance))
	{
		const UINT32 err = freerdp_get_last_error(instance->context);
		const char* name = freerdp_get_last_error_name(err);
		const char* desc = freerdp_get_last_error_string(err);
		char errbuf[512];
		snprintf(errbuf, sizeof(errbuf), "0x%08X|%s|%s",
		         (unsigned int)err,
		         name ? name : "ERRCONNECT_UNKNOWN",
		         desc ? desc : "connect failed");
		rf_emit_state(rf, 3, errbuf);
	}
	else
	{
		HANDLE handles[64];
		while (!freerdp_shall_disconnect_context(instance->context))
		{
			pthread_mutex_lock(&rf->life_mu);
			int keep_running = rf->running && !rf->closing;
			pthread_mutex_unlock(&rf->life_mu);
			if (!keep_running)
				break;
			DWORD n = freerdp_get_event_handles(instance->context, handles, 64);
			if (n == 0)
				break;
			DWORD w = WaitForMultipleObjects(n, handles, FALSE, 200);
			if (w == WAIT_FAILED)
				break;
			if (!freerdp_check_event_handles(instance->context))
				break;
			rf_flush_pending_layout(rf);
		}

		/* 先在 send_mu 下摘除 connected 并等待在途输入调用退出，再调用 freerdp_disconnect 拆掉 transport/input。 */
		pthread_mutex_lock(&rf->send_mu);
		rf->connected = 0;
		pthread_mutex_unlock(&rf->send_mu);

		freerdp_disconnect(instance);
		rf_emit_state(rf, 2, NULL);
	}

	/* 严格互斥释放权：仅当 rf_rdp_destroy 已超时放弃并置 handoff_free=1 时才由本线程释放，
	   正常退出时 handoff_free=0，由 rf_rdp_destroy 唯一释放 —— 零双释放、零 Use-After-Free。 */
	pthread_mutex_lock(&rf->life_mu);
	rf->thread_done = 1;
	int should_free_here = rf->handoff_free;
	HANDLE self_thread = should_free_here ? rf->thread : NULL;
	if (should_free_here)
		rf->thread = NULL;
	pthread_mutex_unlock(&rf->life_mu);

	if (should_free_here)
	{
		if (self_thread)
			CloseHandle(self_thread);
		pthread_mutex_destroy(&rf->send_mu);
		pthread_mutex_destroy(&rf->life_mu);
		freerdp_context_free(instance);
		freerdp_free(instance);
	}
	return 0;
}

/* ── C ABI ──────────────────────────────────────────────────── */

void* rf_rdp_create(void* user, rf_frame_cb fcb, rf_state_cb scb, rf_cert_cb ccb, rf_cursor_cb curcb)
{
	/* 绝不在多线程进程内调用 unsetenv() 修改全局 environ（POSIX 下非线程安全，并发 getenv 可能 SIGSEGV）；
	   每会话通过 FreeRDP_ProxyType = PROXY_TYPE_NONE 与 FreeRDP_ProxyHostname = NULL 显式禁用代理。 */
	freerdp* instance = freerdp_new();
	if (!instance)
		return NULL;
	instance->ContextSize = sizeof(rfContext);
	instance->PreConnect = rf_pre_connect;
	instance->LoadChannels = rf_load_channels;
	instance->PostConnect = rf_post_connect;
	instance->PostDisconnect = rf_post_disconnect;
	instance->VerifyCertificateEx = rf_verify_cert_ex;
	instance->VerifyChangedCertificateEx = rf_verify_changed_cert_ex;
	if (!freerdp_context_new(instance))
	{
		freerdp_free(instance);
		return NULL;
	}
	rfContext* rf = (rfContext*)instance->context;
	pthread_mutex_init(&rf->life_mu, NULL);
	pthread_mutex_init(&rf->send_mu, NULL);
	rf->user = user;
	rf->frame_cb = fcb;
	rf->state_cb = scb;
	rf->cert_cb = ccb;
	rf->cursor_cb = curcb;
	rf->running = 1;
	rf->closing = 0;
	rf->connected = 0;
	rf->handoff_free = 0;
	rf->thread_done = 0;
	rf->desktop_scale = 100;
	return instance;
}

int rf_rdp_connect(void* h, const char* host, int port, const char* username, const char* domain,
                   const char* password, int width, int height)
{
	if (!h || !host)
		return -1;
	freerdp* instance = (freerdp*)h;
	if (!instance->context || !instance->context->settings)
		return -1;
	rdpSettings* s = instance->context->settings;

	freerdp_settings_set_string(s, FreeRDP_ServerHostname, host);
	freerdp_settings_set_uint32(s, FreeRDP_ServerPort, (UINT32)port);
	if (username && *username)
		freerdp_settings_set_string(s, FreeRDP_Username, username);
	if (domain && *domain)
		freerdp_settings_set_string(s, FreeRDP_Domain, domain);
	if (password && *password)
		freerdp_settings_set_string(s, FreeRDP_Password, password);

	rfContext* rf = (rfContext*)instance->context;
	const UINT32 dscale = rf_normalize_desktop_scale(rf->desktop_scale > 0 ? rf->desktop_scale : 100);
	freerdp_settings_set_uint32(s, FreeRDP_DesktopWidth, (UINT32)width);
	freerdp_settings_set_uint32(s, FreeRDP_DesktopHeight, (UINT32)height);
	freerdp_settings_set_uint32(s, FreeRDP_DesktopScaleFactor, dscale);
	freerdp_settings_set_uint32(s, FreeRDP_DeviceScaleFactor, rf_device_scale_for(dscale));
	freerdp_settings_set_uint32(s, FreeRDP_ColorDepth, 32);
	freerdp_settings_set_uint32(s, FreeRDP_TcpConnectTimeout, 8000);
	/* RDP 直连目标地址，显式禁用 FreeRDP 会话级代理（不修改进程全局环境变量） */
	freerdp_settings_set_uint32(s, FreeRDP_ProxyType, PROXY_TYPE_NONE);
	freerdp_settings_set_string(s, FreeRDP_ProxyHostname, NULL);
	freerdp_settings_set_bool(s, FreeRDP_SoftwareGdi, TRUE);
	/* 不设 IgnoreCertificate —— 让 VerifyCertificateEx 回调跑，托管侧做 TOFU / 变化拒绝（§7.4）。 */
	freerdp_settings_set_bool(s, FreeRDP_AutoAcceptCertificate, FALSE);
	freerdp_settings_set_bool(s, FreeRDP_DynamicResolutionUpdate, TRUE);
	freerdp_settings_set_bool(s, FreeRDP_SupportDisplayControl, TRUE);
	freerdp_settings_set_bool(s, FreeRDP_RemoteFxCodec, TRUE);
	freerdp_settings_set_bool(s, FreeRDP_FastPathOutput, TRUE);
	freerdp_settings_set_bool(s, FreeRDP_FastPathInput, TRUE);
	freerdp_settings_set_bool(s, FreeRDP_NlaSecurity, TRUE);
	freerdp_settings_set_bool(s, FreeRDP_TlsSecurity, TRUE);
	freerdp_settings_set_bool(s, FreeRDP_RdpSecurity, TRUE);

	/* ── 性能相关（Tier 4）──
	   这些 Disable* 会算进 PerformanceFlags 发给服务端，服务端据此决定不发某类内容。
	   观感优先：壁纸 / 主题 / 字体平滑一律保留 —— LAN + GFX 下它们几乎不耗流量，
	   为省一点带宽把桌面搞得像被扒了皮不值。只关真正无谓的动画。 */
	freerdp_settings_set_uint32(s, FreeRDP_ConnectionType, CONNECTION_TYPE_LAN); /* 内网，给服务端的带宽提示 */
	freerdp_settings_set_bool(s, FreeRDP_DisableWallpaper, FALSE);      /* 壁纸保留（GFX 下第一帧后几乎不耗流量） */
	freerdp_settings_set_bool(s, FreeRDP_DisableThemes, FALSE);         /* 主题保留 */
	freerdp_settings_set_bool(s, FreeRDP_DisableFullWindowDrag, TRUE);  /* 拖窗口只画轮廓（RDP 默认行为，观感无损） */
	freerdp_settings_set_bool(s, FreeRDP_DisableMenuAnims, TRUE);       /* 菜单淡入淡出动画（默认就关） */
	freerdp_settings_set_bool(s, FreeRDP_AllowFontSmoothing, TRUE);     /* ClearType，可读性 */
	freerdp_settings_set_bool(s, FreeRDP_CompressionEnabled, TRUE);     /* 批量压缩（默认就开，显式写明） */
	freerdp_settings_set_bool(s, FreeRDP_BitmapCacheEnabled, TRUE);     /* GFX 未协商上时的传统路径缓存 */

	PubSub_SubscribeChannelConnected(instance->context->pubSub, rf_on_channel_connected);
	PubSub_SubscribeChannelDisconnected(instance->context->pubSub, rf_on_channel_disconnected);
	rf_emit_state(rf, 0, NULL);
	pthread_mutex_lock(&rf->life_mu);
	if (rf->closing)
	{
		pthread_mutex_unlock(&rf->life_mu);
		return -1;
	}
	rf->thread = CreateThread(NULL, 0, rf_thread, instance, 0, NULL);
	HANDLE created = rf->thread;
	pthread_mutex_unlock(&rf->life_mu);
	return created ? 0 : -1;
}

void rf_rdp_set_scale(void* h, int scale_percent)
{
	if (!h)
		return;
	freerdp* instance = (freerdp*)h;
	rfContext* rf = (rfContext*)instance->context;
	const UINT32 dscale = rf_normalize_desktop_scale(scale_percent);
	pthread_mutex_lock(&rf->life_mu);
	rf->desktop_scale = (int)dscale;
	int before_thread = (rf->thread == NULL);
	if (!before_thread && rf->pending_w > 0 && rf->pending_h > 0)
		rf->layout_dirty = 1;
	pthread_mutex_unlock(&rf->life_mu);
	if (before_thread && instance->context && instance->context->settings)
	{
		freerdp_settings_set_uint32(instance->context->settings, FreeRDP_DesktopScaleFactor, dscale);
		freerdp_settings_set_uint32(instance->context->settings, FreeRDP_DeviceScaleFactor, rf_device_scale_for(dscale));
	}
}

void rf_rdp_send_pointer(void* h, int x, int y, int ptr_flags)
{
	if (!h)
		return;
	freerdp* instance = (freerdp*)h;
	rfContext* rf = (rfContext*)instance->context;
	pthread_mutex_lock(&rf->send_mu);
	if (rf->connected && !rf->closing && instance->context && instance->context->input)
		freerdp_input_send_mouse_event(instance->context->input, (UINT16)ptr_flags, (UINT16)x, (UINT16)y);
	pthread_mutex_unlock(&rf->send_mu);
}

void rf_rdp_send_wheel(void* h, int x, int y, int delta)
{
	if (!h)
		return;
	freerdp* instance = (freerdp*)h;
	rfContext* rf = (rfContext*)instance->context;
	UINT16 flags = PTR_FLAGS_WHEEL;
	int mag = delta < 0 ? -delta : delta;
	if (mag > 0xFF)
		mag = 0xFF;
	if (delta < 0)
		flags |= PTR_FLAGS_WHEEL_NEGATIVE | (UINT16)(0x100 - mag);
	else
		flags |= (UINT16)mag;
	pthread_mutex_lock(&rf->send_mu);
	if (rf->connected && !rf->closing && instance->context && instance->context->input)
		freerdp_input_send_mouse_event(instance->context->input, flags, (UINT16)x, (UINT16)y);
	pthread_mutex_unlock(&rf->send_mu);
}

void rf_rdp_send_key(void* h, int scancode, int down, int extended)
{
	if (!h)
		return;
	freerdp* instance = (freerdp*)h;
	rfContext* rf = (rfContext*)instance->context;
	UINT16 flags = down ? KBD_FLAGS_DOWN : KBD_FLAGS_RELEASE;
	if (extended)
		flags |= KBD_FLAGS_EXTENDED;
	pthread_mutex_lock(&rf->send_mu);
	if (rf->connected && !rf->closing && instance->context && instance->context->input)
		freerdp_input_send_keyboard_event(instance->context->input, flags, (UINT8)scancode);
	pthread_mutex_unlock(&rf->send_mu);
}

void rf_rdp_send_unicode(void* h, uint16_t code, int down)
{
	if (!h)
		return;
	freerdp* instance = (freerdp*)h;
	rfContext* rf = (rfContext*)instance->context;
	UINT16 flags = down ? KBD_FLAGS_DOWN : KBD_FLAGS_RELEASE;
	pthread_mutex_lock(&rf->send_mu);
	if (rf->connected && !rf->closing && instance->context && instance->context->input)
		freerdp_input_send_unicode_keyboard_event(instance->context->input, flags, code);
	pthread_mutex_unlock(&rf->send_mu);
}

void rf_rdp_resize(void* h, int width, int height)
{
	if (!h || width <= 0 || height <= 0)
		return;
	freerdp* instance = (freerdp*)h;
	rfContext* rf = (rfContext*)instance->context;

	/* 只在锁内登记最新意图，由 rf_thread 事件循环内安全调用 Display Control 通道，避免跨线程访问 rf->disp。 */
	pthread_mutex_lock(&rf->life_mu);
	rf->pending_w = width;
	rf->pending_h = height;
	rf->layout_dirty = 1;
	pthread_mutex_unlock(&rf->life_mu);
}

void rf_rdp_disconnect(void* h)
{
	if (!h)
		return;
	freerdp* instance = (freerdp*)h;
	rfContext* rf = (rfContext*)instance->context;
	pthread_mutex_lock(&rf->life_mu);
	rf->running = 0;
	pthread_mutex_unlock(&rf->life_mu);
	freerdp_abort_connect_context(instance->context);
}

void rf_rdp_destroy(void* h)
{
	if (!h)
		return;
	freerdp* instance = (freerdp*)h;
	rfContext* rf = (rfContext*)instance->context;

	pthread_mutex_lock(&rf->send_mu);
	rf->connected = 0;
	pthread_mutex_unlock(&rf->send_mu);

	pthread_mutex_lock(&rf->life_mu);
	rf->running = 0;
	rf->closing = 1;
	rf->frame_cb = NULL;
	rf->state_cb = NULL;
	rf->cert_cb = NULL;
	rf->cursor_cb = NULL;
	rf->user = NULL;
	HANDLE th = rf->thread;
	int already_done = (th == NULL) || rf->thread_done;
	pthread_mutex_unlock(&rf->life_mu);

	freerdp_abort_connect_context(instance->context);

	if (th && !already_done)
	{
		WaitForSingleObject(th, 3000);
	}

	pthread_mutex_lock(&rf->life_mu);
	int can_free_now = (rf->thread == NULL) || rf->thread_done;
	HANDLE close_th = NULL;
	if (can_free_now)
	{
		close_th = rf->thread;
		rf->thread = NULL;
	}
	else
	{
		/* 仅在确实超时且线程仍未退出时，才将释放权移交 rf_thread。 */
		rf->handoff_free = 1;
	}
	pthread_mutex_unlock(&rf->life_mu);

	if (can_free_now)
	{
		if (close_th)
			CloseHandle(close_th);
		pthread_mutex_destroy(&rf->send_mu);
		pthread_mutex_destroy(&rf->life_mu);
		freerdp_context_free(instance);
		freerdp_free(instance);
	}
}
