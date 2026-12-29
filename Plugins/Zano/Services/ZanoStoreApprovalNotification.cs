using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Configuration;
using BTCPayServer.Plugins.Zano.Controllers;
using BTCPayServer.Services.Notifications;

using Microsoft.AspNetCore.Routing;

namespace BTCPayServer.Plugins.Zano.Services;

public class ZanoStoreApprovalNotification : BaseNotification
{
    private const string TYPE = "zano-store-approval";

    internal class Handler(LinkGenerator linkGenerator, BTCPayServerOptions options) : NotificationHandler<ZanoStoreApprovalNotification>
    {
        public override string NotificationType => TYPE;

        public override (string identifier, string name)[] Meta => [(TYPE, "Approval of Zano stores")];

        protected override void FillViewModel(ZanoStoreApprovalNotification notification, NotificationViewModel vm)
        {
            vm.Identifier = notification.Identifier;
            vm.Type = notification.NotificationType;
            vm.StoreId = notification.StoreId;
            vm.Body = notification.Approved
                ? $"Zano stays on in the store \"{notification.StoreName}\", because only server admins can change its settings. " +
                  "There is nothing to do. You can take the approval away under \"Zano assets\"."
                : $"The store \"{notification.StoreName}\" offered Zano payments until this update. " +
                  "Its new invoices offer none until you approve the store for the shared Zano wallet.";
            vm.ActionLink = linkGenerator.GetPathByAction(
                nameof(UIZanoStoreController.StoreZanoAssets), "UIZanoStore", new { storeId = notification.StoreId }, options.RootPath);
        }
    }

    public string StoreId { get; set; }
    public string StoreName { get; set; }
    public bool Approved { get; set; }
    public override string Identifier => TYPE;
    public override string NotificationType => TYPE;
}