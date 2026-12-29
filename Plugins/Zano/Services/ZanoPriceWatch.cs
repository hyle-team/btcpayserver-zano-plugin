using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

namespace BTCPayServer.Plugins.Zano.Services;

// What can be odd about the ZANO price. The later in this list, the more serious.
public enum ZanoPriceOddity
{
    ExplorerNotUsable = 1,
    BigMove,
    SourcesApart,
    NoPrice
}

public sealed record ZanoPriceNotice(ZanoPriceOddity Oddity, string Text);

// Follows the ZANO price from one question to the next and says what is odd about it. It never changes the price: whenever the explorer's
// price can be used, it is used.
public class ZanoPriceWatch(ZanoCoinPaprikaRateProvider coinPaprika, TimeProvider time)
{
    // Compared day by day over a year, CoinPaprika and the origin of the explorer's price were never more than 18.6% apart. The strongest
    // hour in 90 days moved the price by about 25%.
    private const double ApartLimit = 1.20;
    private const double MoveLimit = 1.25;

    // CoinPaprika is only an extra check here, and it limits the number of calls. So it is asked once an hour, and sooner only when the price
    // has made a step or when the two were apart.
    private const double StepLimit = 1.10;
    internal static readonly TimeSpan CompareEvery = TimeSpan.FromHours(1);
    internal static readonly TimeSpan CompareSooner = TimeSpan.FromMinutes(10);

    // BTCPay asks at least every five and a half minutes, unless no store has used the price for a day.
    private static readonly TimeSpan NotInUse = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan IncidentPause = TimeSpan.FromHours(6);

    private readonly object _lock = new();
    private readonly Queue<(decimal Price, long Time, DateTimeOffset At)> _lastHour = new();
    private readonly Ongoing _notUsable = new(time);
    private readonly Ongoing _bigMove = new(time);
    private readonly Ongoing _apart = new(time);
    private readonly Ongoing _noPrice = new(time);
    private ZanoPriceAnswer _explorer;
    private ZanoPriceAnswer _result;
    private long _lastRound;
    private (decimal From, DateTimeOffset At) _move;
    private (decimal Explorer, decimal CoinPaprika, long Time)? _compared;
    private ZanoPriceOddity? _told;
    private long _lastShown;

    // Every round of ZanoExplorerRateProvider ends here: what the explorer has said, and what the invoices get.
    public void Follow(ZanoPriceAnswer explorer, ZanoPriceAnswer result)
    {
        lock (_lock)
        {
            var now = time.GetTimestamp();
            if (!IsInUse(now))
            {
                foreach (var ongoing in new[] { _notUsable, _bigMove, _apart, _noPrice })
                {
                    ongoing.Forget();
                }
                _lastHour.Clear();
                _compared = null;
            }
            _explorer = explorer;
            _result = result;
            _lastRound = now;
            _notUsable.Set(!explorer.IsUsable, now);
            _noPrice.Set(!result.IsUsable, now);
            if (!explorer.IsUsable)
            {
                return;
            }
            while (_lastHour.TryPeek(out var oldest) && time.GetElapsedTime(oldest.Time, now) > TimeSpan.FromHours(1))
            {
                _lastHour.Dequeue();
            }
            _lastHour.Enqueue((explorer.Price, now, time.GetUtcNow()));
            // The furthest price of the last hour, and when the price went so far away from it. That is not always the start of the odd time,
            // because a price that jumps and comes back has moved twice.
            var from = _lastHour.MaxBy(p => Ratio(p.Price, explorer.Price));
            _move = (from.Price, _lastHour.FirstOrDefault(p => p.Time > from.Time && Ratio(p.Price, from.Price) > MoveLimit).At);
            _bigMove.Set(Ratio(from.Price, explorer.Price) > MoveLimit, now);
        }
    }

    // Compares the explorer's price with CoinPaprika's when it is time for that. Nobody waits for it, because the price does not depend on it.
    public async Task CompareAsync()
    {
        decimal price;
        lock (_lock)
        {
            if (_explorer is not { IsUsable: true } || !IsInUse(time.GetTimestamp()))
            {
                return;
            }
            price = _explorer.Price;
            if (_compared is { } last && time.GetElapsedTime(last.Time) <
                (_apart.IsOn || Ratio(last.Explorer, price) > StepLimit ? CompareSooner : CompareEvery))
            {
                return;
            }
        }
        var answer = await coinPaprika.AskAsync();
        lock (_lock)
        {
            var now = time.GetTimestamp();
            _compared = (price, answer.Price, now);
            // Without a price of CoinPaprika there is nothing to compare. That is normal and no reason for a notice.
            _apart.Set(answer.IsUsable && Ratio(price, answer.Price) > ApartLimit, now);
        }
    }

