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

// Whole passes against a fake wallet, daemon and database.
internal static class ZanoPassFixture
{
    public const string ConfiguredWallet = "http://wallet.invalid/";
    public const long WalletHeight = 1000;
    public const long AnchorHeight = 985;
    public const string OtherAsset = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";
    public static readonly string AnchorTx = new('a', 64);

    public static string Tx(int n) => n.ToString("x64");
    public static string Pid(int n) => (0xabcdef0000000000UL + (ulong)n).ToString("x16");

    public static ZanoTransfer Receipt(int n, string? asset = null, long height = AnchorHeight) => new()
    {
        TxHash = Tx(n),
        Height = height,
        SubtransfersByPid = [new() { PaymentId = Pid(n), Subtransfers = [new() { Amount = 1_000_000_000_000m, AssetId = asset ?? ZanoAssets.NativeAssetId, IsIncome = true }] }]
    };

    // One page of the wallet's history, as get_recent_txs_and_info2 fills it (wallet2::
    // get_recent_transfers_history). Transfers that wait for a block come on top of the first
    // page and take up its rows. Only the others have an index and count for the offset.
    public static GetRecentTxsAndInfo2Response HistoryPage(IReadOnlyCollection<ZanoTransfer> waiting, IReadOnlyList<ZanoTransfer> history, int offset, int count)
    {
        var page = new GetRecentTxsAndInfo2Response { Transfers = offset == 0 ? [.. waiting] : [] };
        for (var i = offset; i < history.Count; i++)
        {
            page.TotalTransfers = history.Count;
            page.LastItemIndex = i;
            page.Transfers.Add(history[i]);
            if (page.Transfers.Count >= count)
            {
                break;
            }
        }
        return page;
    }

    // Settled payments one joint miss short of the drop threshold, which the fake
    // endpoints no longer know about.
    public static InvoiceEntity[] LostPayments(int count, InvoiceStatus status = InvoiceStatus.Settled) =>
        Enumerable.Range(1, count).Select(n => Invoice(n, status, PaymentStatus.Settled, missingPolls: 4)).ToArray();

    public static PaymentEntity Payment(this InvoiceEntity invoice) => invoice.GetPayments(false).Single();
    public static string TxOf(InvoiceEntity invoice) => invoice.Payment().Id.Split('#')[0];
    public static ZanoPaymentData Details(InvoiceEntity invoice) => invoice.Payment().Details.ToObject<ZanoPaymentData>(BlobSerializer.CreateSerializer().Serializer)!;
    public static void SetDetail(InvoiceEntity invoice, string name, JToken value) => invoice.Payment().Details[name] = value;

    public static void AssertStatus(PaymentStatus expected, params InvoiceEntity[] invoices)
        => Assert.All(invoices, i => Assert.Equal(expected, i.Payment().Status));

    // An invoice long past its monitoring date, with nothing recorded.
    public static InvoiceEntity OldInvoice(int n, InvoiceStatus status = InvoiceStatus.Expired)
    {
        var invoice = Invoice(n, status, null);
        invoice.InvoiceTime = DateTimeOffset.UtcNow.AddDays(-400);
        invoice.ExpirationTime = DateTimeOffset.UtcNow.AddDays(-399);
        invoice.MonitoringExpiration = DateTimeOffset.UtcNow.AddDays(-398);
        return invoice;
    }

    public static string Address(string paymentId) => $"iZ{paymentId}";

