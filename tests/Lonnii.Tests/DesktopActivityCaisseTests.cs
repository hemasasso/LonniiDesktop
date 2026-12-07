using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Lonnii.Api.Features.Admin;
using Lonnii.Data;
using Lonnii.Data.Entities;
using Lonnii.Shared.Contracts;
using Lonnii.Shared.Security;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Lonnii.Tests;

/// <summary>
/// The dashboard's Activité tab counts like the shop does: cancelled sales left out, a caisse counts its
/// cashier's sales while open even when not booked to it, and what no caisse counts is shown apart -
/// so the day's bar and the caisses add up (the 04/12 "2 ventes 203 000" against "1 · 152 000").
/// </summary>
public class DesktopActivityCaisseTests : IAsyncLifetime
{
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private string _dataDirectory = null!;
    private ECDsa _key = null!;

    private const string Shop = "2b6f1d1e-1a7e-4d55-9a51-2f2a7f0c0401";

    public async Task InitializeAsync()
    {
        _dataDirectory = Path.Combine(Path.GetTempPath(), "lonnii-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dataDirectory);
        _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var publicKeyFile = Path.Combine(_dataDirectory, "dashboard-public.pem");
        await File.WriteAllTextAsync(publicKeyFile, _key.ExportSubjectPublicKeyInfoPem());

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Lonnii:DataDirectory", _dataDirectory);
            builder.UseSetting("DashboardAuth:PublicKeyFile", publicKeyFile);
        });
        _client = _factory.CreateClient();
    }

    public Task DisposeAsync()
    {
        _client.Dispose();
        _factory.Dispose();
        _key.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dataDirectory, recursive: true); } catch (IOException) { }
        return Task.CompletedTask;
    }

    private string Admin() => new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
    {
        Issuer = "lonnii-dashboard-auth",
        Audience = "lonnii-dashboard",
        Expires = DateTime.UtcNow.AddMinutes(5),
        Claims = new Dictionary<string, object>
        {
            ["adminId"] = "admin-7", ["email"] = "a@lonnii.com", ["role"] = "super_admin", ["permissions"] = "all",
        },
        SigningCredentials = new SigningCredentials(new ECDsaSecurityKey(_key), SecurityAlgorithms.EcdsaSha256),
    });

    [Fact]
    public async Task Caisses_and_the_days_bar_add_up_like_on_the_shops_own_screens()
    {
        var now = DateTime.UtcNow;
        // Early enough in the day that "two hours ago" is still today.
        var opened = now.Date.AddMinutes(Math.Max(1, (now - now.Date).TotalMinutes - 120));
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LonniiDbContext>();
            var solange = new User { Email = "solange@shop.bf", FirstName = "Solange", LastName = "TOUSARI" };
            var gerant = new User { Email = "gerant@shop.bf", FirstName = "Gérant" };
            db.Users.AddRange(solange, gerant);
            db.Groupes.Add(new Groupe { Id = Shop, Nom = "Cave", IdUserAdmin = gerant.IdUser, PhoneOnly = true, Mode = DeploymentModes.Online });
            var caisse = new Lonnii.Data.Entities.Caisse
            {
                GroupId = Shop, UserId = solange.IdUser, UserName = "Solange TOUSARI", DateOuverture = opened,
                Status = CaisseStatus.Open, MontantInitial = 152_000m, MontantInitialCash = 152_000m,
            };
            db.Caisses.Add(caisse);
            await db.SaveChangesAsync();

            var at = opened.AddMinutes(1);
            db.Ventes.AddRange(
                // Solange's sale while her caisse is open, not booked to it (rung up from afar): hers all the same.
                new Vente { GroupId = Shop, NumeroVente = "V1", MontantTotal = 152_000m, CreatedBy = solange.IdUser, DateVente = at },
                // The manager's, with no caisse of his own: in no caisse.
                new Vente { GroupId = Shop, NumeroVente = "V2", MontantTotal = 51_000m, CreatedBy = gerant.IdUser, DateVente = at },
                // Cancelled: no sale at all.
                new Vente
                {
                    GroupId = Shop, NumeroVente = "V3", MontantTotal = 10_000m, CreatedBy = solange.IdUser, DateVente = at,
                    CaisseId = caisse.Id, StatutPaiement = StatutPaiement.Annule,
                });
            await db.SaveChangesAsync();
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/admin/desktop/shops/{Shop}/activity?days=1");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Admin());
        var response = await _client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var activity = (await response.Content.ReadFromJsonAsync<ShopActivityDto>())!;

        Assert.Equal((2, 203_000m), (activity.Today.Sales, activity.Today.Amount));
        Assert.Equal(2, activity.Days[^1].Sales);
        var caisseRow = Assert.Single(activity.Caisses!);
        Assert.Equal((1, 152_000m), (caisseRow.Sales, caisseRow.Amount));
        Assert.Equal((1, 51_000m), (activity.WithoutCaisse!.Sales, activity.WithoutCaisse.Amount));
    }
}
