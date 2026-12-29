using BTCPayServer.Tests;

using Xunit;

namespace BTCPayServer.Plugins.IntegrationTests.Zano
{
    public class ZanoIntegrationTestBase : UnitTestBase
    {

        public ZanoIntegrationTestBase(ITestOutputHelper helper) : base(helper)
        {
            SetDefaultEnv("BTCPAY_ZANO_DAEMON_URI", "http://127.0.0.1:11211");
            SetDefaultEnv("BTCPAY_ZANO_WALLET_DAEMON_URI", "http://127.0.0.1:11212");
            SetDefaultEnv("BTCPAY_NODEFAULTCHAIN", "true");
            // The node has to confirm the decimals, so this is an asset of the public test network
            // (Freedom Dollar). A node of another chain needs its own asset with 4 decimals here.
            SetDefaultEnv("BTCPAY_ZANO_EXTRA_ASSETS", "QAASSET|625829188fa787fb71153aa09d251c162be072eaf5402888032d014d7ad4bf9e|4|Fixture Asset|pegged_usd");
        }

        private static void SetDefaultEnv(string key, string defaultValue)
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(key)))
            {
                Environment.SetEnvironmentVariable(key, defaultValue);
            }
        }
    }
}