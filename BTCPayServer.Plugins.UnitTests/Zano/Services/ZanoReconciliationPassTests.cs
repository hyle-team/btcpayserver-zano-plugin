using System.Net;

using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Logging;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Zano;
using BTCPayServer.Plugins.Zano.Configuration;
using BTCPayServer.Plugins.Zano.Payments;
using BTCPayServer.Plugins.Zano.RPC;
using BTCPayServer.Plugins.Zano.RPC.Models;
using BTCPayServer.Plugins.Zano.Services;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Notifications;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Moq;

using NBitcoin;

using NBXplorer;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

using Xunit;

namespace BTCPayServer.Plugins.UnitTests.Zano.Services;

// Poll coalescing, pass counters, the on-hold notification, and whole passes against a
// fake wallet and daemon.
public class ZanoReconciliationPassTests
{
    private const long WalletHeight = 1000;
    private const long AnchorHeight = 985;
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
    private static readonly string AnchorTx = new('a', 64);

    // Twenty ticks during one slow pass leave one waiting pass, not twenty.
    [Fact]
    public async Task TicksDuringASlowPassCollapseIntoOne()
    {
        var events = new EventAggregator(new Logs());
        var listener = new GatedListener(events);
        await listener.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            events.Publish(Poll("wallet-1"));
            await listener.PassStarted(1);
            for (var i = 0; i < 20; i++)
            {
                events.Publish(Poll("wallet-1"));
            }

            listener.Release();
            await listener.PassStarted(2);
            // A marker queued behind everything else shows nothing more was waiting.
            events.Publish(Poll("marker"));
            await listener.PassStarted(3);
            Assert.Equal(["wallet-1", "wallet-1", "marker"], listener.Passes);

            // The slot is free again: later ticks still run.
            events.Publish(Poll("wallet-1"));
            await listener.PassStarted(4);
        }
        finally
        {
            listener.Release();
            await listener.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task EachWalletKeepsItsOwnWaitingTick()
    {
        var events = new EventAggregator(new Logs());
        var listener = new GatedListener(events);
        await listener.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            events.Publish(Poll("wallet-1"));
            await listener.PassStarted(1);
            for (var i = 0; i < 5; i++)
            {
                events.Publish(Poll("wallet-1"));
                events.Publish(Poll("wallet-2"));
            }

            listener.Release();
            await listener.PassStarted(3);
            Assert.Equal(["wallet-1", "wallet-1", "wallet-2"], listener.Passes);
        }
        finally
        {
            listener.Release();
            await listener.StopAsync(CancellationToken.None);
        }
    }

