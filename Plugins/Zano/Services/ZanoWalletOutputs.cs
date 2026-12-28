using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

using BTCPayServer.Plugins.Zano.RPC;

using Newtonsoft.Json;

namespace BTCPayServer.Plugins.Zano.Services
{
    // The outputs of a watch-only wallet that have the same key as an earlier one.
    //
    // Two outputs with one key can only be spent once. A wallet with the spend key counts the
    // first and leaves out the other. A watch-only wallet cannot see it and counts both, so the
    // plugin compares the keys itself. get_outputs lists every output that the wallet received,
    // on its plain address too, in the order in which it found them.
    //
    // The list has no pages and about 650 bytes per output. It is read as a stream, and only
    // the keys are kept.
    //
    // The wallet removes an output from the list a week after it was spent. Its key is used up,
    // and another output with it is worthless. So the plugin remembers the keys of spent outputs
    // while the list still has them.
    internal sealed class ZanoWalletOutputs
    {
        private readonly IReadOnlySet<string> _transactions;
        private readonly IReadOnlyDictionary<string, string> _spent;
        private int _spentInTheList;
        private readonly Dictionary<string, decimal> _amounts = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, decimal> _repeated = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<(UInt128, UInt128)> _keys = [];
        private long _lastId = -1;

        private ZanoWalletOutputs(IReadOnlySet<string> transactions, IReadOnlyDictionary<string, string> spent)
        {
            _transactions = transactions;
            _spent = spent;
        }

        public int Count { get; private set; }

        // The spent outputs that were not remembered yet: the end of the key, and the output as the
        // end of its transaction and its place there. The ends are enough, because nobody can
        // find another key or transaction with the same last 16 digits.
        public Dictionary<string, string> NewlySpent { get; } = [];

        // At least so many outputs are missing. It can be more: when the last ones of the list are
        // removed, the wallet gives their numbers to the next ones.
        public long Removed => _lastId + 1 - Count;

        // At least so many of them were removed before the plugin saw them spent. Another output
        // with one of these keys is not noticed.
        public long RemovedUnseen => Math.Max(0, Removed - (_spent.Count - _spentInTheList));

        // How much of an asset this transaction brought. Only for the transactions that were
        // named when the list was read.
        public decimal AmountOf(string transactionId, string assetId)
            => _amounts.GetValueOrDefault($"{transactionId}#{assetId}");

        // How much of it in outputs whose key came before.
        public decimal RepeatedAmount(string transactionId, string assetId)
            => _repeated.GetValueOrDefault($"{transactionId}#{assetId}");

        // spent: what NewlySpent returned before.
        public static Task<ZanoWalletOutputs> ReadAsync(
            JsonRpcClient walletRpcClient, IReadOnlySet<string> transactions, IReadOnlyDictionary<string, string> spent, CancellationToken cancellationToken)
            => walletRpcClient.ReadCommandAsync("get_outputs", JsonRpcClient.NoRequestModel.Instance,
                (reader, token) => ParseAsync(reader, transactions, spent, token), cancellationToken);

        internal static async Task<ZanoWalletOutputs> ParseAsync(
            JsonReader reader, IReadOnlySet<string> transactions, IReadOnlyDictionary<string, string> spent, CancellationToken cancellationToken)
        {
            var outputs = new ZanoWalletOutputs(transactions, spent);
            Expect(reader, JsonToken.StartObject);
            while (await NextPropertyAsync(reader, cancellationToken) is { } name)
            {
                // An empty list is left out by the wallet.
                if (name != "outputs")
                {
                    await reader.SkipAsync(cancellationToken);
                    continue;
                }
                await reader.ReadAsync(cancellationToken);
                Expect(reader, JsonToken.StartArray);
                while (await reader.ReadAsync(cancellationToken) && reader.TokenType == JsonToken.StartObject)
                {
                    await outputs.AddAsync(reader, cancellationToken);
                }
                Expect(reader, JsonToken.EndArray);
            }
            return outputs;
        }

        private async Task AddAsync(JsonReader reader, CancellationToken cancellationToken)
        {
            decimal? id = null, amount = null, index = null, spentHeight = null;
            string key = null, transactionId = null, assetId = null;
            while (await NextPropertyAsync(reader, cancellationToken) is { } name)
            {
                switch (name)
                {
                    case "out_id":
                        id = await reader.ReadAsDecimalAsync(cancellationToken);
                        break;
                    case "amount":
                        amount = await reader.ReadAsDecimalAsync(cancellationToken);
                        break;
                    case "pub_key":
                        key = await reader.ReadAsStringAsync(cancellationToken);
                        break;
                    case "tx_id":
                        transactionId = await reader.ReadAsStringAsync(cancellationToken);
                        break;
                    case "asset_id":
                        assetId = await reader.ReadAsStringAsync(cancellationToken);
                        break;
                    case "tx_out_index":
                        index = await reader.ReadAsDecimalAsync(cancellationToken);
                        break;
                    case "spent_height":
                        spentHeight = await reader.ReadAsDecimalAsync(cancellationToken);
                        break;
                    default:
                        await reader.SkipAsync(cancellationToken);
                        break;
                }
            }
            // Which of two came first is only known while the order is.
            if (id is null || amount is null || transactionId?.Length != 64 || assetId is null || id <= _lastId)
            {
                throw new JsonException("Unexpected entry in the wallet's list of outputs.");
            }
            _lastId = (long)id;
            Count++;
            var entry = $"{transactionId}#{assetId}";
            if (_transactions.Contains(transactionId))
            {
                _amounts[entry] = _amounts.GetValueOrDefault(entry) + amount.Value;
            }
            var parsed = ParseKey(key);
            if (parsed == default)
            {
                return;
            }
            var (end, output) = (key[^16..].ToLowerInvariant(), FormattableString.Invariant($"{transactionId[^16..].ToLowerInvariant()}:{index}"));
            var isRepeated = !_keys.Add(parsed);
            if (_spent.TryGetValue(end, out var spent))
            {
                _spentInTheList += spent == output ? 1 : 0;
                isRepeated |= spent != output;
            }
            else if (spentHeight > 0)
            {
                NewlySpent[end] = output;
            }
            if (isRepeated)
            {
                _repeated[entry] = _repeated.GetValueOrDefault(entry) + amount.Value;
            }
        }

        private static (UInt128, UInt128) ParseKey(string key)
            => key?.Length == 64
                ? (UInt128.Parse(key.AsSpan(0, 32), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture),
                    UInt128.Parse(key.AsSpan(32), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture))
                : throw new JsonException("Unexpected key in the wallet's list of outputs.");

        // The next property of an object, or null at its end.
        private static async Task<string> NextPropertyAsync(JsonReader reader, CancellationToken cancellationToken)
        {
            await reader.ReadAsync(cancellationToken);
            if (reader.TokenType == JsonToken.PropertyName)
            {
                return (string)reader.Value;
            }
            Expect(reader, JsonToken.EndObject);
            return null;
        }

        private static void Expect(JsonReader reader, JsonToken token)
        {
            if (reader.TokenType != token)
            {
                throw new JsonException($"Unexpected {reader.TokenType} in the wallet's list of outputs.");
            }
        }
    }
}