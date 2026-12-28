using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using BTCPayServer.Plugins.Zano.RPC;
using BTCPayServer.Plugins.Zano.RPC.Models;

namespace BTCPayServer.Plugins.Zano.Services
{
    public enum ZanoAssetState
    {
        // The node has not said it yet. That is no reason to call the asset wrong.
        Unchecked,
        Confirmed,
        WrongDecimals,
        NotFound
    }

    // What the chain says about the decimals of an asset. The number in the server's list is typed by
    // hand, and with a wrong one every payment counts ten, a hundred or more times too much or too little.
    //
    // The decimals of an asset never change: they are part of the hash that makes its ID, and the
    // chain refuses an update with other ones. So one answer per asset is enough until the next start.
    public class ZanoAssetCheck
    {
        internal static readonly TimeSpan AskAgainAfter = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

        // Null: the node does not know the asset.
        private readonly ConcurrentDictionary<string, int?> _answers = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, DateTimeOffset> _asked = new(StringComparer.OrdinalIgnoreCase);

        internal virtual DateTimeOffset UtcNow => DateTimeOffset.UtcNow;

        public ZanoAssetState StateOf(ZanoSpecificBtcPayNetwork network) => StateOf(network, network.AssetId, network.Divisibility);

        // For an invoice, which keeps the asset ID and the decimals it was made with.
        public ZanoAssetState StateOf(ZanoSpecificBtcPayNetwork network, string assetId, int decimals)
        {
            if (network.IsNative)
            {
                return ZanoAssetState.Confirmed;
            }
            if (!_answers.TryGetValue(assetId, out var onChain))
            {
                return ZanoAssetState.Unchecked;
            }
            return onChain is null ? ZanoAssetState.NotFound
                : onChain == decimals ? ZanoAssetState.Confirmed
                : ZanoAssetState.WrongDecimals;
        }

        // Null until the chain has said it.
        public int? DecimalsOf(string assetId) => _answers.GetValueOrDefault(assetId);

        // Asks the node unless the number is known, at most once a minute. The node has to be
        // synchronized: before that, it does not find assets that exist.
        public async Task AskAsync(JsonRpcClient daemon, string assetId, CancellationToken cancellationToken = default)
        {
            var now = UtcNow;
            if (DecimalsOf(assetId) is not null || (_asked.TryGetValue(assetId, out var last) && now - last < AskAgainAfter))
            {
                return;
            }
            _asked[assetId] = now;

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(Timeout);
            GetAssetInfoResponse answer;
            try
            {
                answer = await daemon.SendCommandAsync<GetAssetInfoRequest, GetAssetInfoResponse>(
                    "get_asset_info", new GetAssetInfoRequest { AssetId = assetId }, limit.Token);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                return;
            }

            // Without the status, the 0 of an unknown asset would pass for its decimals.
            if (answer?.Status == "OK" && answer.Asset?.Decimals is { } decimals)
            {
                _answers[assetId] = decimals;
            }
            else if (answer?.Status == "NOT_FOUND")
            {
                _answers[assetId] = null;
            }
        }
    }
}