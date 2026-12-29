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
5. Open **Store Settings > Zano**. The page shows **Watch-only wallet** if the server runs the copy, and **Hot wallet** if it runs the wallet that can send.

To send coins, use the wallet on the other computer.

### 3. Install the plugin

In BTCPay Server, go to **Server Settings > Plugins** and install the Zano plugin. Then configure the environment variables above and restart.

### 4. Enable Zano for your store

1. Go to **Store Settings > Zano assets** and click **Approve shared wallet access**. Only a server administrator can do this.
2. Go to **Store Settings > Zano**, tick **Enabled** and set your preferred confirmation threshold.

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

To look up the decimals of an asset, ask the daemon from inside this network, because it has no port on the server:

```bash
docker run --rm --network generated_default curlimages/curl -s http://zanod:11211/json_rpc \
  -d '{"jsonrpc":"2.0","id":0,"method":"get_asset_info","params":{"asset_id":"<asset_id>"}}'
```

When Zano publishes a new version, use its number instead of `2.2.3.609`. An old daemon does not follow the network after a hard fork.

> [!IMPORTANT]
> Earlier versions of this page started the wallet with `-p 11212:11212`. If you ran a main network wallet that way on a server that others can reach, its recovery phrase may be known. Closing the port is not enough, because the phrase works on any computer. Remove the container (`docker rm -f zano_wallet`), create a new wallet, and send all coins from the old wallet to it, other assets too. Invoices that are still open pay into the old wallet, so look there again later.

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
- **Payment detection**: Polls `get_recent_txs_and_info2` every 15 seconds; targeted RPC lookups support reconciliation. Each poll has up to 20 seconds to look payments up on the daemon: new payments first, then late and unsettled ones, then those that settled in the last 48 hours. While others wait, every fourth lookup goes to a settled payment and every eighth to a late or unsettled one. A slow daemon therefore mainly delays the re-checks of settled payments
- **History window**: Each poll reads up to 2,000 recent wallet transactions. Recorded payments also receive targeted confirmation checks. After long downtime or heavy wallet activity, older payments that were never detected require manual review. Use a dedicated receiving wallet.
- **Late payments**: A transfer that belongs to no open invoice is looked up by its integrated address, as BTCPay Server does for Bitcoin. The payment is recorded whatever the invoice's status or age, also after the Monitoring Date: an Expired invoice becomes Paid late, or paid partially if the sum is not reached. An Invalid or Settled one keeps its status. The first polls after installing this version do the same for every transfer in the history window, so payments that older versions missed appear then, with their usual notifications and webhooks. They carry the date on which they were recorded. A payment in an asset the invoice did not ask for is not recorded
- **Confirmation by the wallet**: A payment that needs confirmations settles only when the daemon has it in a block and the connected wallet counts it there, in the right asset and with the full amount. If the wallet has read that block and does not count the payment in 5 checks in a row, the store is notified once, and the page of the invoice names the payment. One that waits stays Processing. One that had settled, because the store accepts payments without confirmations, becomes Unaccounted. That happens to at most 3 transactions within an hour, because a wrong wallet counts none of them. The payment settles by itself as soon as the wallet counts it. For a watch-only wallet the plugin also compares the keys of its outputs (`get_outputs`), because only the wallet with the spend key can see that two of them can be spent only once. The wallet removes an output from this list a week after it was spent, so the plugin reads the list at least once a day and remembers the keys. Outputs that the wallet removed before this version ran for the first time are not known to the plugin. The server log says how many at least. If the wallet does not return this list within 10 seconds three times in a row, payments settle without the comparison for an hour, and the server log has a warning. A payment that was not counted before waits until the plugin can read the list again. If the reason was its key, it stays as it is while outputs are missing from the list, because the earlier one can be among them
- **Reconciliation summary**: Once per hour and wallet, the server log has a `Zano reconciliation summary` line with counts of passes, lookups, inconclusive lookups and payments marked Unaccounted. It is a warning when no lookup in that hour proved anything. Counts per pass are logged at Debug.
- **Lost payments**: A settled payment is checked for 48 hours. If its transaction disappears from the daemon and the wallet, it is marked Unaccounted after 5 checks, and the store is notified. This covers late payments too. First, the wallet's other settled payments are checked again as well, which normally happens during those 5 checks. Checks wait while the daemon or the wallet has not reached the payment's block. Two losses are not noticed: that of a payment accepted without confirmations, as long as it has no block, and that of the wallet's only confirmed transfer, until there is another one. The plugin needs it to check that the daemon is on the right chain
- **Replaced blocks**: A settled payment goes back to Processing only when its block was replaced by another one, on the daemon and in the wallet, in 5 checks in a row. That takes about 75 seconds, up to a minute more right after the payment has settled, and longer with a slow daemon. The store is notified, and the payment settles again when it has enough confirmations. If it has them again before the fifth check, in a new block, it stays settled. A daemon or wallet that is only behind changes nothing. After a restart of the server the 5 checks begin again
- **Repeated webhooks**: BTCPay Server sends the webhook `InvoicePaymentSettled` each time a payment settles, and runs the e-mail rules for it. A shop can therefore get it more than once for the same payment, for example after a replaced block, or when a payment that was marked Unaccounted is found again. A shop program has to compare `invoiceId` and `payment.id` with the payments it has already handled, and credit each payment only once
- **Large losses**: If more than 3 transactions with settled payments go missing within an hour, a faulty or wrong node is the usual cause. Their payments are put on hold instead: they stay settled, and server admins get a BTCPay notification that lists the invoices. The server log lists each payment with its store, amount and transaction. If the loss is real, tell those stores. While more than 3 are missing, any further payment that goes missing is put on hold too, even after that hour, and only server admins are notified. A payment that is found again is no longer on hold. One that is not stays settled, and is no longer checked after its 48 hours. Payments already marked in that hour count, also after a server restart
- **Fee**: The sender wallet pays the network fee separately; the plugin adds no payment-method fee
- **Divisibility**: 12 decimal places
- **Rate source**: CoinPaprika (`ZANO_USD`). The plugin registers the provider, so USD-priced ZANO invoices work without a separate rate plugin or API key. Other fiat currencies use BTCPay's configured USD conversion rules. Stores with custom CoinGecko scripts must replace their old ZANO rules with `ZANO_USD = zanocoinpaprika(ZANO_USD)` and `ZANO_X = ZANO_USD * USD_X`.
- **Confirmations**: Configurable (0, 1, 10, or custom)

## License

[MIT](LICENSE.md)
