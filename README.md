# Zano BTCPay Server Plugin

Accept [Zano](https://zano.org) payments in BTCPay Server. Privacy-focused cryptocurrency with confidential transactions and integrated addresses.

> [!WARNING]
> This plugin shares a single Zano wallet across all stores in the BTCPay Server instance. Use this plugin only if you are not sharing your instance.

After installing or upgrading, a server administrator must approve each store in **Store Settings > Zano assets**. Click **Approve shared wallet access**. A server administrator can grant or revoke access without joining the store. A store owner can then enable the approved payment methods available to them through Greenfield. Revoking access prevents new Zano payment addresses for that store. Existing invoices with an address can still receive payment.

Open invoices keep the asset ID and decimal precision that were quoted. When retiring an asset, keep its ticker registered until its invoices are complete. If you reuse a ticker for a different asset, existing invoices will still request and accept their original asset.

## How it works

When a customer creates an invoice, the plugin generates a unique **integrated address** (containing an embedded payment ID) for each payment. A background poller checks the wallet every 15 seconds for matching incoming payments and tracks confirmations. BTCPay Server updates invoice status using those payment states and your configured threshold.

## Configuration

| Environment variable | Required | Description | Example |
| --- | --- | --- | --- |
| `BTCPAY_ZANO_DAEMON_URI` | Yes | URI of the zanod RPC interface | `http://127.0.0.1:11211` |
| `BTCPAY_ZANO_WALLET_DAEMON_URI` | Yes | URI of the simplewallet RPC interface | `http://127.0.0.1:11212` |
| `BTCPAY_ZANO_WALLET_DAEMON_WALLETDIR` | No | Directory where wallet files are stored (for auto-loading on startup) | `/wallet` |
| `BTCPAY_ZANO_EXTRA_ASSETS` | No | Confidential Assets to accept in addition to native ZANO. See [Confidential Assets](#confidential-assets) below. | `USDZ\|<asset_id>\|6\|USD Zano\|pegged_usd` |

## Confidential Assets

Beyond native ZANO, the plugin can accept any Zano **Confidential Asset** (USDz, BTCz, custom tokens, etc.). Each extra asset is registered as its own BTCPay payment method (e.g. `ZANOUSDZ`) sharing the daemon and wallet configured above.

Extra assets are declared via the `BTCPAY_ZANO_EXTRA_ASSETS` environment variable. Multiple assets are separated by `;`; fields within each asset are separated by `|`:

```
TICKER|asset_id|decimals|DisplayName|rate_mode|rate_param
```

- **`TICKER`** — short symbol (uppercase in the final crypto code; e.g. `USDZ` → payment method `ZANOUSDZ`). Must not be `ZANO`.
- **`asset_id`** — 64-hex Zano asset ID. Must not equal the native ZANO asset ID.
- **`decimals`** — atomic-unit divisibility (integer, 0–18).
- **`DisplayName`** *(optional)* — shown in the store wallet nav and checkout. Falls back to the ticker.
- **`rate_mode`** *(optional)* — how BTCPay converts invoice currency → asset amount. One of:
  - `none` *(default for every asset except fUSD)* — no automatic rate; configure manually in BTCPay's rate rules.
  - `pegged_usd` *(default for fUSD, which is recognised by its asset ID)* — one unit is always worth one US dollar.
  - `fixed_usd` — fixed price in USD (`rate_param` = USD price, e.g. `0.50`).
  - `coingecko` — *(accepted but currently a no-op)* BTCPay no longer bundles CoinGecko. This compatibility mode records the coin id but emits no default rule. Merchants must configure a supported rate source in BTCPay's UI.
- **`rate_param`** *(required for `fixed_usd` and `coingecko`)* — see above.

### Example

```
BTCPAY_ZANO_EXTRA_ASSETS=USDZ|0123...cdef|6|USD Zano|pegged_usd;;BTCZ|fedc...4567|12|Wrapped BTC|coingecko|wrapped-bitcoin
```

Registers two extra payment methods in addition to native ZANO:

- `ZANOUSDZ` — "USD Zano", 6 decimals, pegged 1:1 to USD.
- `ZANOBTCZ` — "Wrapped BTC", 12 decimals. Configure a supported rate source for it in BTCPay's UI.

Freedom Dollar (fUSD) on the main network, to copy:

```
BTCPAY_ZANO_EXTRA_ASSETS=FUSD|86143388bd056a8f0bab669f78f14873fac8e2dd8d57898cdb725a2d5e2e4f8f|4|Freedom Dollar
```

Each extra asset appears under **Store Settings > Zano** with its own enable/disable toggle and confirmation-threshold setting. The checkout badge shows the asset ticker, and the payment URI includes `&asset_id=…` so customer wallets can pre-select the correct asset.

### Notes & limits

- Assets share the single daemon/wallet configured via `BTCPAY_ZANO_DAEMON_URI` / `BTCPAY_ZANO_WALLET_DAEMON_URI`. One wallet, many assets.
- Adding, removing, or changing an extra asset requires a BTCPay Server restart (payment-method registration is performed once at startup).
- If `BTCPAY_ZANO_EXTRA_ASSETS` is malformed, only the extras are disabled — native ZANO continues to work.

## ZANO price

The ZANO price of a new invoice comes from Zano's block explorer (`https://explorer.zano.org/api/price`). When it cannot be used, the plugin takes CoinPaprika's price at once. That is the case when the explorer does not answer, gives an error or no price, contradicts itself, or has not renewed its price for more than 10 minutes. There is nothing to set up, and no API key is needed.

ZANO, pegged assets and assets with a fixed price can be offered on invoices in every currency for which BTCPay has a Bitcoin price, and in USDT, USDC and the other coins that BTCPay gets from Kraken in dollars.

### Notices about the price

When something is odd, the server admins and the owners of the stores that use this price see a notice at the top of BTCPay's pages, and each of them gets one notification. The notice goes away by itself. Customers never see it.

| What the notice says | Price of new invoices | What to do |
| --- | --- | --- |
| The explorer has given no usable price for 10 minutes | CoinPaprika's | Nothing |
| The price moved by more than 25% within an hour | The explorer's | Compare it with an exchange before you hand over expensive goods |
| The explorer and CoinPaprika are more than 20% apart | The explorer's | Compare it with an exchange. If it is wrong, a server admin can switch ZANO off for the store |
| No source has given a usable price for 5 minutes | None. Only invoices in `ZANO` still offer ZANO | It comes back by itself. If it lasts, check that the server can reach `explorer.zano.org` and `api.coinpaprika.com` |

CoinPaprika limits the number of calls. The plugin asks it about once an hour to compare the two prices, and at most every 5 minutes while it is needed.

### Stores with their own rate script

A store with **Advanced rate rule scripting** under **Settings > Rates** keeps its script when the plugin is updated. If the script names `zanocoinpaprika`, the store stays on CoinPaprika alone and sees none of these notices. To get the explorer first and CoinPaprika as its replacement, change that line to:

```
ZANO_USD = zanoexplorer(ZANO_USD);
```

To offer ZANO on invoices in euros and other currencies, replace `ZANO_X = ZANO_USD * USD_X;` with these lines:

```
ZANO_BTC = ZANO_USD / kraken(BTC_USD);
ZANO_USDT = ZANO_USD / kraken(USDT_USD);
ZANO_USDC = ZANO_USD / kraken(USDC_USD);
ZANO_X = ZANO_BTC * BTC_X;
```

A pegged or fixed-price asset needs the same lines with its own code, for fUSD with `ZANOFUSD_USD = 1;` as the first one. A script that still uses CoinGecko for ZANO needs all of the ZANO lines.

## Setup

### 1. Run Zano daemon

```bash
zanod --rpc-bind-ip=127.0.0.1 --rpc-bind-port=11211
```

### 2. Run Zano wallet in RPC mode

Create or open a wallet, then start simplewallet with RPC enabled:

```bash
simplewallet --wallet-file /path/to/wallet \
  --password "your-password" \
  --daemon-address 127.0.0.1:11211 \
  --rpc-bind-ip 127.0.0.1 --rpc-bind-port 11212 --unsecure-no-auth
```

For receive-only setups, create a watch-only wallet first:

```bash
simplewallet --generate-new-wallet /path/to/wallet
# Then from the wallet prompt:
save_watch_only /path/to/watch-only-wallet password
```

### 3. Install the plugin

In BTCPay Server, go to **Server Settings > Plugins** and install the Zano plugin. Then configure the environment variables above and restart.

### 4. Enable Zano for your store

Go to **Store Settings > Zano** to enable it and set your preferred confirmation threshold.

## Docker

Connect BTCPay Server, the daemon and the wallet to the same user-defined Docker network so their container names resolve. Keep wallet RPC on that private network without publishing its port to the host. The plugin does not send wallet RPC authentication credentials, so restrict access to the BTCPay service and trusted operators.

The integration test Compose file provides a disposable **testnet-only** example with a pinned testnet wallet image. It is not a production deployment template. For mainnet, use binaries or an image built for mainnet and a dedicated receiving wallet. When running the services directly on one host, use the loopback bindings shown above.

## Development

### Requirements

- .NET SDK 10.0.400 or later (BTCPay Server 2.4.5 or later)
- Git
- Docker and Docker Compose

### Clone and build

```bash
git clone --recurse-submodules https://github.com/hyle-team/btcpayserver-zano-plugin
cd btcpayserver-zano-plugin
dotnet build btcpay-zano-plugin.sln
```

`Directory.Build.targets` applies the SignalR and PKCS security patches to the pinned 2.4.5 host during development and tests. Production hosts need these patches too; installing the plugin does not replace BTCPay Server dependencies.

### Run unit tests

```bash
dotnet test --project BTCPayServer.Plugins.UnitTests/BTCPayServer.Plugins.UnitTests.csproj
```

### Run integration tests

```bash
docker compose -f BTCPayServer.Plugins.IntegrationTests/docker-compose.yml run tests
```

The integration suite runs PostgreSQL and a pre-opened Zano wallet on a private Docker network. It connects to the public testnet daemon and requires that daemon to be available.

Dependency submission is optional. Enable the repository's dependency graph, then set the Actions variable `DEPENDENCY_SUBMISSION_ENABLED=true` to run that workflow.

## Technical details

- **Address generation**: Integrated addresses with random 8-byte payment IDs (unique per invoice)
- **Payment detection**: Polls `get_recent_txs_and_info2` every 15 seconds; targeted RPC lookups support reconciliation
- **History window**: Each poll reads up to 2,000 recent wallet transactions. Recorded payments also receive targeted confirmation checks. After long downtime or heavy wallet activity, older payments that were never detected require manual review. Invoices already marked Invalid are not automatically recovered. Use a dedicated receiving wallet.
- **Fee**: The sender wallet pays the network fee separately; the plugin adds no payment-method fee
- **Divisibility**: 12 decimal places
- **Rate source**: Zano's block explorer, replaced by CoinPaprika when needed. See [ZANO price](#zano-price)
- **Confirmations**: Configurable (0, 1, 10, or custom)

## License

[MIT](LICENSE.md)
