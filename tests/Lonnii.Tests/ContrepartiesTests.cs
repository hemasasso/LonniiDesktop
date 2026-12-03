using Lonnii.Shared.Comptabilite;

namespace Lonnii.Tests;

/// <summary>The usual contreparties offered first in Nouvelle écriture, and the pairs flagged as odd.</summary>
public class ContrepartiesTests
{
    [Theory]
    [InlineData("701", "53", 0)]   // a sale: cashed
    [InlineData("70", "51", 1)]    // or by bank
    [InlineData("701", "411", 2)]  // or owed by a customer (sub-account)
    [InlineData("60", "40", 2)]    // a purchase owed to a supplier
    [InlineData("10", "51", 0)]    // capital paid into the bank
    [InlineData("53", "41", 0)]
    public void Usual_contreparties_come_in_order(string compte, string candidat, int rang) =>
        Assert.Equal(rang, Contreparties.RangSuggestion(compte, candidat));

    [Theory]
    [InlineData("701", "60")]
    [InlineData("10", "70")]
    [InlineData("", "53")]
    public void Other_accounts_are_not_suggested(string compte, string candidat) =>
        Assert.Null(Contreparties.RangSuggestion(compte, candidat));

    [Fact]
    public void A_sale_against_a_purchase_is_flagged_but_a_cashed_sale_is_not()
    {
        Assert.Contains("53 Caisse", Contreparties.Avertissement("701", "60"));
        Assert.Contains("53 Caisse", Contreparties.Avertissement("60", "70"));
        Assert.NotNull(Contreparties.Avertissement("70", "77"));
        Assert.Null(Contreparties.Avertissement("701", "51"));
        Assert.Null(Contreparties.Avertissement("40", "53"));
    }
}
