using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using BTCPayServer.Plugins.Zano.RPC;
using BTCPayServer.Plugins.Zano.RPC.Models;

using Microsoft.Extensions.Caching.Memory;

namespace BTCPayServer.Plugins.Zano.Services;

internal sealed class ZanoChainEvidence
{
    private const int BlocksPerRequest = 32;
    private const int PagesPerProbe = 4;
    private const int HeightAboveTip = -2;
    private readonly MemoryCache _prefixes = new(new MemoryCacheOptions { SizeLimit = 2048 });

    private sealed record Prefix(long Count, string LastHash);

    public static bool SameHash(string left, string right) =>
        IsHash(left) && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    public async Task<long?> CountConfirmationsAsync(JsonRpcClient daemon, string txId,
        long height, long target, CancellationToken token)
    {
        if (height <= 0 || !IsHash(txId))
            return null;

        // The daemon holds a blockchain read lock for each returned range. A
        // linked prefix can resume across polls after rechecking its final hash.
        var key = (daemon, txId.ToLowerInvariant(), height);
        long proven = 0;
        string lastHash = null;
        if (_prefixes.TryGetValue(key, out Prefix saved))
        {
            if (await IsCanonicalAsync(daemon, height + saved.Count - 1, saved.LastHash, token))
            {
                proven = saved.Count;
                lastHash = saved.LastHash;
            }
            else
            {
                _prefixes.Remove(key);
            }
        }

        if (proven >= target && proven > 0)
            return proven;

        var resumed = proven > 0;
        var requests = 0;
        var reachedTip = false;
        do
        {
            if (height >= long.MaxValue - proven - BlocksPerRequest)
                return null;
            var offset = height + proven;
            var count = (int)Math.Min(BlocksPerRequest, Math.Max(1, target - proven));
            var response = await daemon.SendCommandAsync<object, MainChainRangeResponse>(
                "get_blocks_details", new { height_start = offset, count, ignore_transactions = false }, token);
            requests++;
            if (!IsOk(response?.Status) || response.Blocks is { Length: var length } && length > count)
                return null;

            // Zano may omit an empty vector at the end of its current chain.
            var blocks = response.Blocks ?? [];
            foreach (var block in blocks)
            {
                if (block is not { IsOrphan: false } || block.Height != height + proven ||
                    !IsHash(block.Id) || (proven != 0 && !SameHash(block.PreviousId, lastHash)))
                {
                    _prefixes.Remove(key);
                    return null;
                }
                if (proven == 0 && block.Transactions?.Any(tx => SameHash(tx?.Id, txId)) != true)
                    return null;
                lastHash = block.Id;
                proven++;
            }

            if (proven > 0 && target > BlocksPerRequest)
                _prefixes.Set(key, new Prefix(proven, lastHash),
                    new MemoryCacheEntryOptions { Size = 1, SlidingExpiration = TimeSpan.FromHours(1) });

            reachedTip = blocks.Length < count;
            if (reachedTip)
                break;
        } while (proven < target && requests < PagesPerProbe);

        // A full capped slice is a lower bound, not evidence of a shorter chain.
        if (proven == 0 || (proven < target && !reachedTip))
            return null;

        if ((resumed || requests > 1) && !await IsCanonicalAsync(daemon, height + proven - 1, lastHash, token))
        {
            _prefixes.Remove(key);
            return null;
        }
        return proven;
    }

    // Whether another block is on the main chain in place of the one that had the transaction.
    // Null when the daemon has no block at that height: it may only be behind.
    public static async Task<bool?> WasBlockReplacedAsync(JsonRpcClient daemon, string txId, long height, CancellationToken token)
    {
        var response = await daemon.SendCommandAsync<object, MainChainRangeResponse>(
            "get_blocks_details", new { height_start = height, count = 1, ignore_transactions = false }, token);
        // A block always lists its coinbase transaction.
        return IsOk(response?.Status) && response.Blocks is [{ IsOrphan: false, Transactions.Length: > 0 } block] && block.Height == height
            ? !block.Transactions.Any(tx => SameHash(tx?.Id, txId))
            : null;
    }

    private static async Task<bool> IsCanonicalAsync(JsonRpcClient daemon, long height, string hash, CancellationToken token)
    {
        try
        {
            var response = await daemon.SendCommandAsync<object, MainChainHeaderResponse>(
                "getblockheaderbyheight", new { height }, token);
            return IsOk(response?.Status) && response.Header is { IsOrphan: false } header
                   && header.Height == height && SameHash(header.Hash, hash);
        }
        catch (JsonRpcClient.JsonRpcApiException ex) when (ex.Error?.Code == HeightAboveTip)
        {
            return false;
        }
    }

    private static bool IsHash(string value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static bool IsOk(string status) => string.Equals(status, "OK", StringComparison.OrdinalIgnoreCase);
}