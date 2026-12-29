using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Zano.Services;
using BTCPayServer.Services.Invoices;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;

using Newtonsoft.Json.Linq;

using Xunit;

namespace BTCPayServer.Plugins.IntegrationTests.Zano;

public class ZanoReconciliationQueryTests(ITestOutputHelper helper) : ZanoIntegrationTestBase(helper)
{
    [Fact]
    public async Task SelectsOldMarkedPaymentsWithTheCoreJsonbMapping()
    {
        await using var server = CreateServerTester(newDb: true);
        await server.StartAsync();
        var repository = server.PayTester.GetService<InvoiceRepository>();
        var now = DateTimeOffset.UtcNow;
        var method = PaymentTypes.CHAIN.GetPaymentMethodId("ZANO");
        using (var db = repository.DbContextFactory.CreateContext())
        {
            foreach (var (id, paymentMethod, status, marked) in new[]
            {
                ("marked", method.ToString(), "Settled", true),
                ("unmarked", method.ToString(), "Settled", false),
                ("other-method", "BTC-CHAIN", "Settled", true),
                ("unsettled", method.ToString(), "New", true),
                ("late", method.ToString(), "Expired", true),
                ("late-unmarked", method.ToString(), "Expired", false),
                ("late-invalid", method.ToString(), "Invalid", true)
            })
            {
                var invoice = new InvoiceData
                {
                    Id = id,
                    Created = now.AddDays(-40),
                    Status = status,
                    Blob2 = "{}"
                };
                db.Payments.Add(new PaymentData
                {
                    Id = id,
                    InvoiceData = invoice,
                    Created = invoice.Created,
                    PaymentMethodId = paymentMethod,
                    Status = PaymentStatus.Settled,
                    Blob2 = marked ? "{\"details\":{\"reconciliationActive\":true}}" : "{}"
                });
            }
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        var listener = server.PayTester.GetService<IEnumerable<IHostedService>>().OfType<ZanoListener>().Single();

        var selected = await listener.SelectReconciliationInvoiceIds(method, now, TestContext.Current.CancellationToken);

        Assert.Equal(["late", "late-invalid", "marked"], selected.Order());
    }

    // A payment on hold is loaded for its 48 hours. Longer only until the admins were told, and
    // for an hour while it counts toward the limit or its alert delays the next one.
    [Fact]
    public async Task SelectsHeldPaymentsUntilTheir48HoursAreOver()
    {
        await using var server = CreateServerTester(newDb: true);
        await server.StartAsync();
        var repository = server.PayTester.GetService<InvoiceRepository>();
        var now = DateTimeOffset.UtcNow;
        var method = PaymentTypes.CHAIN.GetPaymentMethodId("ZANO");
        using (var db = repository.DbContextFactory.CreateContext())
        {
            foreach (var (id, settledHoursAgo, heldHoursAgo, alertedHoursAgo) in new (string, int, int, int?)[]
            {
                ("inside", 47, 5, 5),
                ("over", 49, 5, 5),
                ("over-just-alerted", 49, 5, 0),
                ("over-not-alerted", 49, 5, null),
                ("over-still-counts", 49, 0, null)
            })
            {
                var invoice = new InvoiceData { Id = id, Created = now.AddDays(-3), Status = "Settled", Blob2 = "{}" };
                db.Payments.Add(new PaymentData
                {
                    Id = id,
                    InvoiceData = invoice,
                    Created = invoice.Created,
                    PaymentMethodId = method.ToString(),
                    Status = PaymentStatus.Settled,
                    Blob2 = new JObject
                    {
                        ["details"] = new JObject
                        {
                            ["missingPollCount"] = 5,
                            ["settledAt"] = now.AddHours(-settledHoursAgo).ToUnixTimeSeconds(),
                            ["heldAt"] = now.AddHours(-heldHoursAgo).ToUnixTimeSeconds(),
                            ["holdAlertedAt"] = alertedHoursAgo is { } h ? now.AddHours(-h).ToUnixTimeSeconds() : null
                        }
                    }.ToString()
                });
            }
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        var listener = server.PayTester.GetService<IEnumerable<IHostedService>>().OfType<ZanoListener>().Single();

        var selected = await listener.SelectReconciliationInvoiceIds(method, now, TestContext.Current.CancellationToken);

        Assert.Equal(["inside", "over-just-alerted", "over-not-alerted", "over-still-counts"], selected.Order());
    }

    // While the closed invoices cannot be read, no lost payment is marked.
    [Fact]
    public async Task AFailedSelectionIsRememberedUntilOneSucceeds()
    {
        await using var server = CreateServerTester(newDb: true);
        await server.StartAsync();
        var repository = server.PayTester.GetService<InvoiceRepository>();
        var method = PaymentTypes.CHAIN.GetPaymentMethodId("ZANO");
        var listener = server.PayTester.GetService<IEnumerable<IHostedService>>().OfType<ZanoListener>().Single();
        var token = TestContext.Current.CancellationToken;
        using var db = repository.DbContextFactory.CreateContext();

        await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"Payments\" RENAME COLUMN \"Blob2\" TO \"Moved\"", token);
        Assert.Empty(await listener.SelectReconciliationInvoiceIds(method, DateTimeOffset.UtcNow, token));
        Assert.True(listener.IsScanIncomplete("ZANO"));

        await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"Payments\" RENAME COLUMN \"Moved\" TO \"Blob2\"", token);
        Assert.Empty(await listener.SelectReconciliationInvoiceIds(method, DateTimeOffset.UtcNow, token));
        Assert.False(listener.IsScanIncomplete("ZANO"));
    }

    [Fact]
    public async Task FindsRecordedPaymentsAndAddressOwnersThroughTheCoreMapping()
    {
        await using var server = CreateServerTester(newDb: true);
        await server.StartAsync();
        var repository = server.PayTester.GetService<InvoiceRepository>();
        var method = PaymentTypes.CHAIN.GetPaymentMethodId("ZANO");
        using (var db = repository.DbContextFactory.CreateContext())
        {
            var invoice = new InvoiceData { Id = "old", Created = DateTimeOffset.UtcNow.AddDays(-400), Status = "Expired", Archived = true, Blob2 = "{}" };
            db.Invoices.Add(invoice);
            db.AddressInvoices.Add(new AddressInvoiceData { Address = "iZold", PaymentMethodId = method.ToString(), InvoiceDataId = invoice.Id });
            db.AddressInvoices.Add(new AddressInvoiceData { Address = "iZother", PaymentMethodId = method.ToString(), InvoiceDataId = invoice.Id });
            db.Payments.Add(new PaymentData
            {
                Id = "tx#pid",
                InvoiceData = invoice,
                Created = invoice.Created,
                PaymentMethodId = method.ToString(),
                Status = PaymentStatus.Settled,
                Blob2 = "{}"
            });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        var listener = server.PayTester.GetService<IEnumerable<IHostedService>>().OfType<ZanoListener>().Single();
        var token = TestContext.Current.CancellationToken;

        Assert.Equal("tx#pid", Assert.Single(await listener.FindRecordedPaymentsAsync(["tx#pid", "tx#unknown"], token)));
        Assert.Equal(("iZold", method.ToString(), "old"), Assert.Single(await listener.FindInvoicesByAddressAsync(["iZold", "iZunknown"], token)));
    }
}