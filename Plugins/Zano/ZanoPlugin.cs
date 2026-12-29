using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Configuration;
using BTCPayServer.Hosting;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Zano.Configuration;
using BTCPayServer.Plugins.Zano.Payments;
using BTCPayServer.Plugins.Zano.Services;
using BTCPayServer.Services;
using BTCPayServer.Services.Rates;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using NBitcoin;

using NBXplorer;

namespace BTCPayServer.Plugins.Zano;

public class ZanoPlugin : BaseBTCPayServerPlugin
{
    private const string NativeCryptoCode = "ZANO";

    public override IBTCPayServerPlugin.PluginDependency[] Dependencies { get; } =
    {
        new IBTCPayServerPlugin.PluginDependency { Identifier = nameof(BTCPayServer), Condition = ">=2.4.5" }
    };

    public override void Execute(IServiceCollection services)
    {
        var pluginServices = (PluginServiceCollection)services;
        var prov = pluginServices.BootstrapServices.GetRequiredService<NBXplorerNetworkProvider>();
        var chainName = prov.NetworkType;
        var configuration = pluginServices.BootstrapServices.GetRequiredService<IConfiguration>();

        var blockExplorerLink = chainName == ChainName.Mainnet
                    ? "https://explorer.zano.org/transaction/{0}"
                    : "https://testnet-explorer.zano.org/transaction/{0}";

        var nativeNetwork = new ZanoSpecificBtcPayNetwork()
        {
            CryptoCode = NativeCryptoCode,
            DisplayName = "Zano",
            Divisibility = ZanoAssets.NativeDecimals,
            DefaultRateRules = new[]
            {
                    "ZANO_USD = zanocoinpaprika(ZANO_USD)",
                    "ZANO_X = ZANO_USD * USD_X"
                },
            CryptoImagePath = "zano.svg",
            UriScheme = "zano",
            AssetId = ZanoAssets.NativeAssetId,
            AssetTicker = ZanoAssets.NativeTicker,
            IsNative = true
        };

        services.AddRateProvider<ZanoCoinPaprikaRateProvider>();
        RegisterNetwork(services, nativeNetwork, blockExplorerLink);

        // Register ZANO + each configured CA in BTCPay's CurrencyNameTable so they appear
        // in the currency autocomplete dropdown (Currencies.json ships only fiat + a few
        // legacy cryptos). Without this, merchants must type the full ticker blindly.
        var currencyData = new List<CurrencyData>
        {
            new() { Code = nativeNetwork.CryptoCode, Name = nativeNetwork.DisplayName, Divisibility = nativeNetwork.Divisibility, Symbol = nativeNetwork.AssetTicker, Crypto = true }
        };

        var extraAssets = ParseExtraAssets(configuration, pluginServices);
        foreach (var asset in extraAssets)
        {
            var caNetwork = new ZanoSpecificBtcPayNetwork()
            {
                CryptoCode = asset.CryptoCode,
                DisplayName = asset.DisplayName,
                Divisibility = asset.Decimals,
                DefaultRateRules = asset.BuildDefaultRateRules(),
                CryptoImagePath = "zano.svg",
                UriScheme = "zano",
                AssetId = asset.AssetId,
                AssetTicker = asset.Ticker,
                IsNative = false
            };
            RegisterNetwork(services, caNetwork, blockExplorerLink);
            currencyData.Add(new() { Code = caNetwork.CryptoCode, Name = caNetwork.DisplayName, Divisibility = caNetwork.Divisibility, Symbol = caNetwork.AssetTicker, Crypto = true });
        }

        services.AddSingleton<CurrencyDataProvider>(new InMemoryCurrencyDataProvider(currencyData.ToArray()));

        services.AddSingleton(provider =>
                ConfigureZanoConfiguration(provider));
        services.AddSingleton<ZanoRpcProvider>();
        services.AddSingleton<ZanoStoreWalletAccess>();
        services.AddHostedService<ZanoSummaryUpdaterHostedService>();
        services.AddHostedService<ZanoListener>();
        services.AddHostedService<ZanoLoadUpService>();
        services.AddSingleton<INotificationHandler, ZanoPaymentReconciliationNotification.Handler>();
        services.AddSingleton<INotificationHandler, ZanoReconciliationHeldNotification.Handler>();

        services.AddUIExtension("store-wallets-nav", "/Views/Zano/StoreWalletsNavZanoExtension.cshtml");
        services.AddUIExtension("store-invoices-payments", "/Views/Zano/ViewZanoPaymentData.cshtml");
        services.AddSingleton<ISyncSummaryProvider, ZanoSyncSummaryProvider>();
    }

    private static void RegisterNetwork(IServiceCollection services, ZanoSpecificBtcPayNetwork network, string blockExplorerLink)
    {
        var pmi = PaymentTypes.CHAIN.GetPaymentMethodId(network.CryptoCode);
        services.AddDefaultPrettyName(pmi, network.DisplayName);
        services.AddBTCPayNetwork(network)
                .AddTransactionLinkProvider(pmi, new SimpleTransactionLinkProvider(blockExplorerLink));
        services.AddSingleton(provider =>
                (IPaymentMethodHandler)ActivatorUtilities.CreateInstance(provider, typeof(ZanoPaymentMethodHandler), network));
        services.AddSingleton(provider =>
                (IPaymentLinkExtension)ActivatorUtilities.CreateInstance(provider, typeof(ZanoPaymentLinkExtension), network, pmi));
        services.AddSingleton(provider =>
                (ICheckoutModelExtension)ActivatorUtilities.CreateInstance(provider, typeof(ZanoCheckoutModelExtension), network, pmi));
    }

