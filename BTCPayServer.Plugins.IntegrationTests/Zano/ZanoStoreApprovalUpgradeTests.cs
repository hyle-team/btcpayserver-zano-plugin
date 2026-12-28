using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Zano.Configuration;
using BTCPayServer.Plugins.Zano.Payments;
using BTCPayServer.Plugins.Zano.Services;
using BTCPayServer.Services;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Notifications;
using BTCPayServer.Services.Stores;
using BTCPayServer.Tests;

using Microsoft.Extensions.DependencyInjection;

using Newtonsoft.Json.Linq;

using Xunit;

namespace BTCPayServer.Plugins.IntegrationTests.Zano;

public class ZanoStoreApprovalUpgradeTests(ITestOutputHelper helper) : ZanoIntegrationTestBase(helper)
{
    [Fact]
    public async Task ServerAdminsAreToldOnceWhichStoresWait()
    {
        await using var s = CreateServerTester(newDb: true);
        await s.StartAsync();
        var admin = await CreateUserAsync(s, isAdmin: true);
        var owner = await CreateUserAsync(s, isAdmin: false);
        var zano = await CreateStoreAsync(s, owner, "Offers ZANO", "ZANO");
        var asset = await CreateStoreAsync(s, owner, "Offers an asset", "ZANOQAASSET");
        var other = await CreateStoreAsync(s, owner, "Other coin");
        other.SetPaymentMethodConfig(PaymentTypes.CHAIN.GetPaymentMethodId("BTC"), new JObject());
        await s.PayTester.StoreRepository.UpdateStore(other);
        await SwitchOffAsync(s, await CreateStoreAsync(s, owner, "Switched off", "ZANO"));
        var access = s.PayTester.GetService<ZanoStoreWalletAccess>();
        await access.SetApprovalAsync((await CreateStoreAsync(s, owner, "Approved", "ZANO")).Id, true);
        await access.SetApprovalAsync((await CreateStoreAsync(s, owner, "Approval taken away", "ZANO")).Id, false);

        // The server is new. Its first start had nothing to tell, and nothing follows later.
        await StartAgainAsync(s);
        Assert.Empty(await NotificationsAsync(s, admin));

        await ForgetUpgradeAsync(s);
        await StartAgainAsync(s);
        var told = await NotificationsAsync(s, admin);
        Assert.Equal(2, told.Count);
        foreach (var store in new[] { zano, asset })
        {
            var notification = Assert.Single(told, n => n.StoreId == store.Id);
            Assert.StartsWith($"The store \"{store.StoreName}\" offered Zano payments until this update.", notification.Body);
            Assert.EndsWith($"/stores/{store.Id}/zano/assets", notification.ActionLink);
        }
        Assert.Empty(await NotificationsAsync(s, owner));

        await StartAgainAsync(s);
        Assert.Equal(2, (await NotificationsAsync(s, admin)).Count);
    }

    [Fact]
    public async Task WhatCouldNotBeToldIsToldAtTheNextStart()
    {
        await using var s = CreateServerTester(newDb: true);
        await s.StartAsync();
        var admin = await CreateUserAsync(s, isAdmin: true);
        var owner = await CreateUserAsync(s, isAdmin: false);
        await CreateStoreAsync(s, owner, "First", "ZANO");
        await CreateStoreAsync(s, owner, "Second", "ZANO");
        await ForgetUpgradeAsync(s);

        // Neither a plugin without a wallet address nor an error uses up the only try, stops the server or tells one half.
        await StartWithAsync(s, new ZanoConfiguration());
        await StartWithAsync(s, FailingSettings(s, reads: 1));
        Assert.Empty(await NotificationsAsync(s, admin));

        await StartAgainAsync(s);
        Assert.Equal(2, (await NotificationsAsync(s, admin)).Count);
    }

    [Fact]
    public async Task AStoreThatAServerAdminCanChangeKeepsZano()
    {
        await using var s = CreateServerTester(newDb: true);
        await s.StartAsync();
        var admin = await CreateUserAsync(s, isAdmin: true);
        var disabledAdmin = await CreateUserAsync(s, isAdmin: true);
        await s.PayTester.GetService<UserService>().SetDisabled(disabledAdmin, true);
        var owner = await CreateUserAsync(s, isAdmin: false);
        var access = s.PayTester.GetService<ZanoStoreWalletAccess>();

        var zano = await CreateStoreAsync(s, admin, "ZANO of an admin", "ZANO");
        var asset = await CreateStoreAsync(s, admin, "Asset of an admin", "ZANOQAASSET");
        var second = await CreateStoreAsync(s, owner, "Admin is the second owner", "ZANO");
        await s.PayTester.StoreRepository.AddStoreUser(second.Id, admin, StoreRoleId.Owner);
        var guest = await CreateStoreAsync(s, owner, "Admin is a guest", "ZANO");
        await s.PayTester.StoreRepository.AddStoreUser(guest.Id, admin, StoreRoleId.Guest);
        var disabled = await CreateStoreAsync(s, disabledAdmin, "Admin is disabled", "ZANO");
        var refused = await CreateStoreAsync(s, admin, "Approval taken away", "ZANO");
        await access.SetApprovalAsync(refused.Id, false);
        var off = await CreateStoreAsync(s, admin, "Switched off", "ZANO");
        await SwitchOffAsync(s, off);
        var never = await CreateStoreAsync(s, admin, "Never offered it");

        await ForgetUpgradeAsync(s);
        await StartAgainAsync(s);

        foreach (var store in new[] { zano, asset, second })
        {
            Assert.True(await access.GetDecisionAsync(store.Id), store.StoreName);
        }
        Assert.False(await access.GetDecisionAsync(refused.Id));
        foreach (var store in new[] { guest, disabled, off, never })
        {
            Assert.True(await access.GetDecisionAsync(store.Id) is null, store.StoreName);
        }
        Assert.Equal(new[] { disabled.Id, guest.Id }.Order(), (await NotificationsAsync(s, admin)).Select(n => n.StoreId).Order());

        // It happens once. A store that comes later needs the click of an admin.
        var later = await CreateStoreAsync(s, admin, "Later", "ZANO");
        await StartAgainAsync(s);
        Assert.Null(await access.GetDecisionAsync(later.Id));
    }

