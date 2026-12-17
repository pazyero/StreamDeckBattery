using Xunit;

public sealed class RazerSynapseBatteryReaderTests
{
    [Fact]
    public void ParsesBatteryLevelFromSerializedConnectedDevices()
    {
        const string line =
            "{\"key\":\"connectedDevices\",\"newValue\":\"[{\\\"productId\\\":167,\\\"powerStatus\\\":{\\\"level\\\":96}}]\"}";

        var parsed = RazerSynapseBatteryReader.TryParseBatteryRecord(line, out var batteryLevel);

        Assert.True(parsed);
        Assert.Equal(96, batteryLevel);
    }

    [Fact]
    public void ParsesBatteryLevelFromObjectConnectedDevices()
    {
        const string line =
            "{\"key\":\"connectedDevices\",\"newValue\":{\"productId\":168,\"powerStatus\":{\"level\":\"47\"}}}";

        var parsed = RazerSynapseBatteryReader.TryParseBatteryRecord(line, out var batteryLevel);

        Assert.True(parsed);
        Assert.Equal(47, batteryLevel);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(101)]
    public void RejectsBatteryLevelsOutsidePercentageRange(int batteryLevel)
    {
        var line =
            $"{{\"key\":\"connectedDevices\",\"newValue\":{{\"productId\":167,\"powerStatus\":{{\"level\":{batteryLevel}}}}}}}";

        Assert.False(RazerSynapseBatteryReader.TryParseBatteryRecord(line, out _));
    }

    [Fact]
    public void RejectsUnrelatedDevice()
    {
        const string line =
            "{\"key\":\"connectedDevices\",\"newValue\":{\"productId\":166,\"powerStatus\":{\"level\":80}}}";

        Assert.False(RazerSynapseBatteryReader.TryParseBatteryRecord(line, out _));
    }

    [Fact]
    public void RejectsMalformedEventJson()
    {
        const string line = "{\"key\":\"connectedDevices\",\"newValue\":";

        Assert.False(RazerSynapseBatteryReader.TryParseBatteryRecord(line, out _));
    }
}
