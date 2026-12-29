using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Client;
using BTCPayServer.Client.Models;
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

using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

using Newtonsoft.Json.Linq;

using Xunit;

using StoreData = BTCPayServer.Data.StoreData;

namespace BTCPayServer.Plugins.IntegrationTests.Zano;

public class ZanoStoreApprovalUpgradeTests(ITestOutputHelper helper) : ZanoIntegrationTestBase(helper)
{
    [Fact]
    public async Task AStoreThatCannotBeReadDoesNotHoldBackTheOthers()
    {
        await using var s = CreateServerTester(newDb: true);
        await s.StartAsync();
        var admin = await CreateUserAsync(s, isAdmin: true);
        var owner = await CreateUserAsync(s, isAdmin: false);
        var readable = new[] { await CreateStoreAsync(s, owner, "First", "ZANO"), await CreateStoreAsync(s, owner, "Second", "ZANO") };
        var broken = await CreateStoreAsync(s, owner, "Broken", "ZANO");
        broken.SetPaymentMethodConfig(PaymentMethodId.Parse("zano-chain"), new JObject());
        await s.PayTester.StoreRepository.UpdateStore(broken);
        Assert.Throws<ArgumentException>(() => broken.GetPaymentMethodConfigs());

        await ForgetUpgradeAsync(s);
        await StartAgainAsync(s);
        await StartAgainAsync(s);

        Assert.Equal(readable.Select(store => store.Id).Order(), (await NotificationsAsync(s, admin)).Select(n => n.StoreId).Order());
        Assert.Null(await s.PayTester.GetService<ZanoStoreWalletAccess>().GetDecisionAsync(broken.Id));
    }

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
        await s.PayTester.StoreRepository.RemoveStore((await CreateStoreAsync(s, owner, "Deleted by its owner", "ZANO")).Id, owner);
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
    public async Task OnlyStoresThatNobodyButServerAdminsCanChangeKeepZano()
    {
        await using var s = CreateServerTester(newDb: true);
        await s.StartAsync();
        var repository = s.PayTester.StoreRepository;
        var access = s.PayTester.GetService<ZanoStoreWalletAccess>();
        var admin = s.NewAccount();
        await admin.RegisterAsync(isAdmin: true);
        var user = s.NewAccount();
        await user.RegisterAsync();
        var disabledAdmin = await CreateUserAsync(s, isAdmin: true);
        var disabledUser = await CreateUserAsync(s, isAdmin: false);
        await s.PayTester.GetService<UserService>().SetDisabled(disabledAdmin, true);
        await s.PayTester.GetService<UserService>().SetDisabled(disabledUser, true);
        var forgetfulAdmin = await CreateUserAsync(s, isAdmin: true);
        await EnterWrongPasswordsAsync(s, forgetfulAdmin);
        var ownRole = new StoreRoleId("May change settings");
        await repository.AddOrUpdateStoreRole(ownRole, [Policies.CanModifyStoreSettings]);

        var expected = new List<(StoreData Store, string Outcome)>();
        async Task<StoreData> Expect(string outcome, string name, string owner, string? member = null, StoreRoleId? role = null)
        {
            var store = await CreateStoreAsync(s, owner, name, "ZANO");
            if (member is not null)
            {
                Assert.True(await repository.AddStoreUser(store.Id, member, role));
            }
            expected.Add((store, outcome));
            return store;
        }

        // An admin owns the store and has sent an invitation.
        await using var context = s.PayTester.GetService<ApplicationDbContextFactory>().CreateContext();
        async Task ExpectInvited(string outcome, string name, string invited, StoreRoleId role, string? sql = null)
        {
            var store = await Expect(outcome, name, admin.UserId);
            Assert.IsType<StoreRepository.CreateStoreInvitationResult.Success>(await repository.CreateStoreInvitation(store.Id, invited, role, admin.UserId));
            if (sql is not null)
            {
                Assert.Equal(1, await context.Database.ExecuteSqlRawAsync(sql, store.Id));
            }
        }

        await Expect("approved", "owned by an admin", admin.UserId);
        await Expect("approved and told", "owned by an admin, with an employee", admin.UserId, user.UserId, StoreRoleId.Employee);
        await Expect("approved", "owned by an admin and a disabled admin", admin.UserId, disabledAdmin, StoreRoleId.Owner);
        await Expect("approved", "owned by an admin who entered wrong passwords", forgetfulAdmin);
        await ExpectInvited("approved", "an employee is invited", user.UserId, StoreRoleId.Employee);
        await ExpectInvited("approved", "another admin is invited as an owner", forgetfulAdmin, StoreRoleId.Owner);
        await ExpectInvited("approved", "the invitation of an owner has expired", user.UserId, StoreRoleId.Owner,
            "UPDATE store_invitations SET expires_at = created - interval '1 minute' WHERE store_id = {0}");
        expected.Add((await CreateStoreAsync(s, admin.UserId, "an asset, owned by an admin", "ZANOQAASSET"), "approved"));

        await Expect("waits", "owned by an admin and a user", admin.UserId, user.UserId, StoreRoleId.Owner);
        await Expect("waits", "owned by an admin, a user has a role of its own", admin.UserId, user.UserId, ownRole);
        await Expect("waits", "owned by an admin and a disabled user", admin.UserId, disabledUser, StoreRoleId.Owner);
        await ExpectInvited("waits", "a user is invited as an owner", user.UserId, StoreRoleId.Owner);
        await ExpectInvited("waits", "a user is invited with a role of its own", user.UserId, ownRole);
        await ExpectInvited("waits", "the role of an invitation cannot be read", user.UserId, StoreRoleId.Employee,
            "UPDATE store_invitations SET role_id = NULL WHERE store_id = {0}");
        await Expect("waits", "owned by a disabled admin", disabledAdmin);
        await Expect("waits", "owned by a disabled admin, another admin is a guest", disabledAdmin, admin.UserId, StoreRoleId.Guest);
        await Expect("waits", "owned by a user, an admin is a guest", user.UserId, admin.UserId, StoreRoleId.Guest);

        // BTCPay Server lets a store owner change the role of a member without asking him. This admin only agreed to be a guest.
        var token = TestContext.Current.CancellationToken;
        var ownerClient = await user.CreateClient();
        var adminClient = await admin.CreateClient();
        async Task<StoreData> MakeAdminAnOwner(StoreData store)
        {
            var added = await ownerClient.AddStoreUser(store.Id, new AddStoreUserDataRequest { Id = admin.UserId, StoreRole = "Guest" }, token);
            await adminClient.AcceptStoreInvitation(added.StoreInvitation.Token, token);
            await ownerClient.UpdateStoreUser(store.Id, admin.UserId, new StoreUserDataRequest { StoreRole = "Owner" }, token);
            return store;
        }

        await MakeAdminAnOwner(await Expect("waits", "owned by a user who made an admin an owner", user.UserId));

        // This owner has given his store away: only the admin can change it now.
        var given = await MakeAdminAnOwner(await Expect("approved and told", "given to an admin, the former owner is a manager", user.UserId));
        await ownerClient.UpdateStoreUser(given.Id, user.UserId, new StoreUserDataRequest { StoreRole = "Manager" }, token);

        await access.SetApprovalAsync((await Expect("refused", "approval taken away", admin.UserId)).Id, false);
        await SwitchOffAsync(s, await Expect("untouched", "switched off", admin.UserId));
        expected.Add((await CreateStoreAsync(s, admin.UserId, "never offered it"), "untouched"));

        await ForgetUpgradeAsync(s);
        await StartAgainAsync(s);

        // It happens once. A store that comes later needs the click of an admin, and nobody is told twice.
        await Expect("untouched", "created after the upgrade", admin.UserId);
        await StartAgainAsync(s);

        var told = (await NotificationsAsync(s, admin.UserId)).ToLookup(n => n.StoreId, n => n.Body.StartsWith("Zano stays on") ? "stays" : "waits");
        var wrong = new List<string>();
        foreach (var (store, outcome) in expected)
        {
            var actual = (await access.GetDecisionAsync(store.Id), told[store.Id].ToArray()) switch
            {
                (true, []) => "approved",
                (true, ["stays"]) => "approved and told",
                (false, []) => "refused",
                (null, []) => "untouched",
                (null, ["waits"]) => "waits",
                _ => "told without a reason"
            };
            if (actual != outcome)
            {
                wrong.Add($"[{store.StoreName}] {actual} instead of {outcome}");
            }
        }
        Assert.True(wrong.Count == 0, "Wrong: " + string.Join(" ", wrong));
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

    // BTCPay Server locks an account for five minutes after five wrong passwords.
    private static async Task EnterWrongPasswordsAsync(ServerTester s, string userId)
    {
        using var scope = s.PayTester.ServiceProvider.CreateScope();
        var manager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await manager.FindByIdAsync(userId);
        Assert.NotNull(user);
        for (var i = 0; i < 5; i++)
        {
            await manager.AccessFailedAsync(user);
        }
        Assert.True(user.IsDisabledTemporarily);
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