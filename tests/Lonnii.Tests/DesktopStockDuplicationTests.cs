using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Lonnii.Api.Features.Admin;
using Lonnii.Api.Features.Backup;
using Lonnii.Api.Features.Remote;
using Lonnii.Data;
using Lonnii.Data.Entities;
using Lonnii.Data.Services;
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
/// "Dupliquer Stock" for Lonnii Desktop: a phone-only shop is written at once, an online shop gets one
/// request per product that its own computer applies, a local shop is out of reach; the password must
/// have been re-typed; copying twice does not double the stock.
/// </summary>
public class DesktopStockDuplicationTests : IAsyncLifetime
{
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private string _dataDirectory = null!;
    private ECDsa _key = null!;
    private string _ownerId = null!;

    private const string Source = "0b6f1d1e-1a7e-4d55-9a51-2f2a7f0c0201";
    private const string PhoneTarget = "0b6f1d1e-1a7e-4d55-9a51-2f2a7f0c0202";
    private const string OnlineShop = "0b6f1d1e-1a7e-4d55-9a51-2f2a7f0c0203";
    private const string LocalShop = "0b6f1d1e-1a7e-4d55-9a51-2f2a7f0c0204";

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
        db.Users.Add(owner);
        _ownerId = owner.IdUser;

        db.Groupes.AddRange(
            new Groupe { Id = Source, Nom = "Cave Modèle", IdUserAdmin = owner.IdUser, PhoneOnly = true },
            new Groupe { Id = PhoneTarget, Nom = "Nouvelle Cave", IdUserAdmin = owner.IdUser, PhoneOnly = true },
            new Groupe { Id = OnlineShop, Nom = "Cave En Ligne", IdUserAdmin = owner.IdUser, Mode = DeploymentModes.Online },
            new Groupe { Id = LocalShop, Nom = "Cave Locale", IdUserAdmin = owner.IdUser, LastLicenceCheckAt = DateTime.UtcNow });
        db.Devices.Add(new Device { GroupId = OnlineShop, DeviceId = "pc-online" });
        foreach (var g in new[] { Source, PhoneTarget, OnlineShop, LocalShop })
            db.GroupMembers.Add(new GroupMember { IdGroupe = g, IdUser = owner.IdUser });

        var drinks = new Category { GroupId = Source, Name = "Boissons" };
        var brakina = new Supplier { GroupId = Source, Name = "Brakina", Phone = "70000000" };
        db.Categories.Add(drinks);
        db.Suppliers.Add(brakina);
        db.Products.AddRange(
            new Product { GroupId = Source, Name = "Castel 65 cl", Price = 700, CostPrice = 550, Quantity = 48, CategoryId = drinks.Id, SupplierId = brakina.Id, Barcode = "6001" },
            new Product { GroupId = Source, Name = "Coca 33 cl", Price = 400, Quantity = 24, CategoryId = drinks.Id },
            new Product { GroupId = Source, Name = "Ancien produit", Price = 100, IsActive = false });
        // Already in the phone target: must be left alone.
        db.Products.Add(new Product { GroupId = PhoneTarget, Name = "coca 33 CL", Price = 450, Quantity = 3 });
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

    private string SuperAdmin(string role = "super_admin") => Token("lonnii-dashboard",
        new() { ["adminId"] = "admin-7", ["email"] = "a@lonnii.com", ["role"] = role, ["permissions"] = "all" });

    private string Confirm(string purpose = DesktopStockDuplicationEndpoints.ConfirmPurpose, string adminId = "admin-7") =>
        Token("lonnii-dashboard-confirm", new() { ["adminId"] = adminId, ["purpose"] = purpose });

