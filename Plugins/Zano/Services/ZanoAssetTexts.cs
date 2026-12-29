using System;

using BTCPayServer.Plugins.Zano.Utils;

namespace BTCPayServer.Plugins.Zano.Services
{
    public static class ZanoAssetTexts
    {
        // The list of the server takes 0 to 18 decimals. The chain allows more.
        private const int MostDecimals = 18;

        // For the server log and the pages of the plugin, which only server admins see.
        // Null if the asset is fine.
        public static string ForAdmin(ZanoSpecificBtcPayNetwork asset, ZanoAssetCheck assets) => assets.StateOf(asset) switch
        {
            ZanoAssetState.WrongDecimals =>
                $"{asset.CryptoCode} is switched off: BTCPAY_ZANO_EXTRA_ASSETS gives it {asset.Divisibility} decimals, the Zano chain says {assets.DecimalsOf(asset.AssetId)}. " +
                (assets.DecimalsOf(asset.AssetId) <= MostDecimals
                    ? $"Write {assets.DecimalsOf(asset.AssetId)} into the list and restart BTCPay Server. "
                    : $"The plugin supports at most {MostDecimals}, so remove the asset from the list. ") +
                $"If the asset was already in use, its payments counted {(asset.Divisibility < assets.DecimalsOf(asset.AssetId) ? "too much: compare its settled" : "too little: compare its expired")} invoices with the wallet. " +
                $"Asset ID: {asset.AssetId}",
            ZanoAssetState.NotFound =>
                $"{asset.CryptoCode} is switched off: the Zano node does not know its asset ID. Check the ID in BTCPAY_ZANO_EXTRA_ASSETS, and that BTCPAY_ZANO_DAEMON_URI leads to a node of the right network. " +
                $"A new asset is found without a restart, as soon as its registration is in a block. Asset ID: {asset.AssetId}",
            ZanoAssetState.Unchecked =>
                $"{asset.CryptoCode} is not offered yet: the Zano node has not confirmed its number of decimals. BTCPay Server asks again every minute. " +
                $"If this stays, check that the node is running, synchronized and up to date. Asset ID: {asset.AssetId}",
            _ => null
        };

        // For store owners: in the log of an invoice, or as the answer when no invoice can be made.
        public static string ForStore(ZanoAssetState state) => state switch
        {
            ZanoAssetState.WrongDecimals =>
                "This asset is switched off on this server, because its number of decimals does not match the Zano chain. A server admin has to correct it.",
            ZanoAssetState.NotFound =>
                "This asset is switched off on this server, because the Zano node does not know its asset ID. A server admin has to check it.",
            ZanoAssetState.Unchecked =>
                "The Zano node has not confirmed this asset yet. Try again in a few minutes.",
            _ => null
        };

        // For the store, about a payment to an invoice that was made with a wrong number of decimals.
        public static string ForPayment(string txId, decimal atomicAmount, string cryptoCode, int saved, int onChain)
        {
            var amount = onChain <= MostDecimals
                ? FormattableString.Invariant($"{ZanoMoney.FromAtomic(atomicAmount, onChain):0.##################} {cryptoCode}")
                : FormattableString.Invariant($"{atomicAmount:0} atomic units of {cryptoCode}");
            return $"The payment {txId} of {amount} does not settle, because this invoice was made with {saved} decimals for the asset and the Zano chain says {onChain}.";
        }

        public static string WhatToDo(bool canMark) => canMark
            ? "Check in the wallet that can spend whether the payment is confirmed and the amount is right, or ask the server admin to do it. Then mark the invoice as settled or invalid by hand."
            : "Check the payment in the wallet that can spend, or ask the server admin to do it.";

        // For the page of an invoice, next to its payments.
        public static string ForTable(string cryptoCode, int saved, int onChain) =>
            $"{cryptoCode}: this invoice was made with {saved} decimals, the Zano chain says {onChain}. The amounts in the table are wrong.";

        public static string Short(string txId) => txId.Length > 12 ? $"{txId[..8]}…{txId[^4..]}" : txId;
    }
}