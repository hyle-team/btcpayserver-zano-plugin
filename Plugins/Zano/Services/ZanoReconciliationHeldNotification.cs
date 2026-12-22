using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Configuration;
using BTCPayServer.Plugins.Zano.Controllers;
using BTCPayServer.Services.Notifications;

using Microsoft.AspNetCore.Routing;

namespace BTCPayServer.Plugins.Zano.Services
{
    // Operator-facing signal that more payments were lost than
    // ZanoListener.MaxUnapprovedLosses allows and are on hold. Sent to server admins, not
    // to stores: the hold spans every store on the wallet, and only the operator can fix
    // the daemon or wallet endpoint or accept the loss. The link leads to the page that
    // does the latter.
    public class ZanoReconciliationHeldNotification : BaseNotification
    {
        private const string TYPE = "zano-reconciliation-held";

        internal class Handler : NotificationHandler<ZanoReconciliationHeldNotification>
        {
            private readonly LinkGenerator _linkGenerator;
            private readonly BTCPayServerOptions _options;

            public Handler(LinkGenerator linkGenerator, BTCPayServerOptions options)
            {
                _linkGenerator = linkGenerator;
                _options = options;
            }

            public override string NotificationType => TYPE;

            public override (string identifier, string name)[] Meta
                => new[] { (TYPE, "Zano reconciliation on hold") };

            protected override void FillViewModel(ZanoReconciliationHeldNotification n, NotificationViewModel vm)
            {
                vm.Identifier = n.Identifier;
                vm.Type = n.NotificationType;
                vm.Body =
                    $"Zano reconciliation is on hold: {n.PaymentCount} settled {(n.PaymentCount == 1 ? "payment looks" : "payments look")} lost. " +
                    $"{(n.PaymentCount == 1 ? "It was" : "They were")} not changed, because more than {n.Limit} went missing within an hour. Check that the Zano daemon and wallet are healthy and on the same chain. " +
                    "If the loss is real, review and accept it.";
                vm.ActionLink = _linkGenerator.GetPathByAction(
                    nameof(UIZanoServerController.HeldPayments), "UIZanoServer", null, _options.RootPath);
            }
        }

        public int PaymentCount { get; set; }
        public int Limit { get; set; }

        public override string Identifier => TYPE;
        public override string NotificationType => TYPE;
    }
}