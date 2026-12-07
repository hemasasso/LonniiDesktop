using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Lonnii.Api.Features.Admin;
using Lonnii.Api.Features.Remote;
using Lonnii.Data;
using Lonnii.Data.Entities;
using Lonnii.Shared.Contracts;
using Lonnii.Shared.Security;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Lonnii.Tests;

/// <summary>
/// "Changer l'admin général" from the dashboard: only to a member of the same shop, password re-typed;
/// a phone-only shop changes at once, an online shop's computer gets a request, a local shop is out of
/// reach; the previous owner stays an administrator.
/// </summary>
public class DesktopOwnerTransferTests : IAsyncLifetime
{
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private string _dataDirectory = null!;
    private ECDsa _key = null!;
    private string _ownerId = null!;
    private string _cashierId = null!;

    private const string PhoneShop = "1b6f1d1e-1a7e-4d55-9a51-2f2a7f0c0301";
    private const string OnlineShop = "1b6f1d1e-1a7e-4d55-9a51-2f2a7f0c0302";
    private const string LocalShop = "1b6f1d1e-1a7e-4d55-9a51-2f2a7f0c0303";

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

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LonniiDbContext>();
        var owner = new User { Email = "owner@shop.bf", FirstName = "Awa", LastName = "Ouedraogo" };
        var cashier = new User { Email = "Moussa@Shop.bf", FirstName = "Moussa", LastName = "Kaboré" };
        var outsider = new User { Email = "outsider@shop.bf", FirstName = "Ali" };
        db.Users.AddRange(owner, cashier, outsider);
        _ownerId = owner.IdUser;
        _cashierId = cashier.IdUser;

        db.Groupes.AddRange(
            new Groupe { Id = PhoneShop, Nom = "Cave Téléphone", IdUserAdmin = owner.IdUser, PhoneOnly = true, Mode = DeploymentModes.Online },
            new Groupe { Id = OnlineShop, Nom = "Cave En Ligne", IdUserAdmin = owner.IdUser, Mode = DeploymentModes.Online },
            new Groupe { Id = LocalShop, Nom = "Cave Locale", IdUserAdmin = owner.IdUser });
        foreach (var g in new[] { PhoneShop, OnlineShop, LocalShop })
        {
            db.GroupMembers.Add(new GroupMember { IdGroupe = g, IdUser = owner.IdUser });
            db.GroupMembers.Add(new GroupMember { IdGroupe = g, IdUser = cashier.IdUser });
        }
        await db.SaveChangesAsync();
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

