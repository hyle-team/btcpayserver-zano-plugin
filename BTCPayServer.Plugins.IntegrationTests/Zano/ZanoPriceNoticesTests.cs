using BTCPayServer.Data;
using BTCPayServer.HostedServices;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Zano.Payments;
using BTCPayServer.Plugins.Zano.Services;
using BTCPayServer.Services.Notifications;
using BTCPayServer.Tests;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using Newtonsoft.Json.Linq;

using Xunit;

namespace BTCPayServer.Plugins.IntegrationTests.Zano;

public class ZanoPriceNoticesTests(ITestOutputHelper helper) : ZanoIntegrationTestBase(helper)
{
    // The first and the last line of the notice lie on top of everything else, and the content of the page begins below it.
    private const string CanBeRead = """
        notice => {
            const box = notice.getBoundingClientRect();
            const section = document.querySelector("#mainContent > section");
            const isOnTop = (x, y) => notice.contains(document.elementFromPoint(x, y));
            return isOnTop(box.left + 9, box.top + 2) && isOnTop(box.right - 9, box.bottom - 2)
                && section.getBoundingClientRect().top + parseFloat(getComputedStyle(section).paddingTop) >= box.bottom;
        }
        """;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AdminsAndTheOwnersOfStoresWithZanoAreTold()
    {
        await using var s = CreatePlaywrightTester(newDb: true);
        await s.StartAsync();
        var server = s.Server.PayTester;
        // Otherwise the plugin puts the real state over the one of this test, once a minute.
        await server.GetService<IEnumerable<IHostedService>>().OfType<PeriodicTaskLauncherHostedService>().Single().StopAsync(Token);

        // Each of the stores that must stay out of it has one reason for that.
        var admin = await NewAccountAsync(s, true);
        var adminWithStore = await NewAccountAsync(s, true);
        await SetUpAsync(server, adminWithStore.StoreId);
        var owner = await NewAccountAsync(s);
        await SetUpAsync(server, owner.StoreId);
        var secondStore = await AddStoreAsync(owner);
        await SetUpAsync(server, secondStore);
        var employee = await NewAccountAsync(s);
        await owner.AddEmployee(employee.UserId);
        var withoutZano = await NewAccountAsync(s);
        await SetUpAsync(server, withoutZano.StoreId, takesZano: false);
        var withoutApproval = await NewAccountAsync(s);
        await SetUpAsync(server, withoutApproval.StoreId, approved: false);
        var archived = await NewAccountAsync(s);
        await SetUpAsync(server, archived.StoreId, archived: true);
        var withOwnRules = await NewAccountAsync(s);
        await SetUpAsync(server, withOwnRules.StoreId, script: "ZANO_USD = zanocoinpaprika(ZANO_USD); ZANO_X = ZANO_USD * USD_X;");

        // The explorer is down for twelve minutes.
        var clock = new LaterClock();
        var watch = new ZanoPriceWatch(new ZanoCoinPaprikaRateProvider(new HttpClient(new Offline()), clock), clock);
        var notices = ActivatorUtilities.CreateInstance<ZanoPriceNotices>(server.GetService<IServiceProvider>(), watch, clock);
        for (var i = 0; i < 3; i++)
        {
            watch.Follow(new ZanoPriceAnswer(0m, "no answer"), new ZanoPriceAnswer(2.28m));
            await notices.Do(Token);
            clock.Later += TimeSpan.FromMinutes(6);
        }

        // One message for each of them, however many stores they have and however often the plugin looks.
        await notices.Do(Token);
        var told = await Task.WhenAll(new[] { admin, adminWithStore, owner }.Select(MessagesOfAsync));
        Assert.Equal([1, 1, 1], told);
        var notTold = await Task.WhenAll(new[] { employee, withoutZano, withoutApproval, archived, withOwnRules }.Select(MessagesOfAsync));
        Assert.Equal([0, 0, 0, 0, 0], notTold);

        // The pages show what the plugin has found out.
        var pages = server.GetService<ZanoPriceNotices>();
        pages.Shown = notices.Shown;
        await LogInAsync(s, admin);
        Assert.True(await IsShownAsync(s, $"/stores/{admin.StoreId}"));
        Assert.True(await IsShownAsync(s, "/server/users"));
        Assert.Contains("Zano's explorer gives no usable ZANO price (no answer)", await s.Page.InnerTextAsync("#ZanoPriceNotice"));
        await LogInAsync(s, owner);
        Assert.True(await IsShownAsync(s, $"/stores/{owner.StoreId}"));
        Assert.True(await IsShownAsync(s, $"/stores/{secondStore}/invoices"));
        await LogInAsync(s, employee);
        Assert.False(await IsShownAsync(s, $"/stores/{owner.StoreId}/invoices"));
        await LogInAsync(s, withoutZano);
        Assert.False(await IsShownAsync(s, $"/stores/{withoutZano.StoreId}"));
        await LogInAsync(s, withOwnRules);
        Assert.False(await IsShownAsync(s, $"/stores/{withOwnRules.StoreId}"));

        // It goes by itself.
        watch.Follow(new ZanoPriceAnswer(2.30m), new ZanoPriceAnswer(2.30m));
        await notices.Do(Token);
        pages.Shown = notices.Shown;
        await LogInAsync(s, owner);
        Assert.False(await IsShownAsync(s, $"/stores/{owner.StoreId}"));

        async Task<int> MessagesOfAsync(TestAccount account)
        {
            var inbox = await server.GetService<NotificationManager>().GetNotifications(new NotificationsQuery { UserId = account.UserId, Take = 50 });
            return inbox.Items.Count(m => m.Body?.Contains("Zano's explorer gives no usable ZANO price") is true);
        }
    }

