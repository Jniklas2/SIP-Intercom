using SipIntercom.Core;

namespace SipIntercom.Core.Tests;

public class VideoPacketLossTests
{
    [Theory]
    [InlineData(100, 101, false)]   // next packet
    [InlineData(100, 102, true)]    // one lost
    [InlineData(100, 150, true)]    // several lost
    [InlineData(65535, 0, false)]   // wrap-around
    [InlineData(65535, 1, true)]    // lost across the wrap-around
    [InlineData(100, 100, false)]   // repeated
    [InlineData(100, 99, false)]    // reordered
    public void DetectsGapsInSequenceNumbers(int last, int current, bool gap) =>
        Assert.Equal(gap, IntercomPhone.IsSequenceGap((ushort)last, (ushort)current));
}
