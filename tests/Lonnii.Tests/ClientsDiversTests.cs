using Lonnii.Shared.Comptabilite;

namespace Lonnii.Tests;

/// <summary>Sales with no real customer go on 41100 Clients divers (user, 2026-11-30).</summary>
public class ClientsDiversTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("N/A")]
    [InlineData("n/a")]
    [InlineData(" NA ")]
    [InlineData("-")]
    [InlineData("...")]
    [InlineData("Néant")]
    [InlineData("aucun")]
    [InlineData("Client  divers")]
    [InlineData("client de passage")]
    public void A_filler_or_no_name_is_clients_divers(string? nom) => Assert.True(ClientsDivers.IsDivers(nom));

    [Theory]
    [InlineData("Awa")]
    [InlineData("Nana")]
    [InlineData("Client Koffi")]
    [InlineData("Divers Traoré")]
    [InlineData("N'Guessan")]
    public void A_real_name_is_a_customer(string nom) => Assert.False(ClientsDivers.IsDivers(nom));
}
