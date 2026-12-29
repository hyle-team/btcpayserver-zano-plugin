using System.Net;
using System.Text;

using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Zano;
using BTCPayServer.Plugins.Zano.Configuration;
using BTCPayServer.Plugins.Zano.Payments;
using BTCPayServer.Plugins.Zano.RPC;
using BTCPayServer.Plugins.Zano.RPC.Models;
using BTCPayServer.Plugins.Zano.Services;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Tests;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using Newtonsoft.Json.Linq;

using Xunit;

namespace BTCPayServer.Plugins.IntegrationTests.Zano;

public class ZanoProcessingReconciliationTests(ITestOutputHelper helper) : ZanoIntegrationTestBase(helper)
{
    // The wallet's history does not reach the payment. The daemon shows how deep it is, and it
    // settles once the wallet finds it by its payment ID.
    [Fact]
    public async Task RecordedPaymentOutsideHistorySettlesOnceTheWalletFindsItByPaymentId()
    {
        await using var s = CreatePlaywrightTester(newDb: true);
        var state = await PrepareAsync(s);
        using var fixture = new ProbeFixture(state.Rpc, state.Height, "{\"result\":{\"status\":\"OK\",\"tx_info\":{\"keeper_block\":-1}}}");
        var group = Group(s);
        await state.Listener.UpdateAllPaymentStatesForWalletGroupAsync(group, TestContext.Current.CancellationToken);
        Assert.Equal(PaymentStatus.Processing, Assert.Single((await s.Server.PayTester.InvoiceRepository.GetInvoice(state.Invoice.Id)).GetPayments(false)).Status);

        fixture.Daemon.Reply = Confirmed(state.Height);
        var updates = new List<string>();
        using var subscription = s.Server.PayTester.GetService<EventAggregator>().Subscribe<InvoiceNeedUpdateEvent>(e => updates.Add(e.InvoiceId));
        await state.Listener.UpdateAllPaymentStatesForWalletGroupAsync(group, TestContext.Current.CancellationToken);
        var waiting = Assert.Single((await s.Server.PayTester.InvoiceRepository.GetInvoice(state.Invoice.Id)).GetPayments(false));
        var details = state.Handler.ParsePaymentDetails(waiting.Details);
        Assert.Equal((PaymentStatus.Processing, 10L), (waiting.Status, details.ConfirmationCount));

        fixture.Wallet.OutsideHistory = [Receipt(details.TransactionId, details.PaymentId, state.Height - 10, details.AssetId, 1_000_000_000_000m)];
        await state.Listener.UpdateAllPaymentStatesForWalletGroupAsync(group, TestContext.Current.CancellationToken);
        Assert.Equal(30, fixture.Wallet.Pages);
        Assert.Equal(3, fixture.Daemon.Probes);
        var after = await s.Server.PayTester.InvoiceRepository.GetInvoice(state.Invoice.Id);
        var payment = Assert.Single(after.GetPayments(false));
        details = state.Handler.ParsePaymentDetails(payment.Details);
        Assert.Equal(PaymentStatus.Settled, payment.Status);
        Assert.Equal(1m, payment.Value);
        Assert.Equal(state.Invoice.GetPaymentPrompt(state.Handler.PaymentMethodId).Destination, payment.Destination);
        Assert.Equal((state.Height - 10, state.Height - 10), (details.BlockHeight, details.WalletHeight));
        Assert.Equal(10, details.ConfirmationCount);
        Assert.NotNull(details.SettledAt);
        Assert.Equal(0, details.MissingPollCount);
        Assert.Empty(details.PendingAlerts ?? []);
        Assert.Contains(state.Invoice.Id, updates);
        for (var attempt = 0; attempt < 100 && after.Status != InvoiceStatus.Settled; attempt++)
        {
            await Task.Delay(100, TestContext.Current.CancellationToken);
            after = await s.Server.PayTester.InvoiceRepository.GetInvoice(state.Invoice.Id);
        }
        Assert.Equal(InvoiceStatus.Settled, after.Status);
    }

