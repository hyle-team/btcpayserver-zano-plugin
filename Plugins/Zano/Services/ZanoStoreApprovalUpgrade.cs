using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Client;
using BTCPayServer.Data;
using BTCPayServer.Payments;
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
// A store that offers Zano is approved if server admins can change its settings and nobody else can. An admin among
// its members is not enough: a store owner could switch Zano on through the API, and he can make an admin an owner
// of the store without asking him. Such a store waits, and the admins are told.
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
                .Where(user => user.Roles.Contains(Roles.ServerAdmin))
                .ToDictionary(user => user.User.Id, user => user.User);
            var agreed = new List<StoreData>();
            var waiting = new List<StoreData>();
            foreach (var store in await storeRepository.GetStores())
            {
                // BTCPay Server keeps a store that its owner has deleted, only without members.
                if (store.UserStores.Count > 0 && OffersZano(store) && await walletAccess.GetDecisionAsync(store.Id) is null)
                {
                    (await OnlyAdminsCanChangeAsync(store, admins) ? agreed : waiting).Add(store);
                }
            }

            foreach (var store in agreed)
            {
                await walletAccess.SetApprovalAsync(store.Id, true);
                logger.LogInformation("Store {StoreId} offered Zano before the upgrade and only server admins can change its settings: approved for the shared Zano wallet", store.Id);
            }

            // In a store with other members, one of them may have been its owner and have switched Zano on.
            // So an admin should know that it stays on. A store of admins alone needs no message.
            foreach (var store in agreed.Where(store => !store.UserStores.All(member => admins.ContainsKey(member.ApplicationUserId))))
            {
                await notificationSender.SendNotification(new AdminScope(),
                    new ZanoStoreApprovalNotification { StoreId = store.Id, StoreName = store.StoreName, Approved = true });
            }

            foreach (var store in waiting)
            {
                await notificationSender.SendNotification(new AdminScope(),
                    new ZanoStoreApprovalNotification { StoreId = store.Id, StoreName = store.StoreName });
                logger.LogInformation("Store {StoreId} offered Zano before the upgrade and waits for the approval of a server admin", store.Id);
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

    private async Task<bool> OnlyAdminsCanChangeAsync(StoreData store, Dictionary<string, ApplicationUser> admins)
    {
        // A disabled account without admin rights counts too, because its owner could use the API before.
        var canChange = store.UserStores.Select(member => member.ApplicationUserId)
            .Where(id => store.HasPolicy(id, Policies.CanModifyStoreSettings, permissionService))
            .ToList();
        if (!canChange.All(admins.ContainsKey) || !canChange.Any(id => IsActive(admins[id])))
        {
            return false;
        }

        // An open invitation can be accepted after the upgrade. If its role cannot be read, the store waits.
        var change = Permission.Create(Policies.CanModifyStoreSettings, store.Id);
        var rolesWithoutTheRight = (await storeRepository.GetStoreRoles(store.Id))
            .Where(role => !role.ToPermissionSet(store.Id).HasPermission(change, permissionService))
            .Select(role => role.Id)
            .ToHashSet();
        return (await storeRepository.GetStoreInvitations(store.Id)).All(invitation =>
            invitation.IsExpired() || admins.ContainsKey(invitation.UserId) || rolesWithoutTheRight.Contains(invitation.RoleId));
    }

    // Wrong passwords lock an account for a few minutes. That does not make it a disabled one.
    private static bool IsActive(ApplicationUser admin) => !admin.IsDisabled || admin.IsDisabledTemporarily;

    private bool OffersZano(StoreData store) =>
        ReadPaymentMethods(store).Any(id => handlers.TryGetValue(id, out var handler) && handler is ZanoPaymentMethodHandler);

    // The API can save a payment method twice, in capital and in small letters. After that BTCPay Server cannot read
    // the store any more. Such a store gets no approval, and it must not hold back the others.
    private IEnumerable<PaymentMethodId> ReadPaymentMethods(StoreData store)
    {
        try
        {
            return store.GetPaymentMethodConfigs(onlyEnabled: true).Keys;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The payment methods of store {StoreId} cannot be read, so it is not approved for the shared Zano wallet", store.Id);
            return [];
        }
    }
}