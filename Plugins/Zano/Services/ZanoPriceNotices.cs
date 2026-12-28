using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using BTCPayServer.Client;
using BTCPayServer.Data;
using BTCPayServer.HostedServices;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Zano.Configuration;
using BTCPayServer.Rating;
using BTCPayServer.Services;
using BTCPayServer.Services.Notifications;
using BTCPayServer.Services.Stores;

namespace BTCPayServer.Plugins.Zano.Services;

// Runs once a minute and tells those who have to know when the ZANO price is odd: the server admins, and the users who may change the settings
// of a store that uses the price.
public class ZanoPriceNotices(
    ZanoPriceWatch watch,
    ZanoConfiguration configuration,
    StoreRepository storeRepository,
    ZanoStoreWalletAccess walletAccess,
    DefaultRulesCollection defaultRules,
    UserService userService,
    NotificationSender notificationSender,
    TimeProvider time) : IPeriodicTask
{
    private static readonly TimeSpan AudienceLifetime = TimeSpan.FromMinutes(10);

    private sealed record Audience(IReadOnlySet<string> StoreIds, IReadOnlyList<ApplicationUser> Users, long Found);

    public sealed record ShownNotice(string Text, IReadOnlySet<string> StoreIds);

    private Audience _audience;

    // What ZanoPriceBanner.cshtml shows. It is part of every page, so it only looks here.
    public ShownNotice Shown { get; internal set; }

    public async Task Do(CancellationToken cancellationToken)
    {
        if (configuration.ZanoConfigurationItems.Count == 0)
        {
            return;
        }

        await watch.CompareAsync();
        if (watch.Notice is not { } notice)
        {
            Shown = null;
            _audience = null;
            return;
        }

        if (_audience is null || time.GetElapsedTime(_audience.Found) > AudienceLifetime)
        {
            _audience = await FindAudienceAsync();
        }
        Shown = _audience.StoreIds.Count == 0 ? null : new ShownNotice(notice.Text, _audience.StoreIds);
        if (Shown is null || !watch.ShouldNotify(notice))
        {
            return;
        }

        var notification = new ZanoPriceNotification { Text = notice.Text };
        await notificationSender.SendNotification(new AdminScope(), notification);
        foreach (var user in _audience.Users)
        {
            if (!await userService.IsAdminUser(user))
            {
                await notificationSender.SendNotification(new UserScope(user.Id), notification);
            }
        }
    }

    private async Task<Audience> FindAudienceAsync()
    {
        var stores = new List<StoreData>();
        foreach (var store in (await storeRepository.GetStores()).Where(UsesPrice))
        {
            if (await walletAccess.IsApprovedAsync(store.Id))
            {
                stores.Add(store);
            }
        }
        var users = stores.SelectMany(store => store.UserStores)
            .Where(user => user.StoreRole?.Permissions?.Contains(Policies.CanModifyStoreSettings) is true)
            .Select(user => user.ApplicationUser)
            .DistinctBy(user => user.Id)
            .ToList();
        return new Audience(stores.Select(store => store.Id).ToHashSet(), users, time.GetTimestamp());
    }

    // A store that takes ZANO, unless its own rate rules get the price from somewhere else.
    private bool UsesPrice(StoreData store)
    {
        if (store.Archived || !store.GetPaymentMethodConfigs(true).ContainsKey(PaymentTypes.CHAIN.GetPaymentMethodId(ZanoAssets.NativeTicker)))
        {
            return false;
        }
        var blob = store.GetStoreBlob();
        var rules = blob.GetRateRules(defaultRules).Primary;
        return new[] { "USD", blob.DefaultCurrency }
            .Any(currency => rules.GetRuleFor(new CurrencyPair(ZanoAssets.NativeTicker, currency)).ExchangeRates
                .Any(rate => rate.Exchange == ZanoExplorerRateProvider.Id));
    }
}