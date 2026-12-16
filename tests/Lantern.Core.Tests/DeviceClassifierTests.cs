using System.Net.NetworkInformation;
using Lantern.Core.Devices;

namespace Lantern.Core.Tests;

public sealed class DeviceClassifierTests
{
    private static PhysicalAddress Mac(string hex) => PhysicalAddress.Parse(hex);

    [Theory]
    [InlineData("Islams-iPhone", DeviceKind.Mobile)]
    [InlineData("Redmi-Note-12", DeviceKind.Mobile)]
    [InlineData("Galaxy-S23", DeviceKind.Mobile)]
    [InlineData("android-9f3a1b2c4d5e6f70", DeviceKind.Mobile)]
    [InlineData("iPad-Pro", DeviceKind.Tablet)]
    [InlineData("Galaxy-Tab-S8", DeviceKind.Tablet)]
    [InlineData("Apple-Watch", DeviceKind.Watch)]
    [InlineData("LAPTOP-8F2K1QX", DeviceKind.Laptop)]
    [InlineData("DESKTOP-ABC123", DeviceKind.Desktop)]
    [InlineData("Islams-MacBook-Pro", DeviceKind.Laptop)]
    [InlineData("Living-Room-TV", DeviceKind.Television)]
    [InlineData("Samsung-TV", DeviceKind.Television)]
    [InlineData("PS5-1234", DeviceKind.Console)]
    [InlineData("HP-LaserJet-400", DeviceKind.Printer)]
    [InlineData("Hall-Camera", DeviceKind.Camera)]
    [InlineData("Echo-Dot", DeviceKind.Speaker)]
    [InlineData("HG8245Q2", DeviceKind.Router)]
    [InlineData("esp32-ab12", DeviceKind.SmartHome)]
    [InlineData("Nassers-laptop", DeviceKind.Laptop)]
    [InlineData("zzz", DeviceKind.Unknown)]
    [InlineData(null, DeviceKind.Unknown)]
    public void ClassifyName_RecognisesCommonNames(string? name, DeviceKind expected)
    {
        Assert.Equal(expected, DeviceClassifier.ClassifyName(name));
    }

    [Fact]
    public void Identify_PrefersNamesOverVendorHints()
    {
        // Apple MAC but the host name says it is a Mac laptop.
        var identity = DeviceClassifier.Identify(null, "Islams-MacBook-Pro", Mac("F01898112233"));
        Assert.Equal(DeviceKind.Laptop, identity.Kind);
        Assert.Equal("Apple", identity.Vendor);
    }

    [Fact]
    public void Identify_UsesVendorWhenThereIsNoName()
    {
        var identity = DeviceClassifier.Identify(null, null, Mac("B827EB010203"));
        Assert.Equal(DeviceKind.Desktop, identity.Kind);
        Assert.Equal("Raspberry Pi computer", identity.FriendlyName);
    }

    [Fact]
    public void Identify_TreatsRandomPrivateAddressesAsPhones()
    {
        var identity = DeviceClassifier.Identify(null, null, Mac("E261190DBD54"));
        Assert.Equal(DeviceKind.Mobile, identity.Kind);
        Assert.Equal("Phone or tablet (private address)", identity.FriendlyName);
    }

    [Fact]
    public void Identify_UserAliasWinsOverHostName()
    {
        var identity = DeviceClassifier.Identify("Bedroom TV", "android-0123456789abcdef", null);
        Assert.Equal(DeviceKind.Television, identity.Kind);
    }

    [Fact]
    public void Identify_LocalComputerIsAlwaysAComputer()
    {
        var identity = DeviceClassifier.Identify(null, null, null, isLocalDevice: true);
        Assert.Equal(DeviceKind.Laptop, identity.Kind);
        Assert.Equal("This computer", identity.FriendlyName);
    }

    [Fact]
    public void Identify_UnknownEverythingFallsBackToUnknownDevice()
    {
        var identity = DeviceClassifier.Identify(null, null, null);
        Assert.Equal(DeviceKind.Unknown, identity.Kind);
        Assert.Equal("Unknown device", identity.FriendlyName);
    }

    [Theory]
    [InlineData("Islams-iPhone.local", "Islams iPhone")]
    [InlineData("android-9f3a1b2c4d5e6f70", "Android phone")]
    [InlineData("DESKTOP-ABC123", "DESKTOP-ABC123")]
    [InlineData("Living_Room_TV", "Living Room TV")]
    [InlineData("  ", null)]
    public void CleanHostName_MakesNamesReadable(string input, string? expected)
    {
        Assert.Equal(expected, DeviceClassifier.CleanHostName(input));
    }

    [Fact]
    public void VendorDatabase_IgnoresPrivateAndMulticastAddresses()
    {
        var db = VendorDatabase.Default;
        Assert.NotNull(db.Lookup(Mac("F01898112233")));
        Assert.Null(db.Lookup(Mac("F21898112233"))); // locally administered bit set
        Assert.Null(db.Lookup(Mac("F11898112233"))); // multicast bit set
        Assert.Null(db.Lookup("not a mac"));
        Assert.Equal("Apple", db.Lookup("F0:18:98:11:22:33")?.Name);
    }

    [Fact]
    public void VendorDatabase_LoadsIeeeCsvAndWiresharkFiles()
    {
        var dir = Path.Combine(Path.GetTempPath(), "lantern-oui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var csv = Path.Combine(dir, "oui.csv");
            File.WriteAllText(
                csv,
                "Registry,Assignment,Organization Name,Organization Address\n" +
                "MA-L,00BBCC,\"Acme Widgets, Inc.\",Somewhere\n" +
                "garbage line\n");
            var manuf = Path.Combine(dir, "manuf");
            File.WriteAllText(manuf, "# comment\n3C:EE:FF\tShort\tLong Vendor Name Ltd\n");

            var db = new VendorDatabase();
            Assert.Equal(1, db.LoadFile(csv));
            Assert.Equal(1, db.LoadFile(manuf));
            Assert.Equal("Acme Widgets", db.Lookup(Mac("00BBCC000001"))?.Name);
            Assert.Equal("Long Vendor Name", db.Lookup(Mac("3CEEFF000001"))?.Name);
            Assert.Equal(0, db.LoadFile(Path.Combine(dir, "missing.csv")));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