    // The table on the page of the invoice only says that the wallet does not count the payment.
    // Above it the page says what the store and the log of the invoice are told.
    [Fact]
    public async Task ThePageOfTheInvoiceNamesAPaymentThatTheWalletDoesNotCount()
    {
        await using var s = CreatePlaywrightTester(newDb: true);
        var state = await PrepareAsync(s);
        using var fixture = new ProbeFixture(state.Rpc, state.Height, Confirmed(state.Height));
        var token = TestContext.Current.CancellationToken;
        var repository = s.Server.PayTester.InvoiceRepository;
        var notices = s.Page.Locator(".zano-not-counted");
        var rows = s.Page.Locator("section:has(> h5:text-is('Zano Payments')) tbody");
        const string notCounted = "Not counted by the wallet";
        await s.GoToUrl($"/invoices/{state.Invoice.Id}");
        Assert.Equal(0, await notices.CountAsync());
        Assert.DoesNotContain(notCounted, await rows.InnerTextAsync(), StringComparison.Ordinal);

        for (var poll = 0; poll < ZanoWalletCheck.PollsToBeSure; poll++)
        {
            await state.Listener.UpdateAllPaymentStatesForWalletGroupAsync(Group(s), token);
        }

        var details = state.Handler.ParsePaymentDetails(Assert.Single((await repository.GetInvoice(state.Invoice.Id)).GetPayments(false)).Details);
        var tx = $"(tx {details.TransactionId[..8]}…{details.TransactionId[^4..]})";
        await s.Page.ReloadAsync();
        Assert.StartsWith($"The connected wallet does not count the Zano payment of 1 ZANO {tx}, although it is in a block. Do not hand over goods for it", await notices.InnerTextAsync());
        var notice = await notices.BoundingBoxAsync();
        var table = await s.Page.Locator("section:has(> .zano-not-counted) table").BoundingBoxAsync();
        Assert.True(notice!.Y + notice.Height <= table!.Y);
        Assert.Contains(notCounted, await rows.InnerTextAsync(), StringComparison.Ordinal);
        var told = $"The connected wallet does not count the Zano payment of 1 ZANO on invoice {state.Invoice.Id} {tx}, although it is in a block. The invoice is ";
        Assert.Contains(await repository.GetInvoiceLogs(state.Invoice.Id), log => log.Severity == InvoiceEventData.EventSeverity.Warning && log.Message.StartsWith(told, StringComparison.Ordinal));
        await s.GoToUrl("/notifications");
        Assert.Contains(told, await s.Page.Locator("body").InnerTextAsync(), StringComparison.Ordinal);

        fixture.Wallet.OutsideHistory = [Receipt(details.TransactionId, details.PaymentId, state.Height - 10, details.AssetId, 1_000_000_000_000m)];
        await state.Listener.UpdateAllPaymentStatesForWalletGroupAsync(Group(s), token);
        await s.GoToUrl($"/invoices/{state.Invoice.Id}");
        Assert.Equal(0, await notices.CountAsync());
        Assert.DoesNotContain(notCounted, await rows.InnerTextAsync(), StringComparison.Ordinal);
        Assert.Equal(PaymentStatus.Settled, Assert.Single((await repository.GetInvoice(state.Invoice.Id)).GetPayments(false)).Status);
    }

