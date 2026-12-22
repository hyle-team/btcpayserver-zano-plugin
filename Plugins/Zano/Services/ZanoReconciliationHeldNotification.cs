using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Services.Notifications;

namespace BTCPayServer.Plugins.Zano.Services
{
    // Operator-facing signal that a pass hit ZanoListener.MaxUnaccountedPerPass and
    // changed nothing. Sent to server admins, not to stores: the hold spans every store
    // on the wallet, and only the operator can fix the daemon or wallet endpoint.
    public class ZanoReconciliationHeldNotification : BaseNotification
    {
        private const string TYPE = "zano-reconciliation-held";

        internal class Handler : NotificationHandler<ZanoReconciliationHeldNotification>
        {
            public override string NotificationType => TYPE;

            public override (string identifier, string name)[] Meta
                => new[] { (TYPE, "Zano reconciliation on hold") };

            protected override void FillViewModel(ZanoReconciliationHeldNotification n, NotificationViewModel vm)
            {
                vm.Identifier = n.Identifier;
                vm.Type = n.NotificationType;
                vm.Body =
                    $"Zano reconciliation is on hold: {n.PaymentCount} settled payments look lost at once (limit {n.Limit}), " +
                    "so none were changed. Check that the Zano daemon and wallet are healthy and on the same chain.";
            }
        }

        public int PaymentCount { get; set; }
        public int Limit { get; set; }

        public override string Identifier => TYPE;
        public override string NotificationType => TYPE;
    }
}