    private string Token(string audience, Dictionary<string, object> claims) => new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
    {
        Issuer = "lonnii-dashboard-auth",
        Audience = audience,
        Expires = DateTime.UtcNow.AddMinutes(5),
        Claims = claims,
        SigningCredentials = new SigningCredentials(new ECDsaSecurityKey(_key), SecurityAlgorithms.EcdsaSha256),
    });

    private string Admin(string role = "super_admin") => Token("lonnii-dashboard",
        new() { ["adminId"] = "admin-7", ["email"] = "a@lonnii.com", ["role"] = role, ["permissions"] = "all" });

    private string Confirm(string purpose = DesktopOwnerEndpoints.ConfirmPurpose) =>
        Token("lonnii-dashboard-confirm", new() { ["adminId"] = "admin-7", ["purpose"] = purpose });

    private async Task<HttpResponseMessage> Send(HttpMethod method, string url, object? body = null, string? token = null)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token ?? Admin());
        if (body is not null) request.Content = JsonContent.Create(body);
        return await _client.SendAsync(request);
    }

    private Task<HttpResponseMessage> ChangeOwner(string shop, string email, string? confirm) =>
        Send(HttpMethod.Put, $"/api/admin/desktop/shops/{shop}/owner", new ChangeOwnerRequest(email, confirm));

    private T WithDb<T>(Func<LonniiDbContext, T> read)
    {
        using var scope = _factory.Services.CreateScope();
        return read(scope.ServiceProvider.GetRequiredService<LonniiDbContext>());
    }

    private string OwnerOf(string shop) => WithDb(db => db.Groupes.AsNoTracking().Single(g => g.Id == shop).IdUserAdmin);

    private string? RoleOf(string shop, string userId) =>
        WithDb(db => db.UserRoles.AsNoTracking().FirstOrDefault(r => r.GroupId == shop && r.UserId == userId)?.Role);

    [Fact]
    public async Task Needs_a_super_admin_and_the_password_retyped()
    {
        Assert.Equal(HttpStatusCode.Forbidden,
            (await Send(HttpMethod.Put, $"/api/admin/desktop/shops/{PhoneShop}/owner",
                new ChangeOwnerRequest("moussa@shop.bf", Confirm()), Admin("support"))).StatusCode);
        foreach (var confirm in new[] { null, Confirm("stock-duplication") })
            Assert.Equal(HttpStatusCode.Forbidden, (await ChangeOwner(PhoneShop, "moussa@shop.bf", confirm)).StatusCode);
        Assert.Equal(_ownerId, OwnerOf(PhoneShop));
    }

    [Fact]
    public async Task Lists_the_shops_members_with_its_owner_first()
    {
        var members = (await (await Send(HttpMethod.Get, $"/api/admin/desktop/shops/{PhoneShop}/members"))
            .Content.ReadFromJsonAsync<ShopMembersDto>())!;

        Assert.Null(members.CannotChange);
        Assert.Equal(["owner@shop.bf", "Moussa@Shop.bf"], members.Members.Select(m => m.Email));
        Assert.True(members.Members[0].IsOwner);
        Assert.DoesNotContain(members.Members, m => m.Email == "outsider@shop.bf");
    }

    [Fact]
    public async Task A_phone_only_shop_changes_at_once_and_the_previous_owner_stays_admin()
    {
        var response = await ChangeOwner(PhoneShop, "moussa@shop.bf", Confirm());
        response.EnsureSuccessStatusCode();

        Assert.False((await response.Content.ReadFromJsonAsync<ChangeOwnerResultDto>())!.Queued);
        Assert.Equal(_cashierId, OwnerOf(PhoneShop));
        Assert.Equal(GroupRoles.Admin, RoleOf(PhoneShop, _ownerId));
        Assert.True(WithDb(db => db.GroupMembers.Any(m => m.IdGroupe == PhoneShop && m.IdUser == _ownerId)));
        Assert.Empty(WithDb(db => db.Groupes.Where(g => g.Id == OnlineShop && g.IdUserAdmin == _cashierId).ToList()));
    }

    [Fact]
    public async Task Only_a_member_of_the_same_shop_can_become_owner()
    {
        var response = await ChangeOwner(PhoneShop, "outsider@shop.bf", Confirm());

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(_ownerId, OwnerOf(PhoneShop));
    }

    [Fact]
    public async Task A_local_shop_is_out_of_reach()
    {
        var response = await ChangeOwner(LocalShop, "moussa@shop.bf", Confirm());

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(_ownerId, OwnerOf(LocalShop));
    }

    [Fact]
    public async Task An_online_shops_computer_gets_a_request_it_applies_as_its_owner()
    {
        var response = await ChangeOwner(OnlineShop, "moussa@shop.bf", Confirm());
        response.EnsureSuccessStatusCode();
        Assert.True((await response.Content.ReadFromJsonAsync<ChangeOwnerResultDto>())!.Queued);
        Assert.Equal(_cashierId, OwnerOf(OnlineShop)); // our record, at once

        // The shop's computer still has the old owner until it applies the request (this test server
        // plays that part too).
        WithDb(db =>
        {
            db.Groupes.Single(g => g.Id == OnlineShop).IdUserAdmin = _ownerId;
            return db.SaveChanges();
        });

        using var scope = _factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<RemoteCommandStore>();
        var command = Assert.Single(store.Pending(OnlineShop));
        Assert.Equal(RemoteCommandTypes.EspaceOwner, command.Type);
        var applied = await scope.ServiceProvider.GetRequiredService<RemoteCommandApplier>()
            .ApplyAsync(OnlineShop, command, CancellationToken.None);

        Assert.Equal(RemoteCommandStatuses.Applied, applied.Status);
        Assert.Equal(_cashierId, OwnerOf(OnlineShop));
        Assert.Equal(GroupRoles.Admin, RoleOf(OnlineShop, _ownerId));
    }
}
