using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using ComPortBuddy.Models;
using Microsoft.Win32;

namespace ComPortBuddy.Services;

public static partial class ComPortScanner
{
    private static readonly Guid GuidDevClassPorts = new("4d36e978-e325-11ce-bfc1-08002be10318");
    private static readonly Guid GuidDevClassModem = new("4d36e96d-e325-11ce-bfc1-08002be10318");
    private static readonly Guid GuidDevInterfaceComPort = new("86e0d1e0-8089-11d0-9ce4-08003e301f73");

    private const uint DIGCF_PRESENT = 0x00000002;
    private const uint DIGCF_DEVICEINTERFACE = 0x00000010;

    private const uint SPDRP_DEVICEDESC = 0x00000000;
    private const uint SPDRP_SERVICE = 0x00000004;
    private const uint SPDRP_MFG = 0x0000000B;
    private const uint SPDRP_FRIENDLYNAME = 0x0000000C;

    private const uint DICS_FLAG_GLOBAL = 0x00000001;
    private const uint DIREG_DEV = 0x00000001;
    private const int KEY_READ = 0x20019;
    private const uint OPEN_EXISTING = 3;

    private const int ERROR_ACCESS_DENIED = 5;
    private const int ERROR_SHARING_VIOLATION = 32;

    [GeneratedRegex(@"\(COM(\d+)\)", RegexOptions.IgnoreCase)]
    private static partial Regex ComPortInNameRegex();

