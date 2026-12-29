using BTCPayServer.Plugins.Zano.Services;

using Xunit;

namespace BTCPayServer.Plugins.UnitTests.Zano.Services;

public class ZanoLookupQueueTests
{
    // None of these ever gets done, and every pass ends during a lookup. However few lookups a
    // pass has time for, and however often a new payment arrives, each must get its turn again
    // and again.
    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void EveryPaymentGetsItsTurn(int newPaymentEvery)
    {
        for (var turnsPerPass = 1; turnsPerPass <= 12; turnsPerPass++)
        {
            var lookups = Lookups(8);
            var queue = new ZanoLookupQueue();
            var turns = lookups.ToDictionary(l => l.Key, _ => 0);
            var pending = new List<ZanoLookup>();

            for (var pass = 0; pass < 1000 / turnsPerPass; pass++)
            {
                if (newPaymentEvery > 0 && pass % newPaymentEvery == 0)
                {
                    pending.Insert(0, new ZanoLookup($"arrived{pass}", ZanoLookupKind.New));
                }
                foreach (var lookup in Pass(queue, [.. pending, .. lookups], turnsPerPass))
                {
                    turns[lookup.Key] = turns.GetValueOrDefault(lookup.Key) + 1;
                    pending.Remove(lookup);
                }
            }

            Assert.All(lookups, l => Assert.True(turns[l.Key] >= 5, $"{turnsPerPass} per pass, {l.Key}: {turns[l.Key]}"));
            Assert.InRange(pending.Count, 0, 2);
        }
    }

