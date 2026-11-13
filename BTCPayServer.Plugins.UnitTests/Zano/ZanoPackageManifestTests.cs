using System.Text.Json;

using BTCPayServer.Plugins.Zano;

using Xunit;

namespace BTCPayServer.Plugins.UnitTests.Zano
{
    public class ZanoPackageManifestTests
    {
        [Trait("Category", "Unit")]
        [Fact]
        public void PackagedManifestVersionMatchesPluginVersion()
        {
            var plugin = new ZanoPlugin();
            var path = Path.Combine(AppContext.BaseDirectory, plugin.Identifier + ".json");
            using var manifest = JsonDocument.Parse(File.ReadAllText(path));

            Assert.Equal(plugin.Version.ToString(), manifest.RootElement.GetProperty("Version").GetString());
        }
    }
}