    public static InvoiceEntity Invoice(int n, InvoiceStatus status, PaymentStatus? paymentStatus, int missingPolls = 0, string cryptoCode = "ZANO")
    {
        var pmi = PaymentTypes.CHAIN.GetPaymentMethodId(cryptoCode);
        var serializer = BlobSerializer.CreateSerializer().Serializer;
        var invoice = new InvoiceEntity { Id = $"invoice-{n}", StoreId = "store", Status = status, Currency = "ZANO", SpeedPolicy = SpeedPolicy.MediumSpeed };
        invoice.AddRate(new("ZANO", "ZANO"), 1m);
#pragma warning disable CS0618
        invoice.Payments = [];
#pragma warning restore CS0618
        invoice.SetPaymentPrompt(pmi, new PaymentPrompt
        {
            Currency = cryptoCode,
            Divisibility = 12,
            Destination = Address(Pid(n)),
            Details = JObject.FromObject(new ZanoOnChainPaymentMethodDetails { PaymentId = Pid(n), AssetId = AssetId(cryptoCode) }, serializer)
        });
        if (paymentStatus is not { } recordedStatus)
        {
            return invoice;
        }
#pragma warning disable CS0618
        invoice.Payments.Add(new PaymentEntity
        {
            Id = $"{Tx(n)}#{Pid(n)}",
            PaymentMethodId = pmi,
            Currency = "ZANO",
            Value = 1m,
            Status = recordedStatus,
            ReceivedTime = DateTimeOffset.UtcNow,
            InvoiceEntity = invoice,
            Details = JToken.FromObject(new ZanoPaymentData
            {
                PaymentId = Pid(n),
                TransactionId = Tx(n),
                AssetId = ZanoAssets.NativeAssetId,
                BlockHeight = AnchorHeight,
                ConfirmationCount = recordedStatus == PaymentStatus.Settled ? 7 : 0,
                WalletHeight = recordedStatus == PaymentStatus.Settled ? AnchorHeight : null,
                WalletFinal = recordedStatus == PaymentStatus.Settled,
                MissingPollCount = missingPolls,
                SettledAt = recordedStatus == PaymentStatus.Settled ? DateTimeOffset.UtcNow.ToUnixTimeSeconds() : null
            }, serializer)
        });
#pragma warning restore CS0618
        return invoice;
    }

    // ZANO, or a made-up asset per crypto code.
    public static string AssetId(string cryptoCode) => cryptoCode == "ZANO"
        ? ZanoAssets.NativeAssetId
        : Convert.ToHexString(System.Text.Encoding.ASCII.GetBytes(cryptoCode)).ToLowerInvariant().PadLeft(64, 'e');

    public static ZanoConfiguration Configuration(params string[] moreAssets) => new()
    {
        ZanoConfigurationItems = moreAssets.Prepend("ZANO").ToDictionary(code => code,
            _ => new ZanoConfigurationItem { DaemonRpcUri = new Uri("http://daemon.invalid"), InternalWalletRpcUri = new Uri(ConfiguredWallet) })
    };

