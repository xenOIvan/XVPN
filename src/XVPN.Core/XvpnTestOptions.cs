using System.Text.Json.Serialization;

namespace XVPN.Core;

public sealed record XvpnTestOptions(
    int Interval = 10,
    int SpeedWeight = 55,
    int MinGain = 20,
    int MaxDelay = 0,
    int TestBatch = 12)
{
    [JsonIgnore]
    public bool IsValid =>
        Interval is 5 or 10 or 15 or 30 or 60 &&
        SpeedWeight is 0 or 25 or 55 or 75 or 100 &&
        MinGain is 0 or 5 or 10 or 20 or 30 or 40 or 50 &&
        MaxDelay is 0 or 100 or 200 or 500 &&
        TestBatch is 6 or 12 or 24 or 48;
}