    [Theory]
    [InlineData("{\"error\":{\"code\":-14,\"message\":\"tx is not found\"}}")]
    [InlineData("{\"result\":null}")]
    [InlineData("{\"result\":{\"status\":\"BUSY\"}}")]
    [InlineData("{\"result\":{\"status\":\"OK\",\"tx_info\":{}}}")]
    [InlineData("{\"result\":{\"status\":\"OK\",\"tx_info\":{\"keeper_block\":-2}}}")]
    public async Task MissingOrUncertainPlacementLeavesProcessingPaymentUntouched(string reply)
    {
        await using var s = CreatePlaywrightTester(newDb: true);
        var state = await PrepareAsync(s);
        var before = Assert.Single(state.Invoice.GetPayments(false));
        using var fixture = new ProbeFixture(state.Rpc, state.Height, reply);
        var recorded = state.Handler.ParsePaymentDetails(before.Details);
        fixture.Wallet.OutsideHistory = [Receipt(recorded.TransactionId, recorded.PaymentId, state.Height - 10, recorded.AssetId, 1_000_000_000_000m)];

        await state.Listener.UpdateAllPaymentStatesForWalletGroupAsync(Group(s), TestContext.Current.CancellationToken);

        var after = Assert.Single((await s.Server.PayTester.InvoiceRepository.GetInvoice(state.Invoice.Id)).GetPayments(false));
        Assert.Equal(PaymentStatus.Processing, after.Status);
        Assert.Equal(before.Value, after.Value);
        Assert.Equal(before.Destination, after.Destination);
        Assert.True(JToken.DeepEquals(before.Details, after.Details));
        Assert.Equal(1, fixture.Daemon.Probes);
        Assert.Equal(10, fixture.Wallet.Pages);
    }

    [Fact]
    public async Task WalletAndDaemonMustAgreeBeforeAReceiptAdvances()
    {
        await using var s = CreatePlaywrightTester(newDb: true);
        var state = await PrepareAsync(s);
        var before = state.Handler.ParsePaymentDetails(Assert.Single(state.Invoice.GetPayments(false)).Details);
        using var fixture = new ProbeFixture(state.Rpc, state.Height, Confirmed(state.Height));
        var height = state.Height - 10;
        fixture.Wallet.Receipts = [Receipt(before.TransactionId, before.PaymentId, height + 1, before.AssetId, 1_000_000_000_000m)];
        var token = TestContext.Current.CancellationToken;
        await state.Listener.UpdateAllPaymentStatesForWalletGroupAsync(Group(s), token);
        Assert.Equal(PaymentStatus.Processing, Assert.Single((await s.Server.PayTester.InvoiceRepository.GetInvoice(state.Invoice.Id)).GetPayments(false)).Status);

        fixture.Wallet.Receipts = [Receipt(before.TransactionId, before.PaymentId, height, before.AssetId, 1_000_000_000_000m)];
        fixture.Daemon.IncludesPayment = false;
        await state.Listener.UpdateAllPaymentStatesForWalletGroupAsync(Group(s), token);
        Assert.Equal(PaymentStatus.Processing, Assert.Single((await s.Server.PayTester.InvoiceRepository.GetInvoice(state.Invoice.Id)).GetPayments(false)).Status);

        fixture.Daemon.IncludesPayment = true;
        await state.Listener.UpdateAllPaymentStatesForWalletGroupAsync(Group(s), token);
        Assert.Equal(PaymentStatus.Settled, Assert.Single((await s.Server.PayTester.InvoiceRepository.GetInvoice(state.Invoice.Id)).GetPayments(false)).Status);
    }

