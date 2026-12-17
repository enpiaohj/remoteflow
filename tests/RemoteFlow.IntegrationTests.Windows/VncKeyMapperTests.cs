using System.Windows.Input;
using MarcusW.VncClient;
using RemoteFlow.App.Views.Sessions;
using Xunit;

namespace RemoteFlow.IntegrationTests;

public sealed class VncKeyMapperTests
{
    [Theory]
    [InlineData(Key.C, ModifierKeys.Control, 'c')]
    [InlineData(Key.V, ModifierKeys.Control, 'v')]
    [InlineData(Key.V, ModifierKeys.Control | ModifierKeys.Shift, 'v')]
    public void Control组合键映射为字母键(Key key, ModifierKeys modifiers, char letter)
    {
        Assert.True(VncKeyMapper.TryMapControlLetter(key, modifiers, out var keysym));
        Assert.Equal((KeySymbol)letter, keysym);
    }

    [Theory]
    [InlineData(ModifierKeys.None)]
    [InlineData(ModifierKeys.Shift)]
    [InlineData(ModifierKeys.Control | ModifierKeys.Alt)]
    public void 普通字符和AltGr仍走文本输入(ModifierKeys modifiers)
        => Assert.False(VncKeyMapper.TryMapControlLetter(Key.C, modifiers, out _));
}
