using System.Collections.Immutable;
using System.Net;
using System.Text;

using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Zano;
using BTCPayServer.Plugins.Zano.Configuration;
using BTCPayServer.Plugins.Zano.Payments;
using BTCPayServer.Plugins.Zano.RPC;
using BTCPayServer.Plugins.Zano.Services;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Notifications;
using BTCPayServer.Tests;

using Microsoft.Extensions.Hosting;

using Newtonsoft.Json.Linq;

using Xunit;

namespace BTCPayServer.Plugins.IntegrationTests.Zano;

// Core lists a closed invoice while one of its payments waits for confirmations, and with that
// payment only. The loss check has to see the settled ones all the same.
public class ZanoClosedInvoiceTests(ITestOutputHelper helper) : ZanoIntegrationTestBase(helper)
{
    private static readonly PaymentMethodId Method = PaymentTypes.CHAIN.GetPaymentMethodId("ZANO");
    private static readonly string AnchorTx = new('a', 64);

    // In the last case the other payment waits for so long that only core still lists the invoice.
    [Theory]
    [InlineData("Settled", 2, null)]
    [InlineData("Settled", 2, 0)]
    [InlineData("Expired", 2, 0)]
    [InlineData("Invalid", 2, 0)]
    [InlineData("Settled", 80, 70)]
    public async Task AClosedInvoiceComesWithAllItsPayments(string status, int settledHoursAgo, int? anotherOneWaitsForHours)
    {
        await using var server = CreateServerTester(newDb: true);
        var listener = await StartAsync(server);
        await SaveAsync(server, Invoice(server, 1, status, settledHoursAgo, anotherOneWaitsForHours));

        var invoice = Assert.Single(await listener.GetReconciliationInvoices(Method, TestContext.Current.CancellationToken));

        Assert.Equal(anotherOneWaitsForHours.HasValue ? [Tx(1), Tx(101)] : [Tx(1)], invoice.GetPayments(false).Select(p => p.Id.Split('#')[0]).Order());
    }

    // Four are more than may be marked. The customer of the fourth has just paid again.
    [Fact]
    public async Task FourLostPaymentsGoOnHoldAlsoWhileOneInvoiceHasAPaymentWaiting()
    {
        await using var server = CreateServerTester(newDb: true);
        var listener = await StartAsync(server);
        await SaveAsync(server, Enumerable.Range(1, 4).Select(n => Invoice(server, n, "Settled", 2, anotherOneWaitsForHours: n == 4 ? 0 : null)).ToArray());
        // The payment that waits is in the daemon's pool. The settled ones are nowhere.
        using var client = new HttpClient(new Chain { Pool = { Tx(104) } });

        await PollAsync(server, listener, client, 5);

        var lost = (await LoadAsync(server, 4)).Select(i => i.GetPayments(false).Single(p => p.Status != PaymentStatus.Processing)).ToArray();
        Assert.Equal([Tx(1), Tx(2), Tx(3), Tx(4)], lost.Select(p => p.Id.Split('#')[0]));
        Assert.All(lost, p => Assert.Equal(PaymentStatus.Settled, p.Status));
        Assert.All(lost, p => Assert.NotNull(p.Details["heldAt"]));
    }

    // BTCPay stopped after it had saved the late payment and before it looked at the invoice.
    // After the start it looks at open invoices only.
    [Fact]
    public async Task AnExpiredInvoiceBecomesPaidLateAfterAStop()
    {
        await using var server = CreateServerTester(newDb: true);
        var listener = await StartAsync(server);
        await SaveAsync(server, Invoice(server, 1, "Expired", 0, null));
        using var client = new HttpClient(new Chain { Payments = { 1 } });

        await PollAsync(server, listener, client, 1);

        await TestUtils.EventuallyAsync(async () =>
        {
            var invoice = Assert.Single(await LoadAsync(server, 1));
            Assert.Equal((Client.Models.InvoiceStatus.Expired, Client.Models.InvoiceExceptionStatus.PaidLate), (invoice.Status, invoice.ExceptionStatus));
        });
    }