    // A daemon that is behind also says that the payment is in the pool. So its word alone changes
    // nothing. When the wallet has lost the block too, the fifth check takes the confirmations.
    [Fact]
    public async Task AReturnToThePoolCountsWhenTheWalletLostTheBlockToo()
    {
        await using var s = CreatePlaywrightTester(newDb: true);
        var state = await PrepareAsync(s);
        var before = state.Handler.ParsePaymentDetails(Assert.Single(state.Invoice.GetPayments(false)).Details);
        using var fixture = new ProbeFixture(state.Rpc, state.Height, Confirmed(state.Height));
        var token = TestContext.Current.CancellationToken;
        var repository = s.Server.PayTester.InvoiceRepository;
        fixture.Wallet.Receipts = [Receipt(before.TransactionId, before.PaymentId, state.Height - 10, before.AssetId, 1_000_000_000_000m)];
        await state.Listener.UpdateAllPaymentStatesForWalletGroupAsync(Group(s), token);
        Assert.Equal(PaymentStatus.Settled, Assert.Single((await repository.GetInvoice(state.Invoice.Id)).GetPayments(false)).Status);

        fixture.Daemon.Reply = "{\"result\":{\"status\":\"OK\",\"tx_info\":{\"keeper_block\":-1}}}";
        fixture.Daemon.IncludesPayment = false;
        var restarted = await RestartAfterSettlementAsync(s, state.Invoice.Id);
        Assert.Equal(PaymentStatus.Settled, (await PollAsync(10)).Status);

        (fixture.Wallet.Waiting, fixture.Wallet.Receipts) = (fixture.Wallet.Receipts, []);
        Assert.Equal(PaymentStatus.Settled, (await PollAsync(4)).Status);
        var reverted = await PollAsync(1);
        Assert.Equal(PaymentStatus.Processing, reverted.Status);
        Assert.Equal(0, state.Handler.ParsePaymentDetails(reverted.Details).ConfirmationCount);

        async Task<PaymentEntity> PollAsync(int polls)
        {
            for (var poll = 0; poll < polls; poll++)
            {
                await restarted.UpdateAllPaymentStatesForWalletGroupAsync(Group(s), token);
            }
            return Assert.Single((await repository.GetInvoice(state.Invoice.Id)).GetPayments(false));
        }
    }

    [Fact]
    public async Task AColdDeepProofKeepsAnAlreadySettledReceiptUntilTheProofCompletes()
    {
        await using var s = CreatePlaywrightTester(newDb: true);
        var state = await PrepareAsync(s, settledDepth: 250);
        var repository = s.Server.PayTester.InvoiceRepository;
        var original = state.Handler.ParsePaymentDetails(Assert.Single(state.Invoice.GetPayments(false)).Details);
        using var fixture = new ProbeFixture(state.Rpc, state.Height, Confirmed(state.Height, 250));
        fixture.Daemon.InclusionHeight = original.BlockHeight;
        fixture.Wallet.Receipts = [Receipt(original.TransactionId, original.PaymentId, original.BlockHeight,
            original.AssetId, 1_000_000_000_000m, original.LockTime)];

        var restarted = await RestartAfterSettlementAsync(s, state.Invoice.Id);
        var token = TestContext.Current.CancellationToken;
        for (var poll = 0; poll < 2; poll++)
        {
            await restarted.UpdateAllPaymentStatesForWalletGroupAsync(Group(s), token);
            var receipt = Assert.Single((await repository.GetInvoice(state.Invoice.Id)).GetPayments(false));
            Assert.Equal(PaymentStatus.Settled, receipt.Status);
            var details = state.Handler.ParsePaymentDetails(receipt.Details);
            Assert.Equal(250, details.ConfirmationCount);
            Assert.Empty(details.PendingAlerts ?? []);
        }
        Assert.Equal(1, fixture.Daemon.InclusionReads);
        Assert.Equal(state.Height - 1, fixture.Daemon.LastReadHeight);
    }

