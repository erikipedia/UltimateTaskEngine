using System.Globalization;
using UltimateTaskEngine.Tasks;

namespace UltimateTaskEngine.Tests.Tasks;

public sealed class RegionFormatTests
{
    private static readonly RegionFormat Neutral = new(null);
    private static readonly RegionFormat American = new("en-US");
    private static readonly RegionFormat German = new("de-DE");

    [Fact]
    public void Numbers_look_as_the_region_writes_them()
    {
        Assert.Equal("1,234,567.50", American.Number(1234567.50m));
        Assert.Equal("1.234.567,5", German.Number(1234567.5));
        Assert.Equal("1234567,50", German.Number(1234567.5, 2, thousands: false));
        Assert.Equal("1,234", Neutral.Number(1234L));
        Assert.Equal("1,234.00", Neutral.Number(1234L, 2));
        Assert.Equal("", American.Number(null));
    }

    [Fact]
    public void Halves_go_away_from_zero_and_zero_has_no_sign()
    {
        Assert.Equal("3", Neutral.Number(2.5m, 0));
        Assert.Equal("-3", Neutral.Number(-2.5, 0));
        Assert.Equal("0", Neutral.Number(-0.4, 0));
        Assert.Equal("0.0", Neutral.Number(-0.04m, 1));
    }

    [Fact]
    public void Money_uses_the_regions_currency_or_the_given_one()
    {
        Assert.Equal("$1,234.50", American.Money(1234.5m));
        Assert.Equal("-$1,234.50", American.Money(-1234.5m));
        Assert.Equal("1.234,50 €", German.Money(1234.5).Replace('\u00A0', ' '));
        Assert.Equal("€1,235", American.Money(1234.5m, "€", 0));
        Assert.Equal("EUR 1,234.50", American.Money(1234.5m, "EUR").Replace('\u00A0', ' '));
        Assert.Equal("-EUR 1,234.50", American.Money(-1234.5m, "EUR").Replace('\u00A0', ' '));
        Assert.Contains("Give a currency", Assert.Throws<ArgumentException>(() => Neutral.Money(1m)).Message);
        Assert.Contains("Give a currency", Assert.Throws<ArgumentException>(() => new RegionFormat("en").Money(1m)).Message);
    }

    [Fact]
    public void Dates_use_the_regions_words()
    {
        var day = new DateOnly(2026, 3, 9);

        Assert.Equal("2026-03-09", Neutral.Date(day));
        Assert.Equal("3/9/2026", American.Date(day));
        Assert.Equal("09.03.2026", German.Date(day));
        Assert.Equal("9. März 2026", German.Date(day, "d. MMMM yyyy"));
        Assert.Equal("14:05", German.Date(new DateTime(2026, 3, 9, 14, 5, 0, DateTimeKind.Utc), "HH:mm"));
        Assert.Contains("date without a time", Assert.Throws<ArgumentException>(() => German.Date(day, "HH:mm")).Message);
    }

    [Fact]
    public void The_computers_own_region_never_matters()
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            Assert.Equal("1,234.5", Neutral.Number(1234.5m));
            Assert.Equal("$1.00", American.Money(1m));
            Assert.Equal("March", American.Date(new DateOnly(2026, 3, 9), "MMMM"));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Fact]
    public void Mistakes_are_explained()
    {
        Assert.Contains("'xx-Nowhere'", Assert.Throws<ArgumentException>(() => new RegionFormat("xx-Nowhere")).Message);
        Assert.Contains("'abc'", Assert.Throws<ArgumentException>(() => Neutral.Number("abc")).Message);
        Assert.Contains("'5'", Assert.Throws<ArgumentException>(() => Neutral.Date(5L)).Message);
        Assert.Throws<ArgumentException>(() => Neutral.Number(1m, 16));
    }
}
