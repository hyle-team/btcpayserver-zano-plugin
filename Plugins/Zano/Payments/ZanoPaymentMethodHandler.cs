using System;
using System.Security.Cryptography;
using System.Threading.Tasks;

using BTCPayServer.Client;
using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Zano.RPC.Models;
using BTCPayServer.Plugins.Zano.Services;
using BTCPayServer.Services.Invoices;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.Zano.Payments
{
    public class ZanoPaymentMethodHandler : IPaymentMethodHandler
    {
        private readonly ZanoSpecificBtcPayNetwork _network;
        public ZanoSpecificBtcPayNetwork Network => _network;
        public JsonSerializer Serializer { get; }
        private readonly ZanoRpcProvider _zanoRpcProvider;
        private readonly ZanoStoreWalletAccess _walletAccess;

        public PaymentMethodId PaymentMethodId { get; }

        public ZanoPaymentMethodHandler(ZanoSpecificBtcPayNetwork network, ZanoRpcProvider zanoRpcProvider,
            ZanoStoreWalletAccess walletAccess)
        {
            PaymentMethodId = PaymentTypes.CHAIN.GetPaymentMethodId(network.CryptoCode);
            _network = network;
            Serializer = BlobSerializer.CreateSerializer().Serializer;
            _zanoRpcProvider = zanoRpcProvider;
            _walletAccess = walletAccess;
        }

        bool IsReady() => _zanoRpcProvider.IsConfigured(_network.CryptoCode) && _zanoRpcProvider.IsAvailable(_network.CryptoCode);

        // An invoice that is activated at the checkout keeps the asset ID and the decimals it was made
        // with. They have to be right, and so has the asset in the list of the server.
        private async Task<(ZanoAssetState State, string Reason)> CheckAssetAsync(PaymentPrompt savedPrompt)
        {
            if (_network.IsNative)
            {
                return (ZanoAssetState.Confirmed, null);
            }

            var state = _zanoRpcProvider.Assets.StateOf(_network);
            var savedAsset = savedPrompt is null ? null
                : ZanoOnChainPaymentMethodDetails.ResolveAssetId(_network, ParsePaymentPromptDetails(savedPrompt.Details)?.AssetId);
            if (savedAsset != null && (savedAsset != _network.AssetId || state == ZanoAssetState.Confirmed))
            {
                await _zanoRpcProvider.AskForAssetAsync(_network.CryptoCode, savedAsset);
                state = _zanoRpcProvider.Assets.StateOf(_network, savedAsset, savedPrompt.Divisibility);
                if (state == ZanoAssetState.WrongDecimals)
                {
                    return (state, "This invoice was made with a wrong number of decimals for the asset. Create a new invoice.");
                }
            }
            return (state, ZanoAssetTexts.ForStore(state));
        }

        public async Task BeforeFetchingRates(PaymentMethodContext context)
        {
            var savedPrompt = context.InvoiceEntity.GetPaymentPrompt(PaymentMethodId);
            var (state, reason) = await CheckAssetAsync(savedPrompt);
            // Without a currency, core asks for no rate. An invoice that is activated only at the checkout
            // can wait for the word of the node until then, as it waits for the node itself. A wrong asset
            // is not left for the checkout: activated, it goes to ConfigurePrompt now, which refuses it.
            if (state != ZanoAssetState.Confirmed && (context.Prompt.Activated || state != ZanoAssetState.Unchecked))
            {
                context.Prompt.Inactive = false;
                context.State = new PaymentMethodUnavailableException(reason);
                return;
            }

            context.Prompt.Currency = _network.CryptoCode;
            context.Prompt.Divisibility = savedPrompt?.Divisibility ?? _network.Divisibility;
            var assetId = ZanoOnChainPaymentMethodDetails.ResolveAssetId(_network,
                savedPrompt is null ? _network.AssetId : ParsePaymentPromptDetails(savedPrompt.Details)?.AssetId);
            if (assetId == null || context.Prompt.Divisibility is < 0 or > 18)
                return;

            // Save the quote even when core is deferring activation until checkout.
            context.Prompt.Details = JObject.FromObject(new ZanoOnChainPaymentMethodDetails { AssetId = assetId }, Serializer);
            if (context.Prompt.Activated && IsReady() && await _walletAccess.IsApprovedAsync(context.Store.Id))
            {
                try
                {
                    var paymentId = GeneratePaymentId();
                    var walletClient = _zanoRpcProvider.WalletRpcClients[_network.CryptoCode];
                    context.State = new Prepare()
                    {
                        ReserveAddress = walletClient.SendCommandAsync<MakeIntegratedAddressRequest, MakeIntegratedAddressResponse>(
                            "make_integrated_address",
                            new MakeIntegratedAddressRequest() { PaymentId = paymentId }),
                        PaymentId = paymentId
                    };
                }
                catch (Exception ex)
                {
                    context.Logs.Write($"Error in BeforeFetchingRates: {ex.Message}", InvoiceEventData.EventSeverity.Error);
                }
            }
        }

        public async Task ConfigurePrompt(PaymentMethodContext context)
        {
            if (!await _walletAccess.IsApprovedAsync(context.Store.Id))
                throw new PaymentMethodUnavailableException("A server operator must approve this store's use of the shared Zano wallet.");

            if (context.State is PaymentMethodUnavailableException refusal)
                throw refusal;

            var assetId = ParsePaymentPromptDetails(context.Prompt.Details)?.AssetId;
            if (assetId == null)
                throw new PaymentMethodUnavailableException("This invoice has no saved Zano asset. Create a new invoice.");

            if (!_zanoRpcProvider.IsConfigured(_network.CryptoCode))
            {
                throw new PaymentMethodUnavailableException("BTCPAY_ZANO_WALLET_DAEMON_URI or BTCPAY_ZANO_DAEMON_URI isn't configured");
            }

            if (!_zanoRpcProvider.IsAvailable(_network.CryptoCode) || context.State is not Prepare zanoPrepare)
            {
                throw new PaymentMethodUnavailableException("Node or wallet not available");
            }

            var address = await zanoPrepare.ReserveAddress;

            var details = new ZanoOnChainPaymentMethodDetails()
            {
                PaymentId = zanoPrepare.PaymentId,
                InvoiceSettledConfirmationThreshold = ParsePaymentMethodConfig(context.PaymentMethodConfig).InvoiceSettledConfirmationThreshold,
                AssetId = assetId
            };
            context.Prompt.Destination = address.IntegratedAddress;
            // The Zano tx fee is paid out-of-band by the sender's wallet from their own
            // balance — it is never deducted from the merchant payout, so PaymentMethodFee
            // must stay 0. Adding the fee here (e.g. as a "Network Cost" buffer) double-
            // charges: customer would pay invoice + buffer, the wallet then adds the actual
            // network fee on top, and the merchant receives invoice + buffer instead of the
            // exact invoice amount.
            context.Prompt.PaymentMethodFee = 0m;
            context.Prompt.Details = JObject.FromObject(details, Serializer);
            context.TrackedDestinations.Add(address.IntegratedAddress);
        }

        public async Task ValidatePaymentMethodConfig(PaymentMethodConfigValidationContext validationContext)
        {
            if (!await _walletAccess.IsApprovedAsync(validationContext.Store.Id))
                validationContext.SetMissingPermission(Policies.CanModifyServerSettings,
                    "A server operator must approve this store's use of the shared Zano wallet.");
        }

        private ZanoPaymentPromptDetails ParsePaymentMethodConfig(JToken config)
        {
            return config.ToObject<ZanoPaymentPromptDetails>(Serializer) ?? throw new FormatException($"Invalid {nameof(ZanoPaymentMethodHandler)}");
        }
        object IPaymentMethodHandler.ParsePaymentMethodConfig(JToken config)
        {
            return ParsePaymentMethodConfig(config);
        }

        class Prepare
        {
            public Task<MakeIntegratedAddressResponse> ReserveAddress;
            public string PaymentId;
        }

        public ZanoOnChainPaymentMethodDetails ParsePaymentPromptDetails(JToken details)
        {
            return details?.Type == JTokenType.Object ? details.ToObject<ZanoOnChainPaymentMethodDetails>(Serializer) : null;
        }
        object IPaymentMethodHandler.ParsePaymentPromptDetails(JToken details)
        {
            return ParsePaymentPromptDetails(details);
        }

        public ZanoPaymentData ParsePaymentDetails(JToken details)
        {
            return details.ToObject<ZanoPaymentData>(Serializer) ?? throw new FormatException($"Invalid {nameof(ZanoPaymentMethodHandler)}");
        }
        object IPaymentMethodHandler.ParsePaymentDetails(JToken details)
        {
            return ParsePaymentDetails(details);
        }

        private static string GeneratePaymentId()
        {
            var bytes = new byte[8];
            RandomNumberGenerator.Fill(bytes);
            return Convert.ToHexString(bytes).ToLowerInvariant();
        }
    }
}