using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Services.Notifications;

namespace BTCPayServer.Plugins.Zano.Services;

public class ZanoPriceNotification : BaseNotification
{
    private const string TYPE = "zano-price";

    internal class Handler : NotificationHandler<ZanoPriceNotification>
    {
        public override string NotificationType => TYPE;

        public override (string identifier, string name)[] Meta => [(TYPE, "Odd ZANO price")];

        protected override void FillViewModel(ZanoPriceNotification notification, NotificationViewModel vm)
        {
            vm.Identifier = notification.Identifier;
            vm.Type = notification.NotificationType;
            vm.Body = notification.Text;
        }
    }

    public string Text { get; set; }

    public override string Identifier => TYPE;

    public override string NotificationType => TYPE;
}