using Smoke.Graphics.Abstractions;
using Smoke.UI;
using Xunit;

namespace Smoke.GameFramework.Tests;

public sealed class UIScreenTests
{
    private static readonly UIRect Viewport = new(10, 20, 800, 600);

    private sealed class ControlsScreen : UIScreen
    {
        public UITab First, Second;
        public UIKeyHint Key;
        public UIButton Back;

        protected override UIElement Build()
        {
            var tab = new UITabStyle(32, 14, 1, 2);
            var hint = new UIKeyHintStyle(40, 6, 4, 24, 4, 8, 12, 14, 10, default, 120);
            return Column(
                Row(First = Tab("One", tab), Second = Tab("Two", tab)).Spacing(8),
                Spacer(12),
                Grid(1, 12, 4, Key = KeyHint(hint, 8), KeyHint(hint, 8)),
                Back = Button("Back").Width(180).WithValue(8));
        }
    }

    [Fact]
    public void TabsGridAndValuesUseRetainedBoundsAndCopyTemporaryText()
    {
        var screen = new ControlsScreen();
        screen.Layout(Viewport);
        Assert.Equal(new UIRect(414, 20, 396, 32), screen.Second.Bounds);
        Assert.Equal(new UIRect(10, 104, 180, 44), screen.Back.Bounds);
        Assert.True(screen.Back.IsFocused);
        screen.Second.Select(true);
        Span<char> text = stackalloc char[2] { '4', '2' };
        screen.Back.SetValue(text);
        screen.Key.Set(text, "Use");
        text.Clear();
        var list = new UIDrawList();
        var fonts = MsdfFontAtlasSet.CreateMonospaceFallback();
        screen.Draw(list, fonts);
        Assert.Equal(5, list.PanelCount);
        Assert.Equal(2f, list.Panels[1].BorderThickness);
        Assert.Equal(394, list.Panels[2].MaxPosition.X - list.Panels[2].MinPosition.X);
        Assert.Equal(17, list.GlyphCount);
        list.Begin();
        screen.Key.Clear();
        screen.Back.SetValue([]);
        screen.Draw(list, fonts);
        Assert.Equal(3, list.PanelCount);
        Assert.Equal(10, list.GlyphCount);
        Assert.Throws<ArgumentException>(() => screen.Back.SetValue("too large"));
    }

    private sealed class StyledMenu : UIScreen
    {
        private static readonly UIButtonStyle ActionStyle = new(
            new UITextStyle(52, 19, UIHorizontalAlign.Left, HorizontalPadding: 18),
            FocusAccentWidth: 4, HighlightBorder: false);
        public UIButton Play, Quit;
        public UILabel Hint;
        public int Clicks;

        protected override UIElement Build() =>
            Panel(Column(
                Heading("Menu").Style(new(74, 26, UIHorizontalAlign.Left, 4)),
                Play = Button("Play").Style(ActionStyle).OnActivate(() => Clicks++),
                Quit = Button("Quit").Style(ActionStyle),
                Hint = Label("A").Style(new(60, 14, UIHorizontalAlign.Left, 4, 26, UITextTone.Muted))
            )).Style(new(500, HorizontalPadding: 20, BackgroundAlpha: 242)).Anchor(UIAnchor.Center);
    }

    [Fact]
    public void StyledScreenUsesThemeAndUpdatesHintWithoutChangingHitBounds()
    {
        var menu = new StyledMenu();
        var list = new UIDrawList();
        var fonts = MsdfFontAtlasSet.CreateMonospaceFallback();
        menu.Layout(Viewport);
        var initial = menu.Play.Bounds;
        Assert.Equal(new UIRect(180, 275, 460, 52), initial);
        menu.Draw(list, fonts);
        Assert.Equal(4, list.PanelCount);
        Assert.Equal(UITheme.Default.PanelBackground.WithAlpha(242), list.Panels[0].FillColor);
        Assert.Equal(UITheme.Default.RowBorder, list.Panels[1].BorderColor);
        Assert.Equal(4f, list.Panels[2].MaxPosition.X - list.Panels[2].MinPosition.X);
        int glyphs = list.GlyphCount;

        menu.Quit.Focus();
        menu.Hint.SetText("Enter");
        list.Begin();
        var theme = new UITheme { TextMuted = UITheme.Default.TextAccent };
        menu.Draw(list, fonts, theme);
        Assert.Equal(glyphs + 4, list.GlyphCount);
        Assert.Equal(theme.TextMuted, list.Glyphs[^1].Color);
        Assert.True(menu.Quit.IsFocused);
        Assert.Equal(initial, menu.Play.Bounds);
        menu.PointerDown(initial.Center);
        menu.PointerUp(initial.Center);
        Assert.Equal(1, menu.Clicks);
    }