    public static ZanoRpcProvider Rpc(HttpMessageHandler handler, params string[] moreAssets)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, false));
        var configuration = Configuration(moreAssets);
        var rpc = new ZanoRpcProvider(configuration, new EventAggregator(new Logs()), factory.Object, NullLogger<JsonRpcClient>.Instance);
        foreach (var code in configuration.ZanoConfigurationItems.Keys)
        {
            rpc.Summaries[code] = new ZanoRpcProvider.ZanoSummary { Synced = true, WalletAvailable = true, WalletHeight = WalletHeight, CurrentHeight = WalletHeight };
        }
        return rpc;
    }

    // Runs real passes; invoices, payment writes and notifications stay in memory. scanned
    // is what core and the reconciliation selection return, Database what a lookup finds.
    public sealed class PassListener(FakeRpc rpc, InvoiceEntity[] scanned, ILogger<ZanoListener> logger, string[] moreAssets, ZanoSpecificBtcPayNetwork[] networks, ZanoRpcProvider provider, EventAggregator events)
        : ZanoListener(null, events, provider, Configuration(moreAssets),
            new BTCPayNetworkProvider(networks, new NBXplorerNetworkProvider(ChainName.Regtest), new Logs()), logger,
            new PaymentMethodHandlerDictionary(networks.Select(network => new ZanoPaymentMethodHandler(network, provider, null))), null, null)
    {
        public PassListener(FakeRpc rpc, InvoiceEntity[] scanned, ILogger<ZanoListener>? logger = null, params string[] moreAssets)
            : this(rpc, scanned, logger ?? new CapturingLogger(), moreAssets,
                moreAssets.Prepend("ZANO").Select(code => new ZanoSpecificBtcPayNetwork { CryptoCode = code, Divisibility = 12, AssetId = AssetId(code), IsNative = code == "ZANO" }).ToArray(),
                Rpc(rpc, moreAssets), new(new Logs()))
        {
        }

        public EventAggregator Events { get; } = events;

        public List<PaymentEntity> Updated { get; } = [];
        public List<(INotificationScope Scope, BaseNotification Notification)> Sent { get; } = [];
        public List<(string InvoiceId, string Message)> InvoiceLog { get; } = [];
        internal override Task AddInvoiceLogAsync(string invoiceId, string message)
        {
            InvoiceLog.Add((invoiceId, message));
            return Task.CompletedTask;
        }
        public int FailSends { get; set; }
        public int FailUpdates { get; set; }

        // What the server keeps about spent outputs.
        public Dictionary<string, string> SpentOutputs { get; set; } = [];
        public int FailSettings { get; set; }
        internal override Task<Dictionary<string, string>> LoadSpentOutputsAsync() => Task.FromResult(new Dictionary<string, string>(SpentOutputs));
        internal override Task SaveSpentOutputsAsync(Dictionary<string, string> outputs)
        {
            if (FailSettings-- > 0)
            {
                throw new InvalidOperationException("database unavailable");
            }
            SpentOutputs = outputs;
            return Task.CompletedTask;
        }
        public Action? AfterSend { get; set; }
        public FakeRpc Endpoints { get; } = rpc;
        public ILogger<ZanoListener> Log { get; } = logger;
        public InvoiceEntity[] Scanned { get; set; } = scanned;

        // The invoices of the other assets. Without an entry they have those of ZANO.
        public Dictionary<string, InvoiceEntity[]> ScannedByCode { get; } = [];
        public Action? OnRecorded { get; set; }

        public List<InvoiceEntity> Database { get; } = [];
        public List<PaymentData> Recorded { get; } = [];
        public int RecordedQueries { get; private set; }
        public int AddressQueries { get; private set; }
        public int FailQueries { get; set; }

        // Moves the listener's clock, for caches and windows.
        public TimeSpan ClockOffset { get; set; }
        public bool ScanIncomplete { get; set; }
        internal override DateTimeOffset UtcNow => DateTimeOffset.UtcNow + ClockOffset;
        internal override CancellationTokenSource StartBudget(TimeSpan time, CancellationToken cancellationToken) => Endpoints.StartBudget(time, cancellationToken);
        public int SelectionRefreshes { get; private set; }
        internal override void ForgetSelection(ZanoWalletGroup walletGroup) => SelectionRefreshes++;
        internal override bool IsScanIncomplete(string cryptoCode) => ScanIncomplete || base.IsScanIncomplete(cryptoCode);

        // Polls at the real interval on the listener's clock.
        public async Task PollAsync(int passes, Action? afterEach = null)
        {
            for (var i = 0; i < passes; i++)
            {
                Endpoints.StartPass();
                await RunAsync();
                afterEach?.Invoke();
                ClockOffset += TimeSpan.FromSeconds(15);
            }
        }

        public Task RunAsync()
        {
            foreach (var summary in provider.Summaries.Values)
            {
                // A wallet that is more than five blocks behind would stop the polls.
                summary.WalletHeight = summary.CurrentHeight = Endpoints.WalletReadUpTo;
            }
            return UpdateAllPaymentStatesForWalletGroupAsync(Configuration(moreAssets).GroupByWallet().Single(), TestContext.Current.CancellationToken);
        }

        internal override Task<InvoiceEntity[]> GetReconciliationInvoices(PaymentMethodId paymentMethodId, CancellationToken cancellationToken)
            => Task.FromResult(ScannedByCode.FirstOrDefault(s => PaymentTypes.CHAIN.GetPaymentMethodId(s.Key) == paymentMethodId).Value ?? Scanned);

        internal override Task<HashSet<string>> FindRecordedPaymentsAsync(string[] paymentIds, CancellationToken cancellationToken)
        {
            RecordedQueries++;
            if (FailQueries-- > 0)
            {
                throw new InvalidOperationException("database unavailable");
            }
            var known = Recorded.Select(p => p.Id).Concat(Database.SelectMany(i => i.GetPayments(false)).Select(p => p.Id));
            return Task.FromResult(known.Intersect(paymentIds).ToHashSet());
        }

        internal override Task<List<(string Address, string PaymentMethodId, string InvoiceId)>> FindInvoicesByAddressAsync(string[] addresses, CancellationToken cancellationToken)
        {
            AddressQueries++;
            var method = PaymentTypes.CHAIN.GetPaymentMethodId("ZANO");
            return Task.FromResult(Database.Select(i => (i.GetPaymentPrompt(method)!.Destination, method.ToString(), i.Id))
                .Where(row => addresses.Contains(row.Destination)).ToList());
        }

        internal override Task<InvoiceEntity[]> LoadInvoicesAsync(string[] invoiceIds, CancellationToken cancellationToken)
            => Task.FromResult(Database.Where(i => invoiceIds.Contains(i.Id)).ToArray());

        // Payments the database does not take.
        public HashSet<string> CannotSave { get; } = [];
        public Action? OnUpdate { get; set; }

        internal override Task<PaymentEntity> AddPaymentAsync(PaymentData payment, string transactionId)
        {
            if (CannotSave.Contains(transactionId))
            {
                throw new InvalidOperationException("database unavailable");
            }
            Recorded.Add(payment);
#pragma warning disable CS0618
            ScannedByCode.Where(s => PaymentTypes.CHAIN.GetPaymentMethodId(s.Key).ToString() == payment.PaymentMethodId).SelectMany(s => s.Value)
                .Concat(Scanned).Concat(Database).FirstOrDefault(i => i.Id == payment.InvoiceDataId)?.Payments.Add(payment.GetBlob());
#pragma warning restore CS0618
            OnRecorded?.Invoke();
            // Null is core's answer for "already there": no received-payment event.
            return Task.FromResult<PaymentEntity>(null!);
        }

        internal override Task UpdatePaymentsAsync(List<PaymentEntity> payments)
        {
            if (FailUpdates-- > 0 || payments.Any(p => CannotSave.Contains(p.Id.Split('#')[0])))
            {
                throw new InvalidOperationException("database unavailable");
            }
            Updated.AddRange(payments);
            OnUpdate?.Invoke();
            return Task.CompletedTask;
        }

        internal override Task SendNotificationAsync(INotificationScope scope, BaseNotification notification)
        {
            if (FailSends-- > 0)
            {
                throw new InvalidOperationException("store unavailable");
            }
            Sent.Add((scope, notification));
            AfterSend?.Invoke();
            return Task.CompletedTask;
        }
    }

    // Wallet and daemon in one: the wallet's history holds the anchor plus WalletReceipts,
    // the daemon knows exactly those transactions, except the ones in DaemonLacks.
    public sealed class FakeRpc : HttpMessageHandler
    {
        public bool DaemonHasAnchor { get; set; } = true;
        public List<ZanoTransfer> WalletReceipts { get; init; } = [];
        public HashSet<string> DaemonLacks { get; } = [];
        public HashSet<string> DaemonFailsOn { get; } = [];

        // Asked about one of these, the daemon answers about another transaction.
        public HashSet<string> DaemonConfuses { get; } = [];

        // Transactions older than the wallet's history window: only a lookup finds them.
        public HashSet<string> DaemonKnows { get; } = [];

        // Number of blocks on the daemon's main chain. A daemon that is behind has fewer.
        public long DaemonSize { get; set; } = WalletHeight;

        // The daemon's block of a transaction, when it is another one than in the wallet. 0 is
        // the pool.
        public Dictionary<string, long> DaemonHeights { get; } = [];

        // The address of the daemon leads to two nodes. One answers about these transactions:
        // the pool (-1), or null when it does not know them. The blocks come from the other one.
        public Dictionary<string, long?> OtherNode { get; } = [];

        // The wallet's newest block. It can be behind as well.
        public long WalletReadUpTo { get; set; } = WalletHeight;

        // Their block was replaced. The wallet lists them as waiting, with their old height.
        public HashSet<string> WalletLostBlockOf { get; } = [];

        private long KeeperBlock(string hash)
        {
            var height = DaemonHeights.GetValueOrDefault(hash, WalletReceipts.FirstOrDefault(r => r.TxHash == hash)?.Height ?? AnchorHeight);
            return height > 0 && height < DaemonSize ? height : -1;
        }

        private bool DaemonHas(string hash) => hash == AnchorTx
            ? DaemonHasAnchor
            : !DaemonLacks.Contains(hash) && (DaemonKnows.Contains(hash) || WalletReceipts.Any(r => r.TxHash == hash));

        private bool IsWaiting(ZanoTransfer row) => row.Height == 0 || WalletLostBlockOf.Contains(row.TxHash);
        public Dictionary<string, int> DaemonLookups { get; } = [];

        // After this many lookups per pass (chain anchor aside) the daemon hangs, and with that
        // the time of the pass is over. No clock is involved.
        public int? DaemonAnswersPerPass { get; set; }
        private int _daemonAnswers;
        public void StartPass()
        {
            _daemonAnswers = 0;
            PassLookups.Clear();
        }

        // The transactions looked up in this pass, in order, without the chain anchor.
        public List<string> PassLookups { get; } = [];

        // A slow daemon in simulated time: each answer about a payment takes this long, and the
        // call that is running when the time of the pass is over gets cancelled.
        public TimeSpan DaemonCallTime { get; set; }
        public HashSet<string> DaemonHangsOn { get; } = [];
        private CancellationTokenSource? _budget;
        private TimeSpan _timeLeft;

        public CancellationTokenSource StartBudget(TimeSpan time, CancellationToken cancellationToken)
        {
            var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (time == ZanoListener.WalletCheckBudget)
            {
                return _walletBudget = budget;
            }
            _timeLeft = time;
            return _budget = budget;
        }

        private void SpendTime(bool hangs, CancellationToken cancellationToken)
        {
            _timeLeft = hangs ? -DaemonCallTime : _timeLeft - DaemonCallTime;
            if (_timeLeft < TimeSpan.Zero)
            {
                _budget?.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        // The next question about these transactions, about "block" and a height, or about the
        // "wallet height" hangs until the time of that step is over.
        public HashSet<string> DaemonHangsOnceOn { get; } = [];
        private void Hang(bool hangs, CancellationToken cancellationToken)
        {
            if (hangs)
            {
                _budget?.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
        // Payments in block AnchorHeight that are older than the history window, of 1 unless
        // WalletCounts says otherwise, in ZANO or another asset.
        public HashSet<string> WalletStillLists { get; } = [];
        public string? StillListedAsset { get; set; }

        // Wallets before 2.2.2.513.
        public bool WalletAmountsOfAssetsMissing { get; set; }

        // What the wallet makes of a transaction once it is in a block: it leaves it out, or
        // counts another amount.
        public HashSet<string> WalletLeavesOut { get; } = [];
        public Dictionary<string, decimal> WalletCounts { get; } = [];

        public HashSet<string> WalletPaidItself { get; } = [];

        public string WalletAddress { get; set; } = "ZxWallet";
        public bool WatchOnly { get; set; }

        // The outputs a watch-only wallet lists, as (number, key, transaction, amount), and the
        // numbers of those that are spent.
        public List<(int Id, int Key, string Tx, decimal Amount)> WalletOutputs { get; set; } = [];
        public HashSet<int> WalletSpent { get; } = [];

        // The wallet refuses these commands, does not know them, or does not answer in time.
        public HashSet<string> WalletFailsOn { get; } = [];
        public HashSet<string> WalletDoesNotKnow { get; } = [];
        public HashSet<string> WalletHangsOn { get; } = [];
        private CancellationTokenSource? _walletBudget;

        private IEnumerable<ZanoTransfer> WalletRows()
        {
            foreach (var row in WalletReceipts.Where(row => IsWaiting(row) || !WalletLeavesOut.Contains(row.TxHash)))
            {
                yield return IsWaiting(row) ? row : AsCounted(row);
            }
        }

        private ZanoTransfer AsCounted(ZanoTransfer row) => !WalletCounts.TryGetValue(row.TxHash, out var amount)
            ? row
            : new()
            {
                TxHash = row.TxHash,
                Height = row.Height,
                SubtransfersByPid = row.SubtransfersByPid.Select(g => new ZanoPaymentIdGroup
                {
                    PaymentId = g.PaymentId,
                    Subtransfers = g.Subtransfers.Select(s => new ZanoSubtransfer { Amount = amount, AssetId = s.AssetId, IsIncome = true }).ToList()
                }).ToList()
            };

        private IEnumerable<ZanoTransfer> OlderRows()
            => WalletStillLists.Where(tx => WalletReceipts.All(r => r.TxHash != tx)).Select(tx => AsCounted(Receipt(Convert.ToInt32(tx[^7..], 16), StillListedAsset)));

        private object BulkPayments(List<string> ids)
        {
            if (ids.FirstOrDefault(id => id.Length == 0 || !id.All(char.IsAsciiHexDigit)) is { } bad)
            {
                return new { error = new { code = -5, message = $"invalid payment id given: '{bad}', hex-encoded string was expected" } };
            }
            var payments = WalletRows().Where(row => !IsWaiting(row)).Concat(OlderRows())
                .SelectMany(row => (row.SubtransfersByPid ?? []).Where(g => ids.Contains(g.PaymentId)).Select(g => new
                {
                    tx_hash = row.TxHash,
                    payment_id = g.PaymentId,
                    block_height = row.Height,
                    amount = g.Subtransfers.Where(s => s.AssetId == ZanoAssets.NativeAssetId).Sum(s => s.Amount),
                    payment_subtransfers = WalletAmountsOfAssetsMissing ? null : g.Subtransfers.Where(s => s.AssetId != ZanoAssets.NativeAssetId).Select(s => new { asset_id = s.AssetId, amount = s.Amount }).ToList()
                })).ToList();
            // The wallet leaves out an empty list.
            return payments.Count == 0 ? new { result = new { } } : new { result = new { payments } };
        }

        public string? AddressError { get; set; }
        public Dictionary<string, int> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var payload = JObject.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var parameters = payload["params"]!;
            var method = payload.Value<string>("method")!;
            Calls[method] = Calls.GetValueOrDefault(method) + 1;
            if (WalletFailsOn.Contains(method))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{ "error": { "code": -1, "message": "Unavailable" } }""") };
            }
            if (WalletDoesNotKnow.Contains(method))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{ "error": { "code": -32601, "message": "Method not found" } }""") };
            }
            if (WalletHangsOn.Contains(method))
            {
                _walletBudget!.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
            }
            object body;
            switch (method)
            {
                case "get_recent_txs_and_info2":
                    var rows = WalletRows().Prepend(new() { TxHash = AnchorTx, Height = AnchorHeight }).ToLookup(IsWaiting);
                    body = new { result = HistoryPage(rows[true].ToList(), rows[false].ToList(), parameters.Value<int>("offset"), parameters.Value<int>("count")) };
                    break;
                case "get_wallet_info":
                    // The check of the wallet asks first, and the lookups when that had no answer.
                    if (DaemonHangsOnceOn.Contains("wallet height") && _walletBudget is { IsCancellationRequested: false })
                    {
                        _walletBudget.Cancel();
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                    Hang(DaemonHangsOnceOn.Remove("wallet height"), cancellationToken);
                    body = new { result = new { address = WalletAddress, current_height = WalletReadUpTo, is_whatch_only = WatchOnly } };
                    break;
                case "get_bulk_payments":
                    body = BulkPayments(parameters["payment_ids"]!.Values<string>().ToList()!);
                    break;
                case "search_for_transactions2":
                    // Rows in which the wallet spent something are in another list.
                    var found = WalletRows().Where(row => !IsWaiting(row)).Concat(OlderRows())
                        .Where(row => row.TxHash == parameters.Value<string>("tx_id") && row.Height >= parameters.Value<long>("min_height") && row.Height <= parameters.Value<long>("max_height"))
                        .ToLookup(row => WalletPaidItself.Contains(row.TxHash));
                    body = new { result = new { @in = found[false], @out = found[true] } };
                    break;
                case "get_outputs":
                    var outputs = WalletOutputs.Select((o, i) => new
                    {
                        out_id = o.Id,
                        pub_key = o.Key.ToString("x64"),
                        tx_id = o.Tx,
                        tx_out_index = WalletOutputs.Take(i).Count(other => other.Tx == o.Tx),
                        spent_height = WalletSpent.Contains(o.Id) ? AnchorHeight : 0,
                        amount = o.Amount,
                        asset_id = ZanoAssets.NativeAssetId
                    });
                    body = new { result = new { outputs } };
                    break;
                case "make_integrated_address":
                    if (AddressError != null)
                    {
                        body = JObject.Parse(AddressError);
                        break;
                    }
                    var paymentId = parameters.Value<string>("payment_id")!;
                    body = new { result = new { integrated_address = Address(paymentId), payment_id = paymentId } };
                    break;
                case "get_asset_info":
                    // The made-up assets have the 12 decimals of their networks.
                    body = new { result = new { status = "OK", asset_descriptor = new { decimal_point = 12 } } };
                    break;
                case "get_tx_details":
                    var hash = parameters.Value<string>("tx_hash")!;
                    DaemonLookups[hash] = DaemonLookups.GetValueOrDefault(hash) + 1;
                    if (hash != AnchorTx)
                    {
                        PassLookups.Add(hash);
                        SpendTime(DaemonHangsOn.Contains(hash), cancellationToken);
                    }
                    Hang(DaemonHangsOnceOn.Remove(hash) || (hash != AnchorTx && _daemonAnswers++ >= DaemonAnswersPerPass), cancellationToken);
                    if (DaemonFailsOn.Contains(hash))
                    {
                        body = new { result = new { status = "BUSY" } };
                        break;
                    }
                    long? keeperBlock = DaemonHas(hash) ? KeeperBlock(hash) : null;
                    body = OtherNode.GetValueOrDefault(hash, keeperBlock) is { } keeper
                        ? new { result = new { status = "OK", tx_info = new { id = DaemonConfuses.Contains(hash) ? OtherAsset : hash, keeper_block = keeper } } }
                        : new { error = new { code = -14, message = "tx is not found" } };
                    break;
                case "get_blocks_details":
                    var start = parameters.Value<long>("height_start");
                    Hang(DaemonHangsOnceOn.Remove($"block {start}"), cancellationToken);
                    SpendTime(false, cancellationToken);
                    body = new
                    {
                        result = new
                        {
                            status = "OK",
                            blocks = Enumerable.Range(0, parameters.Value<int>("count")).Select(i => start + i).Where(h => h < DaemonSize).Select(h => new
                            {
                                height = h,
                                id = h.ToString("x64"),
                                prev_id = (h - 1).ToString("x64"),
                                is_orphan = false,
                                // The coinbase transaction comes first, in every block.
                                transactions_details = WalletReceipts.Select(r => r.TxHash).Union(DaemonKnows)
                                    .Where(tx => DaemonHas(tx) && KeeperBlock(tx) == h)
                                    .Prepend(h.ToString("x64").Replace('0', 'c')).Select(tx => new { id = tx })
                            })
                        }
                    };
                    break;
                case "getblockheaderbyheight":
                    SpendTime(false, cancellationToken);
                    var height = parameters.Value<long>("height");
                    body = height < DaemonSize
                        ? new { result = new { status = "OK", block_header = new { height, hash = height.ToString("x64"), orphan_status = false } } }
                        : new { error = new { code = -2, message = "Height is above the top" } };
                    break;
                default:
                    throw new InvalidOperationException("Unexpected RPC.");
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonConvert.SerializeObject(body)) };
        }
    }

    public sealed class CapturingLogger : ILogger<ZanoListener>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }
}