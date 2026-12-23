using Xunit;

namespace OriginalCircuit.Eda.Layout.Tests;

public class IntentTests
{
    private static string Names(IEnumerable<Models.Nets.INetlistPart> parts) => string.Join(' ', parts.Select(p => p.Designator));

    private static Attachment Of(DesignIntent read, string part) => Assert.Single(read.Attachments, a => a.Part.Designator == part);

    // A step-down converter with two of its input capacitors at its pins and one drawn elsewhere.
    private static TestNetlist StepDown() => new TestNetlist()
        .With("IC1").With("C1", "10 uF").With("C2", "100 nF").With("C3", "10uF").With("L1", "4.7 uH").With("C4 C5", "22 µF").With("R1", "100k").With("R2", "10k")
        .Wire("*VIN", "IC1.VIN C1.1 C2.1").Wire("*VIN", "C3.1").Wire("SW", "IC1.SW L1.1").Wire("*3V3", "L1.2 C4.1 C5.1 R1.1")
        .Wire("FB", "R1.2 R2.1 IC1.FB").Wire("*GND", "IC1.GND C1.2 C2.2 C3.2 C4.2 C5.2 R2.2");

    [Fact]
    public void A_converters_loop_is_found_with_the_capacitors_wired_at_its_pins_and_what_it_makes()
    {
        var read = DesignIntent.Read(StepDown());
        var loop = Assert.Single(read.Loops);
        Assert.Equal(("SW", "VIN", "GND", "3V3"), (loop.Node.Name, loop.Supply.Name, loop.Return.Name, loop.Output?.Name));
        Assert.Equal(("C2 C1", Evidence.Drawn), (Names(loop.Capacitors), loop.Evidence));       // the smallest is to be nearest
        Assert.Equal("C4 C5", Names(loop.OutputCapacitors));

        Assert.Equal(("IC1", AttachmentKind.Decoupling), (Of(read, "C1").Anchor.Designator, Of(read, "C1").Kind));
        Assert.Equal(("IC1", AttachmentKind.Power), (Of(read, "L1").Anchor.Designator, Of(read, "L1").Kind));
        Assert.Equal(("L1", AttachmentKind.Output), (Of(read, "C4").Anchor.Designator, Of(read, "C4").Kind));
        Assert.Equal(("IC1", "FB", AttachmentKind.Support), (Of(read, "R2").Anchor.Designator, Of(read, "R2").Net.Name, Of(read, "R2").Kind));

        var made = Assert.Single(read.Rails, r => r.Net.Name == "3V3");
        Assert.Equal((3.3, "IC1", 44), (made.Volts, Names(made.Sources), Math.Round(made.Farads * 1e6)));
    }

    [Fact]
    public void Two_transistors_share_the_capacitors_across_their_supply_when_none_are_drawn_at_them()
    {
        var read = DesignIntent.Read(new TestNetlist().With("Q1 Q2").With("IC1").With("J1").OnSheet("Bulk").With("C1 C2", "10 uF")
            .Wire("*VBATT", "Q1.D").Wire("PHASE", "Q1.S Q2.D J1.1").Wire("*GND", "Q2.S IC1.GND").Wire("GH", "IC1.HO Q1.G").Wire("GL", "IC1.LO Q2.G")
            .Wire("*VBATT", "C1.1 C2.1").Wire("*GND", "C1.2 C2.2"));
        var loop = Assert.Single(read.Loops);
        Assert.Equal(("PHASE", "Q1 Q2", "C1 C2", Evidence.Circuit), (loop.Node.Name, Names(loop.Switches), Names(loop.Capacitors), loop.Evidence));
        Assert.Null(loop.Inductor);
        Assert.Empty(read.Attachments);         // where they go is for the loops that share them to settle
    }

    [Fact]
    public void A_step_up_converter_switches_its_output_through_the_diode()
    {
        var read = DesignIntent.Read(new TestNetlist().With("IC1").With("L1", "10 uH").With("D1").With("C1 C2", "10 uF").With("R1 R2")
            .Wire("*5V", "IC1.VIN C1.1 L1.1").Wire("LX", "IC1.SW L1.2 D1.A").Wire("*12V", "D1.K C2.1 R1.1").Wire("FB", "R1.2 R2.1 IC1.FB").Wire("*GND", "IC1.GND C1.2 C2.2 R2.2"));
        var loop = Assert.Single(read.Loops);
        Assert.Equal(("12V", "IC1 D1", "C2", "12V"), (loop.Supply.Name, Names(loop.Switches), Names(loop.Capacitors), loop.Output?.Name));
        Assert.Equal("IC1", Of(read, "C1").Anchor.Designator);
    }

    [Fact]
    public void An_inductor_in_a_filter_or_at_an_antenna_is_no_converter()
    {
        var read = DesignIntent.Read(new TestNetlist().With("IC1").With("L1", "10 uH").With("L2", "3.3 nH").With("C1 C2", "1 uF").With("C3", "2 pF").With("J1")
            .Wire("*5V", "L1.1 C1.1").Wire("AVDD", "L1.2 IC1.AVDD C2.1").Wire("RF", "IC1.4 L2.1").Wire("ANT", "L2.2 C3.1 J1.1").Wire("*GND", "IC1.GND C1.2 C2.2 C3.2"));
        Assert.Empty(read.Loops);
        Assert.Equal("IC1", Of(read, "C2").Anchor.Designator);
    }

