using System.Runtime.InteropServices;

namespace EarTrumpetNext.Audio.Interop;

internal static class CoreAudioGuids
{
    public static readonly Guid ClsidMMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    public static readonly Guid ClsidPolicyConfigClient = new("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9");

    public static readonly Guid IidIAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");
    public static readonly Guid IidIAudioMeterInformation = new("C02216F6-8C67-4B5B-9D00-D008E73E0064");
    public static readonly Guid IidIAudioSessionManager2 = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");

    // Win11 / Win10 21H2+
    public static readonly Guid IidAudioPolicyConfig21H2 = new("AB3D4648-E242-459F-B02F-541C70306324");
    // Win10 1803 - 21H1
    public static readonly Guid IidAudioPolicyConfigDownlevel = new("2A59116D-6C4F-45E0-A74F-707E3FEF9258");

    public static readonly Guid DevInterfaceAudioRender = new("E6327CAD-DCEC-4949-AE8A-991E976A79D2");

    // PKEY_Device_FriendlyName
    public static readonly PropertyKey PkeyDeviceFriendlyName = new(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 14);
    // PKEY_Device_DeviceDesc
    public static readonly PropertyKey PkeyDeviceDesc = new(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 2);
    // PKEY_DeviceInterface_FriendlyName
    public static readonly PropertyKey PkeyDeviceInterfaceFriendlyName = new(new Guid("026E516E-B814-414B-83CD-856D6FEF4822"), 2);
    // PKEY_DeviceClass_IconPath
    public static readonly PropertyKey PkeyDeviceClassIconPath = new(new Guid("259ABFFC-50A7-47CE-AF08-68C9A7D73366"), 12);

    // Context GUID for our own volume/mute changes so we can identify self-originated callbacks if needed
    public static readonly Guid EventContext = new("9E8C62B0-2B31-4C24-9A15-7B08F043E811");

    public static bool IsTrackedDeviceProperty(PropertyKey key)
    {
        return key.Equals(PkeyDeviceFriendlyName)
            || key.Equals(PkeyDeviceDesc)
            || key.Equals(PkeyDeviceInterfaceFriendlyName)
            || key.Equals(PkeyDeviceClassIconPath);
    }
}

[StructLayout(LayoutKind.Sequential)]
internal struct PropertyKey : IEquatable<PropertyKey>
{
    public Guid FmtId;
    public uint Pid;

    public PropertyKey(Guid fmtId, uint pid)
    {
        FmtId = fmtId;
        Pid = pid;
    }

    public bool Equals(PropertyKey other) => FmtId == other.FmtId && Pid == other.Pid;
    public override bool Equals(object? obj) => obj is PropertyKey other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(FmtId, Pid);
}
