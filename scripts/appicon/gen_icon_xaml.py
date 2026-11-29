"""生成 RemoteFlow 程序图标的 WPF 矢量源（与 AgentDeck 同系：午夜海军蓝底座 + 蓝宝石立体丝带双箭头）。
用法：python scripts/appicon/gen_icon_xaml.py scripts/appicon  → AppIcon.xaml（大尺寸）与 AppIcon-small.xaml（16–32 px 简化）。

立体感的做法（全部是矢量，WPF 渲染）：
  * 厚度：同一路径逐层下移叠出侧面（靛蓝，越深越暗）。
  * 倒角：在箭头自身形状的遮罩里，先铺一整片暗边，再叠上移的青色亮边，最后盖上收窄的正面——
    于是上沿亮、下沿暗，像切出来的斜面，而不是外面贴的亮线。
  * 质感：正面电光蓝渐变 + 缎面光泽 + 左上一点镜面高光；后箭头是半透明青色玻璃。
"""
import sys
from pathlib import Path

out = Path(sys.argv[1])
out.mkdir(parents=True, exist_ok=True)

FRONT = "M402,214 L 612,412 L 402,610"   # 前箭头（底座 824 坐标）
BACK = "M196,250 L 368,412 L 196,574"    # 后箭头（玻璃回声）
FT, BT = 168, 138                        # 前 / 后箭头粗细
CAPS = 'StrokeLineJoin="Round" StrokeStartLineCap="Round" StrokeEndLineCap="Round"'


def grad(stops, start="0,0", end="0,1", mode="RelativeToBoundingBox"):
    s = "".join(f'<GradientStop Color="{c}" Offset="{o}" />' for c, o in stops)
    return f'<LinearGradientBrush StartPoint="{start}" EndPoint="{end}" MappingMode="{mode}">{s}</LinearGradientBrush>'


def path(data, thick, brush, top=0, left=0, extra="", effect=""):
    pos = (f' Canvas.Top="{top}"' if top else "") + (f' Canvas.Left="{left}"' if left else "")
    if brush.startswith("<"):
        stroke_attr, body = "", f"<Path.Stroke>{brush}</Path.Stroke>"
    else:
        stroke_attr, body = f' Stroke="{brush}"', ""
    eff = f"<Path.Effect>{effect}</Path.Effect>" if effect else ""
    return f'<Path Data="{data}" StrokeThickness="{thick}" {CAPS}{stroke_attr}{pos} {extra}>{body}{eff}</Path>'


def masked(data, thick, layers):
    """把若干层限定在「该箭头形状」以内（OpacityMask = 同一路径的 VisualBrush）。"""
    mask = (f'<Canvas.OpacityMask><VisualBrush Stretch="None" AlignmentX="Left" AlignmentY="Top" '
            f'ViewboxUnits="Absolute" Viewbox="0,0,824,824" ViewportUnits="Absolute" Viewport="0,0,824,824">'
            f'<VisualBrush.Visual><Canvas Width="824" Height="824">{path(data, thick, "#FF000000")}</Canvas>'
            f'</VisualBrush.Visual></VisualBrush></Canvas.OpacityMask>')
    return f'<Canvas Width="824" Height="824">{mask}{"".join(layers)}</Canvas>'


g = []
# —— 落在槽底的接触阴影
g.append(path(FRONT, FT + 10, "#B0020512", 64, effect='<BlurEffect Radius="46" />'))
g.append(path(BACK, BT, "#80020512", 50, effect='<BlurEffect Radius="40" />'))

# —— 后箭头：半透明青色玻璃（柔光、浅厚度、玻璃体 + 倒角）
g.append(path(BACK, BT + 40, "#4040C8FF", 0, extra='Opacity="0.7"', effect='<BlurEffect Radius="44" />'))
for dy in range(20, 0, -2):
    g.append(path(BACK, BT, "#C0124A9A", dy))
g.append(masked(BACK, BT, [
    path(BACK, BT, "#D0135AA8"),                                   # 下沿暗边
    path(BACK, BT, grad([("#E0B8F4FF", 0), ("#C04AA6E6", 1)]), -16),   # 上沿亮边（下半段渐暗）
    path(BACK, BT - 20, grad([("#E07EE0FF", 0), ("#D03AB2F2", 0.55), ("#C02586DE", 1)], "0,0", "0.5,1"), -6),
    path(BACK, BT - 20, grad([("#40FFFFFF", 0), ("#00FFFFFF", 0.55)]), -6),
]))

# —— 前箭头：蓝宝石金属丝带（靛蓝厚度、倒角、电光蓝正面、缎面光泽、镜面高光）
for dy in range(32, 0, -2):
    c = "#FF101C70" if dy > 18 else "#FF16289A"
    g.append(path(FRONT, FT, c, dy))