    // The open invoice was paid in two parts. The first one settled and is lost, the second one
    // still waits.
    [Theory]
    [InlineData("Settled", 60, "SETTLED invoice", "The invoice stays settled", "Settled")]
    [InlineData("Processing", 60, "PROCESSING invoice", "the invoice can go back to New and expire", "New")]
    [InlineData("Processing", -1, "PROCESSING invoice", "the invoice can go back to New and expire", "Expired")]
    public async Task TheLossAlertSaysWhatHappensToTheInvoice(string status, int minutesLeft, string invoiceText, string text, string after)
    {
        await using var server = CreateServerTester(newDb: true);
        var listener = await StartAsync(server);
        var user = server.NewAccount();
        await user.GrantAccessAsync();
        var open = status == "Processing";
        var saved = Invoice(server, 1, status, 0, anotherOneWaitsForHours: open ? 0 : null, price: open ? 2m : 1m, expires: DateTimeOffset.UtcNow.AddMinutes(minutesLeft));
        saved.StoreDataId = user.StoreId;
        await SaveAsync(server, saved);
        using var client = new HttpClient(new Chain { Pool = { Tx(101) } });

        await PollAsync(server, listener, client, 5);

        await TestUtils.EventuallyAsync(async () => Assert.Equal(after, Assert.Single(await LoadAsync(server, 1)).Status.ToString()));
        var (alerts, _) = await server.PayTester.GetService<NotificationManager>().GetNotifications(new NotificationsQuery { UserId = user.UserId });
        var alert = Assert.Single(alerts, a => a.Type == "zano-payment-reconciliation").Body;
        Assert.Contains(invoiceText, alert);
        Assert.Contains(text, alert);
    }

    private static async Task PollAsync(ServerTester server, ZanoListener listener, HttpClient client, int polls)
    {
        var group = server.PayTester.GetService<ZanoConfiguration>().GroupByWallet().Single(g => g.CryptoCodes.Contains("ZANO"));
        var rpc = server.PayTester.GetService<ZanoRpcProvider>();
        var endpoint = new JsonRpcClient(new Uri("http://zano.invalid"), client);
        rpc.WalletRpcClients = rpc.WalletRpcClients.Keys.ToImmutableDictionary(code => code, _ => endpoint);
        rpc.DaemonRpcClients = rpc.WalletRpcClients;
        foreach (var code in group.CryptoCodes)
        {
            rpc.Summaries[code] = new ZanoRpcProvider.ZanoSummary { Synced = true, WalletAvailable = true, WalletHeight = 1000, CurrentHeight = 1000 };
        }
        for (var poll = 0; poll < polls; poll++)
        {
            await listener.UpdateAllPaymentStatesForWalletGroupAsync(group, TestContext.Current.CancellationToken);
        }
    }

    private static async Task<InvoiceEntity[]> LoadAsync(ServerTester server, int count)
    {
        var query = new InvoiceQuery { InvoiceId = Enumerable.Range(1, count).Select(n => $"invoice-{n}").ToArray() };
        var invoices = await server.PayTester.GetService<InvoiceRepository>().GetInvoices(query, TestContext.Current.CancellationToken);
        return invoices.OrderBy(i => i.Id).ToArray();
    }

    private static string Tx(int n) => n.ToString("x64");
    private static string Pid(int n) => (0xabcdef0000000000UL + (ulong)n).ToString("x16");

    private static async Task<ZanoListener> StartAsync(ServerTester server)
    {
        await server.StartAsync();
        var services = server.PayTester.GetService<IEnumerable<IHostedService>>();
        await services.OfType<ZanoSummaryUpdaterHostedService>().Single().StopAsync(TestContext.Current.CancellationToken);
        var listener = services.OfType<ZanoListener>().Single();
        await listener.StopAsync(TestContext.Current.CancellationToken);
        return listener;
    }

    private static async Task SaveAsync(ServerTester server, params InvoiceData[] invoices)
    {
        using var db = server.PayTester.GetService<InvoiceRepository>().DbContextFactory.CreateContext();
        db.Invoices.AddRange(invoices);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        // A poll before the listener stopped may have remembered an empty selection.
        server.PayTester.GetService<IEnumerable<IHostedService>>().OfType<ZanoListener>().Single()
            .ForgetSelection(server.PayTester.GetService<ZanoConfiguration>().GroupByWallet().Single(g => g.CryptoCodes.Contains("ZANO")));
    }