    private static IReadOnlyList<ZanoAssetDefinition> ParseExtraAssets(IConfiguration configuration, PluginServiceCollection pluginServices)
    {
        var raw = configuration.GetOrDefault<string>("ZANO_EXTRA_ASSETS", null);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return Array.Empty<ZanoAssetDefinition>();
        }

        // Resilient parse: skip only the invalid entries and keep the valid ones, so a typo
        // in one newly added asset can't disable every other CA (and stop polling their
        // outstanding invoices) on restart.
        var result = ZanoAssetDefinition.ParseExtraAssetsResilient(raw);
        if (result.Errors.Count > 0)
        {
            var loggerFactory = pluginServices.BootstrapServices.GetService<ILoggerFactory>();
            var logger = loggerFactory?.CreateLogger<ZanoPlugin>();
            foreach (var err in result.Errors)
            {
                logger?.LogError("BTCPAY_ZANO_EXTRA_ASSETS: skipped an invalid entry — {Error}", err);
            }
            logger?.LogWarning(
                "BTCPAY_ZANO_EXTRA_ASSETS: {Skipped} invalid entry(ies) skipped, {Kept} valid asset(s) registered.",
                result.Errors.Count, result.Assets.Count);
        }
        return result.Assets;
    }

    class SimpleTransactionLinkProvider : DefaultTransactionLinkProvider
    {
        public SimpleTransactionLinkProvider(string blockExplorerLink) : base(blockExplorerLink)
        {
        }

        public override string GetTransactionLink(string paymentId)
        {
            if (string.IsNullOrEmpty(BlockExplorerLink))
            {
                return null;
            }
            return string.Format(CultureInfo.InvariantCulture, BlockExplorerLink, paymentId);
        }
    }

    private static ZanoConfiguration ConfigureZanoConfiguration(IServiceProvider serviceProvider)
    {
        var configuration = serviceProvider.GetService<IConfiguration>();
        var btcPayNetworkProvider = serviceProvider.GetService<BTCPayNetworkProvider>();
        var logger = serviceProvider.GetRequiredService<ILogger<ZanoPlugin>>();
        var result = new ZanoConfiguration();

        var supportedNetworks = btcPayNetworkProvider.GetAll()
            .OfType<ZanoSpecificBtcPayNetwork>()
            .ToList();

        // Extra-asset networks (IsNative=false) share the daemon/wallet of native ZANO.
        // We resolve the shared URIs from the native entry's env vars and reuse them.
        var daemonUri = configuration.GetOrDefault<Uri>($"{NativeCryptoCode}_daemon_uri", null);
        var walletDaemonUri = configuration.GetOrDefault<Uri>($"{NativeCryptoCode}_wallet_daemon_uri", null);
        var walletDaemonWalletDirectory = configuration.GetOrDefault<string>($"{NativeCryptoCode}_wallet_daemon_walletdir", null);

        if (daemonUri == null || walletDaemonUri == null)
        {
            if (daemonUri is null)
            {
                logger.LogWarning("BTCPAY_{CryptoCode}_DAEMON_URI is not configured", NativeCryptoCode);
            }
            if (walletDaemonUri is null)
            {
                logger.LogWarning("BTCPAY_{CryptoCode}_WALLET_DAEMON_URI is not configured", NativeCryptoCode);
            }
            logger.LogWarning("Zano (and any configured extra assets) got disabled as it is not fully configured.");
            return result;
        }

        WarnAboutRemoteEndpoints(logger, daemonUri, walletDaemonUri);

        foreach (var zanoNetwork in supportedNetworks)
        {
            result.ZanoConfigurationItems.Add(zanoNetwork.CryptoCode, new ZanoConfigurationItem
            {
                DaemonRpcUri = daemonUri,
                InternalWalletRpcUri = walletDaemonUri,
                WalletDirectory = walletDaemonWalletDirectory
            });
        }
        return result;
    }

    internal static void WarnAboutRemoteEndpoints(ILogger logger, Uri daemonUri, Uri walletDaemonUri)
    {
        if (IsRemotePlainHttp(daemonUri))
        {
            logger.LogWarning(
                "BTCPAY_{CryptoCode}_DAEMON_URI points at {Host} over plain HTTP. The daemon decides whether settled payments still exist on chain; use a local node or a TLS endpoint you control.",
                NativeCryptoCode, daemonUri.Host);
        }
        if (IsRemotePlainHttp(walletDaemonUri))
        {
            logger.LogWarning(
                "BTCPAY_{CryptoCode}_WALLET_DAEMON_URI points at {Host} over plain HTTP. The plugin sends no login to the wallet, so whoever can reach this port sees all payments, and can spend the coins unless it is a watch-only wallet. Run the wallet on this server or in a private network.",
                NativeCryptoCode, walletDaemonUri.Host);
        }
    }

    // Plain HTTP to a host that is not loopback, a private address or a single-label
    // (container/LAN) name: the RPC crosses networks nobody here controls.
    internal static bool IsRemotePlainHttp(Uri uri)
    {
        if (uri is null || !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (uri.IsLoopback)
        {
            return false;
        }
        if (System.Net.IPAddress.TryParse(uri.Host.Trim('[', ']'), out var ip))
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6UniqueLocal)
            {
                return false;
            }
            var bytes = ip.MapToIPv4().GetAddressBytes();
            if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork || ip.IsIPv4MappedToIPv6)
            {
                return !(bytes[0] == 10
                         || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
                         || (bytes[0] == 192 && bytes[1] == 168)
                         || (bytes[0] == 169 && bytes[1] == 254)
                         || (bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127));
            }
            return true;
        }
        return uri.Host.Contains('.');
    }
}