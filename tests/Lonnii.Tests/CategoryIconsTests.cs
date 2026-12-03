using Lonnii.Shared.Navigation;

namespace Lonnii.Tests;

public class CategoryIconsTests
{
    [Fact]
    public void A_preset_is_kept_an_old_word_maps_to_its_preset_and_an_unknown_word_shows_nothing()
    {
        Assert.Equal("🍺", CategoryIcons.Resolve("🍺"));
        Assert.Equal("☕", CategoryIcons.Resolve("cup"));
        Assert.Equal("📦", CategoryIcons.Resolve(" Box "));
        Assert.Null(CategoryIcons.Resolve("something-else"));
        Assert.Null(CategoryIcons.Resolve(null));
    }

    [Fact]
    public void Without_a_photo_the_category_icon_wins_then_the_handshake_for_a_prestation_then_the_screens_own()
    {
        Assert.Equal("📄", CategoryIcons.ForItem("📄", prestation: true, "🛒"));
        Assert.Equal("🤝", CategoryIcons.ForItem(null, prestation: true, "🛒"));
        Assert.Equal("🛒", CategoryIcons.ForItem("unknown", prestation: false, "🛒"));
    }

    [Fact]
    public void Every_preset_is_listed_once()
    {
        Assert.Equal(CategoryIcons.Presets.Count, CategoryIcons.Presets.Select(p => p.Emoji).Distinct().Count());
    }
}