    private static InvoiceData Invoice(ServerTester server, int n, string status, int settledHoursAgo, int? anotherOneWaitsForHours,
        decimal price = 1m, DateTimeOffset expires = default)
    {
        var handler = (ZanoPaymentMethodHandler)server.PayTester.GetService<PaymentMethodHandlerDictionary>()[Method];
        var settled = DateTimeOffset.UtcNow.AddHours(-settledHoursAgo);
        var entity = new InvoiceEntity
        {
            InvoiceTime = settled.AddHours(-1),
            ExpirationTime = expires,
            MonitoringExpiration = expires.AddDays(1),
            Currency = "ZANO",
            Price = price,
            SpeedPolicy = Client.Models.SpeedPolicy.MediumSpeed
        };
        entity.AddRate(new("ZANO", "ZANO"), 1m);
        entity.SetPaymentPrompt(Method, new PaymentPrompt
        {
            Currency = "ZANO",
            Divisibility = 12,
            Destination = $"iZ{Pid(n)}",
            Details = JToken.FromObject(new ZanoOnChainPaymentMethodDetails { PaymentId = Pid(n), AssetId = ZanoAssets.NativeAssetId }, handler.Serializer)
        });
        var invoice = new InvoiceData { Id = $"invoice-{n}", Status = status, ExceptionStatus = "", Payments = [Payment(n, PaymentStatus.Settled, settled)] };
        if (anotherOneWaitsForHours is { } hours)
        {
            invoice.Payments.Add(Payment(100 + n, PaymentStatus.Processing, DateTimeOffset.UtcNow.AddHours(-hours)));
        }
        invoice.SetBlob(entity);
        return invoice;

        PaymentData Payment(int tx, PaymentStatus paymentStatus, DateTimeOffset created) => new()
        {
            Id = $"{Tx(tx)}#{Pid(n)}",
            Created = created,
            PaymentMethodId = Method.ToString(),
            Status = paymentStatus,
            Currency = "ZANO",
            Amount = 1m,
            Blob2 = new JObject
            {
                ["details"] = JToken.FromObject(new ZanoPaymentData
                {
                    TransactionId = Tx(tx),
                    PaymentId = Pid(n),
                    AssetId = ZanoAssets.NativeAssetId,
                    BlockHeight = paymentStatus == PaymentStatus.Settled ? 985 : 0,
                    SettledAt = paymentStatus == PaymentStatus.Settled ? created.ToUnixTimeSeconds() : null
                }, handler.Serializer)
            }.ToString()
        };
    }

    // Wallet and daemon on the same chain of 1000 blocks. Block 985 has an older transfer and
    // the payments given here.
    private sealed class Chain : HttpMessageHandler
    {
        public HashSet<int> Payments { get; } = [];
        public HashSet<string> Pool { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var payload = JObject.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var parameters = payload["params"] as JObject ?? [];
            var tx = parameters.Value<string>("tx_hash") ?? "";
            string[] inBlock = [AnchorTx, .. Payments.Select(Tx)];
            object body = payload.Value<string>("method") switch
            {
                "get_recent_txs_and_info2" => new { result = new { transfers = Payments.Select(Row).Append(new { tx_hash = AnchorTx, height = 985 }), total_transfers = inBlock.Length, last_item_index = inBlock.Length - 1 } },
                "get_wallet_info" => new { result = new { current_height = 999, is_whatch_only = false } },
                "get_bulk_payments" => new { result = new { payments = Payments.Select(n => new { tx_hash = Tx(n), payment_id = Pid(n), block_height = 985, amount = 1_000_000_000_000 }) } },
                "get_tx_details" when inBlock.Contains(tx) => new { result = new { status = "OK", tx_info = new { id = tx, keeper_block = 985 } } },
                "get_tx_details" when Pool.Contains(tx) => new { result = new { status = "OK", tx_info = new { id = tx, keeper_block = -1 } } },
                "get_tx_details" => new { error = new { code = -14, message = "tx is not found" } },
                "get_blocks_details" => new { result = new { status = "OK", blocks = Enumerable.Range(parameters.Value<int>("height_start"), parameters.Value<int>("count")).Where(h => h < 1000).Select(h => Block(h, h == 985 ? inBlock : [])) } },
                var method => throw new InvalidOperationException($"Unexpected RPC {method}.")
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JObject.FromObject(body).ToString(), Encoding.UTF8, "application/json") };
        }

        private static object Row(int n) => new
        {
            tx_hash = Tx(n),
            height = 985,
            subtransfers_by_pid = new[]
            {
                new { payment_id = Pid(n), subtransfers = new[] { new { amount = 1_000_000_000_000, asset_id = ZanoAssets.NativeAssetId, is_income = true } } }
            }
        };

        private static object Block(int height, string[] transactions) => new
        {
            height,
            id = height.ToString("x64"),
            prev_id = (height - 1).ToString("x64"),
            is_orphan = false,
            transactions_details = transactions.Prepend(new string('c', 64)).Select(id => new { id })
        };
    }
}