    internal static object Receipt(string tx, string pid, long height, string asset, decimal amount, long unlockTime = 0) => new
    {
        tx_hash = tx,
        height,
        unlock_time = unlockTime,
        subtransfers_by_pid = new[] { new { payment_id = pid, subtransfers = new[] { new { asset_id = asset, amount, is_income = true } } } }
    };

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task FreshPlacementStillRespectsHeightAndTimestampLocks(int lockKind)
    {
        await using var s = CreatePlaywrightTester(newDb: true);
        var state = await PrepareAsync(s, lockKind);
        var before = state.Handler.ParsePaymentDetails(Assert.Single(state.Invoice.GetPayments(false)).Details);
        using var fixture = new ProbeFixture(state.Rpc, state.Height, Confirmed(state.Height));
        fixture.Wallet.OutsideHistory = [Receipt(before.TransactionId, before.PaymentId, state.Height - 10, before.AssetId, 1_000_000_000_000m)];

        await state.Listener.UpdateAllPaymentStatesForWalletGroupAsync(Group(s), TestContext.Current.CancellationToken);

        var after = Assert.Single((await s.Server.PayTester.InvoiceRepository.GetInvoice(state.Invoice.Id)).GetPayments(false));
        var details = state.Handler.ParsePaymentDetails(after.Details);
        Assert.Equal(PaymentStatus.Processing, after.Status);
        Assert.Equal(state.Height - 10, details.BlockHeight);
        Assert.Equal(10, details.ConfirmationCount);
        Assert.Equal(before.LockTime, details.LockTime);
        Assert.Equal(before.AssetId, details.AssetId);
        Assert.Equal(before.PaymentId, details.PaymentId);
        Assert.Equal(before.InvoiceSettledConfirmationThreshold, details.InvoiceSettledConfirmationThreshold);
        Assert.Null(details.SettledAt);
        Assert.Equal(0, details.MissingPollCount);
        Assert.Empty(details.PendingAlerts ?? []);
    }

    internal static string Confirmed(long height, int depth = 10) =>
        new JObject { ["result"] = new JObject { ["status"] = "OK", ["tx_info"] = new JObject { ["keeper_block"] = height - depth } } }.ToString();