    // Every state change runs its own pass, even with a poll for the same wallet waiting.
    [Fact]
    public async Task StateChangesAreNeverMerged()
    {
        var events = new EventAggregator(new Logs());
        var listener = new GatedListener(events);
        await listener.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            events.Publish(Poll("wallet-1"));
            await listener.PassStarted(1);
            for (var i = 0; i < 3; i++)
            {
                events.Publish(Poll("wallet-1"));
                events.Publish(new ZanoRpcProvider.ZanoDaemonStateChange { CryptoCode = "ZANO" });
            }

            listener.Release();
            // The running pass, one merged tick, three state changes.
            await listener.PassStarted(5);
            Assert.Equal(["wallet-1", "wallet-1"], listener.Passes.Where(p => p == "wallet-1"));
            Assert.Equal(3, listener.Passes.Count(p => p == GatedListener.ConfiguredWallet));
        }
        finally
        {
            listener.Release();
            await listener.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AFailedPassDoesNotBlockLaterTicks()
    {
        var events = new EventAggregator(new Logs());
        var listener = new GatedListener(events) { FailFirstPass = true };
        listener.Release();
        await listener.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            events.Publish(Poll("wallet-1"));
            await listener.PassStarted(1);
            events.Publish(Poll("wallet-1"));
            await listener.PassStarted(2);
        }
        finally
        {
            await listener.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public void StatsAreSummarisedOnceAtStartThenOncePerInterval()
    {
        var log = new ZanoReconciliationStatsLog();
        var pass = new ZanoReconciliationStats { Lookups = 3, Inconclusive = 1, Unaccounted = 1 };

        Assert.Equal(3, log.RecordPass("w", pass, Now)!.Value.Totals.Lookups);
        log.RecordCoalescedPoll("w", Now.AddMinutes(1));
        Assert.Null(log.RecordPass("w", pass, Now.AddMinutes(1)));
        Assert.Null(log.RecordPass("w", pass, Now.AddMinutes(59)));

        var (totals, period) = log.RecordPass("w", pass, Now.AddMinutes(60))!.Value;
        Assert.Equal(TimeSpan.FromHours(1), period);
        Assert.Equal((3, 1, 9, 3, 3), (totals.Passes, totals.CoalescedPolls, totals.Lookups, totals.Inconclusive, totals.Unaccounted));

        // The next interval starts from zero, and another wallet has its own totals.
        Assert.Null(log.RecordPass("w", pass, Now.AddMinutes(61)));
        Assert.Equal(1, log.RecordPass("other", pass, Now.AddMinutes(61))!.Value.Totals.Passes);
    }

    [Theory]
    [InlineData(4, 4, LogLevel.Warning)]      // nothing proven for a whole interval
    [InlineData(4, 3, LogLevel.Information)]
    [InlineData(0, 0, LogLevel.Information)]  // nothing to look up is not a fault
    public void TheSummaryWarnsWhenNoLookupProvedAnything(int lookups, int inconclusive, LogLevel expected)
    {
        var logger = new CapturingLogger();
        var listener = new PassListener(new FakeRpc(), [], logger);
        var group = new ZanoWalletGroup("w", ["ZANO"]);
        var pass = new ZanoReconciliationStats { Lookups = lookups, Inconclusive = inconclusive };

        listener.LogStats(group, pass, Now);
        listener.LogStats(group, pass, Now.AddSeconds(15));

        var summary = Assert.Single(logger.Entries, e => e.Level >= LogLevel.Information);
        Assert.Equal(expected, summary.Level);
        Assert.Contains($"lookups={lookups} inconclusive={inconclusive}", summary.Message);
        Assert.Equal(2, logger.Entries.Count(e => e.Level == LogLevel.Debug));
    }

    // One pass that would mark more than the limit changes nothing and tells the operator.
    [Fact]
    public async Task APassAboveTheLimitChangesNothingAndNotifiesOnce()
    {
        var logger = new CapturingLogger();
        var invoices = LostPayments(ZanoListener.MaxUnaccountedPerPass + 1);
        var before = invoices.Select(i => i.GetPayments(false).Single().Details.ToString()).ToArray();
        var listener = new PassListener(new FakeRpc(), invoices, logger);

        await listener.RunAsync();
        await listener.RunAsync();

        Assert.All(invoices, i => Assert.Equal(PaymentStatus.Settled, i.GetPayments(false).Single().Status));
        Assert.Equal(before, invoices.Select(i => i.GetPayments(false).Single().Details.ToString()));
        Assert.Empty(listener.Updated);
        Assert.Single(logger.Entries, e => e.Level == LogLevel.Critical);

        var (scope, notification) = Assert.Single(listener.Sent);
        Assert.IsType<AdminScope>(scope);
        var held = Assert.IsType<ZanoReconciliationHeldNotification>(notification);
        Assert.Equal((4, 3), (held.PaymentCount, held.Limit));

        // Anchor + four daemon lookups + four wallet lookups.
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Debug
            && e.Message.EndsWith("lookups=9 inconclusive=0 notFound=4 unaccounted=0 held=4", StringComparison.Ordinal));
    }

    [Fact]
    public async Task APassAtTheLimitProceeds()
    {
        var logger = new CapturingLogger();
        var invoices = LostPayments(ZanoListener.MaxUnaccountedPerPass);
        var listener = new PassListener(new FakeRpc(), invoices, logger);

        await listener.RunAsync();

        Assert.All(invoices, i => Assert.Equal(PaymentStatus.Unaccounted, i.GetPayments(false).Single().Status));
        Assert.DoesNotContain(listener.Sent, s => s.Notification is ZanoReconciliationHeldNotification);
        // The merchant alert goes to the store, as before.
        Assert.Equal(3, listener.Sent.Count(s => s is { Scope: StoreScope, Notification: ZanoPaymentReconciliationNotification }));
        Assert.Contains(logger.Entries, e => e.Message.EndsWith("unaccounted=3 held=0", StringComparison.Ordinal));
    }

    // "Not found" from a daemon that does not hold the wallet's own chain proves nothing.
    [Fact]
    public async Task NotFoundOnAnotherChainCountsAsInconclusive()
    {
        var logger = new CapturingLogger();
        var invoices = LostPayments(4);
        var listener = new PassListener(new FakeRpc { DaemonHasAnchor = false }, invoices, logger);

        await listener.RunAsync();

        Assert.Empty(listener.Updated);
        Assert.Empty(listener.Sent);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning
            && e.Message.Contains("lookups=5 inconclusive=5 notFound=0 unaccounted=0 held=0", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheHoldNotificationIsRateLimitedAndRetriedAfterAFailure()
    {
        var listener = new PassListener(new FakeRpc(), [], new CapturingLogger()) { FailSends = 1 };

        await listener.NotifyUnaccountingHeldAsync("w", 4, Now);
        Assert.Empty(listener.Sent);
        await listener.NotifyUnaccountingHeldAsync("w", 4, Now.AddSeconds(15));
        Assert.Single(listener.Sent);

        var sentAt = Now.AddSeconds(15);
        await listener.NotifyUnaccountingHeldAsync("w", 9, sentAt + ZanoListener.HoldNotificationInterval - TimeSpan.FromSeconds(1));
        Assert.Single(listener.Sent);
        await listener.NotifyUnaccountingHeldAsync("w", 9, sentAt + ZanoListener.HoldNotificationInterval);
        Assert.Equal(2, listener.Sent.Count);
        await listener.NotifyUnaccountingHeldAsync("other wallet", 5, sentAt);
        Assert.Equal(3, listener.Sent.Count);
    }

    [Fact]
    public void TheHoldNotificationTextNamesTheCountAndTheLimit()
    {
        var vm = new NotificationViewModel();
        ((INotificationHandler)new ZanoReconciliationHeldNotification.Handler()).FillViewModel(
            new ZanoReconciliationHeldNotification { PaymentCount = 7, Limit = 3 }, vm);

        Assert.Contains("7 settled payments look lost at once (limit 3)", vm.Body);
        Assert.Equal("zano-reconciliation-held", vm.Type);
    }

    // An ordinary poll with a matched payment, and one cut short by the pass budget,
    // must not put a payment id or transaction hash in Information output.
    [Fact]
    public async Task AnOrdinaryPollLogsNoPaymentIdOrHashAtInformation()
    {
        var logger = new CapturingLogger();
        var invoice = Invoice(1, InvoiceStatus.Settled, PaymentStatus.Settled, missingPolls: 0);
        var rpc = new FakeRpc { WalletReceipts = [Receipt(1)] };
        var listener = new PassListener(rpc, [invoice], logger);

        await listener.RunAsync();
        var stats = new ZanoReconciliationStats();
        using var spent = new CancellationTokenSource();
        await spent.CancelAsync();
        Assert.Null(await listener.CheckDaemonFollowsWalletChainAsync("w", "ZANO", [new ZanoTransfer { TxHash = AnchorTx, Height = AnchorHeight }],
            stats, spent.Token, TestContext.Current.CancellationToken));

        Assert.Equal((1, 1), (stats.Lookups, stats.Inconclusive));
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Debug && e.Message.Contains("probe budget exhausted", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Information &&
            (e.Message.Contains(AnchorTx, StringComparison.Ordinal) || e.Message.Contains(Tx(1), StringComparison.Ordinal) || e.Message.Contains(Pid(1), StringComparison.Ordinal)));
    }

    // A payment on an expired or invalid invoice advances once, then is left alone.
    [Theory]
    [InlineData(InvoiceStatus.Expired, PaymentStatus.Processing, 1)]
    [InlineData(InvoiceStatus.Invalid, PaymentStatus.Processing, 1)]
    [InlineData(InvoiceStatus.Expired, PaymentStatus.Settled, 0)]
    [InlineData(InvoiceStatus.Invalid, PaymentStatus.Settled, 0)]
    public async Task APaymentOnAClosedInvoiceIsWrittenOnlyWhenItChanges(InvoiceStatus status, PaymentStatus payment, int writes)
    {
        var invoice = Invoice(1, status, payment, missingPolls: 0);
        var listener = new PassListener(new FakeRpc { WalletReceipts = [Receipt(1)] }, [invoice], new CapturingLogger());

        await listener.RunAsync();

        Assert.Equal(writes, listener.Updated.Count);
        Assert.Equal(PaymentStatus.Settled, invoice.GetPayments(false).Single().Status);
        Assert.Equal(status, invoice.Status);
    }

    private static ZanoWalletPollEvent Poll(string walletKey) => new() { WalletKey = walletKey, CryptoCodes = ["ZANO"] };

    private static string Tx(int n) => n.ToString("x64");
    private static string Pid(int n) => (0xabcdef0000000000UL + (ulong)n).ToString("x16");

    private static ZanoTransfer Receipt(int n) => new()
    {
        TxHash = Tx(n),
        Height = AnchorHeight,
        SubtransfersByPid = [new() { PaymentId = Pid(n), Subtransfers = [new() { Amount = 1_000_000_000_000m, AssetId = ZanoAssets.NativeAssetId, IsIncome = true }] }]
    };

    // Settled payments one joint miss short of the drop threshold, which the fake
    // endpoints no longer know about.
    private static InvoiceEntity[] LostPayments(int count) =>
        Enumerable.Range(1, count).Select(n => Invoice(n, InvoiceStatus.Settled, PaymentStatus.Settled, missingPolls: 4)).ToArray();

    private static InvoiceEntity Invoice(int n, InvoiceStatus status, PaymentStatus paymentStatus, int missingPolls)
    {
        var pmi = PaymentTypes.CHAIN.GetPaymentMethodId("ZANO");
        var serializer = BlobSerializer.CreateSerializer().Serializer;
        var invoice = new InvoiceEntity { Id = $"invoice-{n}", StoreId = "store", Status = status, Currency = "ZANO", SpeedPolicy = SpeedPolicy.MediumSpeed };
        invoice.AddRate(new("ZANO", "ZANO"), 1m);
#pragma warning disable CS0618
        invoice.Payments = [];
#pragma warning restore CS0618
        invoice.SetPaymentPrompt(pmi, new PaymentPrompt
        {
            Currency = "ZANO",
            Divisibility = 12,
            Details = JObject.FromObject(new ZanoOnChainPaymentMethodDetails { PaymentId = Pid(n), AssetId = ZanoAssets.NativeAssetId }, serializer)
        });
#pragma warning disable CS0618
        invoice.Payments.Add(new PaymentEntity
        {
            Id = $"{Tx(n)}#{Pid(n)}",
            PaymentMethodId = pmi,
            Currency = "ZANO",
            Value = 1m,
            Status = paymentStatus,
            ReceivedTime = DateTimeOffset.UtcNow,
            InvoiceEntity = invoice,
            Details = JToken.FromObject(new ZanoPaymentData
            {
                PaymentId = Pid(n),
                TransactionId = Tx(n),
                AssetId = ZanoAssets.NativeAssetId,
                BlockHeight = AnchorHeight,
                MissingPollCount = missingPolls,
                SettledAt = paymentStatus == PaymentStatus.Settled ? DateTimeOffset.UtcNow.ToUnixTimeSeconds() : null
            }, serializer)
        });
#pragma warning restore CS0618
        return invoice;
    }

    private static ZanoConfiguration Configuration() => new()
    {
        ZanoConfigurationItems = new()
        {
            ["ZANO"] = new() { DaemonRpcUri = new Uri("http://daemon.invalid"), InternalWalletRpcUri = new Uri(GatedListener.ConfiguredWallet) }
        }
    };

    private static ZanoRpcProvider Rpc(HttpMessageHandler handler)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, false));
        var rpc = new ZanoRpcProvider(Configuration(), new EventAggregator(new Logs()), factory.Object, NullLogger<JsonRpcClient>.Instance);
        rpc.Summaries["ZANO"] = new ZanoRpcProvider.ZanoSummary { Synced = true, WalletAvailable = true, WalletHeight = WalletHeight, CurrentHeight = WalletHeight };
        return rpc;
    }

