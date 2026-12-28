using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Data;
using BTCPayServer.Plugins.Zano.Configuration;
using BTCPayServer.Plugins.Zano.Payments;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Notifications;
using BTCPayServer.Services.Stores;

using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.Zano.Services;

// Up to version 1.2.3 every store could use the shared wallet. Now a server admin has to approve each store.
// At the first start after the upgrade this tells the admins once which stores wait for that.
public class ZanoStoreApprovalUpgrade(
    ZanoConfiguration configuration,
    StoreRepository storeRepository,
    PaymentMethodHandlerDictionary handlers,
    ZanoStoreWalletAccess walletAccess,
    ISettingsRepository settings,
    NotificationSender notificationSender,
    ILogger<ZanoStoreApprovalUpgrade> logger) : IStartupTask
{
    internal const string SettingName = "Zano.StoreApprovalUpgrade";

    internal sealed record Finished(DateTimeOffset At);

    public async Task ExecuteAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (configuration.ZanoConfigurationItems.Count == 0
                || await settings.GetSettingAsync<Finished>(SettingName) is not null)
            {
                return;
            }

            // Read everything before the first notification goes out. An error in between would repeat it at every start.
            var waiting = new List<StoreData>();
            foreach (var store in await storeRepository.GetStores())
            {
                if (OffersZano(store) && await walletAccess.GetDecisionAsync(store.Id) is null)
                {
                    waiting.Add(store);
                }
            }

            foreach (var store in waiting)
            {
                await notificationSender.SendNotification(new AdminScope(),
                    new ZanoStoreApprovalNotification { StoreId = store.Id, StoreName = store.StoreName });
            }

            // Also when no store waits: whoever sets up Zano from now on reads about the approval on its page.
            await settings.UpdateSetting(new Finished(DateTimeOffset.UtcNow), SettingName);
        }
        catch (Exception ex)
        {
            // The server starts all the same.
            logger.LogError(ex, "Could not finish the upgrade to approvals for the shared Zano wallet. The next start tries again");
        }
    }

    private bool OffersZano(StoreData store) =>
        store.GetPaymentMethodConfigs(onlyEnabled: true).Keys
            .Any(id => handlers.TryGetValue(id, out var handler) && handler is ZanoPaymentMethodHandler);
}