    // One payment uses up every pass it gets a turn in.
    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(3, 1)]
    [InlineData(0, 0)]
    [InlineData(1, 0)]
    [InlineData(2, 0)]
    [InlineData(3, 0)]
    public void ALookupThatNeverEndsDoesNotKeepTheOthersWaiting(int kind, int newPaymentsPerPass)
    {
        var lookups = Lookups(3);
        var endless = lookups.First(l => l.Kind == (ZanoLookupKind)kind);
        var queue = new ZanoLookupQueue();
        var turns = lookups.ToDictionary(l => l.Key, _ => 0);
        var pending = new List<ZanoLookup>();

        for (var pass = 0; pass < 100; pass++)
        {
            pending.InsertRange(0, Enumerable.Range(0, newPaymentsPerPass).Select(n => new ZanoLookup($"arrived{pass}-{n}", ZanoLookupKind.New)));
            foreach (var lookup in Pass(queue, [.. pending, .. lookups], 5, endless))
            {
                turns[lookup.Key] = turns.GetValueOrDefault(lookup.Key) + 1;
                pending.Remove(lookup);
            }
            // The endless lookup may have one pass for itself, now and then.
            Assert.InRange(pending.Count, 0, 2 * newPaymentsPerPass);
        }

        Assert.All(lookups.Where(l => l != endless), l => Assert.True(turns[l.Key] >= 5, $"{l.Key}: {turns[l.Key]}"));
    }

    // Also when the only other payment uses up every pass it gets.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void SettledPaymentsGetEverySecondPassBesideALookupThatNeverEnds(int kind)
    {
        var endless = new ZanoLookup("endless", (ZanoLookupKind)kind);
        var settled = Lookups(20).Where(l => l.Kind == ZanoLookupKind.Settled).ToArray();
        var queue = new ZanoLookupQueue();

        var answers = Enumerable.Range(0, 40).Select(_ => Pass(queue, [endless, .. settled], 5, endless).Count).ToArray();

        Assert.DoesNotContain(answers.Zip(answers.Skip(1)), passes => passes is (0, 0));
    }

    // And the other way round: the one that never ends is settled, and too few others wait to
    // make it due within a pass.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void ASettledLookupThatNeverEndsDoesNotKeepTheOtherSettledOnesWaiting(int kind)
    {
        var other = new ZanoLookup("other", (ZanoLookupKind)kind);
        var settled = Lookups(10).Where(l => l.Kind == ZanoLookupKind.Settled).ToArray();
        var queue = new ZanoLookupQueue();

        var answered = Enumerable.Range(0, 100).SelectMany(_ => Pass(queue, [other, .. settled], 5, settled[0])).ToLookup(l => l);

        Assert.All(settled[1..].Append(other), l => Assert.True(answered[l].Count() >= 5, $"{l.Key}: {answered[l].Count()}"));
    }

    // Payments that left the wallet's history are forgotten once there are many. The others
    // must not lose their place by that.
    [Fact]
    public void ForgettingOldPaymentsKeepsTheOrder()
    {
        const int count = 10;
        var settled = Lookups(count).Where(l => l.Kind == ZanoLookupKind.Settled).ToArray();
        var queue = new ZanoLookupQueue();
        var rechecked = new List<string>();

        for (var pass = 0; pass < 800; pass++)
        {
            var arrived = Enumerable.Range(0, 50).Select(n => new ZanoLookup($"arrived{pass}-{n}", ZanoLookupKind.New));
            rechecked.AddRange(Pass(queue, [.. arrived, .. settled], 21).Where(l => l.Kind == ZanoLookupKind.Settled).Select(l => l.Key));
        }

        Assert.Equal(rechecked.Take(rechecked.Count - count), rechecked.Skip(count));
    }

    // More new payments arrive than a pass can look up, for as long as it takes. There are
    // enough of the others for some of them to wait at any time.
    [Fact]
    public void LateAndUnsettledPaymentsKeepTheirShareWhileNewOnesKeepComing()
    {
        var tracked = Lookups(5).Where(l => l.Kind != ZanoLookupKind.New).ToArray();
        for (var turnsPerPass = 1; turnsPerPass <= 12; turnsPerPass++)
        {
            var queue = new ZanoLookupQueue();
            var pending = new List<ZanoLookup>();
            var turns = new List<ZanoLookup>();
            for (var pass = 0; turns.Count < 1000; pass++)
            {
                pending.InsertRange(0, Enumerable.Range(0, turnsPerPass + 1).Select(n => new ZanoLookup($"arrived{pass}-{n}", ZanoLookupKind.New)));
                var answered = Pass(queue, [.. pending, .. tracked], turnsPerPass);
                pending.RemoveAll(answered.Contains);
                turns.AddRange(answered);
            }

            Assert.Equal(3, LongestWait(turns, l => l.Kind == ZanoLookupKind.Settled));
            // One more when a settled payment is due at the same time.
            Assert.InRange(LongestWait(turns, l => l.Kind is ZanoLookupKind.Late or ZanoLookupKind.Unsettled), 7, 8);
            Assert.True(turns.Count(l => l.Kind == ZanoLookupKind.New) > turns.Count / 2, $"{turnsPerPass} per pass");
            Assert.All(tracked, l => Assert.True(turns.Count(t => t == l) >= 5, $"{turnsPerPass} per pass, {l.Key}: {turns.Count(t => t == l)}"));
        }

        static int LongestWait(List<ZanoLookup> turns, Func<ZanoLookup, bool> of)
        {
            var (longest, waiting) = (0, 0);
            foreach (var lookup in turns)
            {
                waiting = of(lookup) ? 0 : waiting + 1;
                longest = Math.Max(longest, waiting);
            }
            return longest;
        }
    }

    // Nothing is saved up for the others while none of them waits.
    [Fact]
    public void ALookupIsOnlyDueAfterItWaited()
    {
        var queue = new ZanoLookupQueue();
        for (var pass = 0; pass < 20; pass++)
        {
            Pass(queue, [new ZanoLookup($"arrived{pass}", ZanoLookupKind.New)], 12);
        }
        ZanoLookup[] waiting = [new("late", ZanoLookupKind.Late), new("settled", ZanoLookupKind.Settled)];
        var arrived = new ZanoLookup("arrived", ZanoLookupKind.New);

        Assert.Equal([arrived, .. waiting], queue.StartPass([.. waiting, arrived]));
    }

    // However many payments are tracked, and whatever the passes before had time for.
    [Fact]
    public void ANewPaymentGoesAheadOfAllButTheLookupsThatAreDue()
    {
        var tracked = Lookups(20).Where(l => l.Kind != ZanoLookupKind.New).ToArray();
        for (var turnsPerPass = 1; turnsPerPass <= 12; turnsPerPass++)
        {
            var queue = new ZanoLookupQueue();
            for (var pass = 0; pass < 200; pass++)
            {
                Pass(queue, tracked, turnsPerPass);
                var arrived = new ZanoLookup($"arrived{pass}", ZanoLookupKind.New);
                var order = queue.StartPass([arrived, .. tracked]);
                var ahead = order.TakeWhile(l => l != arrived).ToArray();

                // One settled payment, and one lookup that was cut short twice.
                Assert.InRange(ahead.Count(l => l.Kind == ZanoLookupKind.Settled), 0, 1);
                Assert.InRange(ahead.Count(l => l.Kind != ZanoLookupKind.Settled), 0, 1);
            }
        }
    }

    private static ZanoLookup[] Lookups(int ofEachKind) => Enum.GetValues<ZanoLookupKind>()
        .SelectMany(kind => Enumerable.Range(1, ofEachKind).Select(n => new ZanoLookup($"{kind}{n}", kind))).ToArray();

    // The lookups that got an answer in a pass that ends during the one after them.
    private static List<ZanoLookup> Pass(ZanoLookupQueue queue, ZanoLookup[] lookups, int turns, ZanoLookup? endless = null)
    {
        var order = queue.StartPass(lookups);
        Assert.Equal(lookups.OrderBy(l => l.Key), order.OrderBy(l => l.Key));
        var answered = new List<ZanoLookup>();
        foreach (var lookup in order)
        {
            if (answered.Count == turns || lookup == endless)
            {
                queue.CutShort(lookup);
                break;
            }
            queue.TookTurn(lookup);
            answered.Add(lookup);
        }
        return answered;
    }
}