    // A payment after the monitoring date, through the real database, address index and
    // invoice watcher. An unrelated transfer beside it is asked for once.
    [Fact]
    public async Task APaymentAfterTheMonitoringDateIsRecordedAndMakesTheInvoicePaidLate()
    {
        await using var s = CreatePlaywrightTester(newDb: true);
        var listener = await ZanoReceiptTests.StartAsync(s);
        await s.Server.PayTester.GetService<IEnumerable<IHostedService>>().OfType<ZanoSummaryUpdaterHostedService>().Single().StopAsync(TestContext.Current.CancellationToken);
        var rpc = s.Server.PayTester.GetService<ZanoRpcProvider>();
        var height = rpc.Summaries["ZANO"].CurrentHeight;
        var repository = s.Server.PayTester.InvoiceRepository;
        var id = await s.CreateInvoice(amount: 1, currency: "ZANO");
        // Monitoring ends one hour after the expiry, so both dates are in the past.
        await repository.UpdateInvoiceExpiry(id, TimeSpan.FromHours(-2));
        s.Server.PayTester.GetService<EventAggregator>().Publish(new InvoiceNeedUpdateEvent(id));
        await TestUtils.EventuallyAsync(async () => Assert.Equal(InvoiceStatus.Expired, (await repository.GetInvoice(id)).Status));
        var invoice = await repository.GetInvoice(id);
        Assert.True(invoice.MonitoringExpiration < DateTimeOffset.UtcNow);

        var handler = (ZanoPaymentMethodHandler)s.Server.PayTester.GetService<PaymentMethodHandlerDictionary>()[PaymentTypes.CHAIN.GetPaymentMethodId("ZANO")];
        var prompt = invoice.GetPaymentPrompt(handler.PaymentMethodId)!;
        var paymentId = handler.ParsePaymentPromptDetails(prompt.Details).PaymentId;
        var tx = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        using var fixture = new ProbeFixture(rpc, height, Confirmed(height));
        fixture.Wallet.Addresses[paymentId] = prompt.Destination;
        fixture.Wallet.Receipts =
        [
            Receipt(tx, paymentId, height - 10, ZanoAssets.NativeAssetId, 1_000_000_000_000m),
            Receipt(Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"), "00000000000000ff", height - 10, ZanoAssets.NativeAssetId, 1_000_000_000_000m)
        ];

        for (var pass = 0; pass < 3; pass++)
        {
            await listener.UpdateAllPaymentStatesForWalletGroupAsync(Group(s), TestContext.Current.CancellationToken);
        }

        await TestUtils.EventuallyAsync(async () =>
            Assert.Equal(InvoiceExceptionStatus.PaidLate, (await repository.GetInvoice(id)).ExceptionStatus));
        var after = await repository.GetInvoice(id);
        Assert.Equal(InvoiceStatus.Expired, after.Status);
        var payment = Assert.Single(after.GetPayments(false));
        Assert.Equal(($"{tx}#{paymentId}", 1m, PaymentStatus.Settled), (payment.Id, payment.Value, payment.Status));
        Assert.Equal(prompt.Destination, payment.Destination);
        Assert.Equal(2, fixture.Wallet.AddressLookups);

        // It is now watched for a drop like any settled payment.
        var selected = await listener.SelectReconciliationInvoiceIds(handler.PaymentMethodId, DateTimeOffset.UtcNow, TestContext.Current.CancellationToken);
        Assert.Contains(id, selected);
    }

    private static async Task<ZanoListener> RestartAfterSettlementAsync(PlaywrightTester s, string invoiceId)
    {
        var tester = s.Server.PayTester;
        await TestUtils.EventuallyAsync(async () =>
        {
            var invoice = await tester.InvoiceRepository.GetInvoice(invoiceId);
            Assert.Equal(InvoiceStatus.Settled, invoice.Status);
        });
        return ActivatorUtilities.CreateInstance<ZanoListener>(tester.ServiceProvider);
    }

    private static ZanoWalletGroup Group(PlaywrightTester s) =>
        s.Server.PayTester.GetService<ZanoConfiguration>().GroupByWallet().Single(g => g.CryptoCodes.Contains("ZANO"));

    private static async Task<(ZanoListener Listener, InvoiceEntity Invoice, ZanoPaymentMethodHandler Handler, ZanoRpcProvider Rpc, long Height)> PrepareAsync(PlaywrightTester s, int lockKind = 0, int settledDepth = 0)
    {
        var listener = await ZanoReceiptTests.StartAsync(s);
        await s.Server.PayTester.GetService<IEnumerable<IHostedService>>().OfType<ZanoSummaryUpdaterHostedService>().Single().StopAsync(TestContext.Current.CancellationToken);
        var rpc = s.Server.PayTester.GetService<ZanoRpcProvider>();
        var height = rpc.Summaries["ZANO"].CurrentHeight;
        var id = await s.CreateInvoice(amount: 1, currency: "ZANO");
        var invoice = await s.Server.PayTester.InvoiceRepository.GetInvoice(id);
        var handler = (ZanoPaymentMethodHandler)s.Server.PayTester.GetService<PaymentMethodHandlerDictionary>()[PaymentTypes.CHAIN.GetPaymentMethodId("ZANO")];
        var paymentId = handler.ParsePaymentPromptDetails(invoice.GetPaymentPrompt(handler.PaymentMethodId).Details).PaymentId;
        var tx = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var lockTime = lockKind switch
        {
            1 => height + 20,
            2 => DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),
            _ => settledDepth > 0 ? height - 1 : 0
        };
        await listener.HandlePaymentData("ZANO", 1_000_000_000_000m, paymentId, tx,
            settledDepth, height - settledDepth, lockTime, ZanoAssets.NativeAssetId, invoice, WalletCounts(tx, paymentId, height - settledDepth, 1_000_000_000_000m),
            [], TestContext.Current.CancellationToken);
        invoice = await s.Server.PayTester.InvoiceRepository.GetInvoice(id);
        Assert.Equal(settledDepth > 0 ? PaymentStatus.Settled : PaymentStatus.Processing, Assert.Single(invoice.GetPayments(false)).Status);
        return (listener, invoice, handler, rpc, height);
    }

    // The answer of a wallet with its spend key that has a payment in this block.
    internal static ZanoWalletCheck WalletCounts(string tx, string paymentId, long blockHeight, decimal amount) =>
        new(new ZanoWalletLedger(new GetWalletInfoResponse { CurrentHeight = blockHeight, IsWatchOnly = false }, [paymentId],
            [new Payment { TxHash = tx, PaymentId = paymentId, BlockHeight = blockHeight, Amount = amount }], []), new ZanoWalletMemory(), false);

    internal sealed class ProbeFixture : IDisposable
    {
        private readonly ZanoRpcProvider _rpc;
        private readonly string _cryptoCode;
        private readonly JsonRpcClient _wallet;
        private readonly JsonRpcClient _daemon;
        private readonly HttpClient _walletClient;
        private readonly HttpClient _daemonClient;
        public HistoryTransport Wallet { get; }
        public DaemonTransport Daemon { get; }

        public ProbeFixture(ZanoRpcProvider rpc, long height, string reply, string cryptoCode = "ZANO")
        {
            _rpc = rpc;
            _cryptoCode = cryptoCode;
            _wallet = rpc.WalletRpcClients[cryptoCode];
            _daemon = rpc.DaemonRpcClients[cryptoCode];
            Wallet = new HistoryTransport(height);
            Daemon = new DaemonTransport(height, reply);
            _walletClient = new HttpClient(Wallet);
            _daemonClient = new HttpClient(Daemon);
            rpc.WalletRpcClients = rpc.WalletRpcClients.SetItem(_cryptoCode, new JsonRpcClient(new Uri("http://wallet.invalid"), _walletClient));
            rpc.DaemonRpcClients = rpc.DaemonRpcClients.SetItem(_cryptoCode, new JsonRpcClient(new Uri("http://daemon.invalid"), _daemonClient));
        }

        public void Dispose()
        {
            _rpc.WalletRpcClients = _rpc.WalletRpcClients.SetItem(_cryptoCode, _wallet);
            _rpc.DaemonRpcClients = _rpc.DaemonRpcClients.SetItem(_cryptoCode, _daemon);
            _walletClient.Dispose();
            _daemonClient.Dispose();
        }
    }

    internal sealed class DaemonTransport(long size, string reply) : HttpMessageHandler
    {
        private string? _tx;
        public string Reply { get; set; } = reply;
        public bool IncludesPayment { get; set; } = true;
        public int Probes { get; private set; }
        public long InclusionHeight { get; set; } = size - 10;
        public int InclusionReads { get; private set; }
        public long LastReadHeight { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var payload = JObject.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var parameters = payload["params"]!;
            JObject result;
            switch (payload.Value<string>("method"))
            {
                case "get_tx_details":
                    Probes++;
                    _tx = parameters.Value<string>("tx_hash");
                    result = JObject.Parse(Reply);
                    if (result["result"]?["tx_info"] is JObject info)
                        info["id"] = _tx;
                    break;
                case "get_blocks_details":
                    var offset = parameters.Value<long>("height_start");
                    var count = parameters.Value<int>("count");
                    if (offset == InclusionHeight)
                        InclusionReads++;
                    var blocks = new JArray();
                    for (var i = 0; i < count && offset + i < size; i++)
                    {
                        var height = offset + i;
                        LastReadHeight = height;
                        blocks.Add(new JObject
                        {
                            ["height"] = height,
                            ["id"] = height.ToString("x64"),
                            ["prev_id"] = (height - 1).ToString("x64"),
                            ["is_orphan"] = false,
                            // The coinbase transaction comes first, in every block.
                            ["transactions_details"] = IncludesPayment && height == InclusionHeight
                                ? new JArray(new JObject { ["id"] = new string('c', 64) }, new JObject { ["id"] = _tx })
                                : new JArray(new JObject { ["id"] = new string('c', 64) })
                        });
                    }
                    result = new JObject { ["result"] = new JObject { ["status"] = "OK", ["blocks"] = blocks } };
                    break;
                case "getblockheaderbyheight":
                    var anchorHeight = parameters.Value<long>("height");
                    result = new JObject
                    {
                        ["result"] = new JObject
                        {
                            ["status"] = "OK",
                            ["block_header"] = new JObject
                            {
                                ["height"] = anchorHeight,
                                ["hash"] = anchorHeight.ToString("x64"),
                                ["orphan_status"] = false
                            }
                        }
                    };
                    break;
                default:
                    throw new InvalidOperationException("Unexpected fixture RPC.");
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(result.ToString(), Encoding.UTF8, "application/json") };
        }
    }

