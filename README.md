# Zano BTCPay Server Plugin

Accept [Zano](https://zano.org) payments in BTCPay Server. Privacy-focused cryptocurrency with confidential transactions and integrated addresses.

> [!WARNING]
> This plugin shares a single Zano wallet across all stores in the BTCPay Server instance. Use this plugin only if you are not sharing your instance.

## How it works

When a customer creates an invoice, the plugin generates a unique **integrated address** (containing an embedded payment ID) for each payment. A background poller checks the wallet every 15 seconds for incoming payments matching pending invoices, tracks confirmations, and settles invoices based on your configured threshold.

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
  - `none` *(default)* — no automatic rate; configure manually in BTCPay's rate rules.
  - `pegged_usd` — `<CODE>_X = USD_X` (1:1 USD stablecoin).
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

Each extra asset appears under **Store Settings > Zano** with its own enable/disable toggle and confirmation-threshold setting. The checkout badge shows the asset ticker, and the payment URI includes `&asset_id=…` so customer wallets can pre-select the correct asset.

### Notes & limits

- Assets share the single daemon/wallet configured via `BTCPAY_ZANO_DAEMON_URI` / `BTCPAY_ZANO_WALLET_DAEMON_URI`. One wallet, many assets.
- Adding, removing, or changing an extra asset requires a BTCPay Server restart (payment-method registration is performed once at startup).
- If `BTCPAY_ZANO_EXTRA_ASSETS` is malformed, only the extras are disabled — native ZANO continues to work.

## Setup

> [!WARNING]
> The plugin sends no login to the wallet or the daemon. Whoever can reach the RPC port of the wallet (11212) can send your coins and read the recovery phrase. Keep the RPC ports on the server itself or in a private Docker network, as shown here. Never publish or forward them.

If BTCPay Server runs in Docker, use the commands under [Docker](#docker) instead of steps 1 and 2. A container does not reach `127.0.0.1` of the server.

### 1. Run Zano daemon

```bash
zanod --rpc-bind-ip=127.0.0.1 --rpc-bind-port=11211
```

### 2. Run Zano wallet in RPC mode

Create a wallet. The program asks for a new password:

```bash
simplewallet --generate-new-wallet /path/to/wallet
```

Show its recovery phrase, write it down and keep it in a safe place. Without the wallet file, only this phrase brings the coins back:

```bash
simplewallet --wallet-file /path/to/wallet --offline-mode show_seed
```

The program also offers a password for the phrase. If you set one, you need both to restore the wallet.

Then start the wallet with RPC enabled:

```bash
simplewallet --wallet-file /path/to/wallet \
  --password "your-password" \
  --daemon-address 127.0.0.1:11211 \
  --rpc-bind-ip 127.0.0.1 --rpc-bind-port 11212 --unsecure-no-auth
```

`--unsecure-no-auth` starts the wallet without a login. This is only safe as long as nobody else can reach the port.

#### Receive-only server

With a watch-only wallet, the server can receive coins but cannot send them. The wallet that can spend, and its recovery phrase, stay on another computer:

1. On the other computer, create a wallet and write down its recovery phrase, as above. No daemon is needed there.
2. On the same computer, save a watch-only copy. The program asks for the password of the wallet, then for a new password for the copy:

   ```bash
   simplewallet --wallet-file /path/to/wallet --offline-mode save_watch_only /path/to/watch-only-wallet
   ```

3. Copy only the file `watch-only-wallet` to the server.
4. On the server, start the wallet with RPC enabled, as above, but with `--wallet-file /path/to/watch-only-wallet` and the password of the copy.

To send coins, use the wallet on the other computer.

### 3. Install the plugin

In BTCPay Server, go to **Server Settings > Plugins** and install the Zano plugin. Then configure the environment variables above and restart.

### 4. Enable Zano for your store

Go to **Store Settings > Zano** to enable it and set your preferred confirmation threshold.

## Docker

The Zano team publishes [an image](https://docs.zano.org/docs/build/docker/) with the daemon and the wallet, for x86-64 servers. The commands below start both in the Docker network of BTCPay Server, where only the containers of that network can reach them. BTCPay Server's own Docker installation calls this network `generated_default`. If yours has another name, replace it. `docker network ls` shows all names.

Do not add `-p` to these commands. `-p 11212:11212` opens the wallet to everybody who can reach the server, even if a firewall such as `ufw` blocks the port.

Run the daemon:

```bash
docker run -d --name zanod --restart unless-stopped \
  --network generated_default \
  -v zanod_data:/home/zano/.Zano \
  zanoproject/zano-full-node:2.2.3.609
```

Create a wallet. The program asks for a new password:

```bash
docker run -it --rm -v zano_wallet_data:/home/zano/.Zano \
  --entrypoint ./simplewallet zanoproject/zano-full-node:2.2.3.609 \
  --generate-new-wallet .Zano/wallet
```

Show its recovery phrase, write it down and keep it in a safe place:

```bash
docker run -it --rm -v zano_wallet_data:/home/zano/.Zano \
  --entrypoint ./simplewallet zanoproject/zano-full-node:2.2.3.609 \
  --wallet-file .Zano/wallet --offline-mode show_seed
```

For a [receive-only server](#receive-only-server), use this command instead of the last two. It puts the watch-only copy into the volume:

```bash
docker run -i --rm -v zano_wallet_data:/home/zano/.Zano \
  --entrypoint sh zanoproject/zano-full-node:2.2.3.609 \
  -c 'cat > .Zano/wallet' < /path/to/watch-only-wallet
```

Run the wallet. Here `0.0.0.0` only opens the port inside the Docker network. The server itself opens none:

```bash
docker run -d --name zano_wallet --restart unless-stopped \
  --network generated_default \
  -v zano_wallet_data:/home/zano/.Zano \
  --entrypoint ./simplewallet zanoproject/zano-full-node:2.2.3.609 \
  --wallet-file .Zano/wallet --password "your-password" \
  --daemon-address zanod:11211 \
  --rpc-bind-ip 0.0.0.0 --rpc-bind-port 11212 --unsecure-no-auth
```

For BTCPay Server, set `BTCPAY_ZANO_DAEMON_URI=http://zanod:11211` and `BTCPAY_ZANO_WALLET_DAEMON_URI=http://zano_wallet:11212`.

When Zano publishes a new version, use its number instead of `2.2.3.609`. An old daemon does not follow the network after a hard fork.

> [!IMPORTANT]
> Earlier versions of this page started the wallet with `-p 11212:11212`. If you ran a main network wallet that way on a server that others can reach, its recovery phrase may be known. Closing the port is not enough, because the phrase works on any computer. Remove the container (`docker rm -f zano_wallet`), create a new wallet, and send all coins from the old wallet to it, other assets too. Invoices that are still open pay into the old wallet, so look there again later.

## Development

### Requirements

- .NET SDK 10.0.402 or later (BTCPay Server 2.4.5 or later)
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
- **Payment detection**: Polls `get_bulk_payments` every 15 seconds
- **Fee**: Fixed 0.01 ZANO per transaction
- **Divisibility**: 12 decimal places
- **Rate source**: CoinPaprika (`ZANO_USD`). The plugin registers the provider, so USD-priced ZANO invoices work without a separate rate plugin or API key. Other fiat currencies use BTCPay's configured USD conversion rules. Stores with custom CoinGecko scripts must replace their old ZANO rules with `ZANO_USD = zanocoinpaprika(ZANO_USD)` and `ZANO_X = ZANO_USD * USD_X`.
- **Confirmations**: Configurable (0, 1, 10, or custom)

## License

[MIT](LICENSE.md)
