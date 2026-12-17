using System.Windows;
using MarcusW.VncClient;
using RemoteFlow.App.Views.Sessions;
using Xunit;
using Size = System.Windows.Size;

namespace RemoteFlow.IntegrationTests;

public sealed class VncPointerMappingTests
{
    [Theory]
    [InlineData(640, 360, 320, 180, 960, 540)]
    [InlineData(640, 480, 320, 120, 960, 270)]
    [InlineData(640, 480, 639.99, 479.99, 1919, 1079)]
    [InlineData(1920, 1080, 500, 300, 500, 300)]
    public void 按实际画面尺寸换算远端坐标(double width, double height, double x, double y, int remoteX, int remoteY)
    {
        var position = VncSessionView.MapPointerPosition(new Point(x, y), new Size(width, height), 1920, 1080);

        Assert.Equal(new Position(remoteX, remoteY), position);
    }

    [Theory]
    [InlineData(-0.01, 10)]
    [InlineData(640, 10)]
    [InlineData(10, 480)]
    public void 画面以外的坐标不映射(double x, double y)
    {
        Assert.Null(VncSessionView.MapPointerPosition(new Point(x, y), new Size(640, 480), 1920, 1080));
    }
}