    [Fact]
    public async Task NobodyIsToldWhenNoStoreTakesZano()
    {
        await using var s = CreatePlaywrightTester(newDb: true);
        await s.StartAsync();
        await NewAccountAsync(s, true);
        var clock = new LaterClock();
        var watch = new ZanoPriceWatch(new ZanoCoinPaprikaRateProvider(new HttpClient(new Offline()), clock), clock);
        var notices = ActivatorUtilities.CreateInstance<ZanoPriceNotices>(s.Server.PayTester.GetService<IServiceProvider>(), watch, clock);
        watch.Follow(new ZanoPriceAnswer(0m, "no answer"), new ZanoPriceAnswer(0m, "no price"));
        clock.Later += TimeSpan.FromMinutes(6);

        await notices.Do(Token);

        Assert.NotNull(watch.Notice);
        Assert.Null(notices.Shown);
    }

    private static async Task<TestAccount> NewAccountAsync(PlaywrightTester s, bool isAdmin = false)
    {
        var account = s.Server.NewAccount();
        await account.RegisterAsync(isAdmin);
        await account.CreateStoreAsync("kraken");
        return account;
    }

    private static async Task<string> AddStoreAsync(TestAccount account)
    {
        var first = account.StoreId;
        await account.CreateStoreAsync("kraken");
        var second = account.StoreId;
        account.StoreId = first;
        return second;
    }

    private static async Task SetUpAsync(BTCPayServerTester server, string storeId, bool takesZano = true, bool approved = true, bool archived = false,
        string? script = null)
    {
        var store = await server.StoreRepository.FindStore(storeId);
        Assert.NotNull(store);
        store.Archived = archived;
        if (takesZano)
        {
            store.SetPaymentMethodConfig(PaymentTypes.CHAIN.GetPaymentMethodId("ZANO"), JObject.FromObject(new ZanoPaymentPromptDetails()));
        }
        if (script is not null)
        {
            var blob = store.GetStoreBlob();
            blob.PrimaryRateSettings = new() { RateScripting = true, RateScript = script };
            store.SetStoreBlob(blob);
        }
        await server.StoreRepository.UpdateStore(store);
        await server.GetService<ZanoStoreWalletAccess>().SetApprovalAsync(storeId, approved);
    }

    private static async Task LogInAsync(PlaywrightTester s, TestAccount account)
    {
        await s.Page.Context.ClearCookiesAsync();
        await s.GoToUrl("/login");
        await s.LogIn(account.Email, account.Password);
    }

    private static async Task<bool> IsShownAsync(PlaywrightTester s, string page)
    {
        await s.GoToUrl(page);
        await s.Page.WaitForLoadStateAsync();
        Assert.EndsWith(page, s.Page.Url);
        var notice = s.Page.Locator("#ZanoPriceNotice");
        if (await notice.CountAsync() == 0)
        {
            return false;
        }

        // On a phone and in the narrowest window with the menu at the side. BTCPay's top bar is fixed and covers what lies under it, and its list of
        // users is wider than such a window. The page is loaded anew each time, because the menu slides over it for a moment when a window is made
        // narrower.
        foreach (var width in new[] { 390, 1000 })
        {
            await s.Page.SetViewportSizeAsync(width, 800);
            await s.Page.ReloadAsync();
            Assert.True(await notice.EvaluateAsync<bool>(CanBeRead), $"The notice on {page} cannot be read, {width} pixels wide");
        }
        return true;
    }

    private sealed class LaterClock : TimeProvider
    {
        public TimeSpan Later { get; set; }

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Later;

        public override long GetTimestamp() => base.GetTimestamp() + (long)(Later.TotalSeconds * TimestampFrequency);
    }

    private sealed class Offline : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("No network in this test");
    }
}