    private async Task<HttpResponseMessage> Send(HttpMethod method, string url, object? body = null, string? token = null)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token ?? SuperAdmin());
        if (body is not null) request.Content = JsonContent.Create(body);
        return await _client.SendAsync(request);
    }

    private Task<HttpResponseMessage> Duplicate(string source, string target, string? confirm, bool reset = false, IReadOnlyList<string>? only = null) =>
        Send(HttpMethod.Post, "/api/admin/desktop/stock-duplication/duplicate",
            new DuplicateStockRequest(source, target, only, ResetQuantities: reset, ConfirmToken: confirm));

    private List<Product> ProductsOf(string groupId)
    {
        using var scope = _factory.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<LonniiDbContext>().Products.AsNoTracking()
            .Include(p => p.Category).Include(p => p.Supplier)
            .Where(p => p.GroupId == groupId).OrderBy(p => p.Name).ToList();
    }

    [Fact]
    public async Task Only_super_admins_may_copy_and_only_with_the_password_retyped()
    {
        var viewer = Token("lonnii-dashboard", new() { ["adminId"] = "admin-7", ["role"] = "admin", ["permissions"] = "desktop.view" });
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Get, "/api/admin/desktop/stock-duplication/shops", token: viewer)).StatusCode);

        foreach (var confirm in new[] { null, Confirm(purpose: "purge-group"), Confirm(adminId: "someone-else") })
            Assert.Equal(HttpStatusCode.Forbidden, (await Duplicate(Source, PhoneTarget, confirm)).StatusCode);
        Assert.Single(ProductsOf(PhoneTarget));
    }

    [Fact]
    public async Task The_shop_list_says_where_each_stock_can_be_read_and_written()
    {
        var shops = (await (await Send(HttpMethod.Get, "/api/admin/desktop/stock-duplication/shops")).Content
            .ReadFromJsonAsync<List<DuplicationShopDto>>())!;

        var phone = shops.Single(s => s.Id == Source);
        Assert.Equal(("live", "direct", 2), (phone.Source, phone.Target, phone.ProductCount!.Value));

        var local = shops.Single(s => s.Id == LocalShop);
        Assert.Null(local.Source);
        Assert.Null(local.Target);
        Assert.Contains("local", local.Why, StringComparison.OrdinalIgnoreCase);

        // An online shop without a cloud copy yet is out of reach too.
        Assert.Null(shops.Single(s => s.Id == OnlineShop).Target);
    }

    [Fact]
    public async Task Copying_into_a_phone_only_shop_adds_products_with_their_category_and_supplier_once()
    {
        var response = await Duplicate(Source, PhoneTarget, Confirm());
        response.EnsureSuccessStatusCode();
        var result = (await response.Content.ReadFromJsonAsync<DuplicateStockResultDto>())!;
        Assert.Equal(("direct", 1, 1, 0), (result.Mode, result.Created, result.AlreadyThere, result.Failed));

        var products = ProductsOf(PhoneTarget);
        Assert.Equal(2, products.Count); // the inactive one stays behind
        var castel = products.Single(p => p.Name == "Castel 65 cl");
        Assert.Equal((700m, 550m, 48), (castel.Price, castel.CostPrice, castel.Quantity));
        Assert.Equal("Boissons", castel.Category!.Name);
        Assert.Equal("Brakina", castel.Supplier!.Name);
        Assert.Equal(450m, products.Single(p => p.Name != "Castel 65 cl").Price); // left as it was

        // Again: nothing doubles.
        var again = (await (await Duplicate(Source, PhoneTarget, Confirm())).Content.ReadFromJsonAsync<DuplicateStockResultDto>())!;
        Assert.Equal((0, 2), (again.Created, again.AlreadyThere));
        Assert.Equal(2, ProductsOf(PhoneTarget).Count);
    }

    [Fact]
    public async Task Quantities_can_be_reset_and_a_selection_copied_alone()
    {
        var castelId = ProductsOf(Source).Single(p => p.Name == "Castel 65 cl").Id;
        (await Duplicate(Source, PhoneTarget, Confirm(), reset: true, only: [castelId])).EnsureSuccessStatusCode();

        var castel = ProductsOf(PhoneTarget).Single(p => p.Name == "Castel 65 cl");
        Assert.Equal(0, castel.Quantity);
        Assert.Equal(2, ProductsOf(PhoneTarget).Count);
    }

    [Fact]
    public async Task A_local_shop_cannot_be_written_to()
    {
        var response = await Duplicate(Source, LocalShop, Confirm());
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(ProductsOf(LocalShop));
    }

    [Fact]
    public async Task An_online_shop_gets_requests_its_own_computer_applies()
    {
        await UploadSnapshotAsync(OnlineShop);

        var response = await Duplicate(Source, OnlineShop, Confirm());
        response.EnsureSuccessStatusCode();
        var result = (await response.Content.ReadFromJsonAsync<DuplicateStockResultDto>())!;
        Assert.Equal(("queue", 2), (result.Mode, result.Queued));
        Assert.Empty(ProductsOf(OnlineShop)); // nothing written here: the shop's computer does it

        // The shop's computer collects and applies them (this test server plays that part too).
        using (var scope = _factory.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<RemoteCommandStore>();
            var applier = scope.ServiceProvider.GetRequiredService<RemoteCommandApplier>();
            var pending = store.Pending(OnlineShop);
            Assert.Equal(2, pending.Count);
            Assert.All(pending, c => Assert.Equal(RemoteCommandTypes.ProductImport, c.Type));
            foreach (var command in pending)
            {
                var applied = await applier.ApplyAsync(OnlineShop, command, CancellationToken.None);
                Assert.Equal(RemoteCommandStatuses.Applied, applied.Status);
                store.Complete(OnlineShop, command.Id, applied.Status, applied.Message);
            }
        }

        var products = ProductsOf(OnlineShop);
        Assert.Equal(2, products.Count);
        Assert.All(products, p => Assert.Equal("Boissons", p.Category!.Name));

        var progress = (await (await Send(HttpMethod.Get, $"/api/admin/desktop/stock-duplication/shops/{OnlineShop}/progress"))
            .Content.ReadFromJsonAsync<DuplicationProgressDto>())!;
        Assert.Equal((0, 2, 0), (progress.Pending, progress.Applied, progress.Failed));
    }

    [Fact]
    public async Task An_online_shop_can_be_the_source_through_its_cloud_copy()
    {
        await UploadSnapshotAsync(OnlineShop, "Sucrerie Fanta");

        var stock = (await (await Send(HttpMethod.Get, $"/api/admin/desktop/stock-duplication/shops/{OnlineShop}/stock"))
            .Content.ReadFromJsonAsync<DuplicationStockDto>())!;
        Assert.Equal("copy", stock.Source);
        Assert.Equal("Sucrerie Fanta", Assert.Single(stock.Products).Name);

        (await Duplicate(OnlineShop, PhoneTarget, Confirm())).EnsureSuccessStatusCode();
        Assert.Contains(ProductsOf(PhoneTarget), p => p.Name == "Sucrerie Fanta");
    }

    /// <summary>What the online shop's computer uploads as its cloud copy, optionally with one product.</summary>
    private async Task UploadSnapshotAsync(string groupId, string? productName = null)
    {
        var path = Path.Combine(_dataDirectory, "host-" + Guid.NewGuid().ToString("N") + ".db");
        await using (var host = new LonniiDbContext(ReplicaStore.OptionsFor(path)))
        {
            await new DatabaseSeeder(host).MigrateAndSeedAsync();
            host.Users.Add(new User { IdUser = _ownerId, Email = "owner@shop.bf" });
            host.Groupes.Add(new Groupe { Id = groupId, Nom = "Cave En Ligne", IdUserAdmin = _ownerId, Mode = DeploymentModes.Online });
            if (productName is not null) host.Products.Add(new Product { GroupId = groupId, Name = productName, Price = 350, Quantity = 10 });
            await host.SaveChangesAsync();
        }
        SqliteConnection.ClearAllPools();

        using var gz = new MemoryStream();
        await using (var gzip = new GZipStream(gz, CompressionLevel.Fastest, leaveOpen: true))
            await gzip.WriteAsync(await File.ReadAllBytesAsync(path));
        gz.Position = 0;

        using var scope = _factory.Services.CreateScope();
        Assert.NotNull(await scope.ServiceProvider.GetRequiredService<BackupStore>()
            .SaveSnapshotAsync(groupId, gz, recordCount: 1, imageCount: 0, CancellationToken.None));
    }
}