    // What the shops have to know now, or null. Short faults and single failed calls are left out.
    public ZanoPriceNotice Notice
    {
        get
        {
            lock (_lock)
            {
                var now = time.GetTimestamp();
                if (!IsInUse(now))
                {
                    return null;
                }
                // BTCPay goes on with its last price for five minutes. Without a price it asks less and less often, so this does not wait for the
                // next round.
                if (_noPrice.HasLasted(TimeSpan.FromMinutes(5), now))
                {
                    return new ZanoPriceNotice(ZanoPriceOddity.NoPrice,
                        $"Since {_noPrice.Since} there is no ZANO price, because no source gives a usable one ({_result.Problem}). New invoices in dollars, " +
                        "euros and other currencies cannot offer ZANO. It comes back by itself. If this lasts, a server admin should check that the " +
                        "server can reach explorer.zano.org and api.coinpaprika.com.");
                }
                if (!_explorer.IsUsable)
                {
                    return !_notUsable.HasLasted(TimeSpan.FromMinutes(10), _lastRound) ? null : new ZanoPriceNotice(ZanoPriceOddity.ExplorerNotUsable,
                        $"Since {_notUsable.Since}, Zano's explorer gives no usable ZANO price ({_explorer.Problem}). New invoices use the price of " +
                        "CoinPaprika. You do not need to do anything, the plugin goes back to the explorer by itself.");
                }
                // Only when a second comparison says the same, because CoinPaprika follows a move of the market some minutes later.
                if (_compared is { } last && _apart.HasLasted(CompareSooner, last.Time))
                {
                    return new ZanoPriceNotice(ZanoPriceOddity.SourcesApart, string.Create(CultureInfo.InvariantCulture,
                        $"Since {_apart.Since}, the two sources of the ZANO price are {(Ratio(last.Explorer, last.CoinPaprika) - 1) * 100:0}% apart: Zano's " +
                        $"explorer says {Dollars(last.Explorer)} dollars, CoinPaprika {Dollars(last.CoinPaprika)}. New invoices use the explorer's price. ") +
                        "Compare it with an exchange. If it is wrong, a server admin can switch ZANO off for the store until this notice is gone.");
                }
                // Later than two comparisons can take, so that a wrong price leads to one notice and not to two.
                return !_bigMove.HasLasted(TimeSpan.FromMinutes(25), _lastRound) ? null : new ZanoPriceNotice(ZanoPriceOddity.BigMove,
                    $"The ZANO price of Zano's explorer moved from {Dollars(_move.From)} to {Dollars(_explorer.Price)} dollars within an hour " +
                    $"({Utc(_move.At)}). New invoices use the new price. Compare it with an exchange before you hand over expensive goods.");
            }
        }
    }

    // True once for an incident, and again when it gets more serious. The incident is over when there was no notice for six hours.
    public bool ShouldNotify(ZanoPriceNotice notice)
    {
        lock (_lock)
        {
            if (time.GetElapsedTime(_lastShown) > IncidentPause)
            {
                _told = null;
            }
            _lastShown = time.GetTimestamp();
            if (_told >= notice.Oddity)
            {
                return false;
            }
            _told = notice.Oddity;
            return true;
        }
    }

    private bool IsInUse(long now) => _explorer is not null && time.GetElapsedTime(_lastRound, now) <= NotInUse;

    // As floating point numbers, because an absurd price must not end in an overflow.
    private static double Ratio(decimal a, decimal b) => (double)Math.Max(a, b) / (double)Math.Min(a, b);

    private static string Dollars(decimal price) => price.ToString(price < 1m ? "0.0000" : "0.00", CultureInfo.InvariantCulture);

    private static string Utc(DateTimeOffset at) => at.ToString("d MMM HH:mm 'UTC'", CultureInfo.InvariantCulture);

    // Something that goes on for a while. When it stops for no more than five minutes, it has not stopped: going back and forth is one incident.
    private sealed class Ongoing(TimeProvider time)
    {
        private long? _start;
        private long _end;
        private DateTimeOffset _since;

        public bool IsOn { get; private set; }

        public string Since => Utc(_since);

        public void Set(bool on, long now)
        {
            if (on && !IsOn && (_start is null || time.GetElapsedTime(_end, now) > TimeSpan.FromMinutes(5)))
            {
                _start = now;
                _since = time.GetUtcNow();
            }
            if (!on && IsOn)
            {
                _end = now;
            }
            IsOn = on;
        }

        public void Forget()
        {
            IsOn = false;
            _start = null;
        }

        public bool HasLasted(TimeSpan duration, long until) => IsOn && time.GetElapsedTime(_start.Value, until) >= duration;
    }
}