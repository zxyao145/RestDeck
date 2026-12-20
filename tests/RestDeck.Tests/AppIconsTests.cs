namespace RestDeck.Tests;

public sealed class AppIconsTests
{
    [Fact]
    public void Logo_loads_from_the_embedded_repo_root_svg()
    {
        Assert.False(AppIcons.Logo.IsEmpty);
        Assert.Equal(new AwAUI.Rect(0, 0, 256, 256), AppIcons.Logo.ViewBox);
    }

    [Fact]
    public void LogoBitmap_draws_the_white_tile_inset_on_a_transparent_background()
    {
        using var icon = AppIcons.LogoBitmap(256); // tile spans 25..231 (inset 100/1024 per side)

        Assert.Equal(256, icon.Width);
        Assert.True(icon.GetPixel(12, 128).IsTransparent); // margin left of the tile
        AssertColor(icon.GetPixel(128, 40), 0xFF, 0xFF, 0xFF); // tile above the mark
        AssertColor(icon.GetPixel(100, 83), 0x1E, 0x60, 0xF0); // inside the mark's top bar
    }

    static void AssertColor(AwAUI.Color c, int r, int g, int b)
    {
        Assert.Equal(r / 255f, c.R, 0.02f);
        Assert.Equal(g / 255f, c.G, 0.02f);
        Assert.Equal(b / 255f, c.B, 0.02f);
        Assert.Equal(1f, c.A, 0.01f);
    }
}
