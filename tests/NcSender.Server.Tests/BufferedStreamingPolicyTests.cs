using NcSender.Server.Connection;

namespace NcSender.Server.Tests;

public class BufferedStreamingPolicyTests
{
    [Theory]
    [InlineData("G1 X10 Y20 F500", true)]
    [InlineData("N120 G1 X10.25 Y-4 F800", true)]
    [InlineData("G2 X10 Y10 I5 J5 F400", true)]
    [InlineData("G3 X10 Y10 R5", true)]
    [InlineData("X10 Y20", true)]
    [InlineData("F500", false)]
    [InlineData("G1 F500", false)]
    [InlineData("G00 X10", true)]
    [InlineData("G01X10Y20F500", true)]
    [InlineData("G1 X10 Y20 (adaptive segment)", true)]
    [InlineData("G1 X10 Y20 ; adaptive segment", true)]
    [InlineData("G90", false)]
    [InlineData("G21", false)]
    [InlineData("G53 G0 X10", false)]
    [InlineData("G4 P1", false)]
    [InlineData("M3 S12000", false)]
    [InlineData("M8", false)]
    [InlineData("G1 X10 M8", false)]
    [InlineData("G1 X[#100] Y10", false)]
    [InlineData("$J=G21G91X10F1000", false)]
    [InlineData("(DONGLE:tool:1)", false)]
    [InlineData("G10 L2 P1 X0", false)]
    [InlineData("G1 X10 S1000", false)]
    [InlineData("G1 X10 E2", false)]
    [InlineData("G1 X10 (NCSENDER_PAUSE:tool check)", false)]
    [InlineData("G1 X10 (DONGLE_WAIT:tool)", false)]
    [InlineData("G1 X10 (PLUGIN:example:out 1 1)", false)]
    [InlineData("G1 X10 (GATE_ABORT_START)", false)]
    [InlineData("", false)]
    [InlineData("; comment only", false)]
    public void IsEligibleJobLine_OnlyAllowsSimpleMotionBlocks(string command, bool expected)
    {
        Assert.Equal(expected, BufferedStreamingPolicy.IsEligibleJobLine(command));
    }
}