    [GeneratedRegex(@"^COM(\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex PureComPortRegex();

    [GeneratedRegex(@"VID_([0-9A-F]{4})&PID_([0-9A-F]{4})", RegexOptions.IgnoreCase)]
    private static partial Regex VidPidRegex();

    [GeneratedRegex(@"&MI_([0-9A-F]{2})", RegexOptions.IgnoreCase)]
    private static partial Regex MultiInterfaceRegex();

    public sealed record ScannedPortData(
        string PortName,
        int PortNumber,
        string DeviceKey,
        string DeviceInstanceId,
        string FriendlyDescription,
        string RawFriendlyName,
        string VidPid,
        string? SerialNumber,
        string Manufacturer,
        string ServiceName,
        PortCategory Category,
        bool? IsBusy);

    public static List<ScannedPortData> ScanActivePorts(bool checkBusyStatus)
    {
        // 1. Read authoritative active COM ports from HKLM\HARDWARE\DEVICEMAP\SERIALCOMM
        var activePortNames = ReadSerialCommMap();

        // 2. Collect PnP device details via SetupAPI
        var pnpByPort = new Dictionary<string, PnpPortEntry>(StringComparer.OrdinalIgnoreCase);
        CollectFromClass(GuidDevClassPorts, isInterface: false, pnpByPort);
        CollectFromClass(GuidDevClassModem, isInterface: false, pnpByPort);
        CollectFromClass(GuidDevInterfaceComPort, isInterface: true, pnpByPort);

        // Merge port names (authoritative SERIALCOMM + any present USB PnP port)
        var allPorts = new HashSet<string>(activePortNames.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var kvp in pnpByPort)
        {
            // Only add if SERIALCOMM was somehow empty or also lists it; SERIALCOMM is the live kernel map
            if (activePortNames.Count == 0 || activePortNames.ContainsKey(kvp.Key))
            {
                allPorts.Add(kvp.Key);
            }
        }

        var results = new List<ScannedPortData>(allPorts.Count);

        foreach (var portName in allPorts)
        {
            var upperPort = portName.Trim().ToUpperInvariant();
            int portNum = ParsePortNumber(upperPort);
            if (portNum < 0)
                continue;

            if (pnpByPort.TryGetValue(upperPort, out var pnp))
            {
                var category = ClassifyPort(pnp.InstanceId, pnp.ServiceName, activePortNames.GetValueOrDefault(upperPort));
                var (vidPid, serialNumber, deviceKey) = ExtractIdentity(upperPort, pnp.InstanceId, pnp.ParentInstanceId);
                var cleanDesc = BuildFriendlyDescription(upperPort, pnp.FriendlyName, pnp.DeviceDesc, vidPid, category);

                bool? isBusy = null;
                if (SerialPortSession.IsOpenedByComPortBuddy(upperPort))
                {
                    isBusy = false;
                }
                else if (checkBusyStatus && category != PortCategory.Bluetooth)
                {
                    isBusy = ProbeIsPortBusy(upperPort);
                }

                results.Add(new ScannedPortData(
                    PortName: upperPort,
                    PortNumber: portNum,
                    DeviceKey: deviceKey,
                    DeviceInstanceId: pnp.InstanceId,
                    FriendlyDescription: cleanDesc,
                    RawFriendlyName: string.IsNullOrWhiteSpace(pnp.FriendlyName) ? pnp.DeviceDesc : pnp.FriendlyName,
                    VidPid: vidPid,
                    SerialNumber: serialNumber,
                    Manufacturer: pnp.Manufacturer,
                    ServiceName: pnp.ServiceName,
                    Category: category,
                    IsBusy: isBusy));
            }
            else
            {
                // Non-PnP / virtual kernel serial device (e.g. com0com or legacy driver)
                var kernelDev = activePortNames.GetValueOrDefault(upperPort) ?? upperPort;
                var category = kernelDev.Contains("BthModem", StringComparison.OrdinalIgnoreCase)
                    ? PortCategory.Bluetooth
                    : kernelDev.Contains("Serial", StringComparison.OrdinalIgnoreCase)
                        ? PortCategory.System
                        : PortCategory.Usb;

                bool? isBusy = (checkBusyStatus && category != PortCategory.Bluetooth)
                    ? ProbeIsPortBusy(upperPort)
                    : null;

                results.Add(new ScannedPortData(
                    PortName: upperPort,
                    PortNumber: portNum,
                    DeviceKey: $"VIRTUAL|{kernelDev}|{upperPort}",
                    DeviceInstanceId: kernelDev,
                    FriendlyDescription: $"Virtual / Serial Port ({kernelDev.Split('\\').LastOrDefault() ?? upperPort})",
                    RawFriendlyName: $"{kernelDev} ({upperPort})",
                    VidPid: string.Empty,
                    SerialNumber: null,
                    Manufacturer: string.Empty,
                    ServiceName: string.Empty,
                    Category: category,
                    IsBusy: isBusy));
            }
        }

        results.Sort((a, b) => a.PortNumber.CompareTo(b.PortNumber));
        return results;
    }

    public static bool? ProbeIsPortBusy(string portName)
    {
        // Zero desired access (0) checks kernel handle exclusivity without touching DCB / DTR / RTS lines!
        IntPtr handle = CreateFileW(
            @"\\.\" + portName,
            dwDesiredAccess: 0,
            dwShareMode: 0,
            lpSecurityAttributes: IntPtr.Zero,
            dwCreationDisposition: OPEN_EXISTING,
            dwFlagsAndAttributes: 0,
            hTemplateFile: IntPtr.Zero);

        if (handle == new IntPtr(-1))
        {
            int err = Marshal.GetLastWin32Error();
            if (err is ERROR_ACCESS_DENIED or ERROR_SHARING_VIOLATION)
                return true;
            return null;
        }

        CloseHandle(handle);
        return false;
    }

    private static Dictionary<string, string> ReadSerialCommMap()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM", writable: false);
            if (key is null) return map;

            foreach (var valueName in key.GetValueNames())
            {
                if (key.GetValue(valueName) is string portName && !string.IsNullOrWhiteSpace(portName))
                {
                    map[portName.Trim()] = valueName;
                }
            }
        }
        catch
        {
            // Ignore unexpected registry errors
        }

        return map;
    }

    private sealed record PnpPortEntry(
        string PortName,
        string InstanceId,
        string? ParentInstanceId,
        string FriendlyName,
        string DeviceDesc,
        string Manufacturer,
        string ServiceName);

