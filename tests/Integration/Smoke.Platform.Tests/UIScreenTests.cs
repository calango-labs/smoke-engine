using Smoke.Graphics.Abstractions;
using Smoke.UI;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class UIScreenTests
{
    private static readonly UIRect Viewport = new(10, 20, 800, 600);

    private sealed class CustomMenu : UIScreen
    {
        protected override UIElement Build() => Button("Play").Height(52);

        protected override void DrawButton(UICanvas canvas, UIButton button) =>
            canvas.DrawSelectableRow(button.Bounds, button.Text, button.IsFocused);
    }

    [Fact]
    public void CustomButtonSharesLayoutWithPointerAndFocus()
    {
        var menu = new CustomMenu();
        var list = new UIDrawList();
        menu.Layout(Viewport);
        menu.Draw(new UICanvas(list, MsdfFontAtlasSet.CreateMonospaceFallback()));
        Assert.Equal(2, list.PanelCount);
        Assert.Equal(52f, list.Panels[0].MaxPosition.Y - list.Panels[0].MinPosition.Y);
        Assert.Equal(4f, list.Panels[1].MaxPosition.X - list.Panels[1].MinPosition.X);
    }

    private sealed class Menu : UIScreen
    {
        public UIButton Back, Apply;
        public int Builds, Applied, Returned;

        protected override UIElement Build()
        {
            Builds++;
            return Panel(
                Column(
                    Heading("Settings"),
                    Row(
                        Back = Button("Back").OnActivate(Return),
                        Apply = Button("Apply").DefaultFocus().OnActivate(Save)
                    ).Spacing(8)
                ).Spacing(12)
            ).Width(320).Padding(16).Anchor(UIAnchor.Center);
        }

        private void Return() => Returned++;
        private void Save() => Applied++;
    }

    [Fact]
    public void ResizeRepositionsNestedButtonsWithoutRebuilding()
    {
        var menu = new Menu();
        menu.Layout(Viewport);
        Assert.Equal(new UIRect(266, 322, 140, 44), menu.Back.Bounds);
        Assert.Equal(new UIRect(414, 322, 140, 44), menu.Apply.Bounds);
        menu.Layout(Viewport with { Width = 280 });
        Assert.Equal(new UIRect(26, 322, 120, 44), menu.Back.Bounds);
        Assert.Equal(1, menu.Builds);
    }

    [Fact]
    public void FocusWrapsAndDisabledControlsCannotActivate()
    {
        var menu = new Menu();
        menu.Layout(Viewport);
        Assert.True(menu.Apply.IsFocused);
        menu.Activate();
        menu.MoveFocus(1);
        Assert.True(menu.Back.IsFocused);
        menu.ResetFocus();
        Assert.True(menu.Apply.IsFocused);
        menu.MoveFocus(1);
        menu.MoveFocus(-1);
        menu.Apply.Enabled(false);
        menu.Activate();
        menu.Back.Enabled(false);
        menu.Activate();
        Assert.Equal(1, menu.Applied);
        Assert.Equal(1, menu.Returned);
    }

    [Fact]
    public void PointerRequiresMatchingPressAndRelease()
    {
        var menu = new Menu();
        menu.Layout(Viewport);
        var back = menu.Back.Bounds.Center;
        menu.PointerDown(back);
        menu.PointerUp(menu.Apply.Bounds.Center);
        menu.PointerDown(back);
        menu.CancelPointer();
        menu.PointerUp(back);
        menu.PointerDown(back);
        menu.Back.Enabled(false).Enabled(true);
        menu.PointerUp(back);
        menu.PointerDown(back);
        menu.PointerUp(back);
        menu.PointerUp(back);
        Assert.Equal(1, menu.Returned);
        Assert.Equal(0, menu.Applied);
    }

    [Fact]
    public void StableFramesAndCallbacksAllocateNoManagedBytes()
    {
        var menu = new Menu();
        var list = new UIDrawList();
        var canvas = new UICanvas(list, MsdfFontAtlasSet.CreateMonospaceFallback());
        for (int i = 0; i < 100; i++) Frame(menu, canvas);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++) Frame(menu, canvas);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, bytes);
        Assert.Equal(1100, menu.Applied);
        Assert.Equal(1100, menu.Returned);
        Assert.Equal(3, list.PanelCount);
        Assert.True(list.GlyphCount > 0);
    }

    private static void Frame(Menu menu, UICanvas canvas)
    {
        canvas.DrawList.Begin();
        menu.Layout(Viewport);
        menu.PointerDown(menu.Back.Bounds.Center);
        menu.PointerUp(menu.Back.Bounds.Center);
        menu.MoveFocus(1);
        menu.Activate();
        menu.Draw(canvas);
    }
}
