using System;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using BTCPayServer.Plugins.Zano.Configuration;
using BTCPayServer.Plugins.Zano.RPC;
using BTCPayServer.Plugins.Zano.RPC.Models;

using Microsoft.Extensions.Logging;

using Newtonsoft.Json;

namespace BTCPayServer.Plugins.Zano.Services
{
    public class ZanoRpcProvider
    {
        private readonly ZanoConfiguration _zanoConfiguration;
        private readonly EventAggregator _eventAggregator;
        public ImmutableDictionary<string, JsonRpcClient> DaemonRpcClients;
        public ImmutableDictionary<string, JsonRpcClient> WalletRpcClients;

        public ConcurrentDictionary<string, ZanoSummary> Summaries { get; } = new();

        public ZanoRpcProvider(ZanoConfiguration zanoConfiguration,
            EventAggregator eventAggregator,
            IHttpClientFactory httpClientFactory,
            ILogger<JsonRpcClient> rpcLogger)
        {
            _zanoConfiguration = zanoConfiguration;
            _eventAggregator = eventAggregator;
            DaemonRpcClients =
                _zanoConfiguration.ZanoConfigurationItems.ToImmutableDictionary(pair => pair.Key,
                    pair => new JsonRpcClient(pair.Value.DaemonRpcUri,
                        httpClientFactory.CreateClient($"{pair.Key}client"),
                        rpcLogger));
            WalletRpcClients =
                _zanoConfiguration.ZanoConfigurationItems.ToImmutableDictionary(pair => pair.Key,
                    pair => new JsonRpcClient(pair.Value.InternalWalletRpcUri,
                        httpClientFactory.CreateClient($"{pair.Key}client"),
                        rpcLogger));
        }

        public bool IsConfigured(string cryptoCode) => WalletRpcClients.ContainsKey(cryptoCode) && DaemonRpcClients.ContainsKey(cryptoCode);
        public bool IsAvailable(string cryptoCode)
        {
            cryptoCode = cryptoCode.ToUpperInvariant();
            return Summaries.ContainsKey(cryptoCode) && IsAvailable(Summaries[cryptoCode]);
        }

        // The wallet reports a top-block-INDEX height while the daemon's getinfo.height is
        // chain SIZE (index + 1), so a fully-synced wallet reads exactly 1 behind. Allow a
        // small extra margin for a block arriving between the daemon and wallet probes;
        // beyond that the wallet is genuinely lagging/rescanning and its transfer history is
        // not yet authoritative — treating it as available would miss recent payments and let
        // confirmations be counted off the daemon's higher height.
        private const long MaxWalletBehindBlocks = 5;

        internal static bool IsAvailable(ZanoSummary summary)
        {
            return summary is { Synced: true, WalletAvailable: true, WalletHeight: > 0 } &&
                   summary.WalletHeight >= summary.CurrentHeight - MaxWalletBehindBlocks;
        }

        // A page waits for this answer, so the limit is shorter than for a poll.
        private static readonly TimeSpan WalletKindTimeout = TimeSpan.FromSeconds(3);

        // Asked anew each time and not kept with the summary, because somebody can exchange
        // the wallet between two polls. Null means that the wallet did not say it.
        public async Task<bool?> IsWatchOnlyWallet(string cryptoCode, CancellationToken cancellation = default)
        {
            if (!WalletRpcClients.TryGetValue(cryptoCode.ToUpperInvariant(), out var walletRpcClient))
            {
                return null;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(WalletKindTimeout);
            try
            {
                var wallet = await walletRpcClient.SendCommandAsync<JsonRpcClient.NoRequestModel, WalletKind>(
                    "get_wallet_info", JsonRpcClient.NoRequestModel.Instance, timeout.Token);
                return wallet?.IsWatchOnly;
            }
            catch
            {
                return null;
            }
        }

        // GetWalletInfoResponse has a plain bool here, which is false as well when the wallet does not send the field.
        private sealed class WalletKind
        {
            [JsonProperty("is_whatch_only")] public bool? IsWatchOnly { get; set; } // the wallet spells it this way
        }

        public async Task<ZanoSummary> UpdateSummary(string cryptoCode)
        {
            if (!DaemonRpcClients.TryGetValue(cryptoCode.ToUpperInvariant(), out var daemonRpcClient) ||
                !WalletRpcClients.TryGetValue(cryptoCode.ToUpperInvariant(), out var walletRpcClient))
            {
                return null;
            }

            var summary = new ZanoSummary();
            try
            {
                var daemonResult =
                    await daemonRpcClient.SendCommandAsync<GetInfoRequest, GetInfoResponse>("getinfo",
                        new GetInfoRequest());
                summary.CurrentHeight = daemonResult.Height;
                // daemon_network_state: 2 = online/synced
                summary.Synced = daemonResult.DaemonNetworkState == 2;
                summary.TargetHeight = daemonResult.MaxNetSeenHeight > 0
                    ? daemonResult.MaxNetSeenHeight
                    : summary.CurrentHeight;
                summary.UpdatedAt = DateTime.UtcNow;
                summary.DaemonAvailable = true;
            }
            catch
            {
                summary.DaemonAvailable = false;
            }
            try
            {
                var walletResult =
                    await walletRpcClient.SendCommandAsync<JsonRpcClient.NoRequestModel, GetWalletInfoResponse>(
                        "get_wallet_info", JsonRpcClient.NoRequestModel.Instance);
                summary.WalletHeight = walletResult.CurrentHeight;
                summary.WalletAvailable = true;
            }
            catch
            {
                summary.WalletAvailable = false;
            }

            var changed = !Summaries.ContainsKey(cryptoCode) || IsAvailable(cryptoCode) != IsAvailable(summary);

            Summaries[cryptoCode] = summary;
            if (changed)
            {
                _eventAggregator.Publish(new ZanoDaemonStateChange() { Summary = summary, CryptoCode = cryptoCode });
            }

            return summary;
        }

        public class ZanoDaemonStateChange
        {
            public string CryptoCode { get; set; }
            public ZanoSummary Summary { get; set; }
        }

        public class ZanoSummary
        {
            public bool Synced { get; set; }
            public long CurrentHeight { get; set; }
            public long WalletHeight { get; set; }
            public long TargetHeight { get; set; }
            public DateTime UpdatedAt { get; set; }
            public bool DaemonAvailable { get; set; }
            public bool WalletAvailable { get; set; }
        }
    }
}