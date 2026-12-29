using TestProject.FileSystem;
using Xunit;

namespace TestProject.Tests.Unit;

/// <summary>
/// The device-name rule, tested once and thoroughly. PathGuard and SafeFileName each get a single wiring case.
/// Numbered names: first and last of each range, plus the nearest names that are NOT reserved.
/// </summary>
public sealed class ReservedDeviceNamesTests
{
    [Theory]
    [InlineData("CON")]
    [InlineData("PRN")]
    [InlineData("AUX")]
    [InlineData("NUL")]
    [InlineData("COM1")]
    [InlineData("COM9")]
    [InlineData("LPT1")]
    [InlineData("LPT9")]
    [InlineData("con.txt")]        // an extension doesn't help: Windows still opens the device
    [InlineData("COM1.tar.gz")]    // nor do several: the stem decides
    [InlineData("Lpt9")]           // any case
    public void Reserved(string name) => Assert.True(ReservedDeviceNames.IsReserved(name));

    [Theory]
    [InlineData("COM0")]           // just below the numbered range
    [InlineData("COM10")]          // just above it
    [InlineData("CONSOLE")]        // a reserved name as a prefix
    [InlineData("xcon")]           // ... and as a suffix
    [InlineData("CONIN$")]         // reserved by Windows, but outside the list this app enforces
    public void Not_reserved(string name) => Assert.False(ReservedDeviceNames.IsReserved(name));
}