    private static void CollectFromClass(Guid guid, bool isInterface, Dictionary<string, PnpPortEntry> target)
    {
        uint flags = isInterface ? (DIGCF_PRESENT | DIGCF_DEVICEINTERFACE) : DIGCF_PRESENT;
        IntPtr hDevInfo = SetupDiGetClassDevsW(ref guid, null, IntPtr.Zero, flags);
        if (hDevInfo == IntPtr.Zero || hDevInfo == new IntPtr(-1))
            return;

        try
        {
            uint index = 0;
            while (true)
            {
                var devInfo = new SP_DEVINFO_DATA
                {
                    cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>()
                };

                if (!SetupDiEnumDeviceInfo(hDevInfo, index, ref devInfo))
                    break;

                index++;

                string friendlyName = GetStringProperty(hDevInfo, ref devInfo, SPDRP_FRIENDLYNAME);
                string portName = ReadPortNameFromDevRegKey(hDevInfo, ref devInfo);

                if (string.IsNullOrWhiteSpace(portName) && !string.IsNullOrWhiteSpace(friendlyName))
                {
                    var m = ComPortInNameRegex().Match(friendlyName);
                    if (m.Success)
                        portName = "COM" + m.Groups[1].Value;
                }

                if (string.IsNullOrWhiteSpace(portName) || !portName.StartsWith("COM", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (target.ContainsKey(portName))
                    continue;

                string deviceDesc = GetStringProperty(hDevInfo, ref devInfo, SPDRP_DEVICEDESC);
                string mfg = GetStringProperty(hDevInfo, ref devInfo, SPDRP_MFG);
                string service = GetStringProperty(hDevInfo, ref devInfo, SPDRP_SERVICE);
                string instanceId = GetDeviceInstanceId(hDevInfo, ref devInfo);
                string? parentInstanceId = GetParentInstanceId(devInfo.DevInst);

                target[portName] = new PnpPortEntry(
                    PortName: portName.ToUpperInvariant(),
                    InstanceId: instanceId,
                    ParentInstanceId: parentInstanceId,
                    FriendlyName: friendlyName,
                    DeviceDesc: deviceDesc,
                    Manufacturer: mfg,
                    ServiceName: service);
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(hDevInfo);
        }
    }

    private static string ReadPortNameFromDevRegKey(IntPtr hDevInfo, ref SP_DEVINFO_DATA devInfo)
    {
        IntPtr hKey = SetupDiOpenDevRegKey(hDevInfo, ref devInfo, DICS_FLAG_GLOBAL, 0, DIREG_DEV, KEY_READ);
        if (hKey == IntPtr.Zero || hKey == new IntPtr(-1))
            return string.Empty;

        try
        {
            uint size = 128;
            var buffer = new byte[size];
            int res = RegQueryValueExW(hKey, "PortName", IntPtr.Zero, out uint type, buffer, ref size);
            if (res == 0 && (type == 1 || type == 2) && size >= 2)
            {
                string str = Encoding.Unicode.GetString(buffer, 0, (int)size).TrimEnd('\0').Trim();
                return str;
            }
        }
        finally
        {
            RegCloseKey(hKey);
        }

        return string.Empty;
    }

    private static string GetStringProperty(IntPtr hDevInfo, ref SP_DEVINFO_DATA devInfo, uint property)
    {
        var buffer = new byte[512];
        if (SetupDiGetDeviceRegistryPropertyW(hDevInfo, ref devInfo, property, out _, buffer, (uint)buffer.Length, out uint reqSize))
        {
            int byteLen = (int)Math.Min(reqSize, (uint)buffer.Length);
            if (byteLen >= 2)
                return Encoding.Unicode.GetString(buffer, 0, byteLen).TrimEnd('\0').Trim();
        }
        return string.Empty;
    }

    private static string GetDeviceInstanceId(IntPtr hDevInfo, ref SP_DEVINFO_DATA devInfo)
    {
        var sb = new StringBuilder(512);
        if (SetupDiGetDeviceInstanceIdW(hDevInfo, ref devInfo, sb, (uint)sb.Capacity, out _))
            return sb.ToString();
        return string.Empty;
    }

    private static string? GetParentInstanceId(uint devInst)
    {
        if (CM_Get_Parent(out uint parentInst, devInst, 0) != 0)
            return null;

        var sb = new StringBuilder(512);
        if (CM_Get_Device_IDW(parentInst, sb, sb.Capacity, 0) == 0)
            return sb.ToString();
        return null;
    }

    private static PortCategory ClassifyPort(string instanceId, string serviceName, string? kernelDevice)
    {
        if (instanceId.StartsWith("BTHENUM\\", StringComparison.OrdinalIgnoreCase) ||
            serviceName.Equals("BTHMODEM", StringComparison.OrdinalIgnoreCase) ||
            (kernelDevice?.Contains("BthModem", StringComparison.OrdinalIgnoreCase) ?? false))
        {
            return PortCategory.Bluetooth;
        }

        if (instanceId.StartsWith("USB\\", StringComparison.OrdinalIgnoreCase) ||
            instanceId.StartsWith("FTDIBUS\\", StringComparison.OrdinalIgnoreCase) ||
            instanceId.Contains("VID_", StringComparison.OrdinalIgnoreCase))
        {
            return PortCategory.Usb;
        }

        return PortCategory.System;
    }

    private static (string VidPid, string? SerialNumber, string DeviceKey) ExtractIdentity(
        string portName,
        string instanceId,
        string? parentInstanceId)
    {
        string vidPid = string.Empty;
        var m = VidPidRegex().Match(instanceId);
        if (!m.Success && !string.IsNullOrWhiteSpace(parentInstanceId))
            m = VidPidRegex().Match(parentInstanceId);

        if (m.Success)
            vidPid = $"{m.Groups[1].Value.ToUpperInvariant()}:{m.Groups[2].Value.ToUpperInvariant()}";

        // Check FTDI format: FTDIBUS\VID_0403+PID_6001+A50285BIA\0000
        string? serial = null;
        if (instanceId.StartsWith("FTDIBUS\\", StringComparison.OrdinalIgnoreCase))
        {
            var ftdiMatch = Regex.Match(instanceId, @"VID_([0-9A-F]{4})\+PID_([0-9A-F]{4})\+([^\\]+)", RegexOptions.IgnoreCase);
            if (ftdiMatch.Success)
            {
                vidPid = $"{ftdiMatch.Groups[1].Value.ToUpperInvariant()}:{ftdiMatch.Groups[2].Value.ToUpperInvariant()}";
                serial = ftdiMatch.Groups[3].Value;
            }
        }

        // For composite USB devices (&MI_00), the true hardware USB serial number lives on parentInstanceId!
        if (serial is null)
        {
            bool hasMi = MultiInterfaceRegex().IsMatch(instanceId);
            string candidateForSerial = (hasMi && !string.IsNullOrWhiteSpace(parentInstanceId) && parentInstanceId.StartsWith("USB\\", StringComparison.OrdinalIgnoreCase))
                ? parentInstanceId
                : instanceId;

            var segments = candidateForSerial.Split('\\');
            if (segments.Length >= 3 && segments[0].Equals("USB", StringComparison.OrdinalIgnoreCase))
            {
                string rawSerial = segments[2];
                // Windows auto-generated hub IDs contain '&' (e.g. 6&1a2b3c4d&0&3) when iSerialNumber == 0
                if (!rawSerial.Contains('&') && !string.IsNullOrWhiteSpace(rawSerial))
                {
                    serial = rawSerial;
                }
            }
        }

        // Build stable DeviceKey for nickname persistence:
        // - Unique serial numbers (not generic "0001") follow the board across any USB socket!
        // - Generic serials ("0001") or serial-less boards (CH340) include portName so multiple identical boards stay distinct.
        string miSuffix = string.Empty;
        var miMatch = MultiInterfaceRegex().Match(instanceId);
        if (miMatch.Success)
            miSuffix = $"|MI_{miMatch.Groups[1].Value.ToUpperInvariant()}";

        string deviceKey;
        if (!string.IsNullOrWhiteSpace(serial) &&
            !serial.Equals("0001", StringComparison.OrdinalIgnoreCase) &&
            !serial.Equals("0000", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(vidPid))
        {
            deviceKey = $"USB|{vidPid}|{serial}{miSuffix}";
        }
        else if (!string.IsNullOrWhiteSpace(instanceId))
        {
            deviceKey = $"INST|{instanceId}|{portName}";
        }
        else
        {
            deviceKey = $"PORT|{portName}";
        }

        return (vidPid, serial, deviceKey);
    }

    private static string BuildFriendlyDescription(
        string portName,
        string friendlyName,
        string deviceDesc,
        string vidPid,
        PortCategory category)
    {
        string baseName = !string.IsNullOrWhiteSpace(friendlyName) ? friendlyName : deviceDesc;
        // Strip "(COMx)" from Windows friendly name
        baseName = Regex.Replace(baseName, $@"\s*\({Regex.Escape(portName)}\)\s*", " ", RegexOptions.IgnoreCase).Trim();

        if (category == PortCategory.Bluetooth && baseName.Contains("Standard Serial over Bluetooth", StringComparison.OrdinalIgnoreCase))
        {
            return "Bluetooth Serial Link";
        }

        string? chipHint = LookupVidPidHint(vidPid);

        // Windows inbox usbser.sys labels native ESP32-S3 / C3 / Pico / STM32 simply as "USB Serial Device"
        bool isGenericDriverLabel =
            string.IsNullOrWhiteSpace(baseName) ||
            baseName.Equals("USB Serial Device", StringComparison.OrdinalIgnoreCase) ||
            baseName.Equals("USB Serial Port", StringComparison.OrdinalIgnoreCase) ||
            baseName.Equals("Communications Port", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(vidPid);

        if (isGenericDriverLabel && !string.IsNullOrWhiteSpace(chipHint))
            return chipHint;

        if (!string.IsNullOrWhiteSpace(chipHint) &&
            !baseName.Contains("CP210", StringComparison.OrdinalIgnoreCase) &&
            !baseName.Contains("CH34", StringComparison.OrdinalIgnoreCase) &&
            !baseName.Contains("CH91", StringComparison.OrdinalIgnoreCase) &&
            !baseName.Contains("Espressif", StringComparison.OrdinalIgnoreCase) &&
            !baseName.Contains("Arduino", StringComparison.OrdinalIgnoreCase))
        {
            return $"{chipHint} ({baseName})";
        }

        // Shorten overly verbose driver names slightly so cards stay clean
        baseName = baseName
            .Replace("Silicon Labs CP210x USB to UART Bridge", "Silicon Labs CP210x", StringComparison.OrdinalIgnoreCase)
            .Replace("USB-Enhanced-SERIAL ", "QinHeng ", StringComparison.OrdinalIgnoreCase)
            .Replace("USB-SERIAL ", "", StringComparison.OrdinalIgnoreCase);

        return string.IsNullOrWhiteSpace(baseName) ? "Serial Device" : baseName;
    }

    private static string? LookupVidPidHint(string vidPid)
    {
        if (string.IsNullOrWhiteSpace(vidPid))
            return null;

        return vidPid switch
        {
            "303A:1001" => "Espressif ESP32 USB JTAG/Serial",
            "303A:0002" => "Espressif ESP32-S2 USB CDC",
            "303A:4001" => "Espressif ESP-USB Bridge",
            _ when vidPid.StartsWith("303A:") => "Espressif ESP32 USB Device",

            "10C4:EA60" => "Silicon Labs CP2102 / CP210x",
            "10C4:EA70" => "Silicon Labs CP2105 Dual UART",
            "10C4:EA71" => "Silicon Labs CP2108 Quad UART",

            "1A86:7523" => "CH340 USB-Serial",
            "1A86:5523" => "CH341 USB-Serial",
            "1A86:55D4" => "CH9102 USB-Serial (ESP32)",
            "1A86:55D3" => "CH343 High-Speed UART",
            "1A86:55D2" => "CH342 Dual USB-UART",

            "0403:6001" => "FTDI FT232R USB-UART",
            "0403:6010" => "FTDI FT2232 Dual USB-UART",
            "0403:6011" => "FTDI FT4232 Quad USB-UART",
            "0403:6014" => "FTDI FT232H High-Speed USB",
            "0403:6015" => "FTDI FT231X / FT-X Series",

            "2E8A:000A" => "Raspberry Pi Pico (RP2040)",
            "2E8A:0005" => "Raspberry Pi Pico MicroPython",
            "2E8A:F00A" => "Raspberry Pi Pico 2 (RP2350)",
            _ when vidPid.StartsWith("2E8A:") => "Raspberry Pi RP2040 / RP2350",

            _ when vidPid.StartsWith("2341:") => "Arduino Board",
            _ when vidPid.StartsWith("2A03:") => "Arduino Board",
            _ when vidPid.StartsWith("239A:") => "Adafruit Board",
            _ when vidPid.StartsWith("1B4F:") => "SparkFun Board",
            "16C0:0483" => "PJRC Teensy USB Serial",
            "0483:5740" => "STM32 Virtual COM Port",
            "0483:374B" or "0483:374E" or "0483:3752" => "ST-LINK Virtual COM Port",
            "1366:0105" or "1366:1015" => "SEGGER J-Link CDC UART",
            "0D28:0204" => "ARM DAPLink / BBC micro:bit",
            _ when vidPid.StartsWith("1915:") => "Nordic nRF USB CDC",
            "067B:2303" or "067B:23A3" => "Prolific PL2303 USB-Serial",
            _ => null
        };
    }

    private static int ParsePortNumber(string portName)
    {
        var m = PureComPortRegex().Match(portName);
        return m.Success && int.TryParse(m.Groups[1].Value, out int num) ? num : -1;
    }

    #region Win32 Interop

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevsW(
        ref Guid ClassGuid,
        string? Enumerator,
        IntPtr hwndParent,
        uint Flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInfo(
        IntPtr DeviceInfoSet,
        uint MemberIndex,
        ref SP_DEVINFO_DATA DeviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceRegistryPropertyW(
        IntPtr DeviceInfoSet,
        ref SP_DEVINFO_DATA DeviceInfoData,
        uint Property,
        out uint PropertyRegDataType,
        byte[] PropertyBuffer,
        uint PropertyBufferSize,
        out uint RequiredSize);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInstanceIdW(
        IntPtr DeviceInfoSet,
        ref SP_DEVINFO_DATA DeviceInfoData,
        StringBuilder DeviceInstanceId,
        uint DeviceInstanceIdSize,
        out uint RequiredSize);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern IntPtr SetupDiOpenDevRegKey(
        IntPtr DeviceInfoSet,
        ref SP_DEVINFO_DATA DeviceInfoData,
        uint Scope,
        uint HwProfile,
        uint KeyType,
        int samDesired);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr DeviceInfoSet);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int RegQueryValueExW(
        IntPtr hKey,
        string lpValueName,
        IntPtr lpReserved,
        out uint lpType,
        byte[] lpData,
        ref uint lpcbData);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern int RegCloseKey(IntPtr hKey);

    [DllImport("cfgmgr32.dll")]
    private static extern int CM_Get_Parent(out uint pdnDevInst, uint dnDevInst, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_IDW(uint dnDevInst, StringBuilder Buffer, int BufferLen, uint ulFlags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    #endregion
}