g.append(masked(FRONT, FT, [
    path(FRONT, FT, "#FF10228A"),                                  # 下沿暗边（深靛蓝）
    path(FRONT, FT, grad([("#FFB2F0FF", 0), ("#FF3F9CF0", 1)]), -18),  # 上沿青色亮边（下半段渐暗）
    path(FRONT, FT - 22, grad([("#FF5AAEFF", 0), ("#FF2D78FF", 0.45), ("#FF1C4FE6", 1)], "0.1,0", "0.7,1"), -7),
    path(FRONT, FT - 22, grad([("#48FFFFFF", 0), ("#08FFFFFF", 0.5), ("#00FFFFFF", 1)]), -7),
    # 左上镜面高光：一小团柔和的白，落在上臂靠前处
    '<Ellipse Width="150" Height="54" Canvas.Left="430" Canvas.Top="232" Fill="#80FFFFFF" '
    'RenderTransformOrigin="0.5,0.5"><Ellipse.RenderTransform><RotateTransform Angle="43" /></Ellipse.RenderTransform>'
    '<Ellipse.Effect><BlurEffect Radius="26" /></Ellipse.Effect></Ellipse>',
]))

full = f'''<!-- RemoteFlow 程序图标（与 AgentDeck 同系）：午夜海军蓝圆角底座 + 浅内凹槽；
     前箭头是蓝宝石质感的立体丝带（电光蓝正面、青色倒角、靛蓝厚度、镜面高光），后箭头是半透明青色玻璃，
     表达「连上、流动」。不用白色符号。1024 设计网格，底座 824 居中。
     本文件由 scripts/appicon/gen_icon_xaml.py 生成（勿手改）；scripts/render-appicon.ps1 渲染为各尺寸。 -->
<Grid Width="1024" Height="1024" xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
  <!-- 落在桌面上的柔和阴影 -->
  <Border Width="800" Height="800" CornerRadius="180" Margin="0,70,0,0" Background="#05081C" Opacity="0.6">
    <Border.Effect><BlurEffect Radius="60" /></Border.Effect>
  </Border>
  <!-- 底座侧面（厚度） -->
  <Border Width="824" Height="824" CornerRadius="186" Margin="0,30,0,0">
    <Border.Background>{grad([("#FF0A1338", 0), ("#FF04081E", 1)])}</Border.Background>
  </Border>
  <!-- 底座正面：午夜海军蓝 -->
  <Border Width="824" Height="824" CornerRadius="186" Margin="0,-10,0,0">
    <Border.Background>{grad([("#FF1E3474", 0), ("#FF111F52", 0.5), ("#FF0A1334", 1)], "0.2,0", "0.8,1")}</Border.Background>
    <Grid>
      <Grid.Clip><RectangleGeometry Rect="0,0,824,824" RadiusX="186" RadiusY="186" /></Grid.Clip>
      <!-- 浅内凹槽：上沿压暗、下沿一道细亮边 -->
      <Border Margin="44" CornerRadius="148">
        <Border.Background>{grad([("#FF0B163C", 0), ("#FF0F1D4A", 1)])}</Border.Background>
      </Border>
      <Border Margin="44" CornerRadius="148" BorderThickness="8" Opacity="0.85">
        <Border.BorderBrush>{grad([("#A0020617", 0), ("#00020617", 0.35), ("#00355AB8", 0.75), ("#60355AB8", 1)])}</Border.BorderBrush>
        <Border.Effect><BlurEffect Radius="6" /></Border.Effect>
      </Border>
      <!-- 上半部一道很淡的弧形反光 -->
      <Path Data="M-40,-40 H 864 V 230 C 600,330 260,330 -40,260 Z">
        <Path.Fill>{grad([("#1CFFFFFF", 0), ("#03FFFFFF", 1)])}</Path.Fill>
      </Path>
      <Canvas Width="824" Height="824">{''.join(g)}</Canvas>
    </Grid>
  </Border>
  <!-- 底座顶边高光 + 底边暗线：像倒角 -->
  <Border Width="824" Height="824" CornerRadius="186" Margin="0,-10,0,0" BorderThickness="6">
    <Border.BorderBrush>{grad([("#907FA8FF", 0), ("#00FFFFFF", 0.3), ("#00000000", 0.75), ("#50000418", 1)])}</Border.BorderBrush>
  </Border>
</Grid>
'''

small = f'''<!-- 16 / 24 / 32 px 简化字形：同色系，去掉厚度与特效，加粗箭头保证小尺寸可读。由 gen_icon_xaml.py 生成（勿手改）。 -->
<Grid Width="1024" Height="1024" xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
  <Border Width="944" Height="944" CornerRadius="210">
    <Border.Background>{grad([("#FF22397E", 0), ("#FF0C1842", 1)], "0.2,0", "0.8,1")}</Border.Background>
    <Canvas Width="944" Height="944">
      <Path Data="M226,268 L 420,472 L 226,676" StrokeThickness="160" {CAPS}>
        <Path.Stroke>{grad([("#FF8BE8FF", 0), ("#FF3BB6F5", 1)])}</Path.Stroke>
      </Path>
      <Path Data="M478,244 L 716,472 L 478,700" StrokeThickness="186" {CAPS}>
        <Path.Stroke>{grad([("#FF74C0FF", 0), ("#FF2160F0", 1)], "0.1,0", "0.7,1")}</Path.Stroke>
      </Path>
    </Canvas>
  </Border>
</Grid>
'''

(out / "AppIcon.xaml").write_text(full, encoding="utf-8")
(out / "AppIcon-small.xaml").write_text(small, encoding="utf-8")
print("ok")