    [Fact]
    public void A_capacitor_belongs_to_the_chip_it_is_wired_to_and_not_to_others_on_its_supply()
    {
        var read = DesignIntent.Read(new TestNetlist().With("IC1 IC2").With("C1 C2", "100n").With("J1")
            .Wire("*3V3", "IC1.1 J1.1").Wire("*3V3", "IC2.8 C1.1").Wire("*3V3", "IC1.14 C2.1").Wire("*GND", "IC1.7 IC2.4 C1.2 C2.2 J1.2").Wire("A", "IC1.2 IC2.2"));
        Assert.Equal(("IC2", "8", Evidence.Drawn), (Of(read, "C1").Anchor.Designator, Of(read, "C1").Pins.Single().PinDesignator, Of(read, "C1").Evidence));
        Assert.Equal(("IC1", "14"), (Of(read, "C2").Anchor.Designator, Of(read, "C2").Pins.Single().PinDesignator));
    }

    [Fact]
    public void Protection_goes_to_the_connector_series_resistors_to_what_drives_them_and_parts_behind_others_along()
    {
        var read = DesignIntent.Read(new TestNetlist().With("IC1 IC2").With("J1").With("D1").With("R1", "33R").With("R2", "4k7").With("R3", "1k").With("C1", "1 nF")
            .Wire("RAW", "J1.1 D1.1 IC1.3").Wire("*GND", "D1.2 IC1.GND IC2.GND C1.2").Wire("OUT", "R1.1 IC1.TXD").Wire("IN", "R1.2 IC2.RXD").Wire("*3V3", "R2.1 IC1.VCC").Wire("SDA", "R2.2 IC1.5 IC2.5")
            .Wire("COMP", "IC1.COMP R3.1").Wire("MID", "R3.2 C1.1"));
        Assert.Equal(("J1", AttachmentKind.Protection), (Of(read, "D1").Anchor.Designator, Of(read, "D1").Kind));
        Assert.Equal(("IC1", AttachmentKind.Series), (Of(read, "R1").Anchor.Designator, Of(read, "R1").Kind));
        Assert.Equal(AttachmentKind.Pull, Of(read, "R2").Kind);
        Assert.Equal(("IC1", 1), (Of(read, "R3").Anchor.Designator, Of(read, "R3").Steps));
        Assert.Equal(("IC1", 2), (Of(read, "C1").Anchor.Designator, Of(read, "C1").Steps));
    }

    [Fact]
    public void Signals_between_the_same_parts_are_a_bundle_through_the_resistors_in_their_way()
    {
        var read = DesignIntent.Read(new TestNetlist().With("IC1").With("R1").OnSheet("Memory").With("IC2")
            .Wire("D0", "IC1.1 R1.1").Wire("D0R", "R1.2 IC2.1").Wire("D1", "IC1.2 IC2.2").Wire("D2", "IC1.3 IC2.3").Wire("*GND", "IC1.4 IC2.4"));
        var bundle = Assert.Single(read.Bundles);
        Assert.Equal((true, 3), (bundle.ByParts, bundle.Paths.Count));
        Assert.Equal(["IC1", "IC2"], bundle.Between);
        Assert.Contains(bundle.Paths, p => p.Nets.Count == 2 && Names(p.Through) == "R1");
    }

    [Fact]
    public void What_is_told_goes_before_what_is_read()
    {
        var options = new IntentOptions
        {
            Attach = new Dictionary<string, string> { ["C1"] = "L1", ["R2"] = "" },
            Role = n => n.Name == "FB" ? NetRole.Power : null,
            Kind = p => p.Designator == "C5" ? PartKind.Other : null,
        };
        var list = StepDown();
        var read = DesignIntent.Read(list, options);
        Assert.Equal(("L1", Evidence.Told), (Of(read, "C1").Anchor.Designator, Of(read, "C1").Evidence));
        Assert.DoesNotContain(read.Attachments, a => a.Part.Designator is "R2" or "C5");
        Assert.Equal(NetRole.Power, read.RoleOf(list.Nets.First(n => n.Name == "FB")));
    }

    [Theory]
    [InlineData("10 µF", 'F', 10e-6)]
    [InlineData("4.7uH", 'H', 4.7e-6)]
    [InlineData("100n", 'F', 100e-9)]
    [InlineData("4,7k", 'R', 4700.0)]
    [InlineData("10 uF 25V", 'F', 10e-6)]
    [InlineData("10 uF", 'H', null)]
    [InlineData("744311470", 'H', null)]
    public void Values_are_read_as_they_are_written(string text, char unit, double? expected)
    {
        var value = PartKinds.Value(text, unit);
        if (expected is { } e) Assert.Equal(e, value!.Value, e * 1e-9);
        else Assert.Null(value);
    }

    [Theory]
    [InlineData("3V3", 3.3)]
    [InlineData("-5VA", -5.0)]
    [InlineData("12V5", 12.5)]
    [InlineData("MCU_3V3", 3.3)]
    [InlineData("+1.8V", 1.8)]
    [InlineData("VBATT", null)]
    public void Supplies_tell_their_voltage(string name, double? expected) => Assert.Equal(expected, PartKinds.VoltsOf(name));
}
