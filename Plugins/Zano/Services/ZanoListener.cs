using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.HostedServices;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Zano.Configuration;
using BTCPayServer.Plugins.Zano.Payments;
using BTCPayServer.Plugins.Zano.RPC;
using BTCPayServer.Plugins.Zano.RPC.Models;
using BTCPayServer.Plugins.Zano.Utils;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Notifications;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.Zano.Services
{
    public partial class ZanoListener : EventHostedServiceBase
    {
        private readonly InvoiceRepository _invoiceRepository;
        private readonly EventAggregator _eventAggregator;
        private readonly ZanoRpcProvider _zanoRpcProvider;
        private readonly ZanoConfiguration _zanoConfiguration;
        private readonly BTCPayNetworkProvider _networkProvider;
        private readonly ILogger<ZanoListener> _logger;
        private readonly PaymentMethodHandlerDictionary _handlers;
        private readonly PaymentService _paymentService;
        private readonly NotificationSender _notificationSender;
        private readonly ISettingsRepository _settingsRepository;
        private readonly ZanoChainEvidence _chainEvidence = new();

        // Keep the wallet scan boundary explicit for any future callers. The current
        // EventHostedServiceBase loop already awaits and serializes both event paths.
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _walletScanSemaphores = new(StringComparer.Ordinal);

        private readonly ConcurrentDictionary<string, ZanoLookupQueue> _lookupQueues = new(StringComparer.Ordinal);

        // Resolved once from ZanoConfiguration.GroupByWallet(). Maps a single crypto
        // code to the wallet group it belongs to, so ZanoDaemonStateChange (per crypto)
        // can dispatch into the consolidated wallet-level scan.
        private readonly IReadOnlyDictionary<string, ZanoWalletGroup> _walletGroupByCryptoCode;

        public ZanoListener(InvoiceRepository invoiceRepository,
            EventAggregator eventAggregator,
            ZanoRpcProvider zanoRpcProvider,
            ZanoConfiguration zanoConfiguration,
            BTCPayNetworkProvider networkProvider,
            ILogger<ZanoListener> logger,
            PaymentMethodHandlerDictionary handlers,
            PaymentService paymentService,
            NotificationSender notificationSender,
            ISettingsRepository settingsRepository = null) : base(eventAggregator, logger)
        {
            _invoiceRepository = invoiceRepository;
            _eventAggregator = eventAggregator;
            _zanoRpcProvider = zanoRpcProvider;
            _zanoConfiguration = zanoConfiguration;
            _networkProvider = networkProvider;
            _logger = logger;
            _handlers = handlers;
            _paymentService = paymentService;
            _notificationSender = notificationSender;
            _settingsRepository = settingsRepository;

            var groups = zanoConfiguration.GroupByWallet();
            var byCrypto = new Dictionary<string, ZanoWalletGroup>(StringComparer.OrdinalIgnoreCase);
            foreach (var g in groups)
            {
                foreach (var code in g.CryptoCodes)
                {
                    byCrypto[code] = g;
                }
            }
            _walletGroupByCryptoCode = byCrypto;
        }

        protected override void SubscribeToEvents()
        {
            base.SubscribeToEvents();
            _pollSubscription = _eventAggregator.Subscribe<ZanoWalletPollEvent>(QueuePoll);
            Subscribe<ZanoRpcProvider.ZanoDaemonStateChange>();
        }

        public override async Task StopAsync(CancellationToken cancellationToken)
        {
            _pollSubscription?.Dispose();
            await base.StopAsync(cancellationToken);
        }

        // Ticks arrive every 15 s whether or not the previous pass is done, and the base
        // class queue is unbounded: passes slower than that would pile up ticks forever
        // and delay everything queued behind them. A pass reads the state current when it
        // runs, so one waiting tick per wallet does the work of any number. Only ticks
        // are merged; daemon and wallet state changes are always queued.
        private readonly ConcurrentDictionary<string, bool> _queuedPolls = new(StringComparer.Ordinal);
        private IEventAggregatorSubscription _pollSubscription;

        private void QueuePoll(ZanoWalletPollEvent pollEvent)
        {
            if (_queuedPolls.TryAdd(pollEvent.WalletKey, true))
            {
                PushEvent(pollEvent);
            }
            else
            {
                _statsLog.RecordCoalescedPoll(pollEvent.WalletKey, UtcNow);
            }
        }

        protected override async Task ProcessEvent(object evt, CancellationToken cancellationToken)
        {
            if (evt is ZanoRpcProvider.ZanoDaemonStateChange stateChange)
            {
                if (_zanoRpcProvider.IsAvailable(stateChange.CryptoCode))
                {
                    _logger.LogInformation("{CryptoCode} just became available", stateChange.CryptoCode);
                    if (_walletGroupByCryptoCode.TryGetValue(stateChange.CryptoCode, out var group))
                    {
                        // Await so errors and cancellation flow through the core event loop.
                        await UpdateAllPaymentStatesForWalletGroupAsync(group, cancellationToken);
                    }
                }
                else
                {
                    _logger.LogInformation("{CryptoCode} just became unavailable", stateChange.CryptoCode);
                }
            }
            else if (evt is ZanoWalletPollEvent pollEvent)
            {
                // Released before the pass, so a tick that arrives during it is kept.
                _queuedPolls.TryRemove(pollEvent.WalletKey, out _);
                var group = new ZanoWalletGroup(pollEvent.WalletKey, pollEvent.CryptoCodes);
                await UpdateAllPaymentStatesForWalletGroupAsync(group, cancellationToken);
            }
        }

        private void ReceivedPayment(PaymentEntity payment)
        {
            // AddPayment returns a payment attached to the freshly loaded full invoice.
            var invoice = payment.InvoiceEntity;
            _logger.LogInformation(
                "Invoice {InvoiceId} received payment {Value} {Currency} {PaymentId}",
                invoice.Id, payment.Value, payment.Currency, payment.Id);
            _eventAggregator.Publish(
                new InvoiceEvent(invoice, InvoiceEvent.ReceivedPayment) { Payment = payment });
        }

        internal virtual DateTimeOffset UtcNow => DateTimeOffset.UtcNow;

        private readonly ZanoReconciliationStatsLog _statsLog = new();

        // Entry point used by both the per-wallet poll and the per-crypto state-change
        // handler: one pass, plus its counters.
        internal virtual async Task UpdateAllPaymentStatesForWalletGroupAsync(
            ZanoWalletGroup walletGroup,
            CancellationToken cancellationToken)
        {
            var stats = new ZanoReconciliationStats();
            try
            {
                await RunWalletPassAsync(walletGroup, stats, cancellationToken);
            }
            finally
            {
                LogStats(walletGroup, stats, UtcNow);
            }
        }

        // Every pass at Debug; the totals once per interval at Information, or at Warning
        // when no lookup in the interval proved anything.
        internal void LogStats(ZanoWalletGroup walletGroup, ZanoReconciliationStats pass, DateTimeOffset now)
        {
            var cryptoCodes = string.Join(",", walletGroup.CryptoCodes);
            _logger.LogDebug(
                "Zano reconciliation pass ({CryptoCodes}): lookups={Lookups} inconclusive={Inconclusive} notFound={NotFound} unaccounted={Unaccounted} held={Held}",
                cryptoCodes, pass.Lookups, pass.Inconclusive, pass.NotFound, pass.Unaccounted, pass.Held);

            if (_statsLog.RecordPass(walletGroup.WalletKey, pass, now) is not { } due)
            {
                return;
            }
            var totals = due.Totals;
            _logger.Log(totals.NothingProven ? LogLevel.Warning : LogLevel.Information,
                "Zano reconciliation summary ({CryptoCodes}), last {Minutes} min: passes={Passes} coalescedPolls={CoalescedPolls} lookups={Lookups} inconclusive={Inconclusive} notFound={NotFound} unaccounted={Unaccounted} held={Held}",
                cryptoCodes, (long)due.Period.TotalMinutes, totals.Passes, totals.CoalescedPolls, totals.Lookups,
                totals.Inconclusive, totals.NotFound, totals.Unaccounted, totals.Held);
        }

        // Acquires the per-wallet semaphore, gathers pending invoices across
        // every network in the group, issues ONE wallet-history fetch, and fans the
        // resulting transfers out to each network's candidate-processing pass.
        //
        // Before this consolidation, each registered network ran its own poll loop and
        // its own scan, so N CAs sharing a wallet meant N+1× the necessary load on
        // get_recent_txs_and_info2. Now the fetch happens once per wallet per tick.
        private async Task RunWalletPassAsync(
            ZanoWalletGroup walletGroup,
            ZanoReconciliationStats stats,
            CancellationToken cancellationToken)
        {
            var sem = _walletScanSemaphores.GetOrAdd(walletGroup.WalletKey, _ => new SemaphoreSlim(1, 1));
            await sem.WaitAsync(cancellationToken);
            try
            {
                // Gather pending invoices per crypto. Skip cryptos that are unavailable
                // (their daemon hasn't reported synced) or that have no pending invoices.
                var perCrypto = new List<CryptoScanContext>();
                var available = walletGroup.CryptoCodes.Where(_zanoRpcProvider.IsAvailable).ToList();
                if (available.Count == 0)
                {
                    return;
                }

                foreach (var cryptoCode in available)
                {
                    var paymentMethodId = PaymentTypes.CHAIN.GetPaymentMethodId(cryptoCode);
                    var invoices = await GetReconciliationInvoices(paymentMethodId, cancellationToken);
                    if (!invoices.Any())
                    {
                        continue;
                    }
                    invoices = invoices
                        .Where(entity => entity.GetPaymentPrompt(paymentMethodId)?.Activated is true)
                        .ToArray();
                    if (invoices.Length == 0)
                    {
                        continue;
                    }

                    var ctx = BuildExpandedInvoicesForCrypto(cryptoCode, invoices);
                    if (ctx.PaymentIds.Count == 0)
                    {
                        continue;
                    }
                    perCrypto.Add(ctx);
                }
                var allPaymentsLoaded = walletGroup.CryptoCodes.All(code => available.Contains(code) && !IsScanIncomplete(code));
                if (IsEarlyForToldPayments(walletGroup.WalletKey, perCrypto))
                {
                    perCrypto.Clear();
                }

                // The wallet is read even when no invoice is being scanned: a transfer may
                // pay an invoice that closed long ago. With nothing to scan, the read stops
                // at the first page that holds nothing new, which is normally the first.
                var walletClientCryptoCode = perCrypto.Count > 0 ? perCrypto[0].CryptoCode : available[0];
                var unmatched = _unmatchedReceipts.GetOrAdd(walletGroup.WalletKey, _ => new ZanoUnmatchedReceipts());
                var newOnly = perCrypto.Count == 0 && !unmatched.NeedsFullHistory;
                var history = await FetchWalletTransfersAsync(
                    _zanoRpcProvider.WalletRpcClients[walletClientCryptoCode], walletClientCryptoCode, cancellationToken,
                    newOnly ? page => !page.Any(unmatched.HasNew) : null);
                var allTransfers = history.Transfers;

                await AddInvoicesOfUnmatchedReceiptsAsync(
                    walletGroup, available, walletClientCryptoCode, perCrypto, history, newOnly, unmatched, cancellationToken);
                if (perCrypto.Count == 0)
                {
                    // The wallet removes spent outputs also while the shop has no customers.
                    using var routineBudget = StartBudget(WalletCheckBudget, cancellationToken);
                    await StartWalletCheckAsync(walletGroup.WalletKey, walletClientCryptoCode, perCrypto, [], history, null, routineBudget.Token, cancellationToken);
                    return;
                }

                // Before a daemon "not found" may count against a recorded payment, the
                // daemon must show that it follows the wallet's chain: a confirmed wallet
                // transfer has to be on the daemon at the height the wallet reports. A
                // daemon on another chain (wrong URI, testnet vs mainnet, a node restored
                // from an old snapshot) answers -14 for every payment the wallet holds,
                // which must not read as a mass drop.
                var answers = new DaemonAnswers();
                bool? daemonFollowsWalletChain;
                using (var anchorBudget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    anchorBudget.CancelAfter(ChainAnchorProbeBudget);
                    daemonFollowsWalletChain = await CheckDaemonFollowsWalletChainAsync(
                        walletGroup.WalletKey, walletClientCryptoCode, allTransfers, answers, stats, anchorBudget.Token, cancellationToken);
                }

                // These lookups and the reconciliation below each have ONE deadline for the
                // whole wallet group. They run while this wallet's scan lock is held, so their
                // total wall-clock — including in-flight RPCs, which the linked token cancels —
                // is capped here. A share per crypto would shrink with every asset, until a slow
                // daemon cannot finish a single lookup in it. Anything not reached is retried
                // next pass with nothing decided (see ZanoLookupQueue).
                var evidence = _lossEvidence.GetOrAdd(walletGroup.WalletKey, _ => new ZanoLossEvidence());
                var transfers = perCrypto.SelectMany(ctx => MatchTransfers(ctx, allTransfers)).ToList();
                // The wallet goes on listing a payment whose block was replaced, for days and also
                // when its transaction is gone for good. That is no reason not to look for it.
                var matchedByCrypto = perCrypto.ToDictionary(ctx => ctx.CryptoCode, ctx => transfers
                    .Where(t => t.Ctx.CryptoCode == ctx.CryptoCode && (t.SettledBlock == 0 || t.Candidate.Height > 0))
                    .Select(t => DropDetectionKey(t.Candidate.TxHash, t.Candidate.PaymentId, t.Candidate.AssetId))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
                HashSet<string> unsaved;
                ZanoWalletCheck wallet;
                using (var lookupBudget = StartBudget(ProbeBudgetPerPass, cancellationToken))
                {
                    // The wallet says which payments it counts before the daemon is asked. That
                    // may take half of the time.
                    using (var walletBudget = StartBudget(WalletCheckBudget, lookupBudget.Token))
                    {
                        wallet = await StartWalletCheckAsync(walletGroup.WalletKey, walletClientCryptoCode, perCrypto, transfers, history,
                            daemonFollowsWalletChain, walletBudget.Token, cancellationToken);
                    }
                    answers.WalletHeight = wallet.Ledger?.Height;
                    transfers.RemoveAll(t => IsToldAndStillNotCounted(wallet, t));
                    unsaved = await ProcessTransfersAsync(walletGroup.WalletKey, transfers, unmatched, daemonFollowsWalletChain, evidence, wallet, answers, stats,
                        lookupBudget.Token, cancellationToken);
                }

                using var probeBudget = StartBudget(ProbeBudgetPerPass, cancellationToken);
                await ReconcileWalletGroupAsync(walletGroup, perCrypto, allPaymentsLoaded, matchedByCrypto, daemonFollowsWalletChain,
                    unsaved, evidence, wallet, answers, stats, probeBudget.Token, cancellationToken);

                if (daemonFollowsWalletChain is not true)
                {
                    stats.DiscountNotFound();
                }
            }
            finally
            {
                sem.Release();
            }
        }

        // Collect all payment_ids from pending invoices for a single crypto code.
        //
        // Keep the current prompt ID and IDs already recorded on the invoice. Earlier
        // plugin versions rotated the prompt after a receipt, so pending confirmations
        // and later transfers to those historical addresses must still be matched.
        // receiptPaymentIds adds the IDs that led to an invoice (see
        // AddInvoicesOfUnmatchedReceiptsAsync), in case they are neither.
        private CryptoScanContext BuildExpandedInvoicesForCrypto(string cryptoCode, InvoiceEntity[] invoices,
            ILookup<string, string> receiptPaymentIds = null)
        {
            var network = (ZanoSpecificBtcPayNetwork)_networkProvider.GetNetwork(cryptoCode);
            var paymentMethodId = PaymentTypes.CHAIN.GetPaymentMethodId(network.CryptoCode);
            var handler = (ZanoPaymentMethodHandler)_handlers[paymentMethodId];

            var expanded = invoices.Select(entity =>
                {
                    var existing = GetAllZanoPayments(entity, cryptoCode).ToList();
                    var existingPids = existing
                        .Select(p => handler.ParsePaymentDetails(p.Details)?.PaymentId)
                        .Where(pid => !string.IsNullOrEmpty(pid))
                        .ToList();
                    var promptDetails = handler.ParsePaymentPromptDetails(entity.GetPaymentPrompt(paymentMethodId).Details);
                    var assetId = ZanoOnChainPaymentMethodDetails.ResolveAssetId(network, promptDetails?.AssetId);
                    var allPids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    if (!string.IsNullOrEmpty(promptDetails?.PaymentId))
                    {
                        allPids.Add(promptDetails.PaymentId);
                    }
                    foreach (var pid in existingPids.Concat(receiptPaymentIds?[entity.Id] ?? []))
                    {
                        allPids.Add(pid);
                    }
                    return (
                        Invoice: entity,
                        ExistingPayments: (IEnumerable<PaymentEntity>)existing,
                        Prompt: entity.GetPaymentPrompt(paymentMethodId),
                        AssetId: assetId,
                        ConfirmationThreshold: promptDetails?.InvoiceSettledConfirmationThreshold,
                        AllPaymentIds: allPids);
                })
                .ToList();

            var paymentIdSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in expanded)
            {
                foreach (var pid in e.AllPaymentIds)
                {
                    paymentIdSet.Add(pid);
                }
            }

            return new CryptoScanContext(cryptoCode, handler, expanded, paymentIdSet);
        }

        // New payments are found here. Unlike get_bulk_payments, the history also has payments
        // that wait for a block, and those whose payment ID no scanned invoice has. Its
        // subtransfers_by_pid groups let us match (payment_id, asset_id) and read the atomic
        // amount for native and CA payments uniformly. Whether a payment may settle is decided
        // with get_bulk_payments (see ZanoWalletLedger): a row here is not proof of that.
        //
        // Scan until history is exhausted or the safety cap is reached. One payment ID
        // can have several receipts, including wrong-asset transfers, so seeing it once
        // cannot establish that all its payments were fetched. A busy wallet (shared by
        // native ZANO and many CAs) could push a valid invoice payment past the
        // first page within minutes and the listener would never see it.
        //
        // Because the wallet's history is the same regardless of which crypto in
        // the group we asked through, a single call here serves every network in
        // the wallet group — the per-network filtering happens afterwards.
        // Returns the wallet transfer rows plus whether the scan was COMPLETE. Complete means
        // it exhausted the wallet history
        // — i.e. absence of a payment from the result is trustworthy. Incomplete means it hit
        // the page cap or an RPC error, so absence proves nothing and must NOT feed
        // drop-detection. Caller cancellation propagates rather than masquerading as an
        // empty/partial history.
        // Failed tells an RPC error apart from the page cap. stopAfter ends the read early,
        // after the first page it accepts.
        internal async Task<(List<ZanoTransfer> Transfers, bool Complete, bool Failed)> FetchWalletTransfersAsync(
            JsonRpcClient walletRpcClient,
            string logCryptoCode,
            CancellationToken cancellationToken,
            Func<IReadOnlyList<ZanoTransfer>, bool> stopAfter = null)
        {
            const int PageSize = 200;
            const int MaxPages = 10;
            var allTransfers = new List<ZanoTransfer>();
            int offset = 0;
            bool complete = false;
            for (int page = 0; page < MaxPages; page++)
            {
                GetRecentTxsAndInfo2Response result;
                try
                {
                    result = await walletRpcClient.SendCommandAsync<GetRecentTxsAndInfo2Request, GetRecentTxsAndInfo2Response>(
                        "get_recent_txs_and_info2",
                        new GetRecentTxsAndInfo2Request
                        {
                            Offset = offset,
                            Count = PageSize,
                            UpdateProvisionInfo = false
                        },
                        cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // Shutdown/cancellation is not "history exhausted" — propagate so the
                    // caller aborts instead of treating a partial prefix as authoritative.
                    throw;
                }
                catch (Exception ex)
                {
                    // RPC failure mid-paging: hand back what we have but mark INCOMPLETE so
                    // drop-detection does not read "absent" as "dropped".
                    _logger.LogError(ex,
                        "Failed to query recent txs via {CryptoCode} client at offset {Offset}",
                        logCryptoCode, offset);
                    return (DedupTransferRows(allTransfers), false, true);
                }

                if (result?.Transfers == null || result.Transfers.Count == 0)
                {
                    complete = true; // history exhausted
                    break;
                }

                if (page == 0)
                {
                    // Transfers that wait for a block stand before the numbered ones, and none
                    // is left out of this request. After a reorganization those of the replaced
                    // blocks are among them, with their old height (wallet2::detach_blockchain).
                    // They are in no block.
                    var numbered = result.TotalTransfers > 0 ? result.LastItemIndex + 1 : 0;
                    foreach (var waiting in result.Transfers.SkipLast((int)numbered))
                    {
                        waiting.Height = 0;
                    }
                }
                allTransfers.AddRange(result.Transfers);

                if (result.Transfers.Count < PageSize)
                {
                    complete = true; // history exhausted
                    break;
                }
                if (stopAfter?.Invoke(result.Transfers) is true)
                {
                    break;
                }
                // The wallet puts transfers that wait for a block on top of the first page and
                // does not count them, so a full page can end before row offset + PageSize.
                offset = result.LastItemIndex >= offset ? (int)result.LastItemIndex + 1 : offset + PageSize;
                // Falling out of the loop via MaxPages leaves complete=false: the history is
                // deeper than our cap, so this pass has not fetched its complete history.
            }

            return (DedupTransferRows(allTransfers), complete, false);
        }

        // Page-overlap guard: get_recent_txs_and_info2 pages newest-first by offset over a
        // growing history, so a tx near a page boundary can be returned on two consecutive
        // pages. AggregateCandidates SUMS same-(tx,pid,asset,height) legs — legitimate for a
        // multi-output payment within one tx — so a duplicated transfer ROW would double the
        // recorded amount. Collapse to one row per tx_hash, keeping the highest-height
        // instance (which also folds a mempool row into its later confirmed row).
        public static List<ZanoTransfer> DedupTransferRows(IEnumerable<ZanoTransfer> transfers)
            => transfers
                .GroupBy(t => t.TxHash ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderByDescending(t => t.Height).First())
                .ToList();

        // Match the wallet's reported receipts to each invoice's saved asset.
        private static IEnumerable<MatchedTransfer> MatchTransfers(CryptoScanContext ctx, List<ZanoTransfer> allTransfers)
        {
            var candidates = new List<(decimal Amount, string PaymentId, string AssetId, string TxHash, long Height, long UnlockTime)>();
            foreach (var tx in allTransfers)
            {
                if (tx.SubtransfersByPid == null)
                {
                    continue;
                }
                foreach (var group in tx.SubtransfersByPid)
                {
                    if (string.IsNullOrEmpty(group.PaymentId) || !ctx.PaymentIds.Contains(group.PaymentId))
                    {
                        continue;
                    }
                    if (group.Subtransfers == null)
                    {
                        continue;
                    }
                    foreach (var sub in group.Subtransfers)
                    {
                        if (!sub.IsIncome)
                        {
                            continue;
                        }
                        candidates.Add((sub.Amount, group.PaymentId, sub.AssetId, tx.TxHash, tx.Height, tx.UnlockTime));
                    }
                }
            }

            return AggregateCandidates(candidates)
                .Where(candidate => !string.IsNullOrEmpty(candidate.TxHash))
                .Select(candidate => (Candidate: candidate, Match: ctx.ExpandedInvoices.FirstOrDefault(invoice =>
                    invoice.AllPaymentIds.Contains(candidate.PaymentId) &&
                    invoice.AssetId != null && string.Equals(candidate.AssetId, invoice.AssetId, StringComparison.OrdinalIgnoreCase))))
                .Where(item => item.Match.Invoice != null)
                .Select(item =>
                {
                    var candidate = item.Candidate;
                    var recorded = item.Match.ExistingPayments.FirstOrDefault(payment =>
                        string.Equals(payment.Id, $"{candidate.TxHash}#{candidate.PaymentId}", StringComparison.OrdinalIgnoreCase));
                    var settled = recorded?.Status == PaymentStatus.Settled ? recorded : null;
                    var settledBlock = settled is null ? 0 : ctx.Handler.ParsePaymentDetails(settled.Details)?.BlockHeight ?? 0;
                    var kind = recorded?.Status switch
                    {
                        null => item.Match.Invoice.Status is InvoiceStatus.New or InvoiceStatus.Processing ? ZanoLookupKind.New : ZanoLookupKind.Late,
                        // Not when the wallet has it in another block now, or in none.
                        PaymentStatus.Settled when settledBlock == 0 || settledBlock == candidate.Height => ZanoLookupKind.Settled,
                        _ => ZanoLookupKind.Unsettled
                    };
                    return new MatchedTransfer(ctx, candidate, item.Match, settled, settledBlock, kind);
                });
        }

        // Prove the placement of each transaction on the daemon's chain before its new or existing
        // payments advance, in the order of ZanoLookupQueue, until the time is up. Returns the
        // payments whose change could not be saved.
        private async Task<HashSet<string>> ProcessTransfersAsync(
            string walletKey, List<MatchedTransfer> transfers, ZanoUnmatchedReceipts unmatched, bool? daemonFollowsWalletChain,
            ZanoLossEvidence evidence, ZanoWalletCheck wallet, DaemonAnswers answers, ZanoReconciliationStats stats, CancellationToken probeToken, CancellationToken cancellationToken)
        {
            var queue = _lookupQueues.GetOrAdd(walletKey, _ => new ZanoLookupQueue());
            var newestFirst = transfers.OrderByDescending(t => t.Candidate.Height > 0 ? t.Candidate.Height : long.MaxValue)
                .GroupBy(t => t.Candidate.TxHash, StringComparer.OrdinalIgnoreCase).ToList();
            var byTransaction = newestFirst.ToDictionary(t => t.Key, t => t.ToList(), StringComparer.OrdinalIgnoreCase);
            var unsaved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // The wallet has these in their block. That ends a row of checks without it, whatever
            // the daemon says and also when there is no time to ask it.
            foreach (var transfer in transfers.Where(t => t.Settled != null && t.SettledBlock == t.Candidate.Height))
            {
                evidence.InBlock(WorkKey(transfer.Ctx.CryptoCode, transfer.Match.Invoice.Id, transfer.Settled.Id));
            }
            foreach (var lookup in queue.StartPass(newestFirst.Select(t => new ZanoLookup(t.Key, t.Min(p => p.Kind))).ToList()))
            {
                if (probeToken.IsCancellationRequested)
                    break;

                // One answer is enough for all its payments, if it covers the one that needs the
                // most confirmations.
                var payments = byTransaction[lookup.Key];
                var proof = await ProbeDaemonAsync(payments[0].Ctx.CryptoCode, lookup.Key, null, answers, stats, probeToken, cancellationToken,
                    height => payments.Max(p => p.Target(height)));
                var answered = proof.Exists is not null || !probeToken.IsCancellationRequested;
                foreach (var payment in answered ? payments : [])
                {
                    try
                    {
                        answered &= await ProcessTransferAsync(payment, proof, daemonFollowsWalletChain, evidence, wallet, answers, stats, probeToken, cancellationToken);
                    }
                    catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                    {
                        // One payment that cannot be saved must not keep the others from their turn.
                        _logger.LogError(ex, "Zano: saving the payment {Tx} to invoice {InvoiceId} failed; it is tried again on the next poll",
                            payment.Candidate.TxHash, payment.Match.Invoice.Id);
                        unsaved.Add(WorkKey(payment.Ctx.CryptoCode, payment.Match.Invoice.Id, $"{payment.Candidate.TxHash}#{payment.Candidate.PaymentId}"));
                    }
                }
                if (!answered)
                {
                    queue.CutShort(lookup);
                    break;
                }
                queue.TookTurn(lookup);
            }

            // A receipt counts as tried once it joins a pass. These had no turn in it.
            foreach (var payment in queue.Waiting.SelectMany(lookup => byTransaction[lookup.Key]))
            {
                unmatched.NotReached($"{payment.Candidate.TxHash}#{payment.Candidate.PaymentId}");
            }
            return unsaved;
        }

        // False when the time ran out before the daemon had said enough.
        private async Task<bool> ProcessTransferAsync(
            MatchedTransfer transfer, DaemonProbeResult proof, bool? daemonFollowsWalletChain, ZanoLossEvidence evidence, ZanoWalletCheck wallet,
            DaemonAnswers answers, ZanoReconciliationStats stats, CancellationToken probeToken, CancellationToken cancellationToken)
        {
            var (ctx, cand, matchingInvoice, settled, settledBlock, _) = transfer;
            if (proof.ConfirmationsFor(transfer.Target) is not { } confirmations || proof.KeeperBlock is not { } keeperBlock)
                return true;

            var blockHeight = Math.Max(0, keeperBlock);
            bool IsEnough(long block, long count) => GetStatus(new ZanoPaymentData
            {
                BlockHeight = block,
                ConfirmationCount = count,
                LockTime = cand.UnlockTime,
                InvoiceSettledConfirmationThreshold = matchingInvoice.ConfirmationThreshold
            }, matchingInvoice.Invoice.SpeedPolicy);
            var settledKey = settled is null ? null : WorkKey(ctx.CryptoCode, matchingInvoice.Invoice.Id, settled.Id);
            if (settled != null && !IsEnough(blockHeight, confirmations))
            {
                var lost = await HasLostItsBlockAsync(ctx.CryptoCode, cand.TxHash, settledKey, settledBlock, cand.Height,
                    newestBlock => IsEnough(cand.Height, newestBlock + 1 - cand.Height),
                    daemonFollowsWalletChain, evidence, answers, stats, probeToken, cancellationToken);
                if (lost is not true)
                    return lost.HasValue;
            }
            else
            {
                if (settled != null)
                    evidence.InBlock(settledKey);

                // Disagreement cannot create or advance a receipt.
                if (cand.Height > 0 && cand.Height != keeperBlock)
                    return true;
            }

            // Debug only: this runs for every matched receipt on every poll and
            // carries payment ids and transaction hashes.
            _logger.LogDebug(
                "Zano CA candidate: cryptoCode={CryptoCode} div={Divisibility} pid={Pid} asset={AssetId} amount_atomic={Amount} txHash={Tx} h={Height}",
                ctx.CryptoCode, matchingInvoice.Prompt.Divisibility, cand.PaymentId, cand.AssetId, cand.Amount, cand.TxHash, cand.Height);

            // Saved right away: a payment that settles does not wait for the lookups behind it.
            var updated = new List<(PaymentEntity Payment, InvoiceEntity invoice)>();
            await HandlePaymentData(
                ctx.CryptoCode,
                cand.Amount,
                cand.PaymentId,
                cand.TxHash,
                confirmations,
                blockHeight,
                cand.UnlockTime,
                cand.AssetId,
                matchingInvoice.Invoice,
                wallet,
                updated, cancellationToken);
            if (updated.Count > 0)
            {
                await UpdatePaymentsAsync(updated.Select(t => t.Payment).ToList());
                _eventAggregator.Publish(new InvoiceNeedUpdateEvent(matchingInvoice.Invoice.Id));
            }
            return true;
        }

        // Whether a settled payment that has too few confirmations on the daemon loses them.
        //
        // The number alone proves nothing. A daemon that is behind has fewer blocks too, for one
        // poll or for many, and BTCPay repeats its "payment settled" webhook when the payment
        // settles again. What counts is the block the payment settled in: both the wallet and the
        // daemon must have another one in its place, and neither has the payment in a new block
        // with enough confirmations, in DropDetectionThreshold checks in a row.
        // A payment that is mined again and has enough confirmations before that stays settled.
        // A check without an answer does not count and does not end the row, and neither does one
        // in which the wallet or the daemon has not reached that block, or only the daemon lacks
        // confirmations. The row ends when one of the two has the payment in its block again.
        // In memory only: a restart begins again.
        // walletHeight: the block the wallet has it in now, 0 while it waits for one.
        // walletHasEnough: whether it has enough confirmations there, given the wallet's newest block.
        // Null when the time ran out before the answer.
        private async Task<bool?> HasLostItsBlockAsync(
            string cryptoCode, string transactionId, string key, long settledBlock, long walletHeight, Func<long, bool> walletHasEnough,
            bool? daemonFollowsWalletChain, ZanoLossEvidence evidence, DaemonAnswers answers, ZanoReconciliationStats stats,
            CancellationToken probeToken, CancellationToken cancellationToken)
        {
            if (settledBlock == 0 || walletHeight == settledBlock || daemonFollowsWalletChain is false)
            {
                return false;
            }
            if (await GetWalletHeightAsync(cryptoCode, answers, stats, probeToken, cancellationToken) is not { } newestBlock)
            {
                return probeToken.IsCancellationRequested ? null : false;
            }
            if (walletHeight == 0 ? newestBlock < settledBlock : walletHasEnough(newestBlock))
            {
                return false;
            }
            if (await GetBlockTransactionsAsync(cryptoCode, settledBlock, answers, stats, probeToken, cancellationToken) is not { } transactions)
            {
                return probeToken.IsCancellationRequested ? null : false;
            }
            if (transactions.Contains(transactionId))
            {
                evidence.InBlock(key);
                return false;
            }
            return evidence.WithoutBlock(key) >= DropDetectionThreshold;
        }

        // The transactions of the daemon's block at that height, asked for once per pass. Null
        // when it has no block there, or gave no answer.
        private async Task<HashSet<string>> GetBlockTransactionsAsync(
            string cryptoCode, long height, DaemonAnswers answers, ZanoReconciliationStats stats, CancellationToken probeToken, CancellationToken cancellationToken)
        {
            if (answers.Blocks.TryGetValue(height, out var transactions))
            {
                return transactions;
            }
            stats.Lookups++;
            try
            {
                transactions = await ZanoChainEvidence.GetBlockTransactionsAsync(_zanoRpcProvider.DaemonRpcClients[cryptoCode], height, probeToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (!probeToken.IsCancellationRequested)
            {
                _logger.LogWarning("Zano reconciliation: the daemon did not return block {Height} ({ErrorType})", height, ex.GetType().Name);
            }
            catch (Exception)
            {
                // The time ran out, so there was no answer. Another step of the pass has its own time.
                stats.Inconclusive++;
                return null;
            }
            if (transactions is null)
            {
                stats.Inconclusive++;
            }
            answers.Blocks[height] = transactions;
            return transactions;
        }

        // The newest block the wallet has read, asked for once per pass. It lists a payment in a
        // later one as waiting, or not at all, and that says nothing. Null without an answer.
        private async Task<long?> GetWalletHeightAsync(
            string cryptoCode, DaemonAnswers answers, ZanoReconciliationStats stats, CancellationToken probeToken, CancellationToken cancellationToken)
        {
            if (answers.WalletHeight is null)
            {
                stats.Lookups++;
                try
                {
                    var info = await _zanoRpcProvider.WalletRpcClients[cryptoCode].SendCommandAsync<JsonRpcClient.NoRequestModel, GetWalletInfoResponse>(
                        "get_wallet_info", JsonRpcClient.NoRequestModel.Instance, probeToken);
                    answers.WalletHeight = info?.CurrentHeight ?? 0;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (!probeToken.IsCancellationRequested)
                {
                    _logger.LogWarning("Zano reconciliation: the wallet did not return its height ({ErrorType})", ex.GetType().Name);
                    stats.Inconclusive++;
                    answers.WalletHeight = 0;
                }
                catch (Exception)
                {
                    stats.Inconclusive++;
                    return null;
                }
            }
            return answers.WalletHeight == 0 ? null : answers.WalletHeight;
        }

        // Wallet-wide reconciliation pass over every recorded payment the wallet did
        // NOT report this pass. One worklist across all cryptos in the group, ordered
        // by a stable key, resumed each pass from where the previous pass stopped, so
        // every eligible payment gets its turn regardless of which crypto it belongs
        // to and regardless of how slow the rows ahead of it are.
        //
        // A history-window miss is never enough to invalidate a payment. Two
        // independent sources must agree before accounting state changes:
        //   1. the daemon's targeted get_tx_details says NOT FOUND (-14: absent from
        //      chain AND pool), and
        //   2. the wallet's targeted get_bulk_payments for the payment id no longer
        //      lists the transaction. The index behind it holds the payments of the
        //      wallet's blocks; detach_blockchain drops those of replaced blocks.
        // Daemon and wallet are independently configured endpoints whose views can
        // legitimately diverge (different nodes, a stale tip, pool eviction the wallet
        // hasn't processed); either one alone is not evidence. Anything short of both
        // agreeing is inconclusive and leaves the payment untouched, and a wallet-
        // positive answer RESETS the miss counter — the threshold means consecutive
        // joint misses, not accumulated ones.
        //
        // Scope: only SETTLED payments are drop-checked (see
        // ShouldUnaccountMissingPayment) and only the payment row changes — the
        // invoice is never rewritten. BTCPay's invoice state machine has no valid
        // path out of Settled: a raw Settled→Processing write decays to New and
        // then Expired on the next watcher pass when the invoice is underpaid, or
        // bounces back to Settled replaying Confirmed/Completed webhooks when
        // other payments still cover it. The merchant-facing signal is a
        // store-scoped dashboard notification, recorded in the payment row as a
        // pending alert in the SAME write as the transition and delivered after
        // commit (see DeliverPendingAlertsAsync), plus the critical log.
        private async Task ReconcileWalletGroupAsync(
            ZanoWalletGroup walletGroup,
            List<CryptoScanContext> perCrypto,
            bool allPaymentsLoaded,
            Dictionary<string, HashSet<string>> matchedByCrypto,
            bool? daemonFollowsWalletChain,
            HashSet<string> unsaved,
            ZanoLossEvidence evidence,
            ZanoWalletCheck wallet,
            DaemonAnswers answers,
            ZanoReconciliationStats stats,
            CancellationToken probeToken,
            CancellationToken cancellationToken)
        {
            var walletKey = walletGroup.WalletKey;
            var now = UtcNow;
            var updated = new List<(PaymentEntity Payment, InvoiceEntity Invoice)>();

            // Stable worklist: every recorded payment across every crypto in the group,
            // in a deterministic order, keyed so the resume point survives list churn.
            var work = perCrypto
                .SelectMany(ctx => ctx.ExpandedInvoices.SelectMany(inv =>
                    inv.ExistingPayments.Select(p => (Ctx: ctx, Invoice: inv.Invoice, Payment: p, Key: WorkKey(ctx.CryptoCode, inv.Invoice.Id, p.Id)))))
                .OrderBy(r => r.Key, StringComparer.Ordinal)
                .ToList();
            var start = NextWorkIndex(work.Select(r => r.Key).ToList(), _reconcileCursor.TryGetValue(walletKey, out var lastKey) ? lastKey : null);
            string lastAttemptedKey = null;
            var probeCircuitOpen = false;
            var due = new List<(CryptoScanContext Ctx, InvoiceEntity Invoice, PaymentEntity Payment, ZanoPaymentData Details)>();
            var dueKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            evidence.Retain(work.Where(r => r.Payment.Status == PaymentStatus.Settled || unsaved.Contains(r.Key))
                .Select(r => r.Key).ToHashSet(StringComparer.OrdinalIgnoreCase));
            StoreWalletAnswers(wallet, perCrypto, updated, now);

            for (var i = 0; i < work.Count; i++)
            {
                var (ctx, invoice, existing, key) = work[(start + i) % work.Count];
                var existingDetails = ctx.Handler.ParsePaymentDetails(existing.Details);
                if (existingDetails == null)
                {
                    continue;
                }

                // Rows whose reconciliation obligations have all lapsed leave the durable
                // active set with one final write; they will not be selected again.
                if (existingDetails.ReconciliationActive
                    && !NeedsReconciliation(existing.Status, existingDetails, existing.ReceivedTime, now))
                {
                    existingDetails.ReconciliationActive = false;
                    existing.Details = JToken.FromObject(existingDetails, ctx.Handler.Serializer);
                    updated.Add((existing, invoice));
                    continue;
                }
                if (IsHoldPastWindow(existing, existingDetails, now))
                {
                    continue;
                }

                var dropKey = DropDetectionKey(existingDetails.TransactionId, existingDetails.PaymentId, existingDetails.AssetId);
                if (matchedByCrypto.TryGetValue(ctx.CryptoCode, out var matched) && matched.Contains(dropKey))
                {
                    Seen(NextAnswer());
                    continue;
                }

                var assetId = ZanoOnChainPaymentMethodDetails.ResolveAssetId(ctx.Handler.Network, existingDetails.AssetId);
                var amount = AtomicAmount(ctx.Handler, invoice, existing);
                if (IsToldAndStillNotCounted(wallet, existingDetails, assetId, amount))
                {
                    continue;
                }

                // One inconclusive probe (transport failure, wedged endpoint, malformed
                // reply) means the endpoint can't be trusted for the rest of this pass.
                // Skipping the remaining probes is free — an inconclusive result changes
                // no state — and keeps a dead endpoint's timeout+retry budget from
                // stalling the whole wallet scan once per unmatched payment. The wallet-
                // group deadline (probeToken) bounds the slow-but-conclusive case the
                // same way, cancelling in-flight RPCs. Rows not reached resume next
                // pass from the first one not attempted.
                if (probeCircuitOpen || probeToken.IsCancellationRequested)
                {
                    break;
                }
                var previousKey = lastAttemptedKey;
                lastAttemptedKey = key;

                // Cached positives are not trusted in the tail of the reconciliation
                // window (a drop right after a cache fill there could ride cached
                // "exists" answers until the invoice ages out) and never for recovery
                // or confirmation refresh, which need the daemon's real placement. Once
                // another payment is missing, only an answer newer than that counts.
                long? cachedAfter = existing.Status == PaymentStatus.Settled
                                    && !IsInReconciliationTail(existingDetails, existing.ReceivedTime, now)
                    ? evidence.LatestFirstMiss
                    : null;
                // For a settled payment it is enough that the daemon has it. Which block it is in
                // matters only as long as the wallet has not counted it there.
                Func<long, long> target = null;
                if (existing.Status != PaymentStatus.Settled || IsPlacementOpen(wallet, existing, existingDetails, now))
                {
                    target = height => ProofTarget(invoice.SpeedPolicy, existingDetails.InvoiceSettledConfirmationThreshold, existingDetails.LockTime, height);
                    cachedAfter = null;
                }
                var probe = await ProbeDaemonAsync(ctx.CryptoCode, existingDetails.TransactionId, cachedAfter,
                    answers, stats, probeToken, cancellationToken, target);
                if (probe.Exists is null)
                {
                    Unanswered(probe.Answer);
                    continue;
                }
                var confirmations = target is null ? null : probe.ConfirmationsFor(target);

                if (existing.Status == PaymentStatus.Processing)
                {
                    // A recorded receipt can fall outside the bounded history scan.
                    // Only fresh, explicit placement can advance it, and only together with
                    // the wallet's word can it settle. Absence or unknown placement never
                    // changes a Processing payment or its loss counters.
                    if (confirmations.HasValue)
                    {
                        ApplyVerifiedPlacement(existingDetails, probe.KeeperBlock.Value, confirmations.Value);
                        var answer = AskWallet(existingDetails.BlockHeight);
                        existing.Status = MaySettle(existingDetails, invoice.SpeedPolicy, existing.Status, answer)
                            ? PaymentStatus.Settled
                            : PaymentStatus.Processing;
                        if (existing.Status == PaymentStatus.Settled)
                        {
                            existingDetails.SettledAt ??= now.ToUnixTimeSeconds();
                        }
                        existingDetails.MissingPollCount = 0;
                        ApplyWalletAnswer(wallet, invoice, existingDetails, answer, existing.Status, now);
                        RefreshReconciliationActive(existingDetails, existing.Status, existing.ReceivedTime, now);
                        existing.Details = JToken.FromObject(existingDetails, ctx.Handler.Serializer);
                        updated.Add((existing, invoice));
                    }
                    continue;
                }

                if (existing.Status == PaymentStatus.Unaccounted)
                {
                    // Recovery: the transaction is back on the daemon (rebroadcast,
                    // re-mined after a reorg, or the earlier unaccounting was wrong).
                    // Its confirmations are recomputed from the daemon's own chain
                    // placement — never from the pre-drop record — so a pool-only
                    // reappearance restores to Processing unless the policy is
                    // zero-confirmation.
                    if (confirmations.HasValue)
                    {
                        var blockItHad = existingDetails.BlockHeight;
                        ApplyVerifiedPlacement(existingDetails, probe.KeeperBlock.Value, confirmations.Value);
                        var answer = AskWallet(existingDetails.BlockHeight);
                        var settles = MaySettle(existingDetails, invoice.SpeedPolicy, existing.Status, answer);
                        if (!settles && GetStatus(existingDetails, invoice.SpeedPolicy))
                        {
                            // Only the wallet's word is missing. Restored when it has spoken.
                            continue;
                        }
                        existing.Status = settles
                            ? PaymentStatus.Settled
                            : PaymentStatus.Processing;
                        if (existing.Status == PaymentStatus.Settled)
                        {
                            existingDetails.SettledAt ??= now.ToUnixTimeSeconds();
                            if (existingDetails.BlockHeight == 0)
                            {
                                // In the pool. The block it had stays on record, as in HandlePaymentData.
                                existingDetails.BlockHeight = blockItHad;
                            }
                        }
                        existingDetails.MissingPollCount = 0;
                        if (!ApplyWalletAnswer(wallet, invoice, existingDetails, answer, existing.Status, now))
                        {
                            QueueAlertLogged(invoice, existingDetails, ZanoPaymentReconciliationNotification.Kind.PaymentRestored, existing.Status, now);
                        }
                        RefreshReconciliationActive(existingDetails, existing.Status, existing.ReceivedTime, now);
                        existing.Details = JToken.FromObject(existingDetails, ctx.Handler.Serializer);
                        updated.Add((existing, invoice));
                        _logger.LogWarning(
                            "Zano reconciliation: transaction reappeared on daemon (keeper_block={KeeperBlock}); restoring payment to {Status}; invoice={InvoiceId} pid={Pid} tx={Tx}",
                            probe.KeeperBlock, existing.Status, invoice.Id, existingDetails.PaymentId, existingDetails.TransactionId);
                    }
                    continue;
                }

                if (probe.Exists is true)
                {
                    Seen(probe.Answer);
                    // Still settled, and maybe in another block than before. The row follows it
                    // once the wallet counts it there too.
                    if (confirmations.HasValue && AskWallet(probe.KeeperBlock.Value) == ZanoWalletAnswer.Counted
                        && ConfirmationsRequired(existingDetails, invoice.SpeedPolicy) <= confirmations.Value)
                    {
                        ApplyVerifiedPlacement(existingDetails, probe.KeeperBlock.Value, confirmations.Value);
                        ApplyWalletAnswer(wallet, invoice, existingDetails, ZanoWalletAnswer.Counted, existing.Status, now);
                        RefreshReconciliationActive(existingDetails, existing.Status, existing.ReceivedTime, now);
                        existing.Details = JToken.FromObject(existingDetails, ctx.Handler.Serializer);
                        updated.Add((existing, invoice));
                    }
                    continue;
                }

                if (daemonFollowsWalletChain is not true)
                {
                    // The daemon has not shown this pass that it follows the wallet's
                    // chain, so its "not found" says nothing about this payment.
                    continue;
                }

                // Daemon says gone. Require the wallet to agree via a targeted lookup
                // before it counts as a miss.
                var walletHasTx = await WalletStillListsTransactionAsync(
                    ctx.CryptoCode, existingDetails.PaymentId, existingDetails.TransactionId, stats, probeToken, cancellationToken);
                if (walletHasTx is null)
                {
                    // Wallet lookup failed or the deadline hit: inconclusive; don't
                    // count, don't stall the rest of the pass on the wallet either.
                    Unanswered(NextAnswer());
                    continue;
                }
                if (walletHasTx is true)
                {
                    _logger.LogWarning(
                        "Zano reconciliation: daemon reports tx {Tx} not found but the wallet still lists it for pid={Pid} — endpoints diverge; leaving payment untouched (invoice={InvoiceId})",
                        existingDetails.TransactionId, existingDetails.PaymentId, invoice.Id);
                    Seen(NextAnswer());
                    continue;
                }

                // Neither of them says anything about a block that it has not reached. With both
                // behind, a payment in the newest block looks like a lost one.
                if (existingDetails.BlockHeight > 0)
                {
                    var transactions = await GetWalletHeightAsync(ctx.CryptoCode, answers, stats, probeToken, cancellationToken) >= existingDetails.BlockHeight
                        ? await GetBlockTransactionsAsync(ctx.CryptoCode, existingDetails.BlockHeight, answers, stats, probeToken, cancellationToken)
                        : null;
                    if (transactions is null && probeToken.IsCancellationRequested)
                    {
                        Unanswered(NextAnswer());
                        continue;
                    }
                    if (transactions is null)
                    {
                        // Not a fault of the endpoint, so the pass goes on.
                        evidence.Unanswered(key, NextAnswer());
                        continue;
                    }
                    if (transactions.Contains(existingDetails.TransactionId))
                    {
                        // Another node behind the same address has it.
                        Seen(NextAnswer());
                        continue;
                    }
                }

                // Both sources agree the settled payment's transaction is gone.
                if (evidence.Missing(key, probe.Answer))
                {
                    // A payment that settled in the last minute may not be selected yet.
                    ForgetSelection(walletGroup);
                }
                existingDetails.MissingPollCount++;
                if (ShouldUnaccountMissingPayment(existing.Status, existingDetails.MissingPollCount))
                {
                    // Decided after the loop, once the pass knows how many payments are missing.
                    due.Add((ctx, invoice, existing, existingDetails));
                    dueKeys.Add(key);
                    continue;
                }
                RefreshReconciliationActive(existingDetails, existing.Status, existing.ReceivedTime, now);
                existing.Details = JToken.FromObject(existingDetails, ctx.Handler.Serializer);
                updated.Add((existing, invoice));

                ZanoWalletAnswer AskWallet(long blockHeight)
                    => wallet.Ask(key, ctx.CryptoCode, invoice, existing, existingDetails, assetId, amount, blockHeight);

                // The daemon or the wallet has the transaction. That breaks a sequence of
                // joint misses.
                void Seen(long answer)
                {
                    if (existing.Status != PaymentStatus.Settled)
                    {
                        return;
                    }
                    evidence.Seen(key, answer);
                    if (existingDetails.MissingPollCount != 0)
                    {
                        existingDetails.MissingPollCount = 0;
                        EndHold(existingDetails, invoice, now);
                        RefreshReconciliationActive(existingDetails, existing.Status, existing.ReceivedTime, now);
                        existing.Details = JToken.FromObject(existingDetails, ctx.Handler.Serializer);
                        updated.Add((existing, invoice));
                    }
                }

                void Unanswered(long answer)
                {
                    probeCircuitOpen = true;
                    if (probeToken.IsCancellationRequested && previousKey != null)
                    {
                        // Rows before this one used up the time. It goes first next pass;
                        // resuming after it could cut the same row short every time.
                        lastAttemptedKey = previousKey;
                    }
                    else
                    {
                        evidence.Unanswered(key, answer);
                    }
                }
            }

            // Circuit breaker: when more transactions are lost than an ordinary reorg explains,
            // none of their settled payments is marked. They go on hold, and with them the ones
            // that have not had all their checks yet: if some come back, the rest stays on hold.
            // A transaction counts once. How many invoices it pays is up to the payer.
            if (due.Count > 0)
            {
                var firstMiss = evidence.LatestFirstMissOf(dueKeys);
                var missing = due.ToList();
                var lost = due.Select(p => p.Details.TransactionId).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var unknown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (ctx, invoice, payment, key) in work)
                {
                    var details = ctx.Handler.ParsePaymentDetails(payment.Details);
                    if (details == null || dueKeys.Contains(key))
                    {
                        continue;
                    }
                    // One that the wallet does not count is not looked up any more, and the store
                    // knows about it. It neither is lost nor could be, and it has a limit of its
                    // own (see TellAboutRefusedPayments).
                    var unmatched = payment.Status == PaymentStatus.Settled && details.NotCounted is null && !IsHoldPastWindow(payment, details, now)
                                    && !(matchedByCrypto.TryGetValue(ctx.CryptoCode, out var matched)
                                         && matched.Contains(DropDetectionKey(details.TransactionId, details.PaymentId, details.AssetId)));
                    if (unmatched && details.MissingPollCount > 0)
                    {
                        missing.Add((ctx, invoice, payment, details));
                        lost.Add(details.TransactionId);
                    }
                    else if (WentMissingRecently(details, now))
                    {
                        lost.Add(details.TransactionId);
                    }
                    else if (unmatched && !evidence.IsAccountedForSince(key, firstMiss))
                    {
                        unknown.Add(details.TransactionId);
                    }
                }
                unknown.ExceptWith(lost);

                var ready = due.Where(p => p.Details.HeldAt is null).ToList();
                if (lost.Count > LossLimit)
                {
                    var added = missing.Where(p => p.Details.HeldAt is null).ToList();
                    if (added.Count > 0)
                    {
                        _logger.LogCritical(
                            "Zano reconciliation: {Count} settled payments look lost and are now on hold, because more than {Limit} transactions went missing within {Minutes} minutes. They stay settled. Check that the daemon at BTCPAY_ZANO_DAEMON_URI and the wallet at BTCPAY_ZANO_WALLET_DAEMON_URI are healthy and on the same chain. The stores were not notified. If the loss is real, tell them:{Payments}",
                            added.Count, LossLimit, (int)LossWindow.TotalMinutes,
                            string.Concat(added.Select(p => FormattableString.Invariant(
                                $"\n  invoice {p.Invoice.Id}, store {p.Invoice.StoreId}, {p.Payment.Value} {p.Payment.Currency}, tx {p.Details.TransactionId}"))));
                    }
                    foreach (var (ctx, invoice, payment, details) in added)
                    {
                        details.HeldAt = now.ToUnixTimeSeconds();
                        RefreshReconciliationActive(details, payment.Status, payment.ReceivedTime, now);
                        payment.Details = JToken.FromObject(details, ctx.Handler.Serializer);
                        updated.Add((payment, invoice));
                    }
                }
                else if (!allPaymentsLoaded || lost.Count + unknown.Count > LossLimit)
                {
                    // Not a hold: the next passes answer it one way or the other. Payments that
                    // this pass did not load could be missing too, and that does not last: all
                    // assets of a wallet share its endpoints and database.
                    if (ready.Count > 0 && ShouldLogCritical($"unaccount-wait:{walletKey}", now))
                    {
                        _logger.LogWarning(
                            "Zano reconciliation: {Count} settled payments look lost. They are not changed until the wallet's other settled payments have been checked again",
                            ready.Count);
                    }
                }
                else
                {
                    foreach (var (ctx, invoice, payment, details) in ready)
                    {
                        payment.Status = PaymentStatus.Unaccounted;
                        details.UnaccountedAt = now.ToUnixTimeSeconds();
                        details.LossEpisode++;
                        // ConfirmationCount/BlockHeight are deliberately kept: they preserve
                        // the last known chain position for the merchant's review. The wallet's
                        // word is not: it was about that block, and the payment can only come
                        // back in another one.
                        details.WalletHeight = null;
                        QueueAlertLogged(invoice, details, ZanoPaymentReconciliationNotification.Kind.PaymentLost, payment.Status, now);
                        _logger.LogCritical(
                            "Zano reconciliation: settled payment lost its transaction (absent from daemon chain+pool and from wallet after {Threshold} checks) and is marked Unaccounted; invoice={InvoiceId} status={InvoiceStatus}. {AfterLoss}. Merchant alert queued (episode L{Episode}). pid={Pid} tx={Tx}",
                            DropDetectionThreshold, invoice.Id, invoice.Status, ZanoPaymentReconciliationNotification.AfterLoss(invoice.Status.ToString()),
                            details.LossEpisode, details.PaymentId, details.TransactionId);
                        RefreshReconciliationActive(details, payment.Status, payment.ReceivedTime, now);
                        payment.Details = JToken.FromObject(details, ctx.Handler.Serializer);
                        updated.Add((payment, invoice));
                    }
                    stats.Unaccounted += ready.Count;
                }
                stats.Held += missing.Count(p => p.Details.HeldAt.HasValue);
            }

            TellAboutRefusedPayments(wallet, perCrypto, allPaymentsLoaded, unsaved, updated, stats, now);

            // Resume point: the row AFTER the last one attempted (attempted = a probe was
            // issued, whatever it returned). Rows never reached this pass are next.
            if (lastAttemptedKey != null)
            {
                _reconcileCursor[walletKey] = lastAttemptedKey;
            }

            if (updated.Count > 0)
            {
                await UpdatePaymentsAsync(updated.Select(t => t.Payment).Distinct().ToList());
                foreach (var group in updated.GroupBy(e => e.Invoice))
                {
                    _eventAggregator.Publish(new InvoiceNeedUpdateEvent(group.Key.Id));
                }
            }

            // Post-commit alert delivery: every pending alert recorded in a payment row
            // — by this pass or any earlier one — is sent now, in order, and removed in
            // a follow-up write only once the notification store accepted it.
            foreach (var ctx in perCrypto)
            {
                await DeliverPendingAlertsAsync(ctx, unsaved, cancellationToken);
            }
            await AlertHeldPaymentsAsync(work.Select(r => (r.Ctx, r.Invoice, r.Payment)), now);
        }

        private static string WorkKey(string cryptoCode, string invoiceId, string paymentId)
            => $"{cryptoCode}\u001f{invoiceId}\u001f{paymentId}";

        // Index of the first key strictly after lastAttemptedKey in a sorted key list;
        // 0 when there is no resume point or it sorts past the end (wrap).
        public static int NextWorkIndex(IReadOnlyList<string> sortedKeys, string lastAttemptedKey)
        {
            if (sortedKeys.Count == 0 || string.IsNullOrEmpty(lastAttemptedKey))
            {
                return 0;
            }
            for (var i = 0; i < sortedKeys.Count; i++)
            {
                if (string.CompareOrdinal(sortedKeys[i], lastAttemptedKey) > 0)
                {
                    return i;
                }
            }
            return 0;
        }

        // Append an immutable alert record capturing the transition as it happened.
        // The outbox is bounded; if a merchant's notification store is down for so long
        // that the bound is hit, the OLDEST records are evicted — the most recent
        // transitions are the ones that describe the row's current state — and RETURNED
        // so the caller, which knows the invoice and payment identity, can log every
        // one of them at error level. Eviction is data loss on the merchant's only
        // reconciliation-alert channel and must never happen silently.
        private const int MaxPendingAlerts = 32;
        public static List<ZanoPendingAlert> QueueAlert(ZanoPaymentData details, ZanoPaymentReconciliationNotification.Kind kind, PaymentStatus status, DateTimeOffset now)
        {
            details.PendingAlerts ??= [];
            details.PendingAlerts.Add(new ZanoPendingAlert
            {
                Kind = kind.ToString(),
                Episode = kind switch
                {
                    ZanoPaymentReconciliationNotification.Kind.ConfirmationsRegressed => $"G{details.RegressionEpisode}",
                    ZanoPaymentReconciliationNotification.Kind.NotCounted or ZanoPaymentReconciliationNotification.Kind.CountedLater => $"N{details.NotCounted?.At}",
                    _ => $"L{details.LossEpisode}"
                },
                BlockHeight = details.BlockHeight,
                Confirmations = details.ConfirmationCount,
                Status = status.ToString(),
                QueuedAt = now.ToUnixTimeSeconds(),
                NotCounted = kind == ZanoPaymentReconciliationNotification.Kind.NotCounted ? details.NotCounted : null
            });
            var evicted = new List<ZanoPendingAlert>();
            while (details.PendingAlerts.Count > MaxPendingAlerts)
            {
                evicted.Add(details.PendingAlerts[0]);
                details.PendingAlerts.RemoveAt(0);
            }
            return evicted;
        }

        // Queue an alert on a payment and log every record the bounded outbox had to
        // evict to make room, with enough identity to reconstruct what was lost.
        private void QueueAlertLogged(
            InvoiceEntity invoice,
            ZanoPaymentData details,
            ZanoPaymentReconciliationNotification.Kind kind,
            PaymentStatus status,
            DateTimeOffset now)
        {
            foreach (var dropped in QueueAlert(details, kind, status, now))
            {
                _logger.LogError(
                    "Zano reconciliation: alert outbox for invoice {InvoiceId} pid={Pid} tx={Tx} exceeded {Max} undelivered records; EVICTED undelivered alert kind={Kind} episode={Episode} status={Status} h={Height} conf={Confirmations} queuedAt={QueuedAt}. The notification store has been rejecting alerts for a long time — check BTCPay notifications/DB health.",
                    invoice.Id, details.PaymentId, details.TransactionId, MaxPendingAlerts,
                    dropped.Kind, dropped.Episode, dropped.Status, dropped.BlockHeight, dropped.Confirmations,
                    DateTimeOffset.FromUnixTimeSeconds(dropped.QueuedAt));
            }
        }

        // Keep the durable selection marker in step with the row's actual obligations.
        public static void RefreshReconciliationActive(ZanoPaymentData details, PaymentStatus status, DateTimeOffset created, DateTimeOffset now)
            => details.ReconciliationActive = NeedsReconciliation(status, details, created, now);

        // Delivers alerts recorded in payment rows, in order, and removes each once
        // persisted by BTCPay's notification store. Runs after the state write, so an
        // alert never exists without its state; a crash between the two just leaves the
        // record in place and this method sends it on the next pass under the same
        // episode identifier. Payments in unsaved wait for the next pass, which may find them
        // in their old state and record the same alert again. Delivery for a payment stops at
        // the first failure so ordering (loss before its restore) is preserved.
        private async Task DeliverPendingAlertsAsync(CryptoScanContext ctx, HashSet<string> unsaved, CancellationToken cancellationToken)
        {
            var now = UtcNow;
            var cleared = new List<PaymentEntity>();
            var delivered = new List<string>();
            foreach (var invoiceCtx in ctx.ExpandedInvoices)
            {
                foreach (var payment in invoiceCtx.ExistingPayments)
                {
                    var details = ctx.Handler.ParsePaymentDetails(payment.Details);
                    if (details == null || !details.HasPendingAlert || unsaved.Contains(WorkKey(ctx.CryptoCode, invoiceCtx.Invoice.Id, payment.Id)))
                    {
                        continue;
                    }
                    var changed = false;
                    while (details.PendingAlerts.Count > 0)
                    {
                        var alert = BuildNotification(invoiceCtx.Invoice, payment, details, details.PendingAlerts[0]);
                        if (!_deliveredAlerts.ContainsKey(alert.Identifier))
                        {
                            if (!await SendReconciliationNotificationAsync(alert))
                            {
                                break;
                            }
                            if (alert.EventKind == ZanoPaymentReconciliationNotification.Kind.NotCounted)
                            {
                                await AddInvoiceWarningAsync(alert);
                            }
                        }
                        _deliveredAlerts[alert.Identifier] = true;
                        delivered.Add(alert.Identifier);
                        details.PendingAlerts.RemoveAt(0);
                        changed = true;
                    }
                    if (changed)
                    {
                        RefreshReconciliationActive(details, payment.Status, payment.ReceivedTime, now);
                        payment.Details = JToken.FromObject(details, ctx.Handler.Serializer);
                        cleared.Add(payment);
                    }
                }
            }
            if (cleared.Count > 0)
            {
                try
                {
                    await UpdatePaymentsAsync(cleared);
                    foreach (var identifier in delivered)
                    {
                        _deliveredAlerts.TryRemove(identifier, out _);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // The alerts ARE delivered, and _deliveredAlerts keeps the next pass from
                    // sending them again. It only removes the records.
                    _logger.LogWarning(ex, "Zano reconciliation: could not clear delivered alert records; will retry");
                }
            }
        }

        // Alerts that were delivered and still have their record. In memory only: when the
        // server stops before the record is gone, the alert is sent once more.
        private readonly ConcurrentDictionary<string, bool> _deliveredAlerts = new(StringComparer.Ordinal);

        // Five missed polls (~75s at the default 15s poll interval) before we
        // consider a Settled invoice's tx as truly dropped from the wallet.
        private const int DropDetectionThreshold = 5;

        // A settled invoice is terminal in BTCPay and drops out of
        // GetMonitoredInvoices. Keep recently settled Zano payments in the
        // reconciliation set long enough to catch ordinary chain reorganizations,
        // without polling the complete invoice history forever.
        //
        // Anchored on the payment's FIRST settlement time (ZanoPaymentData.SettledAt),
        // i.e. the earliest moment a merchant could have shipped, so protection is
        // measured from settlement rather than from first detection. Rows written
        // before SettledAt existed fall back to the row's Created time.
        private static readonly TimeSpan SettledReconciliationWindow = TimeSpan.FromHours(48);

        // After a payment goes Unaccounted it stays eligible for daemon recovery for
        // this long (measured from UnaccountedAt), independent of the settlement window.
        private static readonly TimeSpan UnaccountedRecoveryWindow = TimeSpan.FromDays(7);

        // The Created look-back is a cheap first admission path; it is NOT the only
        // one (see SelectReconciliationInvoiceIds): non-Settled rows and rows carrying
        // the durable ReconciliationActive marker are admitted regardless of age, so
        // no durable state is ever cut off by this bound. It exists to keep the
        // per-refresh blob scan small and to admit rows written before the marker.
        private static readonly TimeSpan ReconciliationLookback = TimeSpan.FromDays(30);

        // JSONB containment predicate for rows carrying the durable selection marker.
        // ZanoPaymentData is serialized camelCase under PaymentBlob.details, and
        // false/default values are omitted, so this matches exactly the active rows.
        private const string ReconciliationActiveJson = "{\"details\":{\"reconciliationActive\":true}}";

        // The eligible-invoice set is recomputed at most this often per payment method:
        // the look-back query returns every settled payment's blob and does not need
        // 15-second freshness. Payments already selected stay selected between refreshes
        // (their in-flight state lives in the blob and re-qualifies them at the next
        // refresh), and a fresh settlement enters within one refresh interval.
        private static readonly TimeSpan ReconciliationSelectionTtl = TimeSpan.FromSeconds(60);
        private readonly ConcurrentDictionary<string, (DateTimeOffset At, string[] InvoiceIds)> _reconciliationSelection = new(StringComparer.OrdinalIgnoreCase);

        // Wall-clock cap on reconciliation probing per wallet-group pass while the
        // wallet-scan lock is held, enforced by a linked cancellation token that cancels
        // in-flight RPCs at the deadline. Whatever is not reached is retried next pass
        // starting from where this one stopped (see _reconcileCursor); nothing is decided
        // from a skipped or cancelled probe.
        private static readonly TimeSpan ProbeBudgetPerPass = TimeSpan.FromSeconds(20);

        internal virtual CancellationTokenSource StartBudget(TimeSpan time, CancellationToken cancellationToken)
        {
            var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(time);
            return budget;
        }

        // Per wallet group: stable key of the last row a probe was issued for. Next
        // pass resumes right after it. In-memory only: it decides ORDER of work, never
        // state, so losing it on restart is fine.
        private readonly ConcurrentDictionary<string, string> _reconcileCursor = new(StringComparer.Ordinal);

        private const int TxNotFoundRpcErrorCode = -14;

        // Positive get_tx_details results are cached briefly: a settled payment that
        // has aged past the wallet scan's page cap would otherwise be re-verified
        // against the daemon on every poll for the whole reconciliation window. A
        // cached hit delays detection of a genuine drop by at most the TTL plus the
        // threshold polls — except in the window tail, where the cache is bypassed
        // (see IsInReconciliationTail), and while another payment of the wallet is missing,
        // where a cached answer must be newer than that (see ZanoLossEvidence).
        private static readonly TimeSpan DaemonHitCacheTtl = TimeSpan.FromMinutes(5);
        private const int DaemonHitCacheMaxEntries = 512;
        private readonly ConcurrentDictionary<string, (DateTimeOffset At, long Answer)> _daemonHitCache = new(StringComparer.OrdinalIgnoreCase);

        // Orders the answers of daemon and wallet without relying on the clock.
        private long _answers;
        private long NextAnswer() => Interlocked.Increment(ref _answers);
        private readonly ConcurrentDictionary<string, ZanoLossEvidence> _lossEvidence = new(StringComparer.Ordinal);

        // Approximate poll cadence, used only to size the cache-bypass tail.
        private static readonly TimeSpan ApproxPollInterval = TimeSpan.FromSeconds(15);

        private void CacheDaemonHit(string transactionId)
        {
            if (_daemonHitCache.Count >= DaemonHitCacheMaxEntries)
            {
                var now = UtcNow;
                foreach (var stale in _daemonHitCache.Where(kv => now - kv.Value.At >= DaemonHitCacheTtl).Select(kv => kv.Key).ToList())
                {
                    _daemonHitCache.TryRemove(stale, out _);
                }
            }
            _daemonHitCache[transactionId] = (UtcNow, NextAnswer());
        }

        internal virtual void ForgetSelection(ZanoWalletGroup walletGroup)
        {
            foreach (var code in walletGroup.CryptoCodes)
            {
                _reconciliationSelection.TryRemove(PaymentTypes.CHAIN.GetPaymentMethodId(code).ToString(), out _);
            }
        }

        // Core's list of monitored invoices and the closed invoices that still need
        // reconciliation. A closed invoice always comes with ALL its payments: core lists it
        // because one of them waits for confirmations, and with that one only.
        internal virtual async Task<InvoiceEntity[]> GetReconciliationInvoices(
            PaymentMethodId paymentMethodId,
            CancellationToken cancellationToken)
        {
            var monitored = await _invoiceRepository.GetMonitoredInvoices(paymentMethodId, cancellationToken);
            var now = UtcNow;
            string paymentMethod = paymentMethodId.ToString();

            string[] eligibleIds;
            if (_reconciliationSelection.TryGetValue(paymentMethod, out var cached)
                && now - cached.At < ReconciliationSelectionTtl)
            {
                eligibleIds = cached.InvoiceIds;
            }
            else
            {
                eligibleIds = await SelectReconciliationInvoiceIds(paymentMethodId, now, cancellationToken);
                _reconciliationSelection[paymentMethod] = (now, eligibleIds);
            }

            var closedIds = monitored.Where(invoice => invoice.Status is not (InvoiceStatus.New or InvoiceStatus.Processing))
                .Select(invoice => invoice.Id).Union(eligibleIds, StringComparer.OrdinalIgnoreCase).ToArray();
            if (closedIds.Length == 0)
            {
                return monitored;
            }

            InvoiceEntity[] closed;
            try
            {
                closed = await LoadInvoicesAsync(closedIds, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Zano reconciliation: loading closed invoices failed; continuing with monitored invoices only for {PaymentMethod}",
                    paymentMethod);
                _incompleteScans[paymentMethod] = true;
                return monitored;
            }

            // An empty selection may be one that failed.
            if (eligibleIds.Length > 0)
            {
                _incompleteScans[paymentMethod] = false;
            }
            return closed
                .Concat(monitored)
                .GroupBy(invoice => invoice.Id, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .ToArray();
        }

        // Which closed invoices still need reconciliation. Settled ones, and Expired or
        // Invalid ones: a late payment can be lost like any other. Decided per PAYMENT from
        // durable state in the payment row (status column + blob) — never from
        // in-process memory — so a restart, a healthy sibling payment, or an idle hour
        // cannot strand a payment mid-sequence.
        internal async Task<string[]> SelectReconciliationInvoiceIds(
            PaymentMethodId paymentMethodId,
            DateTimeOffset now,
            CancellationToken cancellationToken)
        {
            string paymentMethod = paymentMethodId.ToString();
            string settled = InvoiceStatus.Settled.ToString();
            string expired = InvoiceStatus.Expired.ToString();
            string invalid = InvoiceStatus.Invalid.ToString();
            var handler = (ZanoPaymentMethodHandler)_handlers[paymentMethodId];
            var lookbackCutoff = now.Subtract(ReconciliationLookback);
            try
            {
                using var db = _invoiceRepository.DbContextFactory.CreateContext();
                // Settled rows are bounded by Created (see ReconciliationLookback);
                // rows that are NOT Settled (Unaccounted awaiting recovery or carrying an
                // undelivered alert; Processing after a confirmation regression) are
                // included regardless of age — they are rare and their reconciliation
                // state must never be cut off by a time bound.
                // Three ways in, all cheap server-side:
                //  - recent rows by Created (covers rows written before the durable
                //    marker existed and every fresh settlement);
                //  - rows that are NOT Settled (Unaccounted awaiting recovery, Processing
                //    after a regression) regardless of age;
                //  - rows carrying the durable ReconciliationActive marker (JSONB
                //    containment) regardless of age — a fresh SettledAt on a long-
                //    Processing payment, an in-flight miss sequence, an undelivered
                //    alert. No time bound can cut those off.
                var rows = await db.Payments
                    .Where(p => p.PaymentMethodId == paymentMethod
                                && (p.InvoiceData.Status == settled || p.InvoiceData.Status == expired || p.InvoiceData.Status == invalid)
                                && ((p.Created.HasValue && p.Created.Value >= lookbackCutoff)
                                    || p.Status == PaymentStatus.Unaccounted
                                    || p.Status == PaymentStatus.Processing))
                    .Select(p => new { p.InvoiceDataId, p.Created, p.Status, p.Blob2 })
                    .ToArrayAsync(cancellationToken);

                // Marker admission via JSONB containment. Raw SQL rather than
                // EF.Functions.JsonContains: BTCPay maps Blob2 with store type "JSONB"
                // (upper case) and Npgsql's translation only accepts "jsonb", so the
                // LINQ form throws at runtime. Rows matched here are eligible by
                // definition (the marker IS "needs reconciliation"); a stale marker is
                // cleared with a write by the reconcile pass.
                var markerIds = await db.Database
                    .SqlQuery<string>($"""
                        SELECT p."InvoiceDataId" AS "Value"
                        FROM "Payments" p
                        JOIN "Invoices" i ON i."Id" = p."InvoiceDataId"
                        WHERE p."PaymentMethodId" = {paymentMethod}
                          AND i."Status" IN ({settled}, {expired}, {invalid})
                          AND p."Blob2" @> CAST({ReconciliationActiveJson} AS jsonb)
                        """)
                    .ToListAsync(cancellationToken);

                var eligible = new HashSet<string>(markerIds, StringComparer.OrdinalIgnoreCase);
                foreach (var row in rows)
                {
                    ZanoPaymentData details = null;
                    try
                    {
                        var token = row.Blob2 is null ? null : JObject.Parse(row.Blob2)["details"];
                        details = token?.ToObject<ZanoPaymentData>(handler.Serializer);
                    }
                    catch (Exception)
                    {
                        // Unparseable blob: fall back to the Created anchor below.
                    }
                    if (NeedsReconciliation(row.Status, details, row.Created ?? now, now))
                    {
                        eligible.Add(row.InvoiceDataId);
                    }
                }
                _incompleteScans[paymentMethod] = false;
                return eligible.ToArray();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // This side-query reaches into core's EF model. If a core schema or
                // mapping change ever breaks it, degrade to monitored-only scanning
                // instead of killing ALL Zano payment detection for the network.
                _logger.LogError(ex,
                    "Zano reconciliation query failed; continuing with monitored invoices only for {PaymentMethod}",
                    paymentMethod);
                _incompleteScans[paymentMethod] = true;
                return Array.Empty<string>();
            }
        }

        // Payment methods whose closed invoices could not be read the last time. Their
        // payments may be missing without this pass knowing.
        private readonly ConcurrentDictionary<string, bool> _incompleteScans = new(StringComparer.OrdinalIgnoreCase);

        internal virtual bool IsScanIncomplete(string cryptoCode)
            => _incompleteScans.GetValueOrDefault(PaymentTypes.CHAIN.GetPaymentMethodId(cryptoCode).ToString());

        // Per-payment eligibility, from durable state only:
        //  - any merchant alert still undelivered (regardless of status or age), or
        //  - inside the settlement window (SettledAt, or Created for old rows), or
        //  - counting toward the loss limit, or the next hold alert waits because of it, or
        //  - an in-flight sub-threshold miss sequence (never abandoned at the boundary), or
        //  - settled without a block (see WaitsForItsBlock), for up to a week, or
        //  - the store was told that the wallet does not count it (see IsEarlyForToldPayments), or
        //  - Unaccounted and inside the recovery window.
        // A hold is not a sequence in flight: it ends with the settlement window, once the
        // server admins were told about it.
        public static bool NeedsReconciliation(PaymentStatus? status, ZanoPaymentData details, DateTimeOffset created, DateTimeOffset now)
        {
            if (details?.HasPendingAlert == true || details?.HasPendingHoldAlert == true)
            {
                return true;
            }
            if (IsWithinReconciliationWindow(details?.SettledAt, created, now))
            {
                return true;
            }
            if (details == null)
            {
                return false;
            }
            if (WentMissingRecently(details, now) || WasRefusedRecently(details, now) || WasAlertedRecently(details, now)
                || (details.MissingPollCount > 0 && status == PaymentStatus.Settled && details.HeldAt is null))
            {
                return true;
            }
            // The wallet can still say that it counts the payment, or it was accepted without
            // confirmations and waits for its block.
            if (details.NotCounted != null
                || (status == PaymentStatus.Settled && WaitsForItsBlock(details) && details.HeldAt is null && now - created <= UnaccountedRecoveryWindow))
            {
                return true;
            }
            if (status == PaymentStatus.Unaccounted
                && details.UnaccountedAt.HasValue
                && now - DateTimeOffset.FromUnixTimeSeconds(details.UnaccountedAt.Value) <= UnaccountedRecoveryWindow)
            {
                return true;
            }
            return false;
        }

        // Window anchor: first settlement time when known, else the row's creation.
        public static bool IsWithinReconciliationWindow(long? settledAtUnix, DateTimeOffset created, DateTimeOffset now)
        {
            var anchor = settledAtUnix.HasValue
                ? DateTimeOffset.FromUnixTimeSeconds(settledAtUnix.Value)
                : created;
            return now - anchor <= SettledReconciliationWindow;
        }

        // Such a payment stays settled and is not looked up any more, even while its invoice
        // is still scanned.
        private static bool IsHoldPastWindow(PaymentEntity payment, ZanoPaymentData details, DateTimeOffset now)
            => details.HeldAt.HasValue && !IsWithinReconciliationWindow(details.SettledAt, payment.ReceivedTime, now);

        // The last (cache TTL + threshold polls) of the window: cached daemon positives
        // are not trusted here, so a drop can still accumulate enough conclusive misses
        // before eligibility ends. Also true once the window has already passed (rows
        // kept eligible by an in-flight sequence) — nothing to protect by caching there.
        public static bool IsInReconciliationTail(ZanoPaymentData details, DateTimeOffset created, DateTimeOffset now)
        {
            var anchor = details.SettledAt.HasValue
                ? DateTimeOffset.FromUnixTimeSeconds(details.SettledAt.Value)
                : created;
            var windowEnd = anchor + SettledReconciliationWindow;
            var tail = DaemonHitCacheTtl + (ApproxPollInterval * DropDetectionThreshold);
            return windowEnd - now <= tail;
        }

        // Target: the number of confirmations that was asked for.
        internal readonly record struct DaemonProbeResult(
            bool? Exists, long? KeeperBlock, ZanoConfirmations? Counted = null, long Answer = 0, long Target = 0)
        {
            public long? ConfirmationsFor(Func<long, long> target) => KeeperBlock is { } block ? Counted?.For(target(block)) : null;
        }

        // What the daemon said in one pass. One transaction can pay about 30 invoices, and one
        // block can have many payments. Each is asked for once, however many payments need it.
        internal sealed class DaemonAnswers
        {
            public Dictionary<string, DaemonProbeResult> Transactions { get; } = new(StringComparer.OrdinalIgnoreCase);
            public Dictionary<long, HashSet<string>> Blocks { get; } = [];

            // The newest block of the wallet, 0 when it did not say. Null before the question.
            public long? WalletHeight { get; set; }
        }

        // Payments to invoices that are no longer scanned: expired, invalid, settled or
        // archived, however old. Core's Bitcoin listener looks every output up by address,
        // whatever the invoice's status or age (NBXplorerListener, GetInvoiceFromAddress);
        // this does the same for wallet transfers no scanned invoice matched.
        //
        // The payment ID leads to the integrated address, and the address to the invoice
        // through core's AddressInvoices table (primary key). A receipt that is recorded,
        // unknown or in another asset is remembered in ZanoUnmatchedReceipts and not looked
        // up again. One that belongs to an invoice joins this pass and is then handled like
        // any other: the daemon has to prove its placement before it is recorded.
        private const int MaxReceiptLookupsPerPass = 100;

        // The invoices found compete with open ones for the daemon time of the pass.
        internal const int MaxLateInvoicesPerPass = 10;
        private static readonly TimeSpan ReceiptAddressBudget = TimeSpan.FromSeconds(5);
        private const int WrongPaymentIdRpcErrorCode = -5;
        private readonly ConcurrentDictionary<string, ZanoUnmatchedReceipts> _unmatchedReceipts = new(StringComparer.Ordinal);

        private async Task AddInvoicesOfUnmatchedReceiptsAsync(
            ZanoWalletGroup walletGroup,
            IReadOnlyCollection<string> available,
            string walletClientCryptoCode,
            List<CryptoScanContext> perCrypto,
            (List<ZanoTransfer> Transfers, bool Complete, bool Failed) history,
            bool newOnly,
            ZanoUnmatchedReceipts unmatched,
            CancellationToken cancellationToken)
        {
            var unfinished = true;
            try
            {
                if (!newOnly && !history.Failed)
                {
                    unmatched.Prune(history.Transfers);
                }
                var matched = perCrypto.SelectMany(ctx => ctx.PaymentIds).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var pending = unmatched.Pending(history.Transfers, matched);
                if (pending.Count > 0)
                {
                    var recorded = await FindRecordedPaymentsAsync(pending.Select(r => r.Id).ToArray(), cancellationToken);
                    foreach (var id in recorded)
                    {
                        unmatched.Done(id);
                    }
                    pending.RemoveAll(r => recorded.Contains(r.Id));
                }
                // Receipts that join this pass still count as unfinished. The next pass finds
                // them recorded, or tries again.
                unfinished = history.Failed || pending.Count > 0;
                if (pending.Count == 0)
                {
                    return;
                }

                var addresses = await GetReceiptAddressesAsync(
                    pending.Take(MaxReceiptLookupsPerPass).ToList(), walletClientCryptoCode, unmatched, cancellationToken);
                if (addresses.Count == 0)
                {
                    return;
                }
                var invoices = (await FindInvoicesByAddressAsync(addresses.Select(a => a.Address).Distinct().ToArray(), cancellationToken))
                    .ToLookup(row => row.Address, StringComparer.Ordinal);

                var joining = new List<(string CryptoCode, string InvoiceId, ZanoReceipt Receipt)>();
                foreach (var (receipt, address) in addresses)
                {
                    var owners = invoices[address]
                        .Select(row => (row.InvoiceId, CryptoCode: walletGroup.CryptoCodes.FirstOrDefault(code =>
                            PaymentTypes.CHAIN.GetPaymentMethodId(code).ToString() == row.PaymentMethodId)))
                        .Where(owner => owner.CryptoCode != null)
                        .ToList();
                    if (owners.Count == 0)
                    {
                        // Not an invoice address of this wallet's assets.
                        unmatched.Done(receipt.Id);
                    }
                    var usable = owners.Where(owner => available.Contains(owner.CryptoCode)).ToList();
                    if (usable.Count == 0)
                    {
                        unmatched.Attempted(receipt);
                    }
                    joining.AddRange(usable.Select(owner => (owner.CryptoCode, owner.InvoiceId, receipt)));
                }

                var invoiceIds = joining.Select(j => j.InvoiceId).Distinct().Take(MaxLateInvoicesPerPass).ToHashSet(StringComparer.Ordinal);
                if (invoiceIds.Count == 0)
                {
                    return;
                }
                var loaded = await LoadInvoicesAsync(invoiceIds.ToArray(), cancellationToken);
                foreach (var group in joining.Where(j => invoiceIds.Contains(j.InvoiceId)).GroupBy(j => j.CryptoCode))
                {
                    JoinPass(perCrypto, group.Key, loaded, group.Select(j => (j.InvoiceId, j.Receipt)).ToList(), unmatched);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Never stop payment detection for open invoices because this lookup failed.
                unfinished = true;
                _logger.LogError(ex, "Zano: looking up invoices for unmatched wallet transfers failed; it is tried again on the next poll");
            }
            finally
            {
                unmatched.PassFinished(unfinished);
            }
        }

        private void JoinPass(
            List<CryptoScanContext> perCrypto,
            string cryptoCode,
            InvoiceEntity[] loaded,
            List<(string InvoiceId, ZanoReceipt Receipt)> receipts,
            ZanoUnmatchedReceipts unmatched)
        {
            var paymentMethodId = PaymentTypes.CHAIN.GetPaymentMethodId(cryptoCode);
            var paymentIds = receipts.ToLookup(r => r.InvoiceId, r => r.Receipt.PaymentId, StringComparer.Ordinal);
            var found = BuildExpandedInvoicesForCrypto(cryptoCode,
                loaded.Where(i => paymentIds.Contains(i.Id) && i.GetPaymentPrompt(paymentMethodId)?.Activated is true).ToArray(),
                paymentIds);
            foreach (var (invoiceId, receipt) in receipts)
            {
                unmatched.Attempted(receipt);
                var invoice = found.ExpandedInvoices.FirstOrDefault(e => e.Invoice.Id == invoiceId);
                if (invoice.Invoice != null && !receipt.AssetIds.Contains(invoice.AssetId, StringComparer.OrdinalIgnoreCase))
                {
                    // Paid in another asset: never credited, as on an open invoice.
                    unmatched.Done(receipt.Id);
                }
            }
            if (found.ExpandedInvoices.Count == 0)
            {
                return;
            }

            var ctx = perCrypto.FirstOrDefault(c => c.CryptoCode == cryptoCode);
            if (ctx is null)
            {
                perCrypto.Add(found);
                return;
            }
            foreach (var entry in found.ExpandedInvoices)
            {
                // An invoice can already be in the scan when the receipt used an address it
                // had earlier. One entry per invoice, or a payment would be handled twice.
                var scanned = ctx.ExpandedInvoices.FirstOrDefault(e => string.Equals(e.Invoice.Id, entry.Invoice.Id, StringComparison.OrdinalIgnoreCase));
                if (scanned.Invoice is null)
                {
                    ctx.ExpandedInvoices.Add(entry);
                }
                else
                {
                    scanned.AllPaymentIds.UnionWith(entry.AllPaymentIds);
                }
                ctx.PaymentIds.UnionWith(entry.AllPaymentIds);
            }
        }

        // The integrated address of each receipt. The wallet computes it from its own keys
        // and the payment ID, the same call that created the invoice's address. Ends early,
        // with the rest left for the next pass, when the wallet fails or is slow.
        private async Task<List<(ZanoReceipt Receipt, string Address)>> GetReceiptAddressesAsync(
            List<ZanoReceipt> receipts, string cryptoCode, ZanoUnmatchedReceipts unmatched, CancellationToken cancellationToken)
        {
            var result = new List<(ZanoReceipt Receipt, string Address)>();
            var wallet = _zanoRpcProvider.WalletRpcClients[cryptoCode];
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(ReceiptAddressBudget);
            foreach (var receipt in receipts)
            {
                try
                {
                    var response = await wallet.SendCommandAsync<MakeIntegratedAddressRequest, MakeIntegratedAddressResponse>(
                        "make_integrated_address", new MakeIntegratedAddressRequest { PaymentId = receipt.PaymentId }, budget.Token);
                    if (string.IsNullOrWhiteSpace(response?.IntegratedAddress))
                    {
                        break;
                    }
                    result.Add((receipt, response.IntegratedAddress));
                }
                catch (JsonRpcClient.JsonRpcApiException ex) when (ex.Error?.Code == WrongPaymentIdRpcErrorCode)
                {
                    // The wallet cannot make an address with this ID, so no invoice has one.
                    unmatched.Done(receipt.Id);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        "Zano: the wallet did not return an address for an unmatched transfer ({ErrorType}); it is tried again on the next poll",
                        ex.GetType().Name);
                    break;
                }
            }
            return result;
        }

        // Which of these payments exist, by primary key.
        internal virtual async Task<HashSet<string>> FindRecordedPaymentsAsync(string[] paymentIds, CancellationToken cancellationToken)
        {
            using var db = _invoiceRepository.DbContextFactory.CreateContext();
            return (await db.Payments
                    .Where(p => paymentIds.Contains(p.Id))
                    .Select(p => p.Id)
                    .ToListAsync(cancellationToken))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        // Core's GetInvoiceFromAddress for many addresses in one query, by primary key.
        internal virtual async Task<List<(string Address, string PaymentMethodId, string InvoiceId)>> FindInvoicesByAddressAsync(
            string[] addresses, CancellationToken cancellationToken)
        {
            using var db = _invoiceRepository.DbContextFactory.CreateContext();
            return (await db.AddressInvoices
                    .Where(a => addresses.Contains(a.Address))
                    .Select(a => new { a.Address, a.PaymentMethodId, a.InvoiceDataId })
                    .ToListAsync(cancellationToken))
                .Select(a => (a.Address, a.PaymentMethodId, a.InvoiceDataId))
                .ToList();
        }

        internal virtual Task<InvoiceEntity[]> LoadInvoicesAsync(string[] invoiceIds, CancellationToken cancellationToken)
            => _invoiceRepository.GetInvoices(new InvoiceQuery { InvoiceId = invoiceIds, IncludeArchived = true }, cancellationToken);

        private static bool IsClosedUnsettled(InvoiceStatus status)
            => status is InvoiceStatus.Expired or InvoiceStatus.Invalid;

        // Chain anchor: the newest confirmed wallet transfer at least this deep below
        // the wallet's height, so an ordinary shallow reorg cannot fail the check.
        private const long ChainAnchorMinDepth = 10;
        private static readonly TimeSpan ChainAnchorProbeBudget = TimeSpan.FromSeconds(10);

        internal async Task<bool?> CheckDaemonFollowsWalletChainAsync(
            string walletKey,
            string cryptoCode,
            IReadOnlyCollection<ZanoTransfer> transfers,
            DaemonAnswers answers,
            ZanoReconciliationStats stats,
            CancellationToken probeToken,
            CancellationToken cancellationToken)
        {
            var walletHeight = _zanoRpcProvider.Summaries.TryGetValue(cryptoCode.ToUpperInvariant(), out var summary)
                ? summary.WalletHeight
                : 0;
            var anchor = SelectChainAnchor(transfers, walletHeight);
            if (anchor is null)
            {
                return null;
            }
            var probe = await ProbeDaemonAsync(cryptoCode, anchor.TxHash, null, answers, stats, probeToken, cancellationToken);
            var verdict = ClassifyChainAnchor(probe.Exists, probe.KeeperBlock, anchor.Height);
            if (verdict is false && ShouldLogCritical($"chain:{walletKey}", UtcNow))
            {
                _logger.LogCritical(
                    "Zano: the daemon at BTCPAY_ZANO_DAEMON_URI does not follow the wallet's chain: a wallet transaction confirmed at height {WalletTxHeight} is {DaemonPlacement} on the daemon. New payments are not confirmed and missing transactions are not counted as dropped until the daemon and the wallet use the same chain.",
                    anchor.Height, probe.Exists is false ? "not found" : $"at height {probe.KeeperBlock}");
            }
            return verdict;
        }

        public static ZanoTransfer SelectChainAnchor(IEnumerable<ZanoTransfer> transfers, long walletHeight)
        {
            var confirmed = transfers
                .Where(t => t is { Height: > 0 } && ZanoChainEvidence.SameHash(t.TxHash, t.TxHash))
                .ToList();
            if (confirmed.Count == 0)
            {
                return null;
            }
            var deep = confirmed.Where(t => walletHeight > 0 && t.Height <= walletHeight - ChainAnchorMinDepth).ToList();
            return deep.Count > 0
                ? deep.MaxBy(t => t.Height)
                : confirmed.MinBy(t => t.Height);
        }

        // true: the daemon has the anchor at the wallet's height. false: the daemon
        // answered -14 or placed it in another block. null: nothing provable (no
        // answer, pool only, or no placement).
        public static bool? ClassifyChainAnchor(bool? exists, long? keeperBlock, long walletTxHeight)
        {
            if (exists is false)
            {
                return false;
            }
            if (exists is true && keeperBlock is > 0)
            {
                return keeperBlock == walletTxHeight;
            }
            return null;
        }

        // Most transactions of a wallet that may go missing within LossWindow and still have
        // their settled payments marked Unaccounted. When more do, all payments that are missing
        // go on hold instead (blast-radius cap), because a faulty or wrong node is the usual cause.
        internal const int LossLimit = 3;

        // How long a payment counts toward the limit after it was marked, went on hold or came
        // back from it. It has to outlast the spread between payments that vanish together
        // (a cached daemon answer lives 5 minutes, then come 5 polls) and the reorganization
        // or node fault behind it.
        internal static readonly TimeSpan LossWindow = TimeSpan.FromHours(1);

        private static bool WentMissingRecently(ZanoPaymentData details, DateTimeOffset now)
            => now - DateTimeOffset.FromUnixTimeSeconds(new[] { details.UnaccountedAt, details.HeldAt, details.HoldEndedAt }.Max() ?? 0) < LossWindow;

        private static bool WasRefusedRecently(ZanoPaymentData details, DateTimeOffset now)
            => details.RefusedAt is { } at && now - DateTimeOffset.FromUnixTimeSeconds(at) < LossWindow;

        // The daemon or the wallet lists the payment again.
        private void EndHold(ZanoPaymentData details, InvoiceEntity invoice, DateTimeOffset now)
        {
            if (details.HeldAt is null)
            {
                return;
            }
            details.HeldAt = null;
            details.HoldEndedAt = now.ToUnixTimeSeconds();
            _logger.LogInformation("Zano reconciliation: the payment on hold on invoice {InvoiceId} was found again", invoice.Id);
        }

        // The server admins hear about payments on hold at once, and about payments added
        // later at most once per interval. Read from the payment rows, so a restart neither
        // repeats an alert nor forgets one.
        internal static readonly TimeSpan HoldAlertInterval = TimeSpan.FromHours(1);

        private static bool WasAlertedRecently(ZanoPaymentData details, DateTimeOffset now)
            => now - DateTimeOffset.FromUnixTimeSeconds(details.HoldAlertedAt ?? 0) < HoldAlertInterval;

        private async Task AlertHeldPaymentsAsync(
            IEnumerable<(CryptoScanContext Ctx, InvoiceEntity Invoice, PaymentEntity Payment)> payments, DateTimeOffset now)
        {
            var rows = payments.Select(p => (p.Ctx, p.Invoice, p.Payment, Details: p.Ctx.Handler.ParsePaymentDetails(p.Payment.Details)))
                .Where(r => r.Details != null).ToList();
            // Added ones first, in case the alert cannot list them all.
            var held = rows.Where(r => r.Details.HasPendingHoldAlert || (r.Details.HeldAt.HasValue && !IsHoldPastWindow(r.Payment, r.Details, now)))
                .OrderByDescending(r => r.Details.HasPendingHoldAlert).ToList();
            if (!held.Any(r => r.Details.HasPendingHoldAlert)
                || rows.Any(r => WasAlertedRecently(r.Details, now)))
            {
                return;
            }
            var invoiceIds = held.Select(r => r.Invoice.Id).Distinct().ToList();
            try
            {
                await SendNotificationAsync(new AdminScope(), new ZanoReconciliationHeldNotification
                {
                    PaymentCount = held.Count,
                    InvoiceCount = invoiceIds.Count,
                    InvoiceIds = invoiceIds.Take(ZanoReconciliationHeldNotification.MaxInvoiceIds).ToList()
                });
                foreach (var (ctx, _, payment, details) in held)
                {
                    details.HoldAlertedAt = now.ToUnixTimeSeconds();
                    RefreshReconciliationActive(details, payment.Status, payment.ReceivedTime, now);
                    payment.Details = JToken.FromObject(details, ctx.Handler.Serializer);
                }
                await UpdatePaymentsAsync(held.Select(r => r.Payment).ToList());
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Zano reconciliation: the alert about payments on hold failed; it is tried again on the next poll");
            }
        }

        private static readonly TimeSpan CriticalLogInterval = TimeSpan.FromMinutes(10);
        private readonly ConcurrentDictionary<string, DateTimeOffset> _criticalLoggedAt = new(StringComparer.Ordinal);

        // Rate-limit repeating critical conditions to one line per interval per key.
        private bool ShouldLogCritical(string key, DateTimeOffset now)
        {
            if (_criticalLoggedAt.TryGetValue(key, out var last) && now - last < CriticalLogInterval)
            {
                return false;
            }
            _criticalLoggedAt[key] = now;
            return true;
        }

        // probeToken = wallet-group reconciliation deadline (cancels in-flight RPCs);
        // cancellationToken = host shutdown. Deadline expiry is INCONCLUSIVE, shutdown
        // propagates. An answer cached from an earlier pass is used only when it is newer than
        // cachedAfter; null never uses one.
        private async Task<DaemonProbeResult> ProbeDaemonAsync(
            string cryptoCode,
            string transactionId,
            long? cachedAfter,
            DaemonAnswers answers,
            ZanoReconciliationStats stats,
            CancellationToken probeToken,
            CancellationToken cancellationToken,
            Func<long, long> confirmationTarget = null)
        {
            if (string.IsNullOrWhiteSpace(transactionId)
                || !_zanoRpcProvider.DaemonRpcClients.TryGetValue(cryptoCode, out var daemonRpcClient))
            {
                return new DaemonProbeResult(null, null, Answer: NextAnswer());
            }

            // The answer of this pass counts for every payment of the transaction. Only more
            // confirmations than were asked for have to be counted again.
            if (answers.Transactions.TryGetValue(transactionId, out var known)
                && (confirmationTarget == null || known.KeeperBlock is not > 0 || confirmationTarget(known.KeeperBlock.Value) <= known.Target))
            {
                return known;
            }

            if (cachedAfter is { } after
                && _daemonHitCache.TryGetValue(transactionId, out var hit)
                && hit.Answer > after
                && UtcNow - hit.At < DaemonHitCacheTtl)
            {
                // Cache only answers "exists"; placement is unknown from cache. The
                // recovery and confirmation-refresh paths pass no cachedAfter
                // because both require fresh chain placement.
                return new DaemonProbeResult(true, null, Answer: hit.Answer);
            }

            stats.Lookups++;
            var result = await LookUpTransactionAsync(
                daemonRpcClient, cryptoCode, transactionId, known.KeeperBlock, probeToken, cancellationToken, confirmationTarget);
            if (result.Exists is false)
            {
                stats.NotFound++;
            }
            else if (result.Exists is null || (confirmationTarget != null && result.ConfirmationsFor(confirmationTarget) is null))
            {
                stats.Inconclusive++;
            }
            result = result with { Answer = NextAnswer() };
            // When the time ran out there was no answer. Another step of the pass has its own time.
            if (!probeToken.IsCancellationRequested)
            {
                answers.Transactions[transactionId] = result;
            }
            return result;
        }

        private async Task<DaemonProbeResult> LookUpTransactionAsync(
            JsonRpcClient daemonRpcClient,
            string cryptoCode,
            string transactionId,
            long? placement,
            CancellationToken probeToken,
            CancellationToken cancellationToken,
            Func<long, long> confirmationTarget)
        {
            var checkingTransaction = placement is null;
            try
            {
                if (checkingTransaction)
                {
                    var response = await daemonRpcClient.SendCommandAsync<GetTxDetailsRequest, GetTxDetailsResponse>(
                        "get_tx_details",
                        new GetTxDetailsRequest { TxHash = transactionId },
                        probeToken);
                    checkingTransaction = false;
                    if (ClassifyTxDetailsResponse(response) is not true || !ZanoChainEvidence.SameHash(response.TxInfo.Id, transactionId))
                    {
                        _logger.LogWarning(
                            "Zano reconciliation: inconclusive get_tx_details reply for {Tx} via {CryptoCode} (status={Status}, hasTxInfo={HasTxInfo})",
                            transactionId, cryptoCode, response?.Status ?? "(null)", response?.TxInfo != null);
                        return new DaemonProbeResult(null, null);
                    }
                    CacheDaemonHit(transactionId);
                    placement = response.TxInfo.KeeperBlock;
                }

                if (placement is not > 0 || confirmationTarget == null)
                    return new DaemonProbeResult(true, placement, placement == -1 ? new ZanoConfirmations(0) : null);

                var target = confirmationTarget(placement.Value);
                var counted = await _chainEvidence.CountConfirmationsAsync(daemonRpcClient, transactionId, placement.Value, target, probeToken);
                return new DaemonProbeResult(true, placement, counted, Target: target);
            }
            catch (JsonRpcClient.JsonRpcApiException ex) when (checkingTransaction && ex.Error?.Code == TxNotFoundRpcErrorCode)
            {
                _daemonHitCache.TryRemove(transactionId, out _);
                return new DaemonProbeResult(false, null);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                // Debug only, like the candidate line: a slow daemon ends every pass here.
                // The counters report it without the hash.
                _logger.LogDebug(
                    "Zano reconciliation: probe budget exhausted before verifying {Tx} via {CryptoCode} daemon; deferred to next pass",
                    transactionId, cryptoCode);
                return new DaemonProbeResult(null, null);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Zano reconciliation could not verify transaction {Tx} via {CryptoCode} daemon",
                    transactionId, cryptoCode);
                return new DaemonProbeResult(null, null);
            }
        }

        // Targeted wallet-side presence check, independent of the paged history scan.
        // get_bulk_payments lists the tx_hash per payment id, which is all that is needed here.
        // true = wallet still has the tx; false = wallet has no such payment/tx;
        // null = could not determine.
        private async Task<bool?> WalletStillListsTransactionAsync(
            string cryptoCode,
            string paymentId,
            string transactionId,
            ZanoReconciliationStats stats,
            CancellationToken probeToken,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(paymentId)
                || string.IsNullOrWhiteSpace(transactionId)
                || !_zanoRpcProvider.WalletRpcClients.TryGetValue(cryptoCode, out var walletRpcClient))
            {
                return null;
            }
            stats.Lookups++;
            var listed = await LookUpWalletPaymentAsync(
                walletRpcClient, cryptoCode, paymentId, transactionId, probeToken, cancellationToken);
            if (listed is null)
            {
                stats.Inconclusive++;
            }
            return listed;
        }

        private async Task<bool?> LookUpWalletPaymentAsync(
            JsonRpcClient walletRpcClient,
            string cryptoCode,
            string paymentId,
            string transactionId,
            CancellationToken probeToken,
            CancellationToken cancellationToken)
        {
            try
            {
                var response = await walletRpcClient.SendCommandAsync<GetBulkPaymentsRequest, GetBulkPaymentsResponse>(
                    "get_bulk_payments",
                    new GetBulkPaymentsRequest
                    {
                        PaymentIds = [paymentId],
                        MinBlockHeight = 0,
                        AllowLockedTransactions = true
                    },
                    probeToken);
                return ClassifyBulkPaymentsResponse(response, transactionId);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                _logger.LogDebug(
                    "Zano reconciliation: probe budget exhausted before wallet lookup for pid={Pid} via {CryptoCode}; deferred to next pass",
                    paymentId, cryptoCode);
                return null;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Zano reconciliation could not query wallet for pid={Pid} via {CryptoCode}",
                    paymentId, cryptoCode);
                return null;
            }
        }

        // Tri-state for get_bulk_payments: a NULL result object (JSON-RPC result missing
        // or unparseable) is inconclusive. A result object WITHOUT a payments key is a
        // genuine empty answer — Zano's epee serializer omits empty containers
        // (keyvalue_serialization_overloads.h: `if(!container.size()) return true;`) —
        // so it is conclusive "not listed". Otherwise the tx hash must appear.
        public static bool? ClassifyBulkPaymentsResponse(GetBulkPaymentsResponse response, string transactionId)
        {
            if (response == null)
            {
                return null;
            }
            if (response.Payments == null)
            {
                return false;
            }
            return response.Payments.Any(p =>
                string.Equals(p.TxHash, transactionId, StringComparison.OrdinalIgnoreCase));
        }

        // Rewrite a recovered payment's chain placement from the daemon's answer.
        // keeper_block > 0: confirmed at that height → confirmations from the current
        // tip. keeper_block == -1 (or unknown): pool only → zero confirmations, so the
        // row can at most be Processing until the wallet sees it confirm.
        private static long ProofTarget(SpeedPolicy speedPolicy, long? threshold, long lockTime, long height) =>
            Math.Max(10, ConfirmationsRequired(new ZanoPaymentData
            {
                BlockHeight = height,
                LockTime = lockTime,
                InvoiceSettledConfirmationThreshold = threshold
            }, speedPolicy));

        private static void ApplyVerifiedPlacement(ZanoPaymentData details, long keeperBlock, long confirmations)
        {
            details.BlockHeight = Math.Max(0, keeperBlock);
            details.ConfirmationCount = confirmations;
        }

        // A notification is built from the immutable alert record — the placement and
        // status snapshot taken at the transition — never from the row's latest state.
        private static ZanoPaymentReconciliationNotification BuildNotification(
            InvoiceEntity invoice,
            PaymentEntity payment,
            ZanoPaymentData details,
            ZanoPendingAlert alert)
            => new()
            {
                StoreId = invoice.StoreId,
                InvoiceId = invoice.Id,
                TransactionId = details.TransactionId,
                Confirmations = alert.Confirmations,
                BlockHeight = alert.BlockHeight,
                RestoredStatus = alert.Status,
                InvoiceStatus = invoice.Status.ToString(),
                EventKind = Enum.TryParse<ZanoPaymentReconciliationNotification.Kind>(alert.Kind, out var k)
                    ? k
                    : ZanoPaymentReconciliationNotification.Kind.PaymentLost,
                Episode = alert.Episode,
                Amount = FormatAmount(payment.Value, payment.Currency),
                Counted = alert.NotCounted?.Counted is { } counted ? FormatAmount(counted, payment.Currency) : null,
                NotCountedReason = ZanoPaymentReconciliationNotification.ReasonOf(alert.NotCounted)
            };

        internal virtual Task SendNotificationAsync(INotificationScope scope, BaseNotification notification)
            => _notificationSender.SendNotification(scope, notification);

        internal virtual Task<PaymentEntity> AddPaymentAsync(PaymentData payment, string transactionId)
            => _paymentService.AddPayment(payment, [transactionId]);

        internal virtual Task UpdatePaymentsAsync(List<PaymentEntity> payments)
            => _paymentService.UpdatePayments(payments);

        // Returns whether the notification store accepted the notification. Never throws:
        // notification delivery must not break payment processing, but the outcome is
        // reported so the caller can record that a loss alert is still owed.
        private async Task<bool> SendReconciliationNotificationAsync(ZanoPaymentReconciliationNotification n)
        {
            try
            {
                await SendNotificationAsync(new StoreScope(n.StoreId), n);
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Zano reconciliation: failed to send {Kind} notification for invoice {InvoiceId}",
                    n.EventKind, n.InvoiceId);
                return false;
            }
        }

        // Only SETTLED payments are ever unaccounted by drop-detection. A Processing
        // (unconfirmed) payment absent from wallet and daemon is ordinary mempool churn
        // — the wallet rebroadcasts, or the invoice ages out via BTCPay's monitoring
        // expiry. Acting on it would revert a still-payable invoice to New and invite
        // the customer to pay a second time while the original tx can still confirm.
        public static bool ShouldUnaccountMissingPayment(PaymentStatus status, int missingPollCount)
            => missingPollCount >= DropDetectionThreshold
               && status is PaymentStatus.Settled;

        // Classification contract for get_tx_details replies: TRUE only for a
        // structurally valid OK response (status OK AND tx_info present). FALSE is
        // never returned from here — the only conclusive evidence of absence is the
        // daemon's explicit -14 not-found error, handled by the caller's exception
        // filter. A null/absent result, a non-OK status, or an OK reply without its
        // promised tx_info proves nothing: treating any of them as "gone" would let a
        // misbehaving proxy or RPC-layer change unaccount settled payments after
        // ~75s of degraded replies.
        public static bool? ClassifyTxDetailsResponse(GetTxDetailsResponse response)
            => string.Equals(response?.Status, "OK", StringComparison.OrdinalIgnoreCase)
               && response.TxInfo != null
                ? true
                : null;

        private static string DropDetectionKey(string txHash, string paymentId, string assetId) =>
            $"{txHash}#{paymentId}#{assetId}";

        // Called sequentially per candidate (see the caller), which saves what is added to
        // paymentsToUpdate. Alerts are recorded in the payment row and delivered after commit.
        internal async Task HandlePaymentData(string cryptoCode, decimal totalAmount, string paymentId,
            string txId, long confirmations, long blockHeight, long locktime, string assetId, InvoiceEntity invoice, ZanoWalletCheck wallet,
            List<(PaymentEntity Payment, InvoiceEntity invoice)> paymentsToUpdate, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var network = _networkProvider.GetNetwork(cryptoCode);
            var pmi = PaymentTypes.CHAIN.GetPaymentMethodId(network.CryptoCode);
            var handler = (ZanoPaymentMethodHandler)_handlers[pmi];
            var prompt = invoice.GetPaymentPrompt(pmi);
            var promptDetails = handler.ParsePaymentPromptDetails(prompt?.Details);
            if (promptDetails == null || prompt.Divisibility is < 0 or > 18 ||
                ZanoOnChainPaymentMethodDetails.ResolveAssetId(handler.Network, promptDetails.AssetId) is not { } quotedAsset ||
                !string.Equals(quotedAsset, assetId, StringComparison.OrdinalIgnoreCase))
                return;
            var details = new ZanoPaymentData()
            {
                PaymentId = paymentId,
                TransactionId = txId,
                ConfirmationCount = confirmations,
                BlockHeight = blockHeight,
                LockTime = locktime,
                InvoiceSettledConfirmationThreshold = promptDetails.InvoiceSettledConfirmationThreshold,
                AssetId = assetId ?? promptDetails.AssetId
            };
            var id = $"{txId}#{paymentId}";
            var alreadyExistingPayment = GetAllZanoPayments(invoice, cryptoCode)
                .SingleOrDefault(c => c.Id == id && c.PaymentMethodId == pmi);
            var oldDetails = alreadyExistingPayment is null ? null : handler.ParsePaymentDetails(alreadyExistingPayment.Details);
            details.WalletHeight = oldDetails?.WalletHeight;
            details.WalletFinal = oldDetails?.WalletFinal ?? false;
            details.NotCounted = oldDetails?.NotCounted;
            var amount = alreadyExistingPayment is null ? totalAmount : AtomicAmount(handler, invoice, alreadyExistingPayment);
            var answer = wallet.Ask(WorkKey(cryptoCode, invoice.Id, id), cryptoCode, invoice, alreadyExistingPayment, details, quotedAsset, amount, blockHeight);
            var status = MaySettle(details, invoice.SpeedPolicy, alreadyExistingPayment?.Status, answer) ? PaymentStatus.Settled : PaymentStatus.Processing;
            if (status == PaymentStatus.Settled)
            {
                details.SettledAt = UtcNow.ToUnixTimeSeconds();
                details.ReconciliationActive = true;
            }

            if (alreadyExistingPayment == null)
            {
                ApplyWalletAnswer(wallet, invoice, details, answer, status, UtcNow);
                var paymentData = new PaymentData()
                {
                    Status = status,
                    Amount = ZanoMoney.FromAtomic(totalAmount, prompt.Divisibility),
                    Created = UtcNow,
                    Id = id,
                    Currency = network.CryptoCode,
                    InvoiceDataId = invoice.Id,
                }.Set(invoice, handler, details);
                if (!string.Equals(paymentId, promptDetails.PaymentId, StringComparison.OrdinalIgnoreCase))
                {
                    // Core's Set helper copies the current prompt. Reconstruct a historical
                    // destination from its matched ID rather than trusting legacy row metadata.
                    MakeIntegratedAddressResponse address;
                    try
                    {
                        address = await _zanoRpcProvider.WalletRpcClients[cryptoCode]
                            .SendCommandAsync<MakeIntegratedAddressRequest, MakeIntegratedAddressResponse>(
                                "make_integrated_address", new MakeIntegratedAddressRequest { PaymentId = paymentId }, cancellationToken);
                        if (string.IsNullOrWhiteSpace(address?.IntegratedAddress))
                        {
                            throw new InvalidOperationException("Wallet returned no integrated address for the historical payment ID.");
                        }
                    }
                    catch (Exception ex)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        _logger.LogWarning("Deferring historical receipt {Tx} for invoice {InvoiceId}: destination lookup failed ({ErrorType})",
                            txId, invoice.Id, ex.GetType().Name);
                        return;
                    }
                    var blob = paymentData.GetBlob();
                    blob.Destination = address.IntegratedAddress;
                    paymentData.SetBlob(pmi, blob);
                }

                // Funds that actually arrived are recorded even on a settled invoice
                // (late first observation, overpayment, replacement send): the row is
                // idempotent by id, so this fires once per transaction, and BTCPay's
                // payment history / API / refund flow must reflect real receipts. The
                // invoice itself is terminal and does not change.
                if (invoice.Status == InvoiceStatus.Settled)
                {
                    _logger.LogInformation(
                        "Zano: recording late transfer {Tx} ({Amount} atomic) to settled invoice {InvoiceId}",
                        txId, totalAmount, invoice.Id);
                }
                else if (IsClosedUnsettled(invoice.Status))
                {
                    // BTCPay flags an Expired invoice Paid late and leaves an Invalid one as it
                    // is, before or after the monitoring date.
                    _logger.LogInformation(
                        "Zano: recording late transfer {Tx} ({Amount} atomic) to {InvoiceStatus} invoice {InvoiceId}",
                        txId, totalAmount, invoice.Status, invoice.Id);
                }
                var payment = await AddPaymentAsync(paymentData, txId);
                if (payment != null)
                {
                    ReceivedPayment(payment);
                }
            }
            else
            {
                if (alreadyExistingPayment.Status == PaymentStatus.Unaccounted && status == PaymentStatus.Processing && GetStatus(details, invoice.SpeedPolicy))
                {
                    // Only the wallet's word is missing. Restored when it has spoken.
                    return;
                }
                // Preserve the ORIGINAL settlement anchor and every durable
                // reconciliation/alert field across rewrites; only stamp SettledAt when
                // the row settles for the first time.
                details.SettledAt = oldDetails?.SettledAt
                    ?? (status == PaymentStatus.Settled ? UtcNow.ToUnixTimeSeconds() : null);
                details.UnaccountedAt = oldDetails?.UnaccountedAt;
                details.RefusedAt = oldDetails?.RefusedAt;
                details.LossEpisode = oldDetails?.LossEpisode ?? 0;
                details.RegressionEpisode = oldDetails?.RegressionEpisode ?? 0;
                details.PendingAlerts = oldDetails?.PendingAlerts;
                details.HeldAt = oldDetails?.HeldAt;
                details.HoldEndedAt = oldDetails?.HoldEndedAt;
                details.HoldAlertedAt = oldDetails?.HoldAlertedAt;
                EndHold(details, invoice, UtcNow);
                details.MissingPollCount = 0;
                if (status == PaymentStatus.Settled
                    && (blockHeight == 0 || (WaitsForItsBlock(oldDetails) && answer != ZanoWalletAnswer.Counted)))
                {
                    // In the pool, which is enough without confirmations. The block it had stays
                    // on record: the loss check needs to know that there was one. What the wallet
                    // said about it does not. The next block comes on record when the wallet
                    // counts the payment there too. Until then it is looked after for a week (see
                    // NeedsReconciliation).
                    details.BlockHeight = oldDetails?.BlockHeight ?? 0;
                    details.ConfirmationCount = 0;
                    details.WalletHeight = null;
                }

                var countedLater = ApplyWalletAnswer(wallet, invoice, details, answer, status, UtcNow);

                if (invoice.Status == InvoiceStatus.Settled || IsClosedUnsettled(invoice.Status))
                {
                    // On a closed invoice only a status transition is worth a write.
                    // Tracking routine confirmation growth would rewrite the payment
                    // row and wake the invoice watcher every poll for the entire
                    // reconciliation window. The MissingPollCount check keeps the
                    // wallet-rematch path able to clear a partial miss-sequence.
                    // Exceptions: a late payment that is still confirming on an expired or
                    // invalid invoice shows its progress, the row follows a settled payment
                    // into another block (see HasLostItsBlockAsync), and the wallet's word is
                    // stored.
                    if (alreadyExistingPayment.Status == status && (oldDetails?.MissingPollCount ?? 0) == 0
                        && details.WalletHeight == oldDetails?.WalletHeight && WaitsForItsBlock(details) == WaitsForItsBlock(oldDetails) && !countedLater
                        && (status == PaymentStatus.Settled ? oldDetails?.BlockHeight == details.BlockHeight : invoice.Status == InvoiceStatus.Settled))
                    {
                        if (IsBehindItsPayments(invoice))
                        {
                            _eventAggregator.Publish(new InvoiceNeedUpdateEvent(invoice.Id));
                        }
                        return;
                    }
                    if (alreadyExistingPayment.Status == PaymentStatus.Settled && status == PaymentStatus.Processing)
                    {
                        details.RegressionEpisode++;
                        QueueAlertLogged(invoice, details, ZanoPaymentReconciliationNotification.Kind.ConfirmationsRegressed, status, UtcNow);
                        _logger.LogCritical(
                            "Zano reconciliation: the block of a settled payment on invoice {InvoiceId} was replaced (chain reorganization). The payment goes back to Processing, the invoice stays {InvoiceStatus}. Merchant alert queued (episode {Episode}). tx={Tx} confirmations={Confirmations}",
                            invoice.Id, invoice.Status, details.RegressionEpisode, txId, confirmations);
                    }
                }
                if (alreadyExistingPayment.Status == PaymentStatus.Unaccounted && !countedLater)
                {
                    // Wallet-driven recovery: the wallet lists the transaction again, so
                    // the row leaves Unaccounted using verified daemon placement. Any
                    // still-pending loss alert stays queued ahead of it: the delivery phase
                    // sends the loss first, then this restore, both under the same loss
                    // episode.
                    QueueAlertLogged(invoice, details, ZanoPaymentReconciliationNotification.Kind.PaymentRestored, status, UtcNow);
                    _logger.LogWarning(
                        "Zano reconciliation: transaction reappeared in wallet history; restoring payment to {Status}; invoice={InvoiceId} tx={Tx} h={Height} conf={Confirmations}",
                        status, invoice.Id, txId, blockHeight, confirmations);
                }
                // Update existing payment with new confirmation data
                alreadyExistingPayment.Status = status;
                RefreshReconciliationActive(details, status, alreadyExistingPayment.ReceivedTime, UtcNow);
                alreadyExistingPayment.Details = JToken.FromObject(details, handler.Serializer);
                paymentsToUpdate.Add((alreadyExistingPayment, invoice));
            }
        }

        // An expired invoice that is not yet "Paid late", or paid partially, although its payment
        // is saved. BTCPay saves a payment first and then looks at the invoice. When it stops in
        // between, it does not do that after the start either: only open invoices are looked at
        // then (InvoiceWatcher, which also has the rule for the two states).
        private static bool IsBehindItsPayments(InvoiceEntity invoice)
            => invoice.Status == InvoiceStatus.Expired
               && invoice.GetPayments(true).Count > 0
               && invoice.ExceptionStatus != (invoice.IsUnderPaid ? InvoiceExceptionStatus.PaidPartial : InvoiceExceptionStatus.PaidLate);

        private bool GetStatus(ZanoPaymentData details, SpeedPolicy speedPolicy)
            => GetStatus(details, speedPolicy, UtcNow.ToUnixTimeSeconds());

        public static bool GetStatus(ZanoPaymentData details, SpeedPolicy speedPolicy, long nowUnixSeconds)
            => !IsTimestampLocked(details, nowUnixSeconds)
               && !IsHeightLockedUnconfirmed(details)
               && ConfirmationsRequired(details, speedPolicy) <= details.ConfirmationCount;

        // A height-form unlock_time on a still-unconfirmed (mempool, BlockHeight==0) transfer
        // can't be proven satisfied: ConfirmationsRequired deliberately ignores the height
        // lockExtra while BlockHeight==0, so without this gate a HighSpeed/0-conf invoice
        // would settle on an output that is locked until an arbitrary future block. Once the
        // tx confirms (BlockHeight>0) the lockExtra path in ConfirmationsRequired takes over.
        public static bool IsHeightLockedUnconfirmed(ZanoPaymentData details)
            => details.LockTime > 0
               && details.LockTime < ZanoBlockHeightTimestampThreshold
               && details.BlockHeight == 0;

        // Zano `unlock_time` semantics (mirrors CryptoNote):
        //   0                 → output unlocked from the moment the tx is mined
        //   < 500_000_000     → absolute block height the output unlocks at
        //   ≥ 500_000_000     → Unix timestamp the output unlocks at
        // Most user-built txs use 0; the wallet only sets a non-zero unlock_time for
        // specific cases (mined coinbase, time-locked sends). The previous logic
        // compared ConfirmationCount directly against LockTime, which mis-treated an
        // absolute block height as a confirmation count and trapped invoices in
        // Processing forever (e.g. LockTime=13985 demanded ~13980 confs).
        private const long ZanoBlockHeightTimestampThreshold = 500_000_000L;

        // Timestamp-locked outputs are not spendable until wall-clock time reaches the
        // lock. ConfirmationsRequired() can't express "wait until time T" as a
        // confirmation count, so settlement is gated separately in GetStatus(). The
        // listener polling loop re-evaluates pending invoices on every tick, so the
        // status flips automatically once the timestamp passes.
        public static bool IsTimestampLocked(ZanoPaymentData details, long nowUnixSeconds)
            => details.LockTime >= ZanoBlockHeightTimestampThreshold
               && nowUnixSeconds < details.LockTime;

        public static long ConfirmationsRequired(ZanoPaymentData details, SpeedPolicy speedPolicy)
        {
            long baseRequired = details.InvoiceSettledConfirmationThreshold ?? speedPolicy switch
            {
                SpeedPolicy.HighSpeed => 0,
                SpeedPolicy.MediumSpeed => 1,
                SpeedPolicy.LowMediumSpeed => 2,
                SpeedPolicy.LowSpeed => 6,
                _ => 6,
            };

            long lockExtra = 0;
            if (details.LockTime > 0
                && details.LockTime < ZanoBlockHeightTimestampThreshold
                && details.BlockHeight > 0
                && details.LockTime >= details.BlockHeight)
            {
                lockExtra = details.LockTime - details.BlockHeight + 1;
            }

            return Math.Max(baseRequired, lockExtra);
        }

        // Collapse a flat list of (tx, pid, asset, amount, height, unlock) candidates to
        // one entry per (tx, pid, asset). A single tx can legally contain multiple income
        // subtransfers for the same asset_id and payment_id (sender wallet composing the
        // payment from several outputs to one integrated address), and the same tx can
        // also appear first as a mempool row (Height=0) and again as a confirmed row.
        // We keep the highest-height tier per (tx, pid, asset) — that resolves the
        // mempool→confirmed transition — and sum the amounts within that tier so a
        // multi-output payment is recorded at its full amount instead of one leg only.
        public static IReadOnlyList<(decimal Amount, string PaymentId, string AssetId, string TxHash, long Height, long UnlockTime)>
            AggregateCandidates(IEnumerable<(decimal Amount, string PaymentId, string AssetId, string TxHash, long Height, long UnlockTime)> candidates)
            => candidates
                .GroupBy(c => $"{c.TxHash}#{c.PaymentId}#{c.AssetId}", StringComparer.OrdinalIgnoreCase)
                .Select(g =>
                {
                    var maxHeight = g.Max(c => c.Height);
                    var tier = g.Where(c => c.Height == maxHeight).ToList();
                    return (
                        Amount: tier.Sum(c => c.Amount),
                        PaymentId: tier[0].PaymentId,
                        AssetId: tier[0].AssetId,
                        TxHash: tier[0].TxHash,
                        Height: maxHeight,
                        UnlockTime: tier.Max(c => c.UnlockTime));
                })
                .ToList();

        private IEnumerable<PaymentEntity> GetAllZanoPayments(InvoiceEntity invoice, string cryptoCode)
        {
            return invoice.GetPayments(false)
                .Where(p => p.PaymentMethodId == PaymentTypes.CHAIN.GetPaymentMethodId(cryptoCode));
        }

        // Pre-bundled per-crypto state used by the wallet-group scan. Carries the
        // network/handler lookup, the expanded pending-invoice records, and the set
        // of payment_ids we expect to find in the wallet transfer list.
        private sealed record CryptoScanContext(
            string CryptoCode,
            ZanoPaymentMethodHandler Handler,
            List<(InvoiceEntity Invoice,
                  IEnumerable<PaymentEntity> ExistingPayments,
                  PaymentPrompt Prompt,
                  string AssetId,
                  long? ConfirmationThreshold,
                  HashSet<string> AllPaymentIds)> ExpandedInvoices,
            HashSet<string> PaymentIds);

        // A wallet transfer that pays a scanned invoice. Settled is its payment, if that has
        // settled, and SettledBlock the block it settled in, or 0 when it settled without one.
        private sealed record MatchedTransfer(
            CryptoScanContext Ctx,
            (decimal Amount, string PaymentId, string AssetId, string TxHash, long Height, long UnlockTime) Candidate,
            (InvoiceEntity Invoice,
                IEnumerable<PaymentEntity> ExistingPayments,
                PaymentPrompt Prompt,
                string AssetId,
                long? ConfirmationThreshold,
                HashSet<string> AllPaymentIds) Match,
            PaymentEntity Settled,
            long SettledBlock,
            ZanoLookupKind Kind)
        {
            public long Target(long height) => ProofTarget(Match.Invoice.SpeedPolicy, Match.ConfirmationThreshold, Candidate.UnlockTime, height);
        }
    }
}