    [Fact]
    public async Task AnErrorHalfwayIsMadeUpForAtTheNextStart()
    {
        await using var s = CreateServerTester(newDb: true);
        await s.StartAsync();
        var admin = await CreateUserAsync(s, isAdmin: true);
        var owner = await CreateUserAsync(s, isAdmin: false);
        var stores = new[] { await CreateStoreAsync(s, admin, "First", "ZANO"), await CreateStoreAsync(s, admin, "Second", "ZANO") };
        await CreateStoreAsync(s, owner, "Waiting", "ZANO");
        var access = s.PayTester.GetService<ZanoStoreWalletAccess>();
        await ForgetUpgradeAsync(s);

        await StartWithAsync(s, FailingSettings(s, writes: 1));
        Assert.Single(await Task.WhenAll(stores.Select(store => access.IsApprovedAsync(store.Id))), approved => approved);
        Assert.Empty(await NotificationsAsync(s, admin));

        await StartAgainAsync(s);
        Assert.DoesNotContain(false, await Task.WhenAll(stores.Select(store => access.IsApprovedAsync(store.Id))));
        Assert.Single(await NotificationsAsync(s, admin));
    }

    // What BTCPay Server does with every startup task before it takes requests.
    private static Task StartAgainAsync(ServerTester s) => s.PayTester.RestartStartupTask<ZanoStoreApprovalUpgrade>();

    // The same with one part of the plugin exchanged.
    private static Task StartWithAsync(ServerTester s, object part) =>
        ActivatorUtilities.CreateInstance<ZanoStoreApprovalUpgrade>(s.PayTester.ServiceProvider, part)
            .ExecuteAsync(TestContext.Current.CancellationToken);

    // The database of a version that did not know the approval.
    private static Task ForgetUpgradeAsync(ServerTester s) =>
        s.PayTester.GetService<ISettingsRepository>().UpdateSetting<ZanoStoreApprovalUpgrade.Finished>(null!, ZanoStoreApprovalUpgrade.SettingName);

    private static async Task<string> CreateUserAsync(ServerTester s, bool isAdmin)
    {
        var account = s.NewAccount();
        await account.RegisterAsync(isAdmin);
        return account.UserId;
    }

    private static async Task<StoreData> CreateStoreAsync(ServerTester s, string owner, string name, params string[] codes)
    {
        var stores = s.PayTester.StoreRepository;
        var handlers = s.PayTester.GetService<PaymentMethodHandlerDictionary>();
        var created = new StoreData { StoreName = name };
        await stores.CreateStore(owner, created);
        var store = await stores.FindStore(created.Id);
        Assert.NotNull(store);
        foreach (var code in codes)
        {
            store.SetPaymentMethodConfig(handlers[PaymentTypes.CHAIN.GetPaymentMethodId(code)], new ZanoPaymentPromptDetails());
        }
        await stores.UpdateStore(store);
        return store;
    }

    private static async Task SwitchOffAsync(ServerTester s, StoreData store)
    {
        var blob = store.GetStoreBlob();
        blob.SetExcluded(PaymentTypes.CHAIN.GetPaymentMethodId("ZANO"), true);
        store.SetStoreBlob(blob);
        await s.PayTester.StoreRepository.UpdateStore(store);
    }

    private static async Task<List<NotificationViewModel>> NotificationsAsync(ServerTester s, string userId) =>
        (await s.PayTester.GetService<NotificationManager>().GetNotifications(new NotificationsQuery { UserId = userId }))
        .Items.Where(n => n.Type == "zano-store-approval").ToList();

    private static ZanoStoreWalletAccess FailingSettings(ServerTester s, int reads = int.MaxValue, int writes = int.MaxValue) =>
        new(new LimitedSettings(s.PayTester.GetService<ISettingsRepository>(), reads, writes));

    private sealed class LimitedSettings(ISettingsRepository settings, int reads, int writes) : ISettingsRepository
    {
        public Task<T?> GetSettingAsync<T>(string? name = null) where T : class =>
            reads-- > 0 ? settings.GetSettingAsync<T>(name) : throw new InvalidOperationException("cannot be read");

        public Task UpdateSetting<T>(T obj, string? name = null) where T : class =>
            writes-- > 0 ? settings.UpdateSetting(obj, name) : throw new InvalidOperationException("cannot be written");

        public Task<T> WaitSettingsChanged<T>(CancellationToken cancellationToken = default) where T : class =>
            settings.WaitSettingsChanged<T>(cancellationToken);
    }
}