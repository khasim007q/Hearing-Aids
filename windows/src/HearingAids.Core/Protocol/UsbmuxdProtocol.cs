using System.Buffers.Binary;
using System.Net;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace HearingAids.Core.Protocol;

public abstract record UsbmuxdMessage;

public sealed record UsbmuxdResult(int ResultCode) : UsbmuxdMessage;

public sealed record UsbmuxdDeviceAttached(
    int DeviceId,
    string ConnectionType,
    string SerialNumber,
    int ProductId) : UsbmuxdMessage
{
    public bool IsUsb => string.Equals(ConnectionType, "USB", StringComparison.OrdinalIgnoreCase);
}

public sealed record UsbmuxdDeviceDetached(int DeviceId) : UsbmuxdMessage;

public sealed record UsbmuxdUnknown(string RawMessageType) : UsbmuxdMessage;

public static class UsbmuxdProtocol
{
    public const string DefaultHost = "127.0.0.1";
    public const int DefaultPort = 27015;
    public const uint PlistVersion = 1;
    public const uint MessageTypePlist = 8;
    public const int HeaderLength = 16;

    /// <summary>
    /// Apple usbmuxd Connect requests require PortNumber encoded in network byte order (big-endian uint16).
    /// </summary>
    public static ushort ToNetworkPort(ushort hostPort)
    {
        return unchecked((ushort)IPAddress.HostToNetworkOrder(unchecked((short)hostPort)));
    }

    public static byte[] BuildListenPacket(uint tag)
    {
        const string plist = """
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
            <key>ClientVersionString</key><string>HearingAids-1.0</string>
            <key>MessageType</key><string>Listen</string>
            <key>ProgName</key><string>HearingAids</string>
            </dict>
            </plist>
            """;
        return WrapPlistPacket(tag, plist);
    }

    public static byte[] BuildConnectPacket(uint tag, int deviceId, ushort hostPort)
    {
        ushort netPort = ToNetworkPort(hostPort);
        string plist = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
            <key>ClientVersionString</key><string>HearingAids-1.0</string>
            <key>DeviceID</key><integer>{deviceId}</integer>
            <key>MessageType</key><string>Connect</string>
            <key>PortNumber</key><integer>{netPort}</integer>
            <key>ProgName</key><string>HearingAids</string>
            </dict>
            </plist>
            """;
        return WrapPlistPacket(tag, plist);
    }

    public static byte[] WrapPlistPacket(uint tag, string xmlPlist)
    {
        byte[] payload = Encoding.UTF8.GetBytes(xmlPlist);
        uint totalLength = (uint)(HeaderLength + payload.Length);
        var packet = new byte[totalLength];
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(0, 4), totalLength);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4, 4), PlistVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(8, 4), MessageTypePlist);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(12, 4), tag);
        payload.CopyTo(packet.AsSpan(HeaderLength));
        return packet;
    }

    public static UsbmuxdMessage ParsePlistPayload(string xml)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Ignore,
            XmlResolver = null
        };
        using var sr = new StringReader(xml);
        using var reader = XmlReader.Create(sr, settings);
        var doc = XDocument.Load(reader);
        var rootDict = doc.Root?.Element("dict")
            ?? throw new FormatException("Invalid usbmuxd plist: missing root <dict>.");

        var entries = ReadDict(rootDict);
        string msgType = entries.TryGetValue("MessageType", out var mt) ? mt.Value : string.Empty;

        switch (msgType)
        {
            case "Result":
            {
                int code = entries.TryGetValue("Number", out var numEl) && int.TryParse(numEl.Value, out var parsed)
                    ? parsed
                    : -1;
                return new UsbmuxdResult(code);
            }
            case "Attached":
            {
                int devId = entries.TryGetValue("DeviceID", out var idEl) && int.TryParse(idEl.Value, out var parsedId)
                    ? parsedId
                    : 0;
                string connType = string.Empty;
                string serial = string.Empty;
                int productId = 0;

                if (entries.TryGetValue("Properties", out var propsEl) && propsEl.Name == "dict")
                {
                    var props = ReadDict(propsEl);
                    if (props.TryGetValue("ConnectionType", out var ctEl))
                        connType = ctEl.Value;
                    if (props.TryGetValue("SerialNumber", out var snEl))
                        serial = snEl.Value;
                    if (props.TryGetValue("ProductID", out var pidEl) && int.TryParse(pidEl.Value, out var parsedPid))
                        productId = parsedPid;
                    if (devId == 0 && props.TryGetValue("DeviceID", out var pIdEl) && int.TryParse(pIdEl.Value, out var pDevId))
                        devId = pDevId;
                }

                return new UsbmuxdDeviceAttached(devId, connType, serial, productId);
            }
            case "Detached":
            {
                int devId = entries.TryGetValue("DeviceID", out var idEl) && int.TryParse(idEl.Value, out var parsedId)
                    ? parsedId
                    : 0;
                return new UsbmuxdDeviceDetached(devId);
            }
            default:
                return new UsbmuxdUnknown(msgType);
        }
    }

    private static Dictionary<string, XElement> ReadDict(XElement dictElement)
    {
        var map = new Dictionary<string, XElement>(StringComparer.Ordinal);
        var children = dictElement.Elements().ToList();
        for (int i = 0; i + 1 < children.Count; i += 2)
        {
            if (children[i].Name == "key")
                map[children[i].Value] = children[i + 1];
        }

        return map;
    }
}
