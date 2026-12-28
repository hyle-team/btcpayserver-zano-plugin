using System.Net;
using System.Text;

using BTCPayServer.Plugins.Zano.RPC;
using BTCPayServer.Plugins.Zano.Services;

using Newtonsoft.Json.Linq;

using Xunit;

namespace BTCPayServer.Plugins.UnitTests.Zano.Services;

public class ZanoChainEvidenceTests
{
    [Theory]
    [InlineData(false, false, 40)]
    [InlineData(true, false, null)]
    [InlineData(false, true, null)]
    public async Task MultipleRangesMustLinkAndEndOnTheMainChain(bool differentBranch, bool reorgBeforeAnchor, int? expected)
    {
        using var transport = new RangeTransport(differentBranch, reorgBeforeAnchor);
        using var client = new HttpClient(transport);
        var daemon = new JsonRpcClient(new Uri("http://daemon.invalid"), client);
        var result = await new ZanoChainEvidence().CountConfirmationsAsync(
            daemon, RangeTransport.TransactionId, 100, 40, TestContext.Current.CancellationToken);
        Assert.Equal((long?)expected, result?.For(40));
    }

    [Fact]
    public async Task DeepProofResumesFromItsVerifiedPrefixAcrossPolls()
    {
        using var transport = new RangeTransport(false, false);
        using var client = new HttpClient(transport);
        var daemon = new JsonRpcClient(new Uri("http://daemon.invalid"), client);
        var evidence = new ZanoChainEvidence();
        var token = TestContext.Current.CancellationToken;

        // The payment that needs 250 has to wait. Others of the transaction do not.
        var count = (await evidence.CountConfirmationsAsync(daemon, RangeTransport.TransactionId, 100, 250, token))!.Value;
        Assert.Null(count.For(250));
        Assert.Equal(128, count.For(128));
        Assert.Equal(250, (await evidence.CountConfirmationsAsync(daemon, RangeTransport.TransactionId, 100, 250, token))?.For(250));
        Assert.Equal(1, transport.InclusionReads);
    }

    [Theory]
    [InlineData(64)]
    [InlineData(70)]
    public async Task AnObservedShortTipReturnsTheVerifiedCount(int confirmations)
    {
        using var transport = new RangeTransport(false, false, 100 + confirmations);
        using var client = new HttpClient(transport);
        var daemon = new JsonRpcClient(new Uri("http://daemon.invalid"), client);
        var count = await new ZanoChainEvidence().CountConfirmationsAsync(
            daemon, RangeTransport.TransactionId, 100, 250, TestContext.Current.CancellationToken);
        Assert.Equal(confirmations, count?.For(250));
    }

    [Theory]
    [InlineData("""{"status":"OK","blocks":[{"height":100,"is_orphan":false,"transactions_details":[{"id":"coinbase"},{"id":"TX"}]}]}""", false)]
    [InlineData("""{"status":"OK","blocks":[{"height":100,"is_orphan":false,"transactions_details":[{"id":"coinbase"},{"id":"other"}]}]}""", true)]
    // A daemon that is behind.
    [InlineData("""{"status":"OK","blocks":[]}""", null)]
    [InlineData("""{"status":"OK"}""", null)]
    // Not the answer to the question.
    [InlineData("""{"status":"BUSY","blocks":[{"height":100,"is_orphan":false,"transactions_details":[{"id":"coinbase"}]}]}""", null)]
    [InlineData("""{"status":"OK","blocks":[{"height":101,"is_orphan":false,"transactions_details":[{"id":"coinbase"}]}]}""", null)]
    [InlineData("""{"status":"OK","blocks":[{"height":100,"is_orphan":true,"transactions_details":[{"id":"coinbase"}]}]}""", null)]
    [InlineData("""{"status":"OK","blocks":[{"height":100,"is_orphan":false,"transactions_details":[]}]}""", null)]
    [InlineData("""{"status":"OK","blocks":[{"height":100,"is_orphan":false}]}""", null)]
    [InlineData("""{"status":"OK","blocks":[null]}""", null)]
    public async Task OnlyAnotherBlockAtThatHeightReplacesABlock(string reply, bool? expected)
    {
        using var client = new HttpClient(new FixedReply(reply.Replace("TX", RangeTransport.TransactionId)));
        var daemon = new JsonRpcClient(new Uri("http://daemon.invalid"), client);

        var transactions = await ZanoChainEvidence.GetBlockTransactionsAsync(daemon, 100, TestContext.Current.CancellationToken);
        Assert.Equal(expected, !transactions?.Contains(RangeTransport.TransactionId));
    }

    private sealed class FixedReply(string result) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($$"""{"result":{{result}}}""", Encoding.UTF8, "application/json") });
    }

    private sealed class RangeTransport(bool differentBranch, bool reorgBeforeAnchor, long size = long.MaxValue) : HttpMessageHandler
    {
        public int InclusionReads { get; private set; }
        public static readonly string TransactionId = new('a', 64);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var command = JObject.Parse(await request.Content!.ReadAsStringAsync(token));
            var args = command["params"]!;
            JObject result;
            if (command.Value<string>("method") == "get_blocks_details")
            {
                var start = args.Value<long>("height_start");
                if (start == 100)
                    InclusionReads++;
                var count = args.Value<int>("count");
                Assert.InRange(count, 1, 32);
                var blocks = new JArray(Enumerable.Range(0, (int)Math.Min(count, Math.Max(0, size - start))).Select(i => new JObject
                {
                    ["height"] = start + i,
                    ["id"] = (start + i).ToString("x64"),
                    ["prev_id"] = differentBranch && start != 100 && i == 0
                        ? new string('b', 64)
                        : (start + i - 1).ToString("x64"),
                    ["is_orphan"] = false,
                    ["transactions_details"] = start == 100 && i == 0
                        ? new JArray(new JObject { ["id"] = TransactionId })
                        : new JArray()
                }));
                result = new JObject { ["status"] = "OK", ["blocks"] = blocks };
            }
            else
            {
                Assert.Equal("getblockheaderbyheight", command.Value<string>("method"));
                var height = args.Value<long>("height");
                result = new JObject
                {
                    ["status"] = "OK",
                    ["block_header"] = new JObject
                    {
                        ["height"] = height,
                        ["hash"] = reorgBeforeAnchor ? new string('c', 64) : height.ToString("x64"),
                        ["orphan_status"] = false
                    }
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(new JObject { ["result"] = result }.ToString(), Encoding.UTF8, "application/json")
            };
        }
    }
}