using KilicFly.Core;
using Xunit;

namespace KilicFly.Tests;

public class WeatherTests
{
    [Theory]
    [InlineData("KJFK 201251Z 31012KT 1/0SM OVC004 M02/M04 A2992")]
    [InlineData("KJFK 201251Z 31012KT /SM BKN")]
    [InlineData("KJFK 991251Z 99999KT")]
    public void Garbled_metars_never_throw(string raw)
    {
        var m = Metars.Parse(raw);
        Assert.Equal("KJFK", m?.Icao ?? "KJFK");
    }

    [Fact]
    public void Parses_an_icao_metar()
    {
        var m = Metars.Parse("METAR LTBA 201420Z 04015G27KT 9999 -RA SCT020 BKN035 08/05 Q1012 NOSIG")!;
        Assert.Equal("LTBA", m.Icao);
        Assert.Equal(40, m.WindDir);
        Assert.Equal(15, m.WindKt);
        Assert.Equal(27, m.GustKt);
        Assert.Equal(3500, m.CeilingFt);
        Assert.Equal(1012, m.QnhHpa);
        Assert.Equal(8, m.TempC);
        Assert.Contains("-RA", m.Weather);
        Assert.Equal(FlightCategory.VFR, m.Category);
        Assert.Contains("light rain", m.Decoded);
    }

    [Fact]
    public void Parses_us_metar_with_fractional_visibility()
    {
        var m = Metars.Parse("KJFK 201451Z 31008KT 1 1/2SM BR OVC004 M02/M03 A2992 RMK AO2")!;
        Assert.Equal(1.5, m.VisibilitySm!.Value, 2);
        Assert.Equal(400, m.CeilingFt);
        Assert.Equal(-2, m.TempC);
        Assert.Equal(FlightCategory.LIFR, m.Category);
        Assert.Equal(1013, m.QnhHpa!.Value, 0);
    }

    [Fact]
    public void Cavok_calm_and_variable_wind()
    {
        var m = Metars.Parse("LTAC 201420Z VRB02KT CAVOK 10/M01 Q1020")!;
        Assert.Null(m.WindDir);
        Assert.Null(m.CeilingFt);
        Assert.Equal(FlightCategory.VFR, m.Category);
        Assert.Null(Metars.Parse("garbage"));
    }

    [Fact]
    public void Bad_weather_pays_more_and_crosswind_uses_the_best_runway()
    {
        var good = Metars.Parse("LTBA 201420Z 04005KT 9999 FEW030 08/05 Q1012")!;
        var bad = Metars.Parse("LTAC 201420Z 36030G40KT 0800 +TSRA OVC003 08/05 Q1012")!;
        Assert.Equal(1.0, Metars.PayFactor(good, good).Factor);
        var (f, why) = Metars.PayFactor(good, bad);
        Assert.Equal(1.4, f, 2);
        Assert.Contains("LTAC", why);

        // Runway 03/21 roughly north-east: a 040 wind is nearly straight down runway 03.
        var rw = new RunwayRef("03/21", 41.0, 28.80, 41.02, 28.82, 150);
        var best = Metars.BestRunway(Metars.Parse("LTBA 201420Z 04020KT 9999 08/05 Q1012")!, [rw])!.Value;
        Assert.Equal("03", best.Runway);
        Assert.True(best.CrossKt < 8);
        Assert.True(best.HeadKt > 15);
    }

    [Fact]
    public void Splits_raw_tafs()
    {
        var reports = Metars.SplitReports("TAF LTBA 201100Z 2012/2118 04010KT 9999 SCT030\n      TEMPO 2014/2018 -RA\nTAF LTAC 201100Z 2012/2112 VRB03KT CAVOK\n");
        Assert.Equal(2, reports.Count);
        Assert.Equal("LTBA", Metars.StationOf(reports[0]));
        Assert.Contains("TEMPO", reports[0]);
    }
}
