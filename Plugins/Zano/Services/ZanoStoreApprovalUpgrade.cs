using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Client;
using BTCPayServer.Data;
using BTCPayServer.Plugins.Zano.Configuration;
using BTCPayServer.Plugins.Zano.Payments;
using BTCPayServer.Services;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Notifications;
using BTCPayServer.Services.Stores;

using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.Zano.Services;

// Up to version 1.2.3 every store could use the shared wallet. Now a server admin has to approve each store.
// This runs once, at the first start after the upgrade and before the server takes requests.
// A store that offers Zano and that a server admin can change is approved. In 1.2.3 only such an admin could use
// the settings page, and he sees Zano in the menu of the store. In every other store the owner can have switched
// Zano on through the API, without an admin. These stores wait, and the admins are told.
public class ZanoStoreApprovalUpgrade(
    ZanoConfiguration configuration,
    StoreRepository storeRepository,
    PaymentMethodHandlerDictionary handlers,
    ZanoStoreWalletAccess walletAccess,
    UserService userService,
    PermissionService permissionService,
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
            var admins = (await userService.GetUsersWithRoles())
                .Where(user => user.Roles.Contains(Roles.ServerAdmin) && !user.User.IsDisabled)
                .Select(user => user.User.Id)
                .ToHashSet();
            var agreed = new List<StoreData>();
            var waiting = new List<StoreData>();
            foreach (var store in await storeRepository.GetStores())
            {
                if (OffersZano(store) && await walletAccess.GetDecisionAsync(store.Id) is null)
                {
                    (AnAdminCanChange(store, admins) ? agreed : waiting).Add(store);
                }
            }

            foreach (var store in agreed)
            {
                await walletAccess.SetApprovalAsync(store.Id, true);
                logger.LogInformation("Store {StoreId} offered Zano before the upgrade and has a server admin as a member: approved for the shared Zano wallet", store.Id);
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

    private bool AnAdminCanChange(StoreData store, HashSet<string> admins) =>
        store.UserStores.Any(member => admins.Contains(member.ApplicationUserId)
            && store.HasPolicy(member.ApplicationUserId, Policies.CanModifyStoreSettings, permissionService));

    private bool OffersZano(StoreData store) =>
        store.GetPaymentMethodConfigs(onlyEnabled: true).Keys
            .Any(id => handlers.TryGetValue(id, out var handler) && handler is ZanoPaymentMethodHandler);
}