    // Records which passes start and holds them until released.
    private sealed class GatedListener(EventAggregator events) : ZanoListener(null, events, Rpc(new FakeRpc()), Configuration(),
        null, NullLogger<ZanoListener>.Instance, null, null, null)
    {
        public const string ConfiguredWallet = "http://wallet.invalid/";
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<string> _passes = [];

        public bool FailFirstPass { get; init; }
        public string[] Passes
        {
            get
            {
                lock (_passes)
                {
                    return _passes.ToArray();
                }
            }
        }

        public void Release() => _gate.TrySetResult();

        public async Task PassStarted(int count)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            while (Passes.Length < count)
            {
                await Task.Delay(5, timeout.Token);
            }
        }

        internal override async Task UpdateAllPaymentStatesForWalletGroupAsync(ZanoWalletGroup walletGroup, CancellationToken cancellationToken)
        {
            int number;
            lock (_passes)
            {
                _passes.Add(walletGroup.WalletKey);
                number = _passes.Count;
            }
            await _gate.Task.WaitAsync(cancellationToken);
            if (FailFirstPass && number == 1)
            {
                throw new InvalidOperationException("pass failed");
            }
        }
    }

    // Runs real passes; invoices, payment writes and notifications stay in memory.
    private sealed class PassListener(FakeRpc rpc, InvoiceEntity[] invoices, ILogger<ZanoListener> logger, ZanoSpecificBtcPayNetwork network, ZanoRpcProvider provider)
        : ZanoListener(null, new EventAggregator(new Logs()), provider, Configuration(),
            new BTCPayNetworkProvider([network], new NBXplorerNetworkProvider(ChainName.Regtest), new Logs()), logger,
            new PaymentMethodHandlerDictionary([new ZanoPaymentMethodHandler(network, provider, null)]), null, null)
    {
        public PassListener(FakeRpc rpc, InvoiceEntity[] invoices, ILogger<ZanoListener> logger)
            : this(rpc, invoices, logger, new ZanoSpecificBtcPayNetwork { CryptoCode = "ZANO", Divisibility = 12, AssetId = ZanoAssets.NativeAssetId, IsNative = true }, Rpc(rpc))
        {
        }

        public List<PaymentEntity> Updated { get; } = [];
        public List<(INotificationScope Scope, BaseNotification Notification)> Sent { get; } = [];
        public int FailSends { get; set; }
        public FakeRpc Endpoints { get; } = rpc;

        public Task RunAsync() => UpdateAllPaymentStatesForWalletGroupAsync(Configuration().GroupByWallet().Single(), TestContext.Current.CancellationToken);

        internal override Task<InvoiceEntity[]> GetReconciliationInvoices(PaymentMethodId paymentMethodId, CancellationToken cancellationToken)
            => Task.FromResult(invoices);

        internal override Task UpdatePaymentsAsync(List<PaymentEntity> payments)
        {
            Updated.AddRange(payments);
            return Task.CompletedTask;
        }

        internal override Task SendNotificationAsync(INotificationScope scope, BaseNotification notification)
        {
            if (FailSends-- > 0)
            {
                throw new InvalidOperationException("store unavailable");
            }
            Sent.Add((scope, notification));
            return Task.CompletedTask;
        }
    }

    // Wallet and daemon in one: the wallet's history holds the anchor plus WalletReceipts,
    // the daemon knows exactly those transactions.
    private sealed class FakeRpc : HttpMessageHandler
    {
        public bool DaemonHasAnchor { get; init; } = true;
        public List<ZanoTransfer> WalletReceipts { get; init; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var payload = JObject.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var parameters = payload["params"]!;
            object body;
            switch (payload.Value<string>("method"))
            {
                case "get_recent_txs_and_info2":
                    List<ZanoTransfer> rows = [new() { TxHash = AnchorTx, Height = AnchorHeight }, .. WalletReceipts];
                    body = new { result = new GetRecentTxsAndInfo2Response { Transfers = rows } };
                    break;
                case "get_bulk_payments":
                    body = new { result = new { } };
                    break;
                case "get_tx_details":
                    var hash = parameters.Value<string>("tx_hash");
                    var known = hash == AnchorTx ? DaemonHasAnchor : WalletReceipts.Any(r => r.TxHash == hash);
                    body = known
                        ? new { result = new { status = "OK", tx_info = new { id = hash, keeper_block = AnchorHeight } } }
                        : new { error = new { code = -14, message = "tx is not found" } };
                    break;
                case "get_blocks_details":
                    var start = parameters.Value<long>("height_start");
                    body = new
                    {
                        result = new
                        {
                            status = "OK",
                            blocks = Enumerable.Range(0, parameters.Value<int>("count")).Select(i => start + i).Where(h => h < WalletHeight).Select(h => new
                            {
                                height = h,
                                id = h.ToString("x64"),
                                prev_id = (h - 1).ToString("x64"),
                                is_orphan = false,
                                transactions_details = h == AnchorHeight ? WalletReceipts.Select(r => new { id = r.TxHash }).ToArray() : []
                            })
                        }
                    };
                    break;
                default:
                    throw new InvalidOperationException("Unexpected RPC.");
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonConvert.SerializeObject(body)) };
        }
    }

    private sealed class CapturingLogger : ILogger<ZanoListener>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }
}