    [Fact]
    public void RestylingUpdatesLayoutAndRejectsInvalidSizes()
    {
        var menu = new StyledMenu();
        menu.Layout(Viewport);
        float oldTop = menu.Quit.Bounds.Top;
        menu.Play.Style(new(new(72, 20)));
        menu.Layout(Viewport);
        Assert.Equal(oldTop + 10, menu.Quit.Bounds.Top);
        Assert.Throws<ArgumentOutOfRangeException>(() => menu.Play.Style(new(new(float.NaN, 16))));
        Assert.Throws<ArgumentOutOfRangeException>(() => menu.Hint.Style(new(28, 0)));
    }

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

    private sealed class Adaptive : UIScreen
    {
        public UIElement Left, Right, Footer;
        public UILabel Caption;

        protected override UIElement Build()
        {
            Caption = Label("A").Buffer(32);
            return Column(
                Inset(Row(Left = Spacer(20).Grow(), Right = Spacer(20).Grow(2)), 10),
                Caption.Fit(), Spacer().Grow(),
                Footer = Spacer(30).Percent(0.5f).MinWidth(100).MaxWidth(200).Align(UIAlign.End)).Grow();
        }
    }

    [Fact]
    public void FlexibleWidthsAndBufferedTextReflowAfterResize()
    {
        var screen = new Adaptive();
        var fonts = MsdfFontAtlasSet.CreateMonospaceFallback();
        screen.Layout(Viewport, fonts);
        Assert.Equal(new UIRect(20, 20, 260, 20), screen.Left.Bounds);
        Assert.Equal(new UIRect(280, 20, 520, 20), screen.Right.Bounds);
        Assert.Equal(new UIRect(610, 590, 200, 30), screen.Footer.Bounds);
        float width = screen.Caption.Bounds.Width;
        screen.Caption.SetText("AAA");
        screen.Layout(Viewport, fonts);
        Assert.True(screen.Caption.Bounds.Width > width);
        screen.Layout(new(0, 0, 160, 100), fonts);
        Assert.Equal(new UIRect(60, 70, 100, 30), screen.Footer.Bounds);
    }

    private sealed class Settings : UIScreen
    {
        public UIButton Sound, Level;
        public bool Enabled;
        public float Volume;
        public int Directions;
        protected override UIElement Build() => Column(
            Sound = Toggle("Sound", () => Enabled = !Enabled).Tooltip("Audio"),
            Level = Slider("Level", () => Volume, 0, 1, 0.5f, v => Volume = v),
            ValueSelector("Device", direction => Directions += direction));
    }

    [Fact]
    public void ModalOwnsFocusAndCancelsPendingPress()
    {
        var host = new Settings();
        var modal = new Settings();
        host.Layout(Viewport);
        host.PointerDown(host.Sound.Bounds.Center);
        host.ShowModal(modal);
        Assert.Throws<ArgumentException>(() => modal.ShowModal(host));
        host.Activate();
        Assert.True(modal.Enabled);
        Assert.False(host.Enabled);
        host.MoveFocus(1);
        Assert.True(host.Adjust(1));
        Assert.Equal(0.5f, modal.Volume);
        host.Activate();
        host.Activate();
        Assert.Equal(1, modal.Volume);
        Assert.True(host.ActivateAt(modal.Level.Bounds.Center - new System.Numerics.Vector2(10, 0)));
        Assert.Equal(0.5f, modal.Volume);
        host.MoveFocus(1);
        host.Adjust(-1);
        Assert.Equal(-1, modal.Directions);
        host.ShowModal(null);
        host.PointerUp(host.Sound.Bounds.Center);
        Assert.False(host.Enabled);
        var list = new UIDrawList();
        var fonts = MsdfFontAtlasSet.CreateMonospaceFallback();
        host.Draw(list, fonts);
        int panels = list.PanelCount;
        list.Begin();
        host.PointerMove(host.Sound.Bounds.Center);
        host.Draw(list, fonts);
        Assert.Equal(panels + 1, list.PanelCount);
    }

    private sealed class Catalog : UIScreen
    {
        public int Calls;
        public UIListView Items = null!;
        public readonly UITextBox Search = new(32) { Editing = true };

        protected override UIElement Build()
        {
            Items = new(20, _ => { Calls++; return "Item"; }) { Count = 10000 };
            return Column(Widget(Search, 30), Widget(Items, 65),
                Widget(new UIImage(), 16), Widget(new UIProgressBar { Fraction = 0.5f }, 8));
        }
    }

    [Fact]
    public void ListOnlyRequestsCompleteVisibleRowsAndWidgetsReuseStorage()
    {
        var screen = new Catalog();
        var list = new UIDrawList();
        var fonts = MsdfFontAtlasSet.CreateMonospaceFallback();
        screen.Layout(Viewport);
        screen.Search.Buffer.SetText("abc");
        screen.Search.Buffer.Backspace();
        Assert.True(screen.Search.Buffer.WrittenSpan.SequenceEqual("ab"));
        screen.Items.EnsureVisible(9999);
        screen.Draw(list, fonts);
        Assert.Equal(3, screen.Calls);
        Assert.Equal(9997, screen.Items.FirstVisible);
        Assert.Equal(9998, screen.Items.HitTest(screen.Items.Bounds.Center));
        Assert.Equal(-1, screen.Items.HitTest(new(20, 113)));
        screen.Items.ScrollBy(-1);
        Assert.Equal(9996, screen.Items.FirstVisible);
        screen.Items.Count = 0;
        Assert.Equal(-1, screen.Items.HitTest(screen.Items.Bounds.Center));
        screen.Items.Count = 10000;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            list.Begin();
            screen.Items.ScrollBy(1);
            screen.Draw(list, fonts);
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    private sealed class BoundedRow : UIScreen
    {
        public UIElement A, B, C;
        protected override UIElement Build() => Row(
            A = Spacer(10).Grow().MaxWidth(100),
            B = Spacer(10).Grow().MinWidth(400),
            C = Spacer(10).Grow());
    }

    [Fact]
    public void RowRedistributesWidthAfterApplyingConstraints()
    {
        var row = new BoundedRow();
        row.Layout(Viewport);
        Assert.Equal(100, row.A.Bounds.Width);
        Assert.Equal(400, row.B.Bounds.Width);
        Assert.Equal(300, row.C.Bounds.Width, 3);
    }

    private sealed class WideMenu : UIScreen
    {
        public UIButton Last;
        protected override UIElement Build()
        {
            var rows = new UIElement[200];
            for (int i = 0; i < rows.Length; i++) rows[i] = Last = Button("Action");
            return Column(rows);
        }
    }

    [Fact]
    public void RepeatedNavigationAndLayoutDoNotAllocate()
    {
        var menu = new WideMenu();
        menu.Layout(Viewport);
        for (int i = 0; i < 1000; i++) NavigateAndLayout(menu);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10000; i++) NavigateAndLayout(menu);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
        Assert.Equal(0, menu.FocusedIndex);

        static void NavigateAndLayout(WideMenu menu)
        {
            menu.Last.Focus();
            menu.MoveFocus(1);
            menu.Layout(Viewport);
        }
    }

    [Fact]
    public void TruncateToFitUsesMappedAsciiEllipsisAndHandlesTinyBuffers()
    {
        var metrics = MsdfFontMetricsTable.CreateMonospaceFallback(advanceEm: 0.6f);
        Span<char> scratch = stackalloc char[32];
        const float fontSize = 10f;
        const float maxWidth = 48f; // 8 monospace chars * 6px = 48px

        var truncated = UITextMetrics.TruncateToFit("Long menu item label", maxWidth, fontSize, metrics, scratch);
        Assert.EndsWith("...", truncated.ToString());
        Assert.True(UITextMetrics.Measure(truncated, fontSize, metrics) <= maxWidth + 1e-4f);
        foreach (var ch in truncated)
            Assert.True(ch < MsdfFontMetricsTable.CodepointTableSize, $"Unmapped character U+{(int)ch:X4} in truncated text.");

        Span<char> tiny = stackalloc char[3];
        var tinyResult = UITextMetrics.TruncateToFit("abcdef", maxWidth: 20f, fontSize, metrics, tiny);
        Assert.Equal("...", tinyResult.ToString());

        Span<char> single = stackalloc char[2];
        var singleResult = UITextMetrics.TruncateToFit("abcdef", maxWidth: 10f, fontSize, metrics, single);
        Assert.Equal("a", singleResult.ToString());
    }
}
