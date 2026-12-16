using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace UsbSpeedWatch
{
    // ------------------------------------------------------------------
    // Device model
    // ------------------------------------------------------------------
    class UsbDevice
    {
        public string HubPath;
        public int Port;
        public byte Speed;          // 0 low, 1 full, 2 high, 3 super, 4 super+
        public ushort Vid, Pid, BcdUsb;
        public byte DeviceClass;
        public bool IsHub;
        public bool IsSuperSpeedCapable;
        public bool IsSuperSpeedPlusCapable;
        public string Product, Serial;
        public string Name;
        public bool IsStorage;

        public bool HasSerial { get { return !string.IsNullOrEmpty(Serial); } }

        public string Key
        {
            get
            {
                string id = HasSerial ? Serial : ("loc:" + HubPath + "#" + Port.ToString());
                return string.Format("{0:X4}&{1:X4}&{2}", Vid, Pid, id);
            }
        }

        public int Mbps
        {
            get
            {
                switch (Speed)
                {
                    case 0: return 1;
                    case 1: return 12;
                    case 2: return 480;
                    case 3: return 5000;
                    case 4: return 10000;
                    default: return 0;
                }
            }
        }
    }

    class ScanResult
    {
        public List<UsbDevice> Devices = new List<UsbDevice>();
        public HashSet<string> FailedHubs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public bool HubEnumFailed;
    }

    static class SpeedText
    {
        public static string Speed(int mbps)
        {
            if (mbps <= 0) return "Unknown";
            if (mbps == 1) return "1.5 Mbps";
            if (mbps >= 10000) return "10 Gbps+";
            if (mbps >= 5000) return "5 Gbps";
            if (mbps >= 1000) return (mbps / 1000.0).ToString("0.#") + " Gbps";
            return mbps + " Mbps";
        }

        public static string Link(byte speed)
        {
            switch (speed)
            {
                case 0: return "Low Speed";
                case 1: return "Full Speed";
                case 2: return "High Speed";
                case 3: return "SuperSpeed";
                case 4: return "SuperSpeed+";
                default: return "Unknown";
            }
        }

        public static string Throughput(int mbps)
        {
            double actual = mbps == 1 ? 1.5 : mbps;
            double mbs = actual / 8.0;
            return "~" + (mbs >= 10 ? mbs.ToString("0") : mbs.ToString("0.#")) + " MB/s raw";
        }

        // Returns advice + severity (0 normal, 1 warn)
        public static string Verdict(UsbDevice d, int best, out int severity)
        {
            severity = 0;
            if (best > d.Mbps)
            {
                severity = 1;
                return "Slower than this stick's best (" + Speed(best) + "). Unplug and replug, or use another port.";
            }
            if (d.Mbps <= 12)
            {
                severity = 1;
                return "Very slow USB 1.x link. Replug, or change port / cable.";
            }
            if ((d.IsSuperSpeedCapable || d.BcdUsb >= 0x0300) && d.Mbps < 5000)
            {
                severity = 1;
                return "USB 3 device on a USB 2 link. Try a USB 3 port and a shorter cable.";
            }
            if (d.Mbps >= 10000) return "SuperSpeed+ (10 Gbps or higher). Nothing to fix.";
            if (d.Mbps >= 5000)
                return d.IsSuperSpeedPlusCapable ? "SuperSpeed (5 Gbps; drive supports 10 Gbps+)." : "SuperSpeed. Nothing to fix.";
            return "Normal USB 2 speed.";
        }
    }

    // ------------------------------------------------------------------
    // Raw USB hub scan (no WMI, no polling)
    // ------------------------------------------------------------------
    enum PortIdentity { Unavailable, Match, Mismatch }

    static class UsbScanner
    {
        const uint GENERIC_WRITE = 0x40000000;
        const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, OPEN_EXISTING = 3;
        const uint IOCTL_NODE_INFO = 0x00220408;
        const uint IOCTL_CONN_EX = 0x00220448;
        const uint IOCTL_CONN_EX_V2 = 0x0022045C;
        const uint IOCTL_DESCRIPTOR = 0x00220410;
        const int CR_BUFFER_SMALL = 0x1A;

        static readonly Guid GUID_USB_HUB = new Guid("F18A0E88-C30C-11D0-8815-00A0C906BED8");

        class CachedStrings
        {
            public string Product;
            public string Serial;
        }

        static readonly object _cacheLock = new object();
        static readonly Dictionary<string, CachedStrings> _stringCache = new Dictionary<string, CachedStrings>(StringComparer.OrdinalIgnoreCase);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        static extern int CM_Get_Device_Interface_List_SizeW(out uint len, ref Guid guid, string devID, uint flags);
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        static extern int CM_Get_Device_Interface_ListW(ref Guid guid, string devID, IntPtr buf, uint len, uint flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool DeviceIoControl(IntPtr h, uint code, byte[] inBuf, uint inSize, byte[] outBuf, uint outSize, out uint returned, IntPtr overlapped);

        public static ScanResult Scan()
        {
            var res = new ScanResult();
            bool enumFailed;
            List<string> hubs = HubPaths(out enumFailed);
            res.HubEnumFailed = enumFailed;

            var buf = new byte[4096];
            var v2Buf = new byte[16];
            var descReq = new byte[12 + 255];
            var descOut = new byte[12 + 255];
            var seenCacheKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string hub in hubs)
            {
                IntPtr h = CreateFileW(hub, GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                if (h == new IntPtr(-1))
                {
                    res.FailedHubs.Add(hub);
                    continue;     // hub busy or gone
                }
                try
                {
                    Array.Clear(buf, 0, 76);
                    uint ret;
                    if (!DeviceIoControl(h, IOCTL_NODE_INFO, buf, (uint)buf.Length, buf, (uint)buf.Length, out ret, IntPtr.Zero) || ret < 7)
                    {
                        res.FailedHubs.Add(hub);
                        continue;
                    }
                    int ports = buf[6];               // bNumberOfPorts, fixed offset from USB_NODE_INFORMATION
                    for (int port = 1; port <= ports; port++)
                    {
                        Array.Clear(buf, 0, 36);
                        BitConverter.GetBytes((uint)port).CopyTo(buf, 0);
                        if (!DeviceIoControl(h, IOCTL_CONN_EX, buf, (uint)buf.Length, buf, (uint)buf.Length, out ret, IntPtr.Zero) || ret < 35)
                            continue;
                        // struct is #pragma pack(1): DeviceAddress@25, NumberOfOpenPipes@27, ConnectionStatus@31
                        if (BitConverter.ToInt32(buf, 31) != 1) continue;  // 1 = DeviceConnected
                        ushort vid = BitConverter.ToUInt16(buf, 12);
                        if (vid == 0) continue;                            // no VID = empty port

                        var d = new UsbDevice();
                        d.HubPath = hub;
                        d.Port = port;
                        d.Speed = buf[23];
                        d.IsHub = buf[24] != 0;
                        d.Vid = vid;
                        d.Pid = BitConverter.ToUInt16(buf, 14);
                        d.BcdUsb = BitConverter.ToUInt16(buf, 6);
                        d.DeviceClass = buf[8];

                        if (!d.IsHub && d.DeviceClass != 9)
                        {
                            bool ssCapable, sspCapable;
                            int super = SuperSpeedFlags(h, port, v2Buf, out ssCapable, out sspCapable);
                            d.IsSuperSpeedCapable = ssCapable;
                            d.IsSuperSpeedPlusCapable = sspCapable;
                            if (super == 2) d.Speed = 4;
                            else if (super == 1) d.Speed = 3;

                            byte iProduct = buf[19];
                            byte iSerial = buf[20];
                            if (iProduct != 0 || iSerial != 0)
                            {
                                ushort devAddr = BitConverter.ToUInt16(buf, 25);
                                string cKey = hub + "|" + port + "|" + d.Vid + "|" + d.Pid + "|" + devAddr;
                                seenCacheKeys.Add(cKey);
                                CachedStrings cached = null;
                                lock (_cacheLock) _stringCache.TryGetValue(cKey, out cached);
                                if (cached != null)
                                {
                                    d.Product = cached.Product;
                                    d.Serial = cached.Serial;
                                }
                                else
                                {
                                    ushort langId = QueryLangId(h, port, descReq, descOut);
                                    if (iProduct != 0) d.Product = StringDescriptor(h, port, iProduct, langId, descReq, descOut);
                                    if (iSerial != 0) d.Serial = StringDescriptor(h, port, iSerial, langId, descReq, descOut);
                                    if ((iProduct == 0 || d.Product != null) && (iSerial == 0 || d.Serial != null))
                                    {
                                        var cs = new CachedStrings();
                                        cs.Product = d.Product;
                                        cs.Serial = d.Serial;
                                        lock (_cacheLock) _stringCache[cKey] = cs;
                                    }
                                }
                            }
                        }
                        res.Devices.Add(d);
                    }
                }
                catch (Exception ex)
                {
                    res.FailedHubs.Add(hub);
                    Log.Write("scan: " + ex.Message);
                }
                finally { CloseHandle(h); }
            }

            if (!res.HubEnumFailed && res.FailedHubs.Count == 0)
            {
                lock (_cacheLock)
                {
                    var stale = new List<string>();
                    foreach (string k in _stringCache.Keys)
                        if (!seenCacheKeys.Contains(k)) stale.Add(k);
                    foreach (string k in stale) _stringCache.Remove(k);
                }
            }
            return res;
        }

        static List<string> HubPaths(out bool failed)
        {
            var list = new List<string>();
            failed = false;
            Guid g = GUID_USB_HUB;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                uint size;
                int cr = CM_Get_Device_Interface_List_SizeW(out size, ref g, null, 0);
                if (cr != 0 || size == 0) { failed = true; return list; }
                // Raw buffer: StringBuilder marshaling stops at the first NUL, which
                // hides every hub after the first on machines with two controllers.
                IntPtr buf = Marshal.AllocHGlobal((int)size * 2);
                try
                {
                    cr = CM_Get_Device_Interface_ListW(ref g, null, buf, size, 0);
                    if (cr == CR_BUFFER_SMALL) continue;
                    if (cr != 0) { failed = true; return list; }
                    string raw = Marshal.PtrToStringUni(buf, (int)size);
                    int idx = 0;
                    while (idx < raw.Length)
                    {
                        int end = raw.IndexOf('\0', idx);
                        if (end < 0) end = raw.Length;
                        if (end == idx) break;   // terminating double-NUL
                        list.Add(raw.Substring(idx, end - idx));
                        idx = end + 1;
                    }
                    return list;
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            failed = true;
            return list;
        }

        // 0 = not SuperSpeed, 1 = SuperSpeed (5 Gbps), 2 = SuperSpeedPlus (10 Gbps or higher).
        // USB_NODE_CONNECTION_INFORMATION_EX_V2:
        //   0: ConnectionIndex, 4: Length (16), 8: SupportedUsbProtocols (input mask 0x07),
        //   12: Flags (bit 0 = OperatingAtSS, bit 1 = SSCapable, bit 2 = OperatingAtSS+, bit 3 = SS+Capable).
        static int SuperSpeedFlags(IntPtr hub, int port, byte[] buf, out bool ssCapable, out bool sspCapable)
        {
            ssCapable = false;
            sspCapable = false;
            Array.Clear(buf, 0, 16);
            BitConverter.GetBytes((uint)port).CopyTo(buf, 0);
            BitConverter.GetBytes((uint)16).CopyTo(buf, 4);              // Length = sizeof(USB_NODE_CONNECTION_INFORMATION_EX_V2)
            BitConverter.GetBytes(0x07u).CopyTo(buf, 8);                 // SupportedUsbProtocols: Usb110 | Usb200 | Usb300 (ReservedMBZ = 0)
            uint ret;
            if (!DeviceIoControl(hub, IOCTL_CONN_EX_V2, buf, 16, buf, 16, out ret, IntPtr.Zero) || ret < 16)
                return 0;
            uint flags = BitConverter.ToUInt32(buf, 12);
            ssCapable = (flags & 0x2u) != 0;
            sspCapable = (flags & 0x8u) != 0;
            if ((flags & 0x4u) != 0) return 2;   // DeviceIsOperatingAtSuperSpeedPlusOrHigher (10 Gbps+)
            if ((flags & 0x1u) != 0) return 1;   // DeviceIsOperatingAtSuperSpeedOrHigher (5 Gbps)
            return 0;
        }

        static ushort QueryLangId(IntPtr hub, int port, byte[] req, byte[] outp)
        {
            const int header = 12, max = 255;
            Array.Clear(req, 0, req.Length);
            BitConverter.GetBytes((uint)port).CopyTo(req, 0);
            req[4] = 0x80;
            req[5] = 0x06;
            BitConverter.GetBytes((ushort)(3 << 8)).CopyTo(req, 6);      // string descriptor 0 = supported LANGIDs
            BitConverter.GetBytes((ushort)0).CopyTo(req, 8);
            BitConverter.GetBytes((ushort)max).CopyTo(req, 10);
            uint ret;
            if (!DeviceIoControl(hub, IOCTL_DESCRIPTOR, req, (uint)req.Length, outp, (uint)outp.Length, out ret, IntPtr.Zero))
                return 0x0409;
            if (ret < header + 4) return 0x0409;
            int len = Math.Min(outp[header], (int)ret - header);
            if (len < 4 || outp[header + 1] != 3) return 0x0409;
            return BitConverter.ToUInt16(outp, header + 2);
        }

        static string StringDescriptor(IntPtr hub, int port, byte index, ushort langId, byte[] req, byte[] outp)
        {
            const int header = 12, max = 255;
            Array.Clear(req, 0, req.Length);
            BitConverter.GetBytes((uint)port).CopyTo(req, 0);
            req[4] = 0x80;                                               // bmRequestType: device-to-host
            req[5] = 0x06;                                               // bRequest: GET_DESCRIPTOR
            BitConverter.GetBytes((ushort)((3 << 8) | index)).CopyTo(req, 6);
            BitConverter.GetBytes(langId).CopyTo(req, 8);
            BitConverter.GetBytes((ushort)max).CopyTo(req, 10);
            uint ret;
            if (!DeviceIoControl(hub, IOCTL_DESCRIPTOR, req, (uint)req.Length, outp, (uint)outp.Length, out ret, IntPtr.Zero))
                return null;
            if (ret < header + 2) return null;
            int len = Math.Min(outp[header], (int)ret - header);
            if (len < 2 || outp[header + 1] != 3) return null;
            int charBytes = (len - 2) & ~1;
            if (charBytes <= 0) return null;
            string s = Sanitize(Encoding.Unicode.GetString(outp, header + 2, charBytes));
            return s.Length == 0 ? null : s;
        }

        public static string Sanitize(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '\0') break;
                if (c == '\t' || c == '\r' || c == '\n') sb.Append(' ');
                else if (!char.IsControl(c)) sb.Append(c);
            }
            return sb.ToString().Trim();
        }

        public static PortIdentity VerifyDeviceAtPort(string hub, int port, ushort expectedVid, ushort expectedPid, string expectedSerial)
        {
            if (string.IsNullOrEmpty(hub) || string.IsNullOrEmpty(expectedSerial)) return PortIdentity.Unavailable;
            IntPtr h = CreateFileW(hub, GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (h == new IntPtr(-1)) return PortIdentity.Unavailable;
            try
            {
                var buf = new byte[4096];
                BitConverter.GetBytes((uint)port).CopyTo(buf, 0);
                uint ret;
                if (!DeviceIoControl(h, IOCTL_CONN_EX, buf, (uint)buf.Length, buf, (uint)buf.Length, out ret, IntPtr.Zero) || ret < 35)
                    return PortIdentity.Unavailable;
                if (BitConverter.ToInt32(buf, 31) != 1) return PortIdentity.Unavailable;
                ushort vid = BitConverter.ToUInt16(buf, 12), pid = BitConverter.ToUInt16(buf, 14);
                if (vid == 0 && pid == 0) return PortIdentity.Unavailable;
                if (vid != expectedVid || pid != expectedPid) return PortIdentity.Mismatch;
                byte iSerial = buf[20];
                if (iSerial == 0) return PortIdentity.Unavailable;
                var req = new byte[12 + 255];
                var outp = new byte[12 + 255];
                ushort langId = QueryLangId(h, port, req, outp);
                string serial = StringDescriptor(h, port, iSerial, langId, req, outp);
                if (string.IsNullOrEmpty(serial)) return PortIdentity.Unavailable;
                return string.Equals(serial, expectedSerial, StringComparison.OrdinalIgnoreCase)
                    ? PortIdentity.Match : PortIdentity.Mismatch;
            }
            catch { return PortIdentity.Unavailable; }
            finally { CloseHandle(h); }
        }
    }

    // ------------------------------------------------------------------
    // Force a re-enumeration. Windows requires administrator rights for
    // both the hub port power-cycle and the non-persistent restart fallback.
    // ------------------------------------------------------------------
    static class DeviceControl
    {
        const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000;
        const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, OPEN_EXISTING = 3;
        const uint IOCTL_HUB_CYCLE_PORT = 0x00220444;
        const uint IOCTL_CONN_DRIVERKEY = 0x00220420;
        const uint DIGCF_PRESENT = 0x2, DIGCF_ALLCLASSES = 0x4;
        const uint DIF_PROPERTYCHANGE = 0x12, DICS_PROPCHANGE = 3, DICS_FLAG_CONFIGSPECIFIC = 2;
        const uint SPDRP_DRIVER = 9;
        const uint DI_NEEDREBOOT = 0x00000100, DI_NEEDRESTART = 0x00000080;
        const int CR_SUCCESS = 0, CR_REMOVE_VETOED = 23;
        const uint CM_REMOVE_UI_NOT_OK = 0x00000001;
        const uint CM_SETUP_DEVNODE_READY = 0x00000000;

        [StructLayout(LayoutKind.Sequential)]
        struct SP_CLASSINSTALL_HEADER { public uint Size; public uint Function; }
        [StructLayout(LayoutKind.Sequential)]
        struct SP_PROPCHANGE_PARAMS
        {
            public SP_CLASSINSTALL_HEADER Header;
            public uint StateChange;
            public uint Scope;
            public uint HwProfile;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct SP_DEVINFO_DATA
        {
            public uint Size;
            public Guid ClassGuid;
            public uint DevInst;
            public IntPtr Reserved;
        }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct SP_DEVINSTALL_PARAMS
        {
            public uint cbSize;
            public uint Flags;
            public uint FlagsEx;
            public IntPtr hwndParent;
            public IntPtr InstallMsgHandler;
            public IntPtr InstallMsgHandlerContext;
            public IntPtr FileQueue;
            public IntPtr ClassInstallReserved;
            public uint Reserved;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string DriverPath;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool DeviceIoControl(IntPtr h, uint code, byte[] inBuf, uint inSize, byte[] outBuf, uint outSize, out uint returned, IntPtr overlapped);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr h);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr SetupDiGetClassDevsW(IntPtr classGuid, string enumerator, IntPtr parent, uint flags);
        [DllImport("setupapi.dll", SetLastError = true)]
        static extern bool SetupDiEnumDeviceInfo(IntPtr set, uint index, ref SP_DEVINFO_DATA data);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool SetupDiGetDeviceRegistryPropertyW(IntPtr set, ref SP_DEVINFO_DATA data, uint prop, out uint regType, byte[] buf, uint size, out uint required);
        [DllImport("setupapi.dll", SetLastError = true)]
        static extern bool SetupDiSetClassInstallParamsW(IntPtr set, ref SP_DEVINFO_DATA data, ref SP_PROPCHANGE_PARAMS p, int size);
        [DllImport("setupapi.dll", SetLastError = true)]
        static extern bool SetupDiCallClassInstaller(uint function, IntPtr set, ref SP_DEVINFO_DATA data);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool SetupDiGetDeviceInstallParamsW(IntPtr set, ref SP_DEVINFO_DATA data, ref SP_DEVINSTALL_PARAMS p);
        [DllImport("setupapi.dll", SetLastError = true)]
        static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        static extern int CM_Query_And_Remove_SubTreeW(uint dnAncestor, out int vetoType, StringBuilder vetoName, uint nameLength, uint flags);
        [DllImport("cfgmgr32.dll")]
        static extern int CM_Get_Parent(out uint dnParent, uint dnDevInst, uint flags);
        [DllImport("cfgmgr32.dll")]
        static extern int CM_Reenumerate_DevNode(uint dnDevInst, uint flags);
        [DllImport("cfgmgr32.dll")]
        static extern int CM_Setup_DevNode(uint dnDevInst, uint flags);

        public static bool Reconnect(UsbDevice d, out string error)
        {
            error = null;
            string driverKey = GetDriverKeyName(d.HubPath, d.Port);
            if (string.IsNullOrEmpty(driverKey))
            {
                error = "Could not identify " + d.Name + " on its USB port.";
                return false;
            }

            IntPtr set = SetupDiGetClassDevsW(IntPtr.Zero, "USB", IntPtr.Zero, DIGCF_PRESENT | DIGCF_ALLCLASSES);
            if (set == new IntPtr(-1))
            {
                error = "Could not enumerate USB devices (error " + Marshal.GetLastWin32Error() + ").";
                return false;
            }
            try
            {
                SP_DEVINFO_DATA data;
                if (!FindByDriverKey(set, driverKey, out data))
                {
                    error = "Could not match " + d.Name + " in Device Manager.";
                    return false;
                }

                uint parentDevInst = 0;
                CM_Get_Parent(out parentDevInst, data.DevInst, 0);
                int vetoType;
                var vetoName = new StringBuilder(260);
                if (UsbScanner.VerifyDeviceAtPort(d.HubPath, d.Port, d.Vid, d.Pid, d.Serial) != PortIdentity.Match)
                {
                    error = d.Name + " is no longer at its USB port; skipped reconnect.";
                    return false;
                }

                // Flush caches and refuse if any file is open or this is a system/boot volume.
                int cr = CM_Query_And_Remove_SubTreeW(data.DevInst, out vetoType, vetoName, (uint)vetoName.Capacity, CM_REMOVE_UI_NOT_OK);
                if (cr == CR_REMOVE_VETOED)
                {
                    error = d.Name + " is in use (open files or system volume; veto " + vetoType + "); skipped reconnect.";
                    return false;
                }
                if (cr != CR_SUCCESS)
                {
                    error = "Could not safely prepare " + d.Name + " for reconnect (CM error " + cr + ").";
                    return false;
                }

                // A prepared device may no longer expose its descriptors. Only a
                // confirmed change of identity rules out cycling the port here.
                bool replaced = UsbScanner.VerifyDeviceAtPort(d.HubPath, d.Port, d.Vid, d.Pid, d.Serial) == PortIdentity.Mismatch;
                int code = 0;
                if (!replaced && CyclePort(d.HubPath, d.Port, out code)) return true;

                // Restore the original devnode if the cycle was skipped or failed.
                int restoreCr = CM_Setup_DevNode(data.DevInst, CM_SETUP_DEVNODE_READY);
                if (restoreCr != CR_SUCCESS && parentDevInst != 0)
                    CM_Reenumerate_DevNode(parentDevInst, 0);

                if (replaced)
                {
                    error = "A different device is now on the USB port; skipped reconnect for " + d.Name + ".";
                    return false;
                }

                // Try a non-persistent single-step restart (DICS_PROPCHANGE).
                string status;
                if (RestartInPlace(set, ref data, out status)) return true;

                // Ensure the drive is not left in Code 47 (prepared for safe removal).
                CM_Setup_DevNode(data.DevInst, CM_SETUP_DEVNODE_READY);
                error = "Could not reconnect " + d.Name + ". " + status + " (port cycle error " + code + ")";
                return false;
            }
            finally { SetupDiDestroyDeviceInfoList(set); }
        }

        static string GetDriverKeyName(string hub, int port)
        {
            IntPtr h = CreateFileW(hub, GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (h == new IntPtr(-1)) return null;
            try
            {
                var buf = new byte[1024];
                BitConverter.GetBytes((uint)port).CopyTo(buf, 0);
                uint ret;
                if (!DeviceIoControl(h, IOCTL_CONN_DRIVERKEY, buf, (uint)buf.Length, buf, (uint)buf.Length, out ret, IntPtr.Zero) || ret <= 8)
                    return null;
                int bytes = ((int)Math.Min(ret, (uint)buf.Length) - 8) & ~1;
                if (bytes <= 0) return null;
                string s = Encoding.Unicode.GetString(buf, 8, bytes);
                int nul = s.IndexOf('\0');
                return (nul >= 0 ? s.Substring(0, nul) : s).Trim();
            }
            finally { CloseHandle(h); }
        }

        static bool FindByDriverKey(IntPtr set, string driverKey, out SP_DEVINFO_DATA found)
        {
            found = new SP_DEVINFO_DATA();
            found.Size = (uint)Marshal.SizeOf(typeof(SP_DEVINFO_DATA));
            var propBuf = new byte[1024];
            for (uint i = 0; SetupDiEnumDeviceInfo(set, i, ref found); i++)
            {
                uint regType, req;
                if (!SetupDiGetDeviceRegistryPropertyW(set, ref found, SPDRP_DRIVER, out regType, propBuf, (uint)propBuf.Length, out req))
                    continue;
                int len = ((int)Math.Min(req, (uint)propBuf.Length)) & ~1;
                if (len <= 0) continue;
                string s = Encoding.Unicode.GetString(propBuf, 0, len);
                int nul = s.IndexOf('\0');
                if (nul >= 0) s = s.Substring(0, nul);
                if (string.Equals(s, driverKey, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        // Confirmed on this machine: needs GENERIC_READ|GENERIC_WRITE, an 8-byte
        // input and a 16-byte output buffer, and an elevated caller.
        static bool CyclePort(string hub, int port, out int error)
        {
            error = 0;
            IntPtr h = CreateFileW(hub, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (h == new IntPtr(-1)) { error = Marshal.GetLastWin32Error(); return false; }
            try
            {
                var input = new byte[8];
                BitConverter.GetBytes((uint)port).CopyTo(input, 0);
                uint ret;
                if (DeviceIoControl(h, IOCTL_HUB_CYCLE_PORT, input, 8, new byte[16], 16, out ret, IntPtr.Zero)) return true;
                error = Marshal.GetLastWin32Error();
                return false;
            }
            finally { CloseHandle(h); }
        }

        static bool RestartInPlace(IntPtr set, ref SP_DEVINFO_DATA data, out string error)
        {
            error = null;
            var pp = new SP_PROPCHANGE_PARAMS();
            pp.Header.Size = 8;   // sizeof(SP_CLASSINSTALL_HEADER), not the whole struct
            pp.Header.Function = DIF_PROPERTYCHANGE;
            pp.StateChange = DICS_PROPCHANGE;
            pp.Scope = DICS_FLAG_CONFIGSPECIFIC;
            if (!SetupDiSetClassInstallParamsW(set, ref data, ref pp, Marshal.SizeOf(typeof(SP_PROPCHANGE_PARAMS))))
            {
                error = "Restart setup failed (error " + Marshal.GetLastWin32Error() + ").";
                return false;
            }
            if (!SetupDiCallClassInstaller(DIF_PROPERTYCHANGE, set, ref data))
            {
                error = "Restart failed (error " + Marshal.GetLastWin32Error() + ").";
                return false;
            }
            var dip = new SP_DEVINSTALL_PARAMS();
            dip.cbSize = (uint)Marshal.SizeOf(typeof(SP_DEVINSTALL_PARAMS));
            if (SetupDiGetDeviceInstallParamsW(set, ref data, ref dip) && ((dip.Flags & (DI_NEEDREBOOT | DI_NEEDRESTART)) != 0))
            {
                error = "Windows requires a reboot to restart this device.";
                return false;
            }
            return true;
        }
    }

    // ------------------------------------------------------------------
    // Registry lookup: which VID/PID are storage, and their product names
    // ------------------------------------------------------------------
    class RegistryInfo
    {
        readonly Dictionary<string, string> _descByVidPid = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, bool> _storageByVidPid = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, string> _nameBySerial = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public static RegistryInfo Load(List<UsbDevice> devices)
        {
            var info = new RegistryInfo();
            var wantedVp = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var wantedSerials = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (UsbDevice d in devices)
            {
                if (d.IsHub || d.DeviceClass == 9) continue;
                wantedVp.Add(string.Format("VID_{0:X4}&PID_{1:X4}", d.Vid, d.Pid));
                if (d.HasSerial) wantedSerials.Add(d.Serial);
            }
            if (wantedVp.Count == 0) return info;

            try
            {
                using (RegistryKey usb = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USB"))
                {
                    if (usb != null)
                        foreach (string vp in usb.GetSubKeyNames())
                        {
                            int mi = vp.IndexOf("&MI_", StringComparison.OrdinalIgnoreCase);
                            string baseVp = mi > 0 ? vp.Substring(0, mi) : vp;
                            if (!wantedVp.Contains(baseVp)) continue;
                            using (RegistryKey vpKey = usb.OpenSubKey(vp))
                            {
                                if (vpKey == null) continue;
                                foreach (string inst in vpKey.GetSubKeyNames())
                                {
                                    using (RegistryKey ik = vpKey.OpenSubKey(inst))
                                    {
                                        if (ik == null) continue;
                                        string svc = ik.GetValue("Service") as string;
                                        if (string.Equals(svc, "USBSTOR", StringComparison.OrdinalIgnoreCase) ||
                                            string.Equals(svc, "UASPStor", StringComparison.OrdinalIgnoreCase))
                                        {
                                            info._storageByVidPid[baseVp] = true;
                                        }
                                        string desc = Clean(ik.GetValue("DeviceDesc") as string);
                                        if (!string.IsNullOrEmpty(desc) && !info._descByVidPid.ContainsKey(baseVp))
                                            info._descByVidPid[baseVp] = desc;
                                    }
                                }
                            }
                        }
                }
                if (wantedSerials.Count > 0)
                {
                    using (RegistryKey stor = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USBSTOR"))
                    {
                        if (stor != null)
                            foreach (string model in stor.GetSubKeyNames())
                            {
                                using (RegistryKey mKey = stor.OpenSubKey(model))
                                {
                                    if (mKey == null) continue;
                                    foreach (string inst in mKey.GetSubKeyNames())
                                    {
                                        int amp = inst.LastIndexOf('&');
                                        string serial = amp > 0 ? inst.Substring(0, amp) : inst;
                                        if (!wantedSerials.Contains(serial)) continue;
                                        using (RegistryKey ik = mKey.OpenSubKey(inst))
                                        {
                                            if (ik == null) continue;
                                            string friendly = Clean(ik.GetValue("FriendlyName") as string);
                                            if (!string.IsNullOrEmpty(friendly))
                                                info._nameBySerial[serial] = friendly;
                                        }
                                    }
                                }
                            }
                    }
                }
            }
            catch (Exception ex) { Log.Write("registry: " + ex.Message); }
            return info;
        }

        static string Clean(string s)
        {
            if (s == null) return null;
            int semi = s.LastIndexOf(';');
            return UsbScanner.Sanitize(semi >= 0 ? s.Substring(semi + 1) : s);
        }

        public void Enrich(UsbDevice d)
        {
            string vp = string.Format("VID_{0:X4}&PID_{1:X4}", d.Vid, d.Pid);
            bool storage;
            if (_storageByVidPid.TryGetValue(vp, out storage)) d.IsStorage = storage;
            if (d.DeviceClass == 8) d.IsStorage = true;       // device-level mass storage class

            string name = null;
            if (d.HasSerial) _nameBySerial.TryGetValue(d.Serial, out name);
            if (string.IsNullOrEmpty(name)) name = d.Product;
            if (string.IsNullOrEmpty(name)) _descByVidPid.TryGetValue(vp, out name);
            if (string.IsNullOrEmpty(name)) name = string.Format("USB device {0:X4}:{1:X4}", d.Vid, d.Pid);
            d.Name = UsbScanner.Sanitize(name);
        }
    }

    // ------------------------------------------------------------------
    // Tiny history store: "%LOCALAPPDATA%\UsbSpeedWatch\devices.txt"
    // ------------------------------------------------------------------
    class History
    {
        readonly Dictionary<string, int> _best = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, string> _names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        static string Dir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UsbSpeedWatch"); }
        }
        static string FilePath { get { return Path.Combine(Dir, "devices.txt"); } }
        public static string DumpPath { get { return Path.Combine(Dir, "last-scan.txt"); } }

        public static void AtomicWrite(string path, string content)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, content, Encoding.UTF8);
            if (File.Exists(path)) File.Replace(tmp, path, null);
            else File.Move(tmp, path);
        }

        public static History Load()
        {
            var h = new History();
            try
            {
                if (!File.Exists(FilePath)) return h;
                foreach (string line in File.ReadAllLines(FilePath))
                {
                    string[] p = line.Split('\t');
                    if (p.Length < 2) continue;
                    int mbps;
                    if (!int.TryParse(p[1], out mbps) || mbps <= 0) continue;
                    h._best[p[0]] = mbps;
                    if (p.Length > 2) h._names[p[0]] = p[2];
                }
            }
            catch (Exception ex) { Log.Write("history load: " + ex.Message); }
            return h;
        }

        public int Best(UsbDevice d)
        {
            int best;
            return _best.TryGetValue(d.Key, out best) ? best : 0;
        }

        public bool Record(UsbDevice d, bool saveNow)
        {
            int best;
            _best.TryGetValue(d.Key, out best);
            if (d.Mbps <= best) return false;
            _best[d.Key] = d.Mbps;
            _names[d.Key] = UsbScanner.Sanitize(d.Name);
            if (saveNow) Save();
            return true;
        }

        public void Save()
        {
            try
            {
                var sb = new StringBuilder();
                foreach (var kv in _best)
                {
                    string name;
                    _names.TryGetValue(kv.Key, out name);
                    sb.Append(UsbScanner.Sanitize(kv.Key)).Append('\t').Append(kv.Value).Append('\t').Append(UsbScanner.Sanitize(name)).Append("\r\n");
                }
                AtomicWrite(FilePath, sb.ToString());
            }
            catch (Exception ex) { Log.Write("history save: " + ex.Message); }
        }

        public void WriteDump(List<UsbDevice> devices)
        {
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine("UsbSpeedWatch scan " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                foreach (UsbDevice d in devices)
                {
                    int sev = 0;
                    int best = Best(d);
                    string verdict = d.IsStorage ? SpeedText.Verdict(d, best, out sev) : "not storage";
                    sb.AppendFormat("{0} | {1} | {2} | port {3} of {4} | best {5} | {6}\r\n",
                        d.Name, SpeedText.Speed(d.Mbps), SpeedText.Link(d.Speed), d.Port, d.HubPath,
                        best > 0 ? SpeedText.Speed(best) : "-", verdict);
                }
                AtomicWrite(DumpPath, sb.ToString());
            }
            catch (Exception ex) { Log.Write("dump: " + ex.Message); }
        }
    }

    // ------------------------------------------------------------------
    // Per-drive auto-reconnect targets: "%LOCALAPPDATA%\UsbSpeedWatch\targets.txt"
    // ------------------------------------------------------------------
    class Targets
    {
        readonly Dictionary<string, int> _target = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        static string FilePath
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UsbSpeedWatch", "targets.txt"); }
        }

        static bool IsValidTarget(int mbps)
        {
            return mbps == 480 || mbps == 5000 || mbps == 10000;
        }

        public static Targets Load()
        {
            var t = new Targets();
            try
            {
                if (!File.Exists(FilePath)) return t;
                foreach (string line in File.ReadAllLines(FilePath))
                {
                    string[] p = line.Split('\t');
                    int mbps;
                    if (p.Length >= 2 && int.TryParse(p[1], out mbps) && IsValidTarget(mbps))
                        t._target[p[0]] = mbps;
                }
            }
            catch (Exception ex) { Log.Write("targets load: " + ex.Message); }
            return t;
        }

        public int Get(UsbDevice d)
        {
            if (!d.HasSerial) return 0;
            int mbps;
            return _target.TryGetValue(d.Key, out mbps) ? mbps : 0;
        }

        public bool Set(UsbDevice d, int mbps)
        {
            if (mbps > 0 && !IsValidTarget(mbps)) return false;
            string key = d.Key;
            int prev;
            bool hadPrev = _target.TryGetValue(key, out prev);
            if (mbps > 0) _target[key] = mbps;
            else _target.Remove(key);
            if (!Save())
            {
                if (hadPrev) _target[key] = prev;
                else _target.Remove(key);
                return false;
            }
            return true;
        }

        bool Save()
        {
            try
            {
                var sb = new StringBuilder();
                foreach (var kv in _target)
                    sb.Append(UsbScanner.Sanitize(kv.Key)).Append('\t').Append(kv.Value).Append("\r\n");
                History.AtomicWrite(FilePath, sb.ToString());
                return true;
            }
            catch (Exception ex) { Log.Write("targets save: " + ex.Message); return false; }
        }
    }

    static class Log
    {
        static readonly object _lock = new object();

        static string PathName
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UsbSpeedWatch", "error.log"); }
        }

        // Set USBSPEEDWATCH_DEBUG=1 to get device-change and scan lines in error.log.
        static readonly bool DebugEnabled = Environment.GetEnvironmentVariable("USBSPEEDWATCH_DEBUG") == "1";

        public static void Debug(string message)
        {
            if (DebugEnabled) Write("[debug] " + message);
        }

        public static void Write(string message)
        {
            lock (_lock)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(PathName));
                    var fi = new FileInfo(PathName);
                    if (fi.Exists && fi.Length > 65536) fi.Delete();
                    File.AppendAllText(PathName, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + message + "\r\n");
                }
                catch { }   // logging must never take the app down
            }
        }
    }

    // ------------------------------------------------------------------
    // Theme & native Windows 11 chrome helpers
    // ------------------------------------------------------------------
    static class UiTheme
    {
        const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        const int DWMWCP_ROUND = 2;

        static readonly Font MenuFont = new Font("Segoe UI", 9.5f);

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
        [DllImport("user32.dll")]
        static extern bool SetProcessDpiAwarenessContext(IntPtr value);
        [DllImport("user32.dll")]
        static extern bool SetProcessDPIAware();

        public static void EnableDpiAwareness()
        {
            try
            {
                if (SetProcessDpiAwarenessContext(new IntPtr(-4))) return; // PER_MONITOR_AWARE_V2
            }
            catch { }
            try { SetProcessDPIAware(); } catch { }
        }

        public static bool IsDark
        {
            get
            {
                try
                {
                    using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                    {
                        if (k != null)
                        {
                            object v = k.GetValue("AppsUseLightTheme");
                            if (v is int) return ((int)v) == 0;
                        }
                    }
                }
                catch { }
                return true;
            }
        }

        public static Color WindowBg { get { return IsDark ? Color.FromArgb(24, 25, 29) : Color.FromArgb(247, 248, 250); } }
        public static Color SurfaceBg { get { return IsDark ? Color.FromArgb(30, 32, 38) : Color.White; } }
        public static Color HeaderBg { get { return IsDark ? Color.FromArgb(36, 38, 46) : Color.FromArgb(243, 244, 246); } }
        public static Color HoverBg { get { return IsDark ? Color.FromArgb(40, 44, 54) : Color.FromArgb(243, 246, 251); } }
        public static Color SelectBg { get { return IsDark ? Color.FromArgb(42, 54, 78) : Color.FromArgb(232, 241, 255); } }
        public static Color Border { get { return IsDark ? Color.FromArgb(52, 56, 68) : Color.FromArgb(224, 228, 235); } }
        public static Color TextPrimary { get { return IsDark ? Color.FromArgb(243, 244, 246) : Color.FromArgb(17, 24, 39); } }
        public static Color TextMuted { get { return IsDark ? Color.FromArgb(156, 163, 175) : Color.FromArgb(107, 114, 128); } }
        public static Color WarnText { get { return IsDark ? Color.FromArgb(251, 176, 92) : Color.FromArgb(186, 82, 0); } }
        public static Color AccentGreen { get { return IsDark ? Color.FromArgb(52, 211, 153) : Color.FromArgb(16, 152, 102); } }
        public static Color AccentBlue { get { return IsDark ? Color.FromArgb(96, 165, 250) : Color.FromArgb(37, 99, 235); } }
        public static Color AccentWarn { get { return IsDark ? Color.FromArgb(251, 146, 60) : Color.FromArgb(217, 119, 6); } }

        public static void ApplyWindowChrome(IntPtr hwnd, bool roundCorners)
        {
            if (hwnd == IntPtr.Zero) return;
            try
            {
                int dark = IsDark ? 1 : 0;
                DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, 4);
                if (roundCorners)
                {
                    int pref = DWMWCP_ROUND;
                    DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, 4);
                }
            }
            catch { }
        }

        public static System.Drawing.Drawing2D.GraphicsPath RoundedRect(RectangleF r, float radius)
        {
            var path = new System.Drawing.Drawing2D.GraphicsPath();
            float d = radius * 2f;
            if (d > r.Width) d = r.Width;
            if (d > r.Height) d = r.Height;
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        public static void ApplyMenuTheme(ContextMenuStrip menu)
        {
            menu.ShowImageMargin = false;
            menu.BackColor = SurfaceBg;
            menu.ForeColor = TextPrimary;
            menu.Font = MenuFont;
            menu.Renderer = new ThemedMenuRenderer();
        }

        class ThemedColorTable : ProfessionalColorTable
        {
            public override Color MenuBorder { get { return Border; } }
            public override Color MenuItemBorder { get { return Color.Transparent; } }
            public override Color MenuItemSelected { get { return HoverBg; } }
            public override Color ToolStripDropDownBackground { get { return SurfaceBg; } }
            public override Color SeparatorDark { get { return Border; } }
            public override Color SeparatorLight { get { return Border; } }
        }

        class ThemedMenuRenderer : ToolStripProfessionalRenderer
        {
            public ThemedMenuRenderer() : base(new ThemedColorTable()) { RoundedEdges = false; }
            protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
            {
                e.TextColor = e.Item.Enabled ? TextPrimary : TextMuted;
                base.OnRenderItemText(e);
            }
        }
    }

    // ------------------------------------------------------------------
    // Popup card
    // ------------------------------------------------------------------
    class Popup : Form
    {
        static Popup _current;
        readonly System.Windows.Forms.Timer _close;
        readonly Color _accent;
        readonly Font _fEyebrow;
        readonly Font _fTitle;
        readonly Font _fDevice;
        readonly Font _fMeta;
        readonly Font _fVerdict;

        public static void Show(UsbDevice d, int best, bool upgrade)
        {
            int severity;
            string verdict = SpeedText.Verdict(d, best, out severity);
            Color accent = severity == 1 ? UiTheme.AccentWarn : (d.Mbps >= 5000 ? UiTheme.AccentGreen : UiTheme.AccentBlue);
            string title = (upgrade ? "\u2191 Now " : "") + SpeedText.Speed(d.Mbps) + "  \u00b7  " + SpeedText.Link(d.Speed);
            string meta = SpeedText.Throughput(d.Mbps) + (best > d.Mbps ? "  \u00b7  Best: " + SpeedText.Speed(best) : "");
            Open(title, d.Name, meta, verdict, accent, severity == 1);
        }

        public static void ShowMessage(string title, string body, bool warning)
        {
            Open(title, null, null, body, warning ? UiTheme.AccentWarn : UiTheme.AccentBlue, warning);
        }

        static void Open(string title, string device, string meta, string verdict, Color accent, bool warning)
        {
            if (_current != null && !_current.IsDisposed) _current.Close();
            try { _current = new Popup(title, device, meta, verdict, accent, warning); _current.Show(); }
            catch (Exception ex) { Log.Write("popup: " + ex.Message); }
        }

        Popup(string title, string device, string meta, string verdict, Color accent, bool warning)
        {
            _accent = accent;
            float scale = 1f;
            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) scale = g.DpiX / 96f;

            int w = (int)(400 * scale);
            int padX = (int)(20 * scale);
            int padTop = (int)(12 * scale);
            int padBottom = (int)(14 * scale);
            int contentW = w - padX - (int)(18 * scale);

            _fEyebrow = new Font("Segoe UI Semibold", 7.5f);
            _fTitle = new Font("Segoe UI Semibold", 12.5f);
            _fDevice = new Font("Segoe UI Semibold", 9.5f);
            _fMeta = new Font("Segoe UI", 8.5f);
            _fVerdict = new Font("Segoe UI", 9f);

            int y = padTop;
            var eyebrow = new Label();
            eyebrow.Text = "USB SPEED WATCH";
            eyebrow.Font = _fEyebrow;
            eyebrow.ForeColor = UiTheme.TextMuted;
            eyebrow.BackColor = Color.Transparent;
            int eyeH = (int)(16 * scale);
            eyebrow.SetBounds(padX, y, contentW - (int)(24 * scale), eyeH);
            Controls.Add(eyebrow);

            var closeHint = new Label();
            closeHint.Text = "\u00d7";
            closeHint.Font = _fTitle;
            closeHint.ForeColor = UiTheme.TextMuted;
            closeHint.BackColor = Color.Transparent;
            closeHint.TextAlign = ContentAlignment.TopRight;
            closeHint.Cursor = Cursors.Hand;
            closeHint.SetBounds(w - (int)(34 * scale), (int)(6 * scale), (int)(24 * scale), (int)(24 * scale));
            Controls.Add(closeHint);

            y += eyeH + (int)(2 * scale);

            Size titleSz = TextRenderer.MeasureText(title, _fTitle, new Size(contentW, 0), TextFormatFlags.SingleLine);
            var titleLabel = new Label();
            titleLabel.Text = title;
            titleLabel.Font = _fTitle;
            titleLabel.ForeColor = UiTheme.TextPrimary;
            titleLabel.BackColor = Color.Transparent;
            titleLabel.SetBounds(padX, y, contentW, titleSz.Height + (int)(2 * scale));
            Controls.Add(titleLabel);
            y += titleSz.Height + (int)(6 * scale);

            if (!string.IsNullOrEmpty(device))
            {
                Size devSz = TextRenderer.MeasureText(device, _fDevice, new Size(contentW, 0), TextFormatFlags.WordBreak);
                var devLabel = new Label();
                devLabel.Text = device;
                devLabel.Font = _fDevice;
                devLabel.ForeColor = UiTheme.TextPrimary;
                devLabel.BackColor = Color.Transparent;
                devLabel.SetBounds(padX, y, contentW, devSz.Height + (int)(2 * scale));
                Controls.Add(devLabel);
                y += devSz.Height + (int)(2 * scale);
            }

            if (!string.IsNullOrEmpty(meta))
            {
                Size metaSz = TextRenderer.MeasureText(meta, _fMeta, new Size(contentW, 0), TextFormatFlags.WordBreak);
                var metaLabel = new Label();
                metaLabel.Text = meta;
                metaLabel.Font = _fMeta;
                metaLabel.ForeColor = UiTheme.TextMuted;
                metaLabel.BackColor = Color.Transparent;
                metaLabel.SetBounds(padX, y, contentW, metaSz.Height + (int)(2 * scale));
                Controls.Add(metaLabel);
                y += metaSz.Height + (int)(6 * scale);
            }

            Size verdSz = TextRenderer.MeasureText(verdict, _fVerdict, new Size(contentW, 0), TextFormatFlags.WordBreak);
            var verdLabel = new Label();
            verdLabel.Text = verdict;
            verdLabel.Font = _fVerdict;
            verdLabel.ForeColor = warning ? UiTheme.WarnText : UiTheme.TextMuted;
            verdLabel.BackColor = Color.Transparent;
            verdLabel.SetBounds(padX, y, contentW, verdSz.Height + (int)(4 * scale));
            Controls.Add(verdLabel);
            y += verdSz.Height + padBottom;

            Rectangle wa = Screen.FromPoint(Cursor.Position).WorkingArea;
            int margin = (int)(16 * scale);

            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            BackColor = UiTheme.SurfaceBg;
            DoubleBuffered = true;
            AutoScaleMode = AutoScaleMode.None;
            Cursor = Cursors.Hand;
            Bounds = new Rectangle(wa.Right - w - margin, wa.Bottom - y - margin, w, y);

            _close = new System.Windows.Forms.Timer();
            _close.Interval = 9000;
            _close.Tick += delegate { _close.Stop(); Close(); };
            _close.Start();

            EventHandler dismiss = delegate { Close(); };
            EventHandler pause = delegate { _close.Stop(); };
            EventHandler resume = delegate { if (!IsDisposed) _close.Start(); };
            Click += dismiss;
            MouseEnter += pause;
            MouseLeave += resume;
            foreach (Control c in Controls)
            {
                c.Click += dismiss;
                c.MouseEnter += pause;
                c.MouseLeave += resume;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            UiTheme.ApplyWindowChrome(Handle, true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using (var pen = new Pen(UiTheme.Border, 1f))
                e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
            using (var path = UiTheme.RoundedRect(new RectangleF(6, 10, 4, Height - 20), 2f))
            using (var brush = new SolidBrush(_accent))
                e.Graphics.FillPath(brush, path);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            if (_current == this) _current = null;
            base.OnFormClosed(e);
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x08000000;   // WS_EX_NOACTIVATE - never steal focus
                cp.ExStyle |= 0x00000080;   // WS_EX_TOOLWINDOW - stay out of Alt+Tab
                cp.ClassStyle |= 0x00020000; // CS_DROPSHADOW
                return cp;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_close != null) _close.Dispose();
                if (_fEyebrow != null) _fEyebrow.Dispose();
                if (_fTitle != null) _fTitle.Dispose();
                if (_fDevice != null) _fDevice.Dispose();
                if (_fMeta != null) _fMeta.Dispose();
                if (_fVerdict != null) _fVerdict.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    // ------------------------------------------------------------------
    // Device list window
    // ------------------------------------------------------------------
    class SmoothListView : ListView
    {
        public SmoothListView()
        {
            DoubleBuffered = true;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
        }
    }

    class ViewerForm : Form
    {
        readonly SmoothListView _list = new SmoothListView();
        readonly ImageList _rowSpacer = new ImageList();
        readonly Label _title = new Label();
        readonly Label _status = new Label();
        readonly Button _refresh = new Button();
        readonly ContextMenuStrip _rowMenu = new ContextMenuStrip();
        readonly History _history;
        readonly Targets _targets;
        readonly Action<UsbDevice, int> _onTarget;
        readonly Action _onRescan;
        readonly ListViewGroup _storageGroup = new ListViewGroup("USB storage");
        readonly ListViewGroup _otherGroup = new ListViewGroup("Other USB devices");
        readonly Font _fTitle = new Font("Segoe UI Semibold", 12.5f);
        readonly Font _fStatus = new Font("Segoe UI", 8.75f);
        readonly Font _fList = new Font("Segoe UI", 9.25f);
        readonly Font _fPill = new Font("Segoe UI Semibold", 8.5f);
        readonly Font _fHeader = new Font("Segoe UI Semibold", 8.5f);
        readonly Font _fButton = new Font("Segoe UI Semibold", 9f);
        readonly Font _fBadge = new Font("Segoe UI Semibold", 7.5f);
        int _hoveredIndex = -1;

        public ViewerForm(History history, Targets targets, Action<UsbDevice, int> onTarget, Action onRescan)
        {
            _history = history;
            _targets = targets;
            _onTarget = onTarget;
            _onRescan = onRescan;

            Text = "USB Speed Watch";
            BackColor = UiTheme.WindowBg;
            ForeColor = UiTheme.TextPrimary;
            Font = _fList;
            ClientSize = new Size(1020, 420);
            StartPosition = FormStartPosition.CenterScreen;
            MinimumSize = new Size(700, 280);

            UiTheme.ApplyMenuTheme(_rowMenu);

            var top = new Panel();
            top.Dock = DockStyle.Top;
            top.Height = 64;
            top.BackColor = UiTheme.WindowBg;
            top.Paint += delegate(object s, PaintEventArgs e)
            {
                using (var pen = new Pen(UiTheme.Border, 1f))
                    e.Graphics.DrawLine(pen, 0, top.Height - 1, top.Width, top.Height - 1);
            };

            _title.Text = "USB Speed Watch";
            _title.Font = _fTitle;
            _title.ForeColor = UiTheme.TextPrimary;
            _title.AutoSize = true;
            _title.Location = new Point(18, 10);

            _status.Text = "Scanning USB hubs\u2026";
            _status.Font = _fStatus;
            _status.ForeColor = UiTheme.TextMuted;
            _status.AutoSize = false;
            _status.SetBounds(18, 36, 760, 20);
            _status.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            _refresh.Text = "Rescan";
            _refresh.Font = _fButton;
            _refresh.FlatStyle = FlatStyle.Flat;
            _refresh.BackColor = UiTheme.SurfaceBg;
            _refresh.ForeColor = UiTheme.TextPrimary;
            _refresh.FlatAppearance.BorderColor = UiTheme.Border;
            _refresh.FlatAppearance.BorderSize = 1;
            _refresh.FlatAppearance.MouseOverBackColor = UiTheme.HoverBg;
            _refresh.FlatAppearance.MouseDownBackColor = UiTheme.SelectBg;
            _refresh.Cursor = Cursors.Hand;
            _refresh.Size = new Size(96, 32);
            _refresh.Location = new Point(ClientSize.Width - 114, 16);
            _refresh.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _refresh.Click += delegate { if (_onRescan != null) _onRescan(); };

            top.Controls.Add(_title);
            top.Controls.Add(_status);
            top.Controls.Add(_refresh);

            if (Elevation.IsElevated)
            {
                var badge = new Label();
                badge.Text = "ADMIN";
                badge.Font = _fBadge;
                badge.ForeColor = UiTheme.AccentGreen;
                badge.BackColor = UiTheme.SurfaceBg;
                badge.TextAlign = ContentAlignment.MiddleCenter;
                badge.Size = new Size(54, 22);
                badge.Location = new Point(ClientSize.Width - 178, 21);
                badge.Anchor = AnchorStyles.Top | AnchorStyles.Right;
                badge.Paint += delegate(object s, PaintEventArgs e)
                {
                    using (var pen = new Pen(UiTheme.Border, 1f))
                        e.Graphics.DrawRectangle(pen, 0, 0, badge.Width - 1, badge.Height - 1);
                };
                top.Controls.Add(badge);
            }

            var footer = new Panel();
            footer.Dock = DockStyle.Bottom;
            footer.Height = 30;
            footer.BackColor = UiTheme.WindowBg;
            footer.Paint += delegate(object s, PaintEventArgs e)
            {
                using (var pen = new Pen(UiTheme.Border, 1f))
                    e.Graphics.DrawLine(pen, 0, 0, footer.Width, 0);
            };
            var hint = new Label();
            hint.Text = "Right-click a storage device to configure auto-reconnect  \u00b7  Double-click tray icon anytime to reopen";
            hint.Font = _fStatus;
            hint.ForeColor = UiTheme.TextMuted;
            hint.Dock = DockStyle.Fill;
            hint.TextAlign = ContentAlignment.MiddleLeft;
            hint.Padding = new Padding(18, 0, 18, 0);
            footer.Controls.Add(hint);

            _rowSpacer.ImageSize = new Size(1, 34);
            _list.SmallImageList = _rowSpacer;
            _list.View = View.Details;
            _list.FullRowSelect = true;
            _list.HideSelection = false;
            _list.BorderStyle = BorderStyle.None;
            _list.BackColor = UiTheme.SurfaceBg;
            _list.ForeColor = UiTheme.TextPrimary;
            _list.Font = _fList;
            _list.Dock = DockStyle.Fill;
            _list.OwnerDraw = true;
            _list.Columns.Add("Device", 260);
            _list.Columns.Add("Link speed", 112);
            _list.Columns.Add("Speed class", 112);
            _list.Columns.Add("Best seen", 96);
            _list.Columns.Add("Auto-retry", 96);
            _list.Columns.Add("Verdict", 320);
            _list.ShowGroups = true;
            _list.Groups.Add(_storageGroup);
            _list.Groups.Add(_otherGroup);
            _list.DrawColumnHeader += OnDrawColumnHeader;
            _list.DrawItem += delegate { };
            _list.DrawSubItem += OnDrawSubItem;
            _list.MouseMove += OnListMouseMove;
            _list.MouseLeave += delegate { SetHovered(-1); };
            _list.MouseUp += delegate(object s, MouseEventArgs e) { if (e.Button == MouseButtons.Right) ShowRowMenu(e.Location); };
            _list.Resize += delegate { FitLastColumn(); };

            Controls.Add(_list);
            Controls.Add(top);
            Controls.Add(footer);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            UiTheme.ApplyWindowChrome(Handle, false);
        }

        void FitLastColumn()
        {
            if (_list.Columns.Count < 6) return;
            int used = 0;
            for (int i = 0; i < 5; i++) used += _list.Columns[i].Width;
            int avail = _list.ClientSize.Width - used - 4;
            if (avail > 180) _list.Columns[5].Width = avail;
        }

        void SetHovered(int index)
        {
            if (_hoveredIndex == index) return;
            int prev = _hoveredIndex;
            _hoveredIndex = index;
            if (prev >= 0 && prev < _list.Items.Count) _list.Invalidate(_list.Items[prev].Bounds);
            if (_hoveredIndex >= 0 && _hoveredIndex < _list.Items.Count) _list.Invalidate(_list.Items[_hoveredIndex].Bounds);
        }

        void OnListMouseMove(object sender, MouseEventArgs e)
        {
            ListViewItem item = _list.GetItemAt(e.X, e.Y);
            SetHovered(item != null ? item.Index : -1);
        }

        void OnDrawColumnHeader(object sender, DrawListViewColumnHeaderEventArgs e)
        {
            using (var bg = new SolidBrush(UiTheme.HeaderBg))
                e.Graphics.FillRectangle(bg, e.Bounds);
            using (var pen = new Pen(UiTheme.Border, 1f))
                e.Graphics.DrawLine(pen, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
            Rectangle textRect = new Rectangle(e.Bounds.X + 12, e.Bounds.Y, Math.Max(0, e.Bounds.Width - 16), e.Bounds.Height);
            TextRenderer.DrawText(e.Graphics, e.Header.Text.ToUpperInvariant(), _fHeader, textRect, UiTheme.TextMuted,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
        }

        void OnDrawSubItem(object sender, DrawListViewSubItemEventArgs e)
        {
            UsbDevice d = e.Item.Tag as UsbDevice;
            bool selected = e.Item.Selected;
            bool hovered = e.ItemIndex == _hoveredIndex;
            Color bg = selected ? UiTheme.SelectBg : (hovered ? UiTheme.HoverBg : UiTheme.SurfaceBg);
            using (var b = new SolidBrush(bg))
                e.Graphics.FillRectangle(b, e.Bounds);
            using (var pen = new Pen(Color.FromArgb(UiTheme.IsDark ? 36 : 235, UiTheme.Border), 1f))
                e.Graphics.DrawLine(pen, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);

            if (e.ColumnIndex == 1 && d != null)
            {
                int sev = 0;
                if (d.IsStorage) SpeedText.Verdict(d, _history.Best(d), out sev);
                Color accent = (d.IsStorage && sev == 1) ? UiTheme.AccentWarn
                    : (d.Mbps >= 5000 ? UiTheme.AccentGreen : (d.Mbps >= 480 ? UiTheme.AccentBlue : UiTheme.AccentWarn));
                DrawPill(e.Graphics, e.Bounds, e.SubItem.Text, accent);
                return;
            }

            if (e.ColumnIndex == 4 && e.SubItem.Text != "off")
            {
                DrawPill(e.Graphics, e.Bounds, e.SubItem.Text, UiTheme.AccentBlue);
                return;
            }

            Color fg = UiTheme.TextPrimary;
            if (e.ColumnIndex == 2 || e.ColumnIndex == 3 || (e.ColumnIndex == 4 && e.SubItem.Text == "off"))
                fg = UiTheme.TextMuted;
            else if (e.ColumnIndex == 5)
                fg = (d != null && d.IsStorage && e.Item.ForeColor != UiTheme.TextPrimary) ? UiTheme.WarnText : UiTheme.TextMuted;

            Rectangle textRect = new Rectangle(e.Bounds.X + 12, e.Bounds.Y, Math.Max(0, e.Bounds.Width - 18), e.Bounds.Height);
            TextRenderer.DrawText(e.Graphics, e.SubItem.Text, _fList, textRect, fg,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }

        void DrawPill(Graphics g, Rectangle cell, string text, Color accent)
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            Size sz = TextRenderer.MeasureText(text, _fPill);
            int pw = Math.Min(cell.Width - 16, sz.Width + 14);
            int ph = 22;
            int px = cell.X + 10;
            int py = cell.Y + (cell.Height - ph) / 2;
            var rect = new RectangleF(px, py, pw, ph);
            using (var path = UiTheme.RoundedRect(rect, 11f))
            using (var fill = new SolidBrush(Color.FromArgb(UiTheme.IsDark ? 42 : 28, accent)))
            using (var border = new Pen(Color.FromArgb(UiTheme.IsDark ? 110 : 90, accent), 1f))
            {
                g.FillPath(fill, path);
                g.DrawPath(border, path);
            }
            TextRenderer.DrawText(g, text, _fPill, new Rectangle(px, py, pw, ph), accent,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }

        public void UpdateDevices(List<UsbDevice> devices)
        {
            try
            {
                _list.BeginUpdate();
                int storageCount = 0;
                try
                {
                    _list.Items.Clear();
                    foreach (UsbDevice d in devices)
                    {
                        if (d.IsHub || d.DeviceClass == 9) continue;
                        int sev = 0;
                        string verdict = d.IsStorage ? SpeedText.Verdict(d, _history.Best(d), out sev) : "Not storage (speed not judged)";
                        var item = new ListViewItem(d.Name);
                        item.Tag = d;
                        item.Group = d.IsStorage ? _storageGroup : _otherGroup;
                        if (d.IsStorage) storageCount++;
                        item.SubItems.Add(SpeedText.Speed(d.Mbps));
                        item.SubItems.Add(SpeedText.Link(d.Speed));
                        int best = _history.Best(d);
                        item.SubItems.Add(best > 0 ? SpeedText.Speed(best) : "\u2014");
                        int target = _targets.Get(d);
                        item.SubItems.Add(target > 0 ? SpeedText.Speed(target) : "off");
                        item.SubItems.Add(verdict);
                        item.ForeColor = sev == 1 ? UiTheme.WarnText : UiTheme.TextPrimary;
                        _list.Items.Add(item);
                    }
                }
                finally { _list.EndUpdate(); }
                FitLastColumn();
                _status.Text = storageCount + " storage  \u00b7  " + (_list.Items.Count - storageCount) + " other  \u00b7  updated " +
                               DateTime.Now.ToString("HH:mm:ss");
            }
            catch (Exception ex) { Log.Write("viewer update: " + ex.Message); }
        }

        void ShowRowMenu(Point where)
        {
            ListViewItem item = _list.GetItemAt(where.X, where.Y);
            if (item == null) return;
            item.Selected = true;
            UsbDevice d = item.Tag as UsbDevice;
            if (d == null || !d.IsStorage) return;

            _rowMenu.Items.Clear();
            if (!d.HasSerial)
            {
                var info = new ToolStripMenuItem("Auto-reconnect unavailable (no hardware serial)");
                info.Enabled = false;
                _rowMenu.Items.Add(info);
                _rowMenu.Show(_list, where);
                return;
            }

            int current = _targets.Get(d);
            int[] speeds = { 480, 5000, 10000 };
            foreach (int mbps in speeds)
            {
                int target = mbps;
                var mi = new ToolStripMenuItem("Reconnect until " + SpeedText.Speed(mbps), null,
                    delegate { if (d != null) _onTarget(d, target); });
                mi.Checked = current == mbps;
                _rowMenu.Items.Add(mi);
            }
            _rowMenu.Items.Add(new ToolStripSeparator());
            var off = new ToolStripMenuItem("Stop reconnecting", null, delegate { if (d != null) _onTarget(d, 0); });
            off.Checked = current == 0;
            _rowMenu.Items.Add(off);
            _rowMenu.Show(_list, where);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); }
            base.OnFormClosing(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _rowMenu.Dispose();
                _rowSpacer.Dispose();
                _fTitle.Dispose();
                _fStatus.Dispose();
                _fList.Dispose();
                _fPill.Dispose();
                _fHeader.Dispose();
                _fButton.Dispose();
                _fBadge.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    // ------------------------------------------------------------------
    // Tray application
    // ------------------------------------------------------------------
    class TrayContext : ApplicationContext
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunValue = "UsbSpeedWatch";
        const int MaxAttempts = 6;

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool DestroyIcon(IntPtr hIcon);

        class RetryState
        {
            public int Attempts;
            public double LastSeconds;
            public bool InFlight;
            public bool Done;
        }

        readonly Control _uiSync = new Control();
        readonly NotifyIcon _tray = new NotifyIcon();
        readonly System.Windows.Forms.Timer _debounce = new System.Windows.Forms.Timer();
        readonly System.Windows.Forms.Timer _removalDebounce = new System.Windows.Forms.Timer();
        readonly System.Windows.Forms.Timer _followup = new System.Windows.Forms.Timer();
        readonly System.Windows.Forms.Timer _verify = new System.Windows.Forms.Timer();
        readonly History _history = History.Load();
        readonly Targets _targets = Targets.Load();
        readonly HiddenWindow _window;
        readonly ViewerForm _viewer;

        readonly Dictionary<string, UsbDevice> _last = new Dictionary<string, UsbDevice>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, double> _firstSeen = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, RetryState> _retry = new Dictionary<string, RetryState>(StringComparer.OrdinalIgnoreCase);
        List<UsbDevice> _lastDevices = new List<UsbDevice>();
        int _followupsLeft;
        bool _startupDone;
        bool _showViewerAfterStartup;
        bool _muted;
        bool _exiting;
        bool _scanRunning;
        bool _scanQueued;
        bool _queuedNotify;

        readonly Dictionary<Color, Icon> _icons = new Dictionary<Color, Icon>();
        readonly ToolStripMenuItem _pauseItem = new ToolStripMenuItem("Pause notifications");
        readonly ToolStripMenuItem _autoRunItem = new ToolStripMenuItem("Start with Windows");

        static double MonotonicSeconds()
        {
            return Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        }

        public TrayContext(bool showViewerOnStart)
        {
            IntPtr _ = _uiSync.Handle; // force UI-thread handle creation for BeginInvoke
            _showViewerAfterStartup = showViewerOnStart;
            _viewer = new ViewerForm(_history, _targets, SetTarget, delegate { RequestScan(true); });
            Log.Debug("elevated=" + Elevation.IsElevated);

            var menu = new ContextMenuStrip();
            UiTheme.ApplyMenuTheme(menu);
            var open = new ToolStripMenuItem("Show connected devices", null, delegate { ShowViewer(); });
            var rescan = new ToolStripMenuItem("Rescan now", null, delegate { ShowViewer(); RequestScan(true); });
            _pauseItem.Click += delegate { _muted = !_muted; _pauseItem.Checked = _muted; };
            _autoRunItem.Click += delegate { SetAutoStart(!_autoRunItem.Checked); _autoRunItem.Checked = IsAutoStart(); };
            menu.Items.Add(open);
            menu.Items.Add(rescan);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(_pauseItem);
            menu.Items.Add(_autoRunItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("Exit", null, delegate { BeginExit(); }));
            menu.Opening += delegate { _autoRunItem.Checked = IsAutoStart(); _pauseItem.Checked = _muted; };

            _tray.ContextMenuStrip = menu;
            _tray.Text = "USB Speed Watch";
            _tray.Visible = true;
            _tray.MouseDoubleClick += delegate { ShowViewer(); };
            SetTrayIcon(Color.FromArgb(120, 120, 130));

            _window = new HiddenWindow(OnDeviceChange);

            _debounce.Interval = 2000;
            _debounce.Tick += delegate { _debounce.Stop(); _followupsLeft = 2; RequestScan(true); _followup.Start(); };
            _removalDebounce.Interval = 300;
            _removalDebounce.Tick += delegate { _removalDebounce.Stop(); RequestScan(true); };
            _followup.Interval = 3000;
            _followup.Tick += delegate { RequestScan(true); if (--_followupsLeft <= 0) _followup.Stop(); };

            // Runs only while a drive is being reconnected, to check the new speed.
            _verify.Interval = 4000;
            _verify.Tick += delegate { RequestScan(true); };

            // First scan happens after the message loop is alive: no notification flood.
            var startup = new System.Windows.Forms.Timer();
            startup.Interval = 800;
            startup.Tick += delegate
            {
                startup.Stop();
                startup.Dispose();
                RequestScan(false);
            };
            startup.Start();
        }

        void OnDeviceChange(int reason)
        {
            if (_exiting) return;
            Log.Debug("device change reason=0x" + reason.ToString("X"));
            if (reason == 0x8004)   // DBT_DEVICEREMOVECOMPLETE: coalesce removal bursts without cancelling arrival debounce
            {
                _removalDebounce.Stop();
                _removalDebounce.Start();
                return;
            }
            if (reason == 0x8000 || reason == 0x0007) // DBT_DEVICEARRIVAL / DBT_DEVNODES_CHANGED
            {
                _debounce.Stop();
                _debounce.Start();   // let enumeration settle first
            }
        }

        void RequestScan(bool notify)
        {
            if (_exiting) return;
            if (_scanRunning)
            {
                _scanQueued = true;
                _queuedNotify = _queuedNotify || notify;
                return;
            }
            _scanRunning = true;
            ThreadPool.QueueUserWorkItem(delegate
            {
                ScanResult res = null;
                try
                {
                    res = UsbScanner.Scan();
                    RegistryInfo info = RegistryInfo.Load(res.Devices);
                    foreach (UsbDevice d in res.Devices) info.Enrich(d);
                }
                catch (Exception ex) { Log.Write("scan worker: " + ex.Message); }

                if (_exiting || !_uiSync.IsHandleCreated) return;
                try
                {
                    _uiSync.BeginInvoke(new Action(delegate
                    {
                        _scanRunning = false;
                        if (!_exiting && res != null) ApplyScanResult(res, notify);
                        if (!_exiting && _scanQueued)
                        {
                            bool nextNotify = _queuedNotify;
                            _scanQueued = false;
                            _queuedNotify = false;
                            RequestScan(nextNotify);
                        }
                    }));
                }
                catch { }
            });
        }

        void ApplyScanResult(ScanResult res, bool notify)
        {
            try
            {
                List<UsbDevice> devices = res.Devices;
                Log.Debug("scan: " + devices.Count + " port(s), notify=" + notify + " failedHubs=" + res.FailedHubs.Count);
                if (res.HubEnumFailed)
                {
                    if (!_startupDone) FinishStartup();
                    return;
                }

                var current = new Dictionary<string, UsbDevice>(StringComparer.OrdinalIgnoreCase);
                foreach (UsbDevice d in devices)
                {
                    if (d.IsHub || d.DeviceClass == 9) continue;    // skip hubs themselves
                    current[d.Key] = d;
                }

                // Preserve prior snapshot entries for hubs that transiently failed to open.
                if (res.FailedHubs.Count > 0)
                {
                    foreach (var kv in _last)
                    {
                        if (!current.ContainsKey(kv.Key) && res.FailedHubs.Contains(kv.Value.HubPath))
                        {
                            current[kv.Key] = kv.Value;
                            devices.Add(kv.Value);
                        }
                    }
                }

                double now = MonotonicSeconds();
                bool historyDirty = false;
                bool allowNotify = notify && _startupDone;

                foreach (var kv in current)
                {
                    UsbDevice d = kv.Value;
                    UsbDevice prev;
                    if (!_last.TryGetValue(kv.Key, out prev))
                    {
                        _firstSeen[kv.Key] = now;
                        if (d.IsStorage && _history.Record(d, false)) historyDirty = true;
                        int target = _targets.Get(d);
                        bool retrying = d.IsStorage && target > 0 && d.Mbps < target;
                        RetryState st;
                        bool handledByRetrySuccess = _retry.TryGetValue(kv.Key, out st) && st.Attempts > 0 && target > 0 && d.Mbps >= target;
                        if (allowNotify && !_muted && d.IsStorage && !retrying && !handledByRetrySuccess)
                            Announce(d, false);
                        else
                            SetTrayFor(d);
                    }
                    else if (!prev.IsStorage && d.IsStorage)
                    {
                        if (_history.Record(d, false)) historyDirty = true;
                        int target = _targets.Get(d);
                        bool retrying = target > 0 && d.Mbps < target;
                        if (allowNotify && !_muted && !retrying)
                            Announce(d, false);
                        else
                            SetTrayFor(d);
                    }
                    else if (d.Mbps > prev.Mbps)
                    {
                        double seen;
                        _firstSeen.TryGetValue(kv.Key, out seen);
                        if (d.IsStorage && _history.Record(d, false)) historyDirty = true;
                        int target = _targets.Get(d);
                        bool retrying = d.IsStorage && target > 0 && d.Mbps < target;
                        RetryState st;
                        bool handledByRetrySuccess = _retry.TryGetValue(kv.Key, out st) && st.Attempts > 0 && target > 0 && d.Mbps >= target;
                        if (allowNotify && !_muted && d.IsStorage && !retrying && !handledByRetrySuccess && (now - seen) < 20.0)
                            Announce(d, true);
                        SetTrayFor(d);
                    }
                }
                if (historyDirty) _history.Save();

                _last.Clear();
                foreach (var kv in current) _last[kv.Key] = kv.Value;

                var staleFirstSeen = new List<string>();
                foreach (string k in _firstSeen.Keys)
                    if (!current.ContainsKey(k)) staleFirstSeen.Add(k);
                foreach (string k in staleFirstSeen) _firstSeen.Remove(k);

                _lastDevices = devices;

                ProcessTargets(current, res.FailedHubs);

                if (!_startupDone) FinishStartup();
                if (_viewer.Visible) _viewer.UpdateDevices(_lastDevices);
            }
            catch (Exception ex) { Log.Write("apply scan: " + ex.Message); }
        }

        void FinishStartup()
        {
            _startupDone = true;
            if (_showViewerAfterStartup)
            {
                _showViewerAfterStartup = false;
                ShowViewer();
            }
        }

        void Announce(UsbDevice d, bool upgrade)
        {
            int best = _history.Best(d);
            Popup.Show(d, best, upgrade);
            SetTrayFor(d);
            _tray.Text = Clip("USB Speed Watch - " + SpeedText.Speed(d.Mbps) + " (" + SpeedText.Link(d.Speed) + ") " + d.Name, 63);
        }

        static string Clip(string s, int max)
        {
            return s.Length <= max ? s : s.Substring(0, max - 1) + "\u2026";
        }

        void SetTrayFor(UsbDevice d)
        {
            if (!d.IsStorage) return;
            int sev;
            SpeedText.Verdict(d, _history.Best(d), out sev);
            SetTrayIcon(sev == 1 ? Color.FromArgb(245, 140, 50) : (d.Mbps >= 5000 ? Color.FromArgb(60, 190, 110) : Color.FromArgb(70, 150, 245)));
        }

        // Power-cycles a drive's port when it linked slower than the target
        // the user chose for that drive. Opt-in, capped, and admin-only.
        void ProcessTargets(Dictionary<string, UsbDevice> current, HashSet<string> failedHubs)
        {
            double now = MonotonicSeconds();

            foreach (var kv in current)
            {
                UsbDevice d = kv.Value;
                if (failedHubs != null && failedHubs.Contains(d.HubPath)) continue;
                if (!d.IsStorage || _targets.Get(d) <= 0)
                {
                    _retry.Remove(kv.Key);
                    continue;
                }
                if (!_retry.ContainsKey(kv.Key))
                {
                    var created = new RetryState();
                    created.LastSeconds = now;   // let the first enumeration settle
                    _retry[kv.Key] = created;
                }
            }

            var drop = new List<string>();
            foreach (var kv in new List<KeyValuePair<string, RetryState>>(_retry))
            {
                string key = kv.Key;
                RetryState st = kv.Value;
                if (st.InFlight) continue;
                UsbDevice d;
                if (!current.TryGetValue(key, out d))
                {
                    // A reconnect of ours takes the device away for a few seconds.
                    // After a give-up / error (Done), any absence is a real unplug.
                    if (st.Done || (now - st.LastSeconds) > 12.0) drop.Add(key);
                    continue;
                }
                if (failedHubs != null && failedHubs.Contains(d.HubPath)) continue;
                int target = _targets.Get(d);
                if (target <= 0) { drop.Add(key); continue; }
                if (d.Mbps >= target)
                {
                    drop.Add(key);
                    if (st.Attempts > 0)
                    {
                        _history.Record(d, true);
                        if (!_muted) Announce(d, true);
                        else SetTrayFor(d);
                    }
                    continue;
                }
                if (st.Done) continue;
                if ((now - st.LastSeconds) < 8.0) continue;

                if (st.Attempts >= MaxAttempts)
                {
                    st.Done = true;
                    if (!_muted)
                        Popup.ShowMessage("Still " + SpeedText.Speed(d.Mbps),
                            d.Name + "\r\nGave up after " + MaxAttempts + " reconnects. Try another port or cable, ideally a USB 3 port directly on the PC.", true);
                    continue;
                }
                if (!Elevation.IsElevated)
                {
                    st.Done = true;
                    Log.Write("reconnect " + d.Name + " skipped: not elevated");
                    if (!_muted)
                        Popup.ShowMessage("Administrator needed",
                            "Auto-reconnect needs USB Speed Watch to run elevated. Right-click the drive in USB Speed Watch to set up elevated auto-reconnect.", true);
                    continue;
                }

                st.Attempts++;
                st.LastSeconds = now;
                st.InFlight = true;
                UsbDevice targetDevice = d;
                RetryState state = st;
                ThreadPool.QueueUserWorkItem(delegate
                {
                    string error = null;
                    bool ok = false;
                    try
                    {
                        ok = DeviceControl.Reconnect(targetDevice, out error);
                    }
                    catch (Exception ex)
                    {
                        Log.Write("reconnect worker: " + ex);
                        error = "Unexpected reconnect error: " + ex.Message;
                        ok = false;
                    }
                    Log.Debug("reconnect " + targetDevice.Name + " #" + state.Attempts + " ok=" + ok + " " + error);
                    if (_exiting || !_uiSync.IsHandleCreated) return;
                    try
                    {
                        _uiSync.BeginInvoke(new Action(delegate
                        {
                            state.InFlight = false;
                            state.LastSeconds = MonotonicSeconds();
                            if (_exiting) return;
                            if (ok)
                            {
                                if (!_verify.Enabled) _verify.Start();
                            }
                            else
                            {
                                state.Done = true;
                                if (!_muted) Popup.ShowMessage("Reconnect failed", error, true);
                            }
                            UpdateVerifyTimer();
                        }));
                    }
                    catch { }
                });
            }

            foreach (string key in drop) _retry.Remove(key);
            UpdateVerifyTimer();
        }

        void UpdateVerifyTimer()
        {
            bool pending = false;
            foreach (var kv in _retry)
                if (!kv.Value.Done) { pending = true; break; }
            if (pending)
            {
                if (!_verify.Enabled) _verify.Start();
            }
            else _verify.Stop();
        }

        void SetTarget(UsbDevice d, int mbps)
        {
            if (!d.IsStorage || !d.HasSerial) return;
            if (mbps > 0)
            {
                string warning = "Power-cycle this drive's USB port (it disappears for a few seconds) up to " + MaxAttempts +
                                 " times until it links at " + SpeedText.Speed(mbps) + "?\r\n\r\nDrives with open files are skipped, but avoid enabling this while writing to the drive.";
                if (MessageBox.Show(warning, "USB Speed Watch", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK)
                    return;

                if (!Elevation.IsElevated)
                {
                    if (MessageBox.Show("Auto-reconnect needs administrator rights.\r\n\r\nUSB Speed Watch will copy itself to Program Files, install an elevated logon task (no UAC prompt later), and restart elevated.\r\n\r\nContinue?",
                        "USB Speed Watch", MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK)
                        return;
                    int previous = _targets.Get(d);
                    if (!_targets.Set(d, mbps))
                    {
                        MessageBox.Show("Could not save target settings.", "USB Speed Watch", MessageBoxButtons.OK, MessageBoxIcon.Error);
                        return;
                    }
                    try
                    {
                        Elevation.InstallAndRestart();
                        using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
                            if (k != null) k.DeleteValue(RunValue, false);
                        BeginExit();
                    }
                    catch (Exception ex)
                    {
                        _targets.Set(d, previous);
                        Log.Write("elevate: " + ex.Message);
                        MessageBox.Show(ex.Message, "USB Speed Watch", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    }
                    return;
                }
            }

            if (!_targets.Set(d, mbps))
            {
                MessageBox.Show("Could not save target settings.", "USB Speed Watch", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            _retry.Remove(d.Key);
            if (_viewer.Visible) _viewer.UpdateDevices(_lastDevices);
            RequestScan(false);
        }

        void SetTrayIcon(Color color)
        {
            Icon icon;
            if (!_icons.TryGetValue(color, out icon))
            {
                using (var bmp = new Bitmap(16, 16))
                {
                    using (var g = Graphics.FromImage(bmp))
                    {
                        g.Clear(Color.Transparent);
                        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                        using (var b = new SolidBrush(color)) g.FillEllipse(b, 1, 1, 14, 14);
                        using (var pen = new Pen(Color.FromArgb(40, 0, 0, 0), 1f)) g.DrawEllipse(pen, 1, 1, 13, 13);
                        using (var pen = new Pen(Color.White, 1.6f))
                        {
                            g.DrawLine(pen, 4, 8, 12, 8);
                            g.DrawLine(pen, 8, 8, 8, 4);
                            g.DrawLine(pen, 8, 8, 8, 12);
                        }
                    }
                    IntPtr hIcon = bmp.GetHicon();
                    try
                    {
                        using (Icon raw = Icon.FromHandle(hIcon))
                            icon = (Icon)raw.Clone();
                    }
                    finally { DestroyIcon(hIcon); }
                }
                _icons[color] = icon;
            }
            _tray.Icon = icon;
            if (!_viewer.IsDisposed) _viewer.Icon = icon;
        }

        void ShowViewer()
        {
            _viewer.UpdateDevices(_lastDevices);
            if (!_viewer.Visible) _viewer.Show();
            if (_viewer.WindowState == FormWindowState.Minimized) _viewer.WindowState = FormWindowState.Normal;
            _viewer.Activate();
        }

        static bool IsAutoStart()
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey))
                if (k != null && k.GetValue(RunValue) != null) return true;
            return Elevation.TaskExists();
        }

        static void SetAutoStart(bool on)
        {
            bool elevated = Elevation.IsElevated;
            if (on && elevated)
            {
                try
                {
                    Elevation.CreateTask(false);
                    using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
                        if (k != null) k.DeleteValue(RunValue, false);
                }
                catch (Exception ex)
                {
                    Log.Write("autostart on: " + ex.Message);
                    MessageBox.Show("Could not enable Start with Windows: " + ex.Message, "USB Speed Watch", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                return;
            }
            if (on)
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
                    if (k != null) k.SetValue(RunValue, "\"" + Application.ExecutablePath + "\"");
                return;
            }
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
                if (k != null) k.DeleteValue(RunValue, false);
            if (Elevation.TaskExists())
            {
                try { Elevation.DeleteTask(); }
                catch (Exception ex)
                {
                    Log.Write("autostart off: " + ex.Message);
                    MessageBox.Show("Could not remove the elevated logon task: " + ex.Message, "USB Speed Watch", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
        }

        void BeginExit()
        {
            _exiting = true;
            if (_uiSync.IsHandleCreated) _uiSync.BeginInvoke(new Action(Application.Exit));
            else Application.Exit();
        }

        protected override void ExitThreadCore()
        {
            _exiting = true;
            _debounce.Stop(); _debounce.Dispose();
            _removalDebounce.Stop(); _removalDebounce.Dispose();
            _followup.Stop(); _followup.Dispose();
            _verify.Stop(); _verify.Dispose();
            _tray.Visible = false;
            if (_tray.ContextMenuStrip != null) _tray.ContextMenuStrip.Dispose();
            _tray.Dispose();
            foreach (Icon ic in _icons.Values) ic.Dispose();
            _icons.Clear();
            if (!_viewer.IsDisposed) _viewer.Dispose();
            if (_window != null) _window.Dispose();
            if (!_uiSync.IsDisposed) _uiSync.Dispose();
            base.ExitThreadCore();
        }
    }

    class HiddenWindow : NativeWindow, IDisposable
    {
        const int DEVICE_NOTIFY_WINDOW_HANDLE = 0;
        const int DBT_DEVTYP_DEVICEINTERFACE = 5;
        static readonly Guid GUID_DEVINTERFACE_USB_DEVICE = new Guid("A5DCBF10-6530-11D2-901F-00C04FB951ED");

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct DevBroadcastDeviceInterface
        {
            public int Size;
            public int DeviceType;
            public int Reserved;
            public Guid ClassGuid;
            public char Name;
        }

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern IntPtr RegisterDeviceNotification(IntPtr recipient, ref DevBroadcastDeviceInterface filter, int flags);
        [DllImport("user32.dll", SetLastError = true)]
        static extern bool UnregisterDeviceNotification(IntPtr handle);

        readonly Action<int> _onChange;
        IntPtr _notifyHandle;

        public HiddenWindow(Action<int> onChange)
        {
            _onChange = onChange;
            var cp = new CreateParams();
            cp.Caption = "UsbSpeedWatchHidden";
            cp.Style = 0;
            cp.ExStyle = 0;
            CreateHandle(cp);

            var filter = new DevBroadcastDeviceInterface();
            filter.Size = Marshal.SizeOf(typeof(DevBroadcastDeviceInterface));
            filter.DeviceType = DBT_DEVTYP_DEVICEINTERFACE;
            filter.ClassGuid = GUID_DEVINTERFACE_USB_DEVICE;
            _notifyHandle = RegisterDeviceNotification(Handle, ref filter, DEVICE_NOTIFY_WINDOW_HANDLE);
            Log.Debug("hidden window=" + Handle + " registration=" + _notifyHandle + " err=" + Marshal.GetLastWin32Error());
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0219 && _onChange != null)
                _onChange(unchecked((int)m.WParam.ToInt64()));   // WM_DEVICECHANGE
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            if (_notifyHandle != IntPtr.Zero)
            {
                UnregisterDeviceNotification(_notifyHandle);
                _notifyHandle = IntPtr.Zero;
            }
            if (Handle != IntPtr.Zero) DestroyHandle();
        }
    }

    // ------------------------------------------------------------------
    // Elevated start: power-cycling needs admin. A logon scheduled task
    // with highest privileges starts the app from Program Files with no UAC prompt.
    // ------------------------------------------------------------------
    static class Elevation
    {
        public const string TaskName = "UsbSpeedWatch";

        public static readonly bool IsElevated = CheckElevated();

        static bool CheckElevated()
        {
            try
            {
                using (var id = System.Security.Principal.WindowsIdentity.GetCurrent())
                    return new System.Security.Principal.WindowsPrincipal(id).IsInRole(
                        System.Security.Principal.WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }

        public static string CurrentUserSid()
        {
            using (var id = System.Security.Principal.WindowsIdentity.GetCurrent())
                return id.User != null ? id.User.Value : "";
        }

        static string InstalledExePath()
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "UsbSpeedWatch");
            return Path.Combine(dir, "UsbSpeedWatch.exe");
        }

        static string SchTasksPath()
        {
            return Path.Combine(Environment.SystemDirectory, "schtasks.exe");
        }

        public static bool TaskExists()
        {
            object svc = null, folder = null, task = null;
            try
            {
                Type t = Type.GetTypeFromProgID("Schedule.Service");
                if (t == null) return false;
                svc = Activator.CreateInstance(t);
                t.InvokeMember("Connect", System.Reflection.BindingFlags.InvokeMethod, null, svc, null);
                folder = t.InvokeMember("GetFolder", System.Reflection.BindingFlags.InvokeMethod, null, svc, new object[] { "\\" });
                task = folder.GetType().InvokeMember("GetTask", System.Reflection.BindingFlags.InvokeMethod, null, folder, new object[] { TaskName });
                return task != null;
            }
            catch (System.Reflection.TargetInvocationException tie)
            {
                Exception inner = tie.InnerException;
                if (inner is FileNotFoundException) return false;
                if (inner is UnauthorizedAccessException) return true;
                var com = inner as COMException;
                if (com != null)
                {
                    if ((uint)com.ErrorCode == 0x80070002u) return false; // ERROR_FILE_NOT_FOUND
                    if ((uint)com.ErrorCode == 0x80070005u) return true;  // E_ACCESSDENIED (task exists)
                }
                return false;
            }
            catch (FileNotFoundException) { return false; }
            catch (UnauthorizedAccessException) { return true; }
            catch { return false; }
            finally
            {
                if (task != null) try { Marshal.FinalReleaseComObject(task); } catch { }
                if (folder != null) try { Marshal.FinalReleaseComObject(folder); } catch { }
                if (svc != null) try { Marshal.FinalReleaseComObject(svc); } catch { }
            }
        }

        static int RunHidden(string fileName, string arguments)
        {
            var psi = new ProcessStartInfo(fileName, arguments);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            using (Process p = Process.Start(psi))
            {
                p.WaitForExit();
                return p.ExitCode;
            }
        }

        // Must be called from an elevated process. Copies the binary into Program Files
        // (admin-only writable) and registers a logon task via UTF-16 XML (no cmd.exe).
        public static void CreateTask(bool startNow)
        {
            string targetExe = InstalledExePath();
            string targetDir = Path.GetDirectoryName(targetExe);
            Directory.CreateDirectory(targetDir);

            string currentExe = Path.GetFullPath(Application.ExecutablePath);
            if (!string.Equals(currentExe, Path.GetFullPath(targetExe), StringComparison.OrdinalIgnoreCase))
                File.Copy(currentExe, targetExe, true);

            string sid = System.Security.SecurityElement.Escape(CurrentUserSid());
            string cmdEscaped = System.Security.SecurityElement.Escape(targetExe);
            string xml =
                "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
                "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n" +
                "  <Triggers>\r\n" +
                "    <LogonTrigger>\r\n" +
                "      <Enabled>true</Enabled>\r\n" +
                "      <UserId>" + sid + "</UserId>\r\n" +
                "    </LogonTrigger>\r\n" +
                "  </Triggers>\r\n" +
                "  <Principals>\r\n" +
                "    <Principal id=\"Author\">\r\n" +
                "      <UserId>" + sid + "</UserId>\r\n" +
                "      <LogonType>InteractiveToken</LogonType>\r\n" +
                "      <RunLevel>HighestAvailable</RunLevel>\r\n" +
                "    </Principal>\r\n" +
                "  </Principals>\r\n" +
                "  <Settings>\r\n" +
                "    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\r\n" +
                "    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\r\n" +
                "    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\r\n" +
                "    <AllowHardTerminate>true</AllowHardTerminate>\r\n" +
                "    <StartWhenAvailable>true</StartWhenAvailable>\r\n" +
                "    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>\r\n" +
                "    <Enabled>true</Enabled>\r\n" +
                "  </Settings>\r\n" +
                "  <Actions Context=\"Author\">\r\n" +
                "    <Exec>\r\n" +
                "      <Command>" + cmdEscaped + "</Command>\r\n" +
                "    </Exec>\r\n" +
                "  </Actions>\r\n" +
                "</Task>\r\n";

            // Write XML inside the admin-only Program Files directory to avoid temp-folder races.
            string xmlPath = Path.Combine(targetDir, "task-" + Guid.NewGuid().ToString("N") + ".xml");
            try
            {
                File.WriteAllText(xmlPath, xml, Encoding.Unicode);
                int code = RunHidden(SchTasksPath(), "/Create /TN \"" + TaskName + "\" /XML \"" + xmlPath + "\" /F");
                if (code != 0) throw new Exception("schtasks /Create failed (exit code " + code + ").");
            }
            finally
            {
                try { if (File.Exists(xmlPath)) File.Delete(xmlPath); } catch { }
            }

            if (startNow)
            {
                var psi = new ProcessStartInfo(targetExe, "-wait");
                psi.UseShellExecute = false;
                Process.Start(psi);
            }
        }

        public static void DeleteTask()
        {
            if (IsElevated)
            {
                int code = RunHidden(SchTasksPath(), "/Delete /TN \"" + TaskName + "\" /F");
                if (code != 0) throw new Exception("schtasks /Delete failed (exit code " + code + ").");
                return;
            }
            var psi = new ProcessStartInfo(SchTasksPath(), "/Delete /TN \"" + TaskName + "\" /F");
            psi.UseShellExecute = true;
            psi.Verb = "runas";
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            using (Process p = Process.Start(psi))
            {
                p.WaitForExit();
                if (p.ExitCode != 0) throw new Exception("schtasks /Delete failed (exit code " + p.ExitCode + ").");
            }
        }

        // Called from a non-elevated process: elevates this executable directly with
        // -install-task (no temp .cmd script), waits for verification, then lets the caller exit.
        public static void InstallAndRestart()
        {
            string sid = CurrentUserSid();
            var psi = new ProcessStartInfo(Application.ExecutablePath, "-install-task " + sid);
            psi.UseShellExecute = true;
            psi.Verb = "runas";
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            using (Process p = Process.Start(psi))
            {
                p.WaitForExit();
                if (p.ExitCode == 2)
                    throw new Exception("Elevated under a different user account. Auto-reconnect requires your current account to be an administrator.");
                if (p.ExitCode != 0)
                    throw new Exception("Could not install elevated startup task (exit code " + p.ExitCode + ").");
            }
        }
    }

    static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "-install-task")
            {
                try
                {
                    if (!Elevation.IsElevated || args.Length < 2) return 1;
                    if (!string.Equals(args[1], Elevation.CurrentUserSid(), StringComparison.OrdinalIgnoreCase))
                        return 2;
                    Elevation.CreateTask(true);
                    return 0;
                }
                catch (Exception ex)
                {
                    Log.Write("install-task: " + ex.Message);
                    return 1;
                }
            }

            if (args.Length > 0 && args[0] == "-dump")
            {
                var res = UsbScanner.Scan();
                RegistryInfo info = RegistryInfo.Load(res.Devices);
                foreach (UsbDevice d in res.Devices) info.Enrich(d);
                History history = History.Load();
                bool dirty = false;
                foreach (UsbDevice d in res.Devices)
                    if (!d.IsHub && d.DeviceClass != 9 && d.IsStorage && history.Record(d, false)) dirty = true;
                if (dirty) history.Save();
                history.WriteDump(res.Devices);
                return 0;
            }

            if (args.Length > 0 && args[0] == "-test")
            {
                UiTheme.EnableDpiAwareness();
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                var all = UsbScanner.Scan().Devices;
                RegistryInfo info = RegistryInfo.Load(all);
                UsbDevice sample = null;
                foreach (UsbDevice d in all)
                {
                    info.Enrich(d);
                    if (sample == null && !d.IsHub && d.DeviceClass != 9 && d.IsStorage) sample = d;
                }
                if (sample == null)
                {
                    sample = new UsbDevice();
                    sample.Name = "Test USB Drive";
                    sample.Speed = 2;
                    sample.BcdUsb = 0x0300;
                    sample.IsSuperSpeedCapable = true;
                    sample.Vid = 0x1234;
                    sample.Pid = 0x5678;
                    sample.IsStorage = true;
                }
                Popup.Show(sample, 0, false);
                using (var quit = new System.Windows.Forms.Timer())
                {
                    quit.Interval = 6000;
                    quit.Tick += delegate { quit.Stop(); Application.Exit(); };
                    quit.Start();
                    Application.Run();
                }
                return 0;
            }

            bool waitForPrev = args.Length > 0 && args[0] == "-wait";
            bool showView = args.Length > 0 && args[0] == "-view";
            bool created;
            Mutex mutex;
            try
            {
                mutex = new Mutex(true, "UsbSpeedWatch.SingleInstance", out created);
            }
            catch (UnauthorizedAccessException)
            {
                // An elevated instance already owns the single-instance mutex.
                return 0;
            }
            using (mutex)
            {
                bool acquired = created;
                if (!acquired && waitForPrev)
                {
                    try { acquired = mutex.WaitOne(10000); }
                    catch (AbandonedMutexException) { acquired = true; }
                }
                if (!acquired) return 0;

                UiTheme.EnableDpiAwareness();
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e)
                {
                    Log.Write("ui exception: " + e.Exception);
                };
                Application.Run(new TrayContext(showView));
                try { mutex.ReleaseMutex(); } catch { }
            }
            return 0;
        }
    }
}
