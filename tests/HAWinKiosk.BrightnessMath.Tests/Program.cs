// Dependency-free tests: dotnet run --project tests/HAWinKiosk.BrightnessMath.Tests
using HAWinKiosk.Mqtt;

static void Equal<T>(T expected, T actual, string name)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new Exception($"{name}: expected {expected}, got {actual}");
    Console.WriteLine($"PASS {name}");
}

Equal(100u, BrightnessMath.ToNative(100, 0, 100), "100% standard range");
Equal(25u, BrightnessMath.ToNative(25, 0, 100), "25% standard range");
Equal(1u, BrightnessMath.ToNative(1, 0, 100), "1% standard range");
Equal(25u, BrightnessMath.ToNative(10, 0, 250), "10% on a 250-step range");
Equal(10, BrightnessMath.ToPercent(25, 250), "Readback normalization");
Equal(1u, BrightnessMath.ToNative(1, 0, 10), "Never round positive command to zero");
Equal(0u, BrightnessMath.ToNative(0, 0, 10), "Explicit zero allowed by caller");
Equal(10u, BrightnessMath.ToNative(1, 10, 100), "Respect hardware minimum");
Equal(10, BrightnessMath.ToPercent(10, 100), "Report actual hardware minimum");
Equal(1, BrightnessMath.ToPercent(1, 1000), "Nonzero native read remains nonzero");
Equal(true, BrightnessMath.IsValidRange(0, 100, 100), "Valid range including high endpoint");
Equal(false, BrightnessMath.IsValidRange(0, 0, 0), "Reject zero maximum");
Equal(false, BrightnessMath.IsValidRange(20, 10, 100), "Reject value below minimum");
Equal(false, BrightnessMath.IsValidRange(0, 101, 100), "Reject value above maximum");
Equal<byte?>(10, BrightnessMath.NearestWmiLevel(1, [0, 10, 20, 100]), "WMI positive request avoids zero");
Equal<byte?>(0, BrightnessMath.NearestWmiLevel(0, [0, 10, 20, 100]), "WMI explicit zero");
Equal<byte?>(20, BrightnessMath.NearestWmiLevel(15, [0, 10, 20, 100]), "WMI ties choose brighter level");
Equal<byte?>(null, BrightnessMath.NearestWmiLevel(20, []), "WMI no advertised levels");
Console.WriteLine("All brightness conversion tests passed.");
