using System.Buffers.Binary;
using System.Text;
using HearingAids.Core.Protocol;
using Xunit;

namespace HearingAids.Core.Tests;

public sealed class UsbmuxdProtocolTests
{
    [Theory]
    [InlineData((ushort)49420, (ushort)3265)]   // 0xC10C -> 0x0CC1
    [InlineData((ushort)22, (ushort)5632)]      // 0x0016 -> 0x1600
    [InlineData((ushort)8080, (ushort)36895)]   // 0x1F90 -> 0x901F
    public void ToNetworkPort_SwapsBytesForAppleUsbmuxdConnect(ushort hostPort, ushort expectedNetworkOrder)
    {
        Assert.Equal(expectedNetworkOrder, UsbmuxdProtocol.ToNetworkPort(hostPort));
    }

    [Fact]
    public void BuildConnectPacket_EncodesPlistHeaderAndBigEndianPort()
    {
        var packet = UsbmuxdProtocol.BuildConnectPacket(tag: 7, deviceId: 12, hostPort: 49420);

        Assert.True(packet.Length > 16);
        uint totalLen = BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(0, 4));
        uint version = BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(4, 4));
        uint msgType = BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(8, 4));
        uint tag = BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(12, 4));

        Assert.Equal((uint)packet.Length, totalLen);
        Assert.Equal(1u, version);  // Plist protocol version 1
        Assert.Equal(8u, msgType);  // MessageType Plist = 8
        Assert.Equal(7u, tag);

        var xml = Encoding.UTF8.GetString(packet.AsSpan(16));
        Assert.Contains("<string>Connect</string>", xml);
        Assert.Contains("<key>DeviceID</key><integer>12</integer>", xml);
        Assert.Contains("<key>PortNumber</key><integer>3265</integer>", xml);
    }

    [Fact]
    public void ParseEvent_ExtractsAttachedUsbDevice_Detached_AndResultCode()
    {
        const string attachedPlist = """
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
                <key>DeviceID</key>
                <integer>42</integer>
                <key>MessageType</key>
                <string>Attached</string>
                <key>Properties</key>
                <dict>
                    <key>ConnectionType</key>
                    <string>USB</string>
                    <key>DeviceID</key>
                    <integer>42</integer>
                    <key>ProductID</key>
                    <integer>4776</integer>
                    <key>SerialNumber</key>
                    <string>00008110-001234567890ABCD</string>
                </dict>
            </dict>
            </plist>
            """;

        var attached = UsbmuxdProtocol.ParsePlistPayload(attachedPlist);
        var dev = Assert.IsType<UsbmuxdDeviceAttached>(attached);
        Assert.Equal(42, dev.DeviceId);
        Assert.Equal("USB", dev.ConnectionType);
        Assert.Equal("00008110-001234567890ABCD", dev.SerialNumber);

        const string wifiAttachedPlist = """
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0">
            <dict>
                <key>DeviceID</key><integer>99</integer>
                <key>MessageType</key><string>Attached</string>
                <key>Properties</key>
                <dict>
                    <key>ConnectionType</key><string>Network</string>
                    <key>SerialNumber</key><string>WIFI-DEVICE</string>
                </dict>
            </dict>
            </plist>
            """;
        var wifiDev = Assert.IsType<UsbmuxdDeviceAttached>(UsbmuxdProtocol.ParsePlistPayload(wifiAttachedPlist));
        Assert.False(wifiDev.IsUsb);

        const string resultPlist = """
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0">
            <dict>
                <key>MessageType</key><string>Result</string>
                <key>Number</key><integer>3</integer>
            </dict>
            </plist>
            """;
        var res = Assert.IsType<UsbmuxdResult>(UsbmuxdProtocol.ParsePlistPayload(resultPlist));
        Assert.Equal(3, res.ResultCode); // ConnectionRefused
    }

    [Fact]
    public void BugM5_ParseAttached_MissingConnectionType_IsNotTreatedAsUsb()
    {
        const string missingConnTypePlist = """
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0">
            <dict>
                <key>DeviceID</key><integer>55</integer>
                <key>MessageType</key><string>Attached</string>
                <key>Properties</key>
                <dict>
                    <key>SerialNumber</key><string>UNKNOWN-CONN</string>
                </dict>
            </dict>
            </plist>
            """;

        var dev = Assert.IsType<UsbmuxdDeviceAttached>(UsbmuxdProtocol.ParsePlistPayload(missingConnTypePlist));
        Assert.False(dev.IsUsb);
    }
}
