using GridGate.Launcher.Core.Search;
using Xunit;

namespace GridGate.Launcher.Tests;

public sealed class SearchTextTests
{
    [Fact]
    public void Fold_lowers_strips_accents_and_collapses_spaces()
    {
        Assert.Equal("cafe creme", SearchText.Fold("  Café \t  Crème "));
        Assert.Equal("", SearchText.Fold(""));
    }

    [Theory]
    [InlineData("cafe")]
    [InlineData("CAFE")]
    [InlineData("café")]
    [InlineData("Café")]
    public void Text_matching_ignores_case_and_accents(string query)
    {
        Assert.Equal(0, SearchText.Rank(query, "Café", ""));
        Assert.Equal(2, SearchText.Rank(query, "Le Café", ""));
        Assert.Equal(3, SearchText.Rank(query, "Le Bistro", "a small Café by the sea"));
    }

    [Fact]
    public void Three_letter_words_match()
    {
        Assert.Equal(2, SearchText.Rank("pub", "The Pub", ""));
        Assert.Equal(3, SearchText.Rank("pub", "The Anchor", "an old pub"));
    }

    [Fact]
    public void Ranks_in_order_exact_prefix_word_all_words()
    {
        Assert.Equal(0, SearchText.Rank("sea view", "Sea View", "anything"));
        Assert.Equal(1, SearchText.Rank("sea", "Seaside Mall", ""));
        Assert.Equal(2, SearchText.Rank("mall", "Seaside Mall", ""));
        Assert.Equal(2, SearchText.Rank("mall shoes", "Seaside Mall", "shoes and hats"));
        Assert.Equal(3, SearchText.Rank("hats shoes", "Seaside Mall", "shoes and hats"));
    }

    [Fact]
    public void Every_query_word_must_be_found()
    {
        Assert.Null(SearchText.Rank("pub xyz", "The Pub", "")); // one name word alone is not enough
    }

    [Fact]
    public void No_match_is_null()
    {
        Assert.Null(SearchText.Rank("pub", "Republic Garden", "")); // part of a word is not a word
        Assert.Null(SearchText.Rank("mall shoes", "Seaside Mart", "shoes and hats"));
    }

    [Fact]
    public void Empty_query_matches_everything_at_rank_3()
    {
        Assert.Equal(3, SearchText.Rank("", "Anything", ""));
        Assert.Equal(3, SearchText.Rank("   ", "Anything", ""));
    }
}