    internal sealed class HistoryTransport(long size) : HttpMessageHandler
    {
        public int Pages { get; private set; }

        // Newest first. Null is a history without an end and without a payment of ours.
        public object[]? Receipts { get; set; }

        // Transfers that wait for a block: on top of the first page and without an index.
        public object[] Waiting { get; set; } = [];

        // Transfers in a block that are older than the pages of the history.
        public object[] OutsideHistory { get; set; } = [];
        public Dictionary<string, string> Addresses { get; } = [];
        public int AddressLookups { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var payload = JObject.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            if (payload.Value<string>("method") == "make_integrated_address")
            {
                AddressLookups++;
                var address = Addresses.GetValueOrDefault(payload["params"]!.Value<string>("payment_id")!, "iZunknown");
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(new JObject { ["result"] = new JObject { ["integrated_address"] = address } }.ToString(), Encoding.UTF8, "application/json")
                };
            }
            if (payload.Value<string>("method") == "get_wallet_info")
            {
                return Json(new JObject { ["current_height"] = size - 1, ["is_whatch_only"] = false });
            }
            if (payload.Value<string>("method") == "get_bulk_payments")
            {
                var ids = payload["params"]!["payment_ids"]!.Values<string>().ToHashSet();
                var payments = JArray.FromObject((Receipts ?? []).Concat(OutsideHistory)).SelectMany(row => row["subtransfers_by_pid"]!
                    .Where(received => ids.Contains(received.Value<string>("payment_id")))
                    .Select(received => new JObject
                    {
                        ["tx_hash"] = row["tx_hash"],
                        ["payment_id"] = received["payment_id"],
                        ["block_height"] = row["height"],
                        ["amount"] = received["subtransfers"]!.Where(IsNative).Sum(s => s.Value<decimal>("amount")),
                        ["payment_subtransfers"] = new JArray(received["subtransfers"]!.Where(s => !IsNative(s))
                            .Select(s => new JObject { ["asset_id"] = s["asset_id"], ["amount"] = s["amount"] }))
                    }));
                return Json(new JObject { ["payments"] = new JArray(payments) });
            }
            Assert.Equal("get_recent_txs_and_info2", payload.Value<string>("method"));
            var offset = payload["params"]!["offset"]!.Value<int>();
            Pages++;
            var history = Receipts ?? Enumerable.Range(offset, 200)
                .Select(i => (object)new { tx_hash = $"other-{i}", subtransfers_by_pid = Array.Empty<object>() }).ToArray();
            var result = new JObject
            {
                ["transfers"] = JArray.FromObject(offset == 0 ? Waiting.Concat(history) : history),
                ["total_transfers"] = Receipts?.Length ?? 1_000_000,
                ["last_item_index"] = Math.Max(0, offset + history.Length - 1)
            };
            return Json(result);

            static bool IsNative(JToken subtransfer) => subtransfer.Value<string>("asset_id") == ZanoAssets.NativeAssetId;
        }

        private static HttpResponseMessage Json(JObject result) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(new JObject { ["result"] = result }.ToString(), Encoding.UTF8, "application/json")
        };
    }
}