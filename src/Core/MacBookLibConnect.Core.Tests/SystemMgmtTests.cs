using core.audiamus.sysmgmt;

namespace MacBookLibConnect.Core.Tests;

/// <summary>
/// Plan Task 4 acceptance test. MACHINE-DEPENDENT: these assertions require the
/// macOS platform services (ioreg / diskutil) to work on the machine running the
/// tests — this suite runs only on the user's Mac, never in CI.
/// </summary>
public class SystemMgmtTests
{
    // IOPlatformUUID / volume UUIDs are reported as standard 8-4-4-4-12 UUID strings.
    private const string UuidPattern = "^[0-9A-Fa-f]{8}(-[0-9A-Fa-f]{4}){3}-[0-9A-Fa-f]{12}$";

    [Fact]
    public void GetCpuId_ReturnsNonEmptyPlatformUuid_ThisMac ()
    {
        string cpuId = HardwareId.GetCpuId ();
        Assert.False (string.IsNullOrWhiteSpace (cpuId), "IOPlatformUUID must be readable via ioreg on this Mac");
        Assert.Matches (UuidPattern, cpuId);
    }

    [Fact]
    public void GetMotherboardId_ReturnsNonEmptyPlatformUuid_ThisMac ()
    {
        // Q2 default: the motherboard component is the same IOPlatformUUID.
        string mbId = HardwareId.GetMotherboardId ();
        Assert.False (string.IsNullOrWhiteSpace (mbId));
        Assert.Matches (UuidPattern, mbId);
        Assert.Equal (HardwareId.GetCpuId (), mbId);
    }

    [Fact]
    public void GetDiskId_ReturnsNonEmptyBootVolumeUuid_ThisMac ()
    {
        string diskId = HardwareId.GetDiskId ();
        Assert.False (string.IsNullOrWhiteSpace (diskId), "boot-volume UUID must be readable via diskutil on this Mac");
        Assert.Matches (UuidPattern, diskId);
    }

    [Fact]
    public void PNPDeviceID_IsEmptyString_WmiHasNoMacEquivalent ()
    {
        // Documented deviation: the getConfigurationToken fallback is the empty
        // string; unreachable in practice because GetMotherboardId() is non-empty.
        Assert.Equal (string.Empty, MotherboardInfo.PNPDeviceID);
    }
}