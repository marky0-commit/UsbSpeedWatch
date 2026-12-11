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
        public byte Speed;          // 0 low, 1 full, 2 high, 3 super
        public ushort Vid, Pid, BcdUsb;
        public byte DeviceClass;
        public bool IsHub;
        public string Product, Serial;
        public string Name;
        public bool IsStorage;

        public string Key
        {
            get
            {
                string id = (Serial != null && Serial.Length > 0) ? Serial : ("loc:" + HubPath + "#" + Port.ToString());
                return string.Format("{0:X4}&{1:X4}&{2}", Vid, Pid, id);
            }
        }

        public int Mbps { get { return Speed == 0 ? 1 : (Speed == 1 ? 12 : (Speed == 2 ? 480 : (Speed == 3 ? 5000 : 10000))); } }
    }

    static class SpeedText
    {
        public static string Speed(int mbps)
        {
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
            double mbs = mbps / 8.0;
            return "~" + (mbs >= 10 ? mbs.ToString("0") : mbs.ToString("0.#")) + " MB/s max";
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
            if (d.BcdUsb >= 0x0300 && d.Mbps < 5000)
            {
                severity = 1;
                return "USB 3 device on a USB 2 link. Try a USB 3 port and a shorter cable.";
            }
            if (d.Mbps >= 10000) return "SuperSpeed+ (10 Gbps or higher). Nothing to fix.";
            if (d.Mbps >= 5000) return "SuperSpeed. Nothing to fix.";
            return "Normal USB 2 speed.";
        }
    }

    // ------------------------------------------------------------------
    // Raw USB hub scan (no WMI, no polling)
    // ------------------------------------------------------------------
    static class UsbScanner
    {
        const uint GENERIC_WRITE = 0x40000000;
        const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, OPEN_EXISTING = 3;
        const uint IOCTL_NODE_INFO = 0x00220408;
        const uint IOCTL_CONN_EX = 0x00220448;
        const uint IOCTL_CONN_EX_V2 = 0x0022045C;
        const uint IOCTL_DESCRIPTOR = 0x00220410;

        static readonly Guid GUID_USB_HUB = new Guid("F18A0E88-C30C-11D0-8815-00A0C906BED8");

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

        public static List<UsbDevice> Scan()
        {
            var result = new List<UsbDevice>();
            foreach (string hub in HubPaths())
            {
                IntPtr h = CreateFileW(hub, GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                if (h == new IntPtr(-1)) continue;     // hub busy or gone
                try
                {
                    var buf = new byte[4096];
                    uint ret;
                    if (!DeviceIoControl(h, IOCTL_NODE_INFO, buf, (uint)buf.Length, buf, (uint)buf.Length, out ret, IntPtr.Zero))
                        continue;
                    int ports = buf[6];               // bNumberOfPorts, fixed offset from USB_NODE_INFORMATION
                    for (int port = 1; port <= ports; port++)
                    {
                        var b = new byte[4096];
                        BitConverter.GetBytes((uint)port).CopyTo(b, 0);
                        if (!DeviceIoControl(h, IOCTL_CONN_EX, b, (uint)b.Length, b, (uint)b.Length, out ret, IntPtr.Zero))
                            continue;
                        // struct is #pragma pack(1): DeviceAddress@25, NumberOfOpenPipes@27, ConnectionStatus@31
                        if (BitConverter.ToInt32(b, 31) != 1) continue;  // 1 = DeviceConnected
                        if (BitConverter.ToUInt16(b, 12) == 0) continue; // no VID = empty port

                        var d = new UsbDevice();
                        d.HubPath = hub;
                        d.Port = port;
                        d.Speed = b[23];
                        // EX.Speed reports 2 for SuperSpeed devices; EX_V2 flags are authoritative.
                        int super = SuperSpeedFlags(h, port);
                        if (super == 2) d.Speed = 4;
                        else if (super == 1) d.Speed = 3;
                        d.IsHub = b[24] != 0;
                        d.Vid = BitConverter.ToUInt16(b, 12);
                        d.Pid = BitConverter.ToUInt16(b, 14);
                        d.BcdUsb = BitConverter.ToUInt16(b, 6);
                        d.DeviceClass = b[8];
                        byte iProduct = b[19];
                        byte iSerial = b[20];
                        if (iProduct != 0) d.Product = StringDescriptor(h, port, iProduct);
                        if (iSerial != 0) d.Serial = StringDescriptor(h, port, iSerial);
                        result.Add(d);
                    }
                }
                catch (Exception ex) { Log.Write("scan: " + ex.Message); }
                finally { CloseHandle(h); }
            }
            return result;
        }

        static List<string> HubPaths()
        {
            var list = new List<string>();
            uint size;
            Guid g = GUID_USB_HUB;
            if (CM_Get_Device_Interface_List_SizeW(out size, ref g, null, 0) != 0) return list;
            // Raw buffer: StringBuilder marshaling stops at the first NUL, which
            // hides every hub after the first on machines with two controllers.
            IntPtr buf = Marshal.AllocHGlobal((int)size * 2);
            try
            {
                if (CM_Get_Device_Interface_ListW(ref g, null, buf, size, 0) != 0) return list;
                foreach (string s in Marshal.PtrToStringUni(buf, (int)size).Split('\0'))
                    if (s.Length > 0) list.Add(s);
            }
            finally { Marshal.FreeHGlobal(buf); }
            return list;
        }

        // 0 = not SuperSpeed, 1 = SuperSpeed (5 Gbps), 2 = SuperSpeedPlus (10 Gbps or higher).
        // The negotiated protocol mask is authoritative; the Flags field sets extra bits on some stacks.
        static int SuperSpeedFlags(IntPtr hub, int port)
        {
            var buf = new byte[16];
            BitConverter.GetBytes((uint)port).CopyTo(buf, 0);
            BitConverter.GetBytes((uint)16).CopyTo(buf, 4);              // Length = sizeof(USB_NODE_CONNECTION_INFORMATION_EX_V2)
            BitConverter.GetBytes(0xFFFFFFFFu).CopyTo(buf, 8);           // SupportedUsbProtocols: ask for all
            uint ret;
            if (!DeviceIoControl(hub, IOCTL_CONN_EX_V2, buf, 16, buf, 16, out ret, IntPtr.Zero)) return 0;
            uint protocols = BitConverter.ToUInt32(buf, 8);
            if ((protocols & 0x8) != 0) return 2;   // Usb311: Gen 2 (10 Gbps)
            if ((protocols & 0x4) != 0) return 1;   // Usb300: Gen 1 (5 Gbps)
            if ((BitConverter.ToUInt32(buf, 12) & 0x1) != 0) return 1;  // operating at SuperSpeed
            return 0;
        }

        static string StringDescriptor(IntPtr hub, int port, byte index)        {
            const int header = 12, max = 255;
            var req = new byte[header + max];
            BitConverter.GetBytes((uint)port).CopyTo(req, 0);
            req[4] = 0x80;                                  // bmRequestType: device-to-host
            req[5] = 0x06;                                  // bRequest: GET_DESCRIPTOR
            BitConverter.GetBytes((ushort)((3 << 8) | index)).CopyTo(req, 6);   // wValue: string, index
            BitConverter.GetBytes((ushort)0x0409).CopyTo(req, 8);               // wIndex: en-US
            BitConverter.GetBytes((ushort)max).CopyTo(req, 10);
            var outp = new byte[header + max];
            uint ret;
            if (!DeviceIoControl(hub, IOCTL_DESCRIPTOR, req, (uint)req.Length, outp, (uint)outp.Length, out ret, IntPtr.Zero))
                return null;
            int len = outp[header];
            if (len < 2 || len > max) return null;
            string s = Encoding.Unicode.GetString(outp, header + 2, len - 2).TrimEnd('\0').Trim();
            return s.Length == 0 ? null : s;
        }
    }

    // ------------------------------------------------------------------
    // Force a re-enumeration. Windows requires administrator rights for
    // both the hub port power-cycle and the disable/enable fallback.
    // ------------------------------------------------------------------
    static class DeviceControl
    {
        const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000;
        const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, OPEN_EXISTING = 3;
        const uint IOCTL_HUB_CYCLE_PORT = 0x00220444;
        const uint DIGCF_PRESENT = 0x2, DIGCF_ALLCLASSES = 0x4;
        const uint DIF_PROPERTYCHANGE = 0x12, DICS_ENABLE = 1, DICS_DISABLE = 2, DICS_FLAG_GLOBAL = 1;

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
        static extern bool SetupDiGetDeviceInstanceIdW(IntPtr set, ref SP_DEVINFO_DATA data, StringBuilder id, int size, out int required);
        [DllImport("setupapi.dll", SetLastError = true)]
        static extern bool SetupDiSetClassInstallParamsW(IntPtr set, ref SP_DEVINFO_DATA data, ref SP_PROPCHANGE_PARAMS p, int size);
        [DllImport("setupapi.dll", SetLastError = true)]
        static extern bool SetupDiCallClassInstaller(uint function, IntPtr set, ref SP_DEVINFO_DATA data);
        [DllImport("setupapi.dll", SetLastError = true)]
        static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

        public static bool Reconnect(UsbDevice d, out string error)
        {
            error = null;
            int code;
            if (CyclePort(d.HubPath, d.Port, out code)) return true;
            string status;
            if (Restart(d, out status)) return true;
            error = "Could not reconnect " + d.Name + ". " + status + " (port cycle error " + code + ")";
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

        // Same as Device Manager's Disable / Enable: unloads the device and
        // lets PnP enumerate it again, which renegotiates the link.
        static bool Restart(UsbDevice d, out string error)
        {
            error = null;
            string instance = InstanceId(d);
            if (instance == null) { error = "The device instance was not found in the registry."; return false; }
            int code;
            if (!PropertyChange(instance, DICS_DISABLE, out code)) { error = "Disable failed (error " + code + ")."; return false; }
            Thread.Sleep(1200);
            for (int i = 0; i < 4; i++)
            {
                if (PropertyChange(instance, DICS_ENABLE, out code)) return true;
                Thread.Sleep(600);
            }
            error = "Re-enable failed (error " + code + "); replug the drive.";
            return false;
        }

        static string InstanceId(UsbDevice d)
        {
            try
            {
                string vp = string.Format("VID_{0:X4}&PID_{1:X4}", d.Vid, d.Pid);
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USB\" + vp))
                {
                    if (k == null) return null;
                    string[] names = k.GetSubKeyNames();
                    if (names.Length == 0) return null;
                    string match = null;
                    foreach (string n in names)
                        if (!string.IsNullOrEmpty(d.Serial) && string.Equals(n, d.Serial, StringComparison.OrdinalIgnoreCase)) { match = n; break; }
                    if (match == null && names.Length == 1) match = names[0];
                    if (match == null && !string.IsNullOrEmpty(d.Serial))
                        foreach (string n in names)
                            if (n.StartsWith(d.Serial, StringComparison.OrdinalIgnoreCase)) { match = n; break; }
                    if (match == null) return null;
                    return "USB\\" + vp + "\\" + match;
                }
            }
            catch (Exception ex) { Log.Write("instance: " + ex.Message); return null; }
        }

        static bool PropertyChange(string instance, uint state, out int error)
        {
            error = 0;
            IntPtr set = SetupDiGetClassDevsW(IntPtr.Zero, "USB", IntPtr.Zero, DIGCF_PRESENT | DIGCF_ALLCLASSES);
            if (set == new IntPtr(-1)) { error = Marshal.GetLastWin32Error(); return false; }
            try
            {
                var data = new SP_DEVINFO_DATA();
                data.Size = (uint)Marshal.SizeOf(typeof(SP_DEVINFO_DATA));
                for (uint i = 0; SetupDiEnumDeviceInfo(set, i, ref data); i++)
                {
                    var sb = new StringBuilder(512);
                    int need;
                    if (!SetupDiGetDeviceInstanceIdW(set, ref data, sb, 512, out need)) continue;
                    if (!string.Equals(sb.ToString(), instance, StringComparison.OrdinalIgnoreCase)) continue;
                    var pp = new SP_PROPCHANGE_PARAMS();
                    pp.Header.Size = 8;   // sizeof(SP_CLASSINSTALL_HEADER), not the whole struct
                    pp.Header.Function = DIF_PROPERTYCHANGE;
                    pp.StateChange = state;
                    pp.Scope = DICS_FLAG_GLOBAL;
                    if (!SetupDiSetClassInstallParamsW(set, ref data, ref pp, Marshal.SizeOf(typeof(SP_PROPCHANGE_PARAMS)))) { error = Marshal.GetLastWin32Error(); return false; }
                    if (!SetupDiCallClassInstaller(DIF_PROPERTYCHANGE, set, ref data)) { error = Marshal.GetLastWin32Error(); return false; }
                    return true;
                }
                return false;
            }
            finally { SetupDiDestroyDeviceInfoList(set); }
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

        public static RegistryInfo Load()
        {
            var info = new RegistryInfo();
            try
            {
                using (RegistryKey usb = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USB"))
                {
                    if (usb != null)
                        foreach (string vp in usb.GetSubKeyNames())
                        {
                            using (RegistryKey vpKey = usb.OpenSubKey(vp))
                            {
                                if (vpKey == null) continue;
                                foreach (string inst in vpKey.GetSubKeyNames())
                                {
                                    using (RegistryKey ik = vpKey.OpenSubKey(inst))
                                    {
                                        if (ik == null) continue;
                                        string svc = ik.GetValue("Service") as string;
                                        if (svc == "USBSTOR" || svc == "UASPStor")
                                        {
                                            int mi = vp.IndexOf("&MI_", StringComparison.OrdinalIgnoreCase);
                                            info._storageByVidPid[mi > 0 ? vp.Substring(0, mi) : vp] = true;
                                        }
                                        string desc = Clean(ik.GetValue("DeviceDesc") as string);
                                        if (!string.IsNullOrEmpty(desc) && !info._descByVidPid.ContainsKey(vp))
                                            info._descByVidPid[vp] = desc;
                                    }
                                }
                            }
                        }
                }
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
                                    using (RegistryKey ik = mKey.OpenSubKey(inst))
                                    {
                                        if (ik == null) continue;
                                        string friendly = Clean(ik.GetValue("FriendlyName") as string);
                                        if (string.IsNullOrEmpty(friendly)) continue;
                                        int amp = inst.LastIndexOf('&');
                                        string serial = amp > 0 ? inst.Substring(0, amp) : inst;
                                        info._nameBySerial[serial] = friendly;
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
            return semi >= 0 ? s.Substring(semi + 1) : s;
        }

        public void Enrich(UsbDevice d)
        {
            string vp = string.Format("VID_{0:X4}&PID_{1:X4}", d.Vid, d.Pid);
            bool storage;
            if (_storageByVidPid.TryGetValue(vp, out storage)) d.IsStorage = storage;
            if (d.DeviceClass == 8) d.IsStorage = true;       // device-level mass storage class

            string name = null;
            if (!string.IsNullOrEmpty(d.Serial)) _nameBySerial.TryGetValue(d.Serial, out name);
            if (string.IsNullOrEmpty(name)) name = d.Product;
            if (string.IsNullOrEmpty(name)) _descByVidPid.TryGetValue(vp, out name);
            if (string.IsNullOrEmpty(name)) name = string.Format("USB device {0:X4}:{1:X4}", d.Vid, d.Pid);
            d.Name = name;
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
                    if (!int.TryParse(p[1], out mbps)) continue;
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

        public void Record(UsbDevice d)
        {
            int best;
            _best.TryGetValue(d.Key, out best);
            if (d.Mbps <= best) return;
            _best[d.Key] = d.Mbps;
            _names[d.Key] = d.Name;
            Save();
        }

        void Save()
        {
            try
            {
                Directory.CreateDirectory(Dir);
                var sb = new StringBuilder();
                foreach (var kv in _best)
                {
                    string name;
                    _names.TryGetValue(kv.Key, out name);
                    sb.Append(kv.Key).Append('\t').Append(kv.Value).Append('\t').Append(name).Append("\r\n");
                }
                File.WriteAllText(FilePath, sb.ToString(), Encoding.UTF8);
            }
            catch (Exception ex) { Log.Write("history save: " + ex.Message); }
        }

        public void WriteDump(List<UsbDevice> devices)
        {
            try
            {
                Directory.CreateDirectory(Dir);
                var sb = new StringBuilder();
                sb.AppendLine("UsbSpeedWatch scan " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                foreach (UsbDevice d in devices)
                {
                    int sev = 0;
                    string verdict = d.IsStorage ? SpeedText.Verdict(d, Best(d), out sev) : "not storage";
                    sb.AppendFormat("{0} | {1} | {2} | port {3} of {4} | best {5} | {6}\r\n",
                        d.Name, SpeedText.Speed(d.Mbps), SpeedText.Link(d.Speed), d.Port, d.HubPath,
                        SpeedText.Speed(Best(d)), verdict);
                }
                File.WriteAllText(DumpPath, sb.ToString(), Encoding.UTF8);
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
                    if (p.Length >= 2 && int.TryParse(p[1], out mbps) && mbps > 0) t._target[p[0]] = mbps;
                }
            }
            catch (Exception ex) { Log.Write("targets load: " + ex.Message); }
            return t;
        }

        public int Get(UsbDevice d)
        {
            int mbps;
            return _target.TryGetValue(d.Key, out mbps) ? mbps : 0;
        }

        public void Set(UsbDevice d, int mbps)
        {
            if (mbps > 0) _target[d.Key] = mbps;
            else _target.Remove(d.Key);
            Save();
        }

        void Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                var sb = new StringBuilder();
                foreach (var kv in _target) sb.Append(kv.Key).Append('\t').Append(kv.Value).Append("\r\n");
                File.WriteAllText(FilePath, sb.ToString(), Encoding.UTF8);
            }
            catch (Exception ex) { Log.Write("targets save: " + ex.Message); }
        }
    }

    static class Log
    {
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

    // ------------------------------------------------------------------
    // Popup card
    // ------------------------------------------------------------------
    class Popup : Form
    {
        static Popup _current;
        readonly System.Windows.Forms.Timer _close;
        readonly Font _fTitle;
        readonly Font _fBody;

        public static void Show(UsbDevice d, int best, bool upgrade)
        {
            int severity;
            string verdict = SpeedText.Verdict(d, best, out severity);
            Color accent = severity == 1 ? Color.FromArgb(255, 145, 60) : (d.Mbps >= 5000 ? Color.FromArgb(70, 200, 120) : Color.FromArgb(80, 160, 255));
            string title = (upgrade ? "\u2191 Now " : "") + SpeedText.Speed(d.Mbps) + "  \u00b7  " + SpeedText.Link(d.Speed);
            string body = d.Name + "\r\n" + SpeedText.Throughput(d.Mbps) +
                          (best > d.Mbps ? "\r\nBest seen on this drive: " + SpeedText.Speed(best) : "") +
                          "\r\n" + verdict;
            Open(title, body, accent, severity == 1 ? Color.FromArgb(255, 210, 170) : Color.FromArgb(205, 205, 210));
        }

        public static void ShowMessage(string title, string body, bool warning)
        {
            Open(title, body,
                warning ? Color.FromArgb(255, 145, 60) : Color.FromArgb(80, 160, 255),
                warning ? Color.FromArgb(255, 210, 170) : Color.FromArgb(205, 205, 210));
        }

        static void Open(string title, string body, Color accent, Color bodyColor)
        {
            if (_current != null && !_current.IsDisposed) _current.Close();
            try { _current = new Popup(title, body, accent, bodyColor); _current.Show(); }
            catch (Exception ex) { Log.Write("popup: " + ex.Message); }
        }

        Popup(string title, string body, Color accent, Color bodyColor)
        {
            Rectangle wa = Screen.FromPoint(Cursor.Position).WorkingArea;
            int w = 420;
            var fTitle = new Font("Segoe UI Semibold", 13f);
            var fBody = new Font("Segoe UI", 9.5f);
            _fTitle = fTitle;
            _fBody = fBody;

            Size bodySize = TextRenderer.MeasureText(body, fBody, new Size(w - 40, 0), TextFormatFlags.WordBreak);
            int h = 16 + 28 + 4 + bodySize.Height + 18;

            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.FromArgb(26, 26, 30);
            AutoScaleMode = AutoScaleMode.None;
            Bounds = new Rectangle(wa.Right - w - 14, wa.Bottom - h - 14, w, h);

            var bar = new Panel();
            bar.BackColor = accent;
            bar.SetBounds(0, 0, 6, h);
            Controls.Add(bar);

            var titleLabel = new Label();
            titleLabel.Text = title;
            titleLabel.Font = fTitle;
            titleLabel.ForeColor = Color.White;
            titleLabel.BackColor = Color.Transparent;
            titleLabel.SetBounds(20, 14, w - 30, 28);
            Controls.Add(titleLabel);

            var bodyLabel = new Label();
            bodyLabel.Text = body;
            bodyLabel.Font = fBody;
            bodyLabel.ForeColor = bodyColor;
            bodyLabel.BackColor = Color.Transparent;
            bodyLabel.SetBounds(20, 46, w - 34, bodySize.Height + 6);
            Controls.Add(bodyLabel);

            Click += delegate { Close(); };
            titleLabel.Click += delegate { Close(); };
            bodyLabel.Click += delegate { Close(); };
            bar.Click += delegate { Close(); };

            _close = new System.Windows.Forms.Timer();
            _close.Interval = 9000;
            _close.Tick += delegate { _close.Stop(); Close(); };
            _close.Start();
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x08000000;   // WS_EX_NOACTIVATE - never steal focus
                cp.ExStyle |= 0x00000080;   // WS_EX_TOOLWINDOW - stay out of Alt+Tab
                return cp;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_close != null) _close.Dispose();
                if (_fTitle != null) _fTitle.Dispose();
                if (_fBody != null) _fBody.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    // ------------------------------------------------------------------
    // Device list window
    // ------------------------------------------------------------------
    class ViewerForm : Form
    {
        readonly ListView _list = new ListView();
        readonly Label _status = new Label();
        readonly History _history;
        readonly Targets _targets;
        readonly Action<UsbDevice, int> _onTarget;
        readonly ListViewGroup _storageGroup = new ListViewGroup("USB storage");
        readonly ListViewGroup _otherGroup = new ListViewGroup("Other USB devices");
        List<UsbDevice> _devices = new List<UsbDevice>();

        public ViewerForm(History history, Targets targets, Action<UsbDevice, int> onTarget)
        {
            _history = history;
            _targets = targets;
            _onTarget = onTarget;
            Text = "USB Speed Watch";
            ClientSize = new Size(980, 320);
            StartPosition = FormStartPosition.CenterScreen;
            MinimumSize = new Size(620, 220);

            _list.View = View.Details;
            _list.FullRowSelect = true;
            _list.Dock = DockStyle.Fill;
            _list.Columns.Add("Device", 300);
            _list.Columns.Add("Link speed", 110);
            _list.Columns.Add("Speed class", 110);
            _list.Columns.Add("Best seen", 95);
            _list.Columns.Add("Auto-retry", 95);
            _list.Columns.Add("Verdict", 240);
            _list.ShowGroups = true;
            _list.Groups.Add(_storageGroup);
            _list.Groups.Add(_otherGroup);
            _list.MouseUp += delegate(object s, MouseEventArgs e) { if (e.Button == MouseButtons.Right) ShowRowMenu(e.Location); };

            var top = new Panel();
            top.Dock = DockStyle.Top;
            top.Height = 38;
            var refresh = new Button();
            refresh.Text = "Rescan";
            refresh.SetBounds(8, 6, 90, 26);
            refresh.Click += delegate { Reload(); };
            _status.SetBounds(110, 12, 700, 20);
            _status.ForeColor = Color.DimGray;
            top.Controls.Add(refresh);
            top.Controls.Add(_status);

            Controls.Add(_list);
            Controls.Add(top);
        }

        public void Reload()
        {
            _devices = UsbScanner.Scan();
            RegistryInfo info = RegistryInfo.Load();
            foreach (UsbDevice d in _devices) info.Enrich(d);

            _list.BeginUpdate();
            _list.Items.Clear();
            int storageCount = 0;
            foreach (UsbDevice d in _devices)
            {
                if (d.IsHub) continue;
                int sev = 0;
                string verdict = d.IsStorage ? SpeedText.Verdict(d, _history.Best(d), out sev) : "not storage (speed not judged)";
                var item = new ListViewItem(d.Name);
                item.Tag = d;
                item.Group = d.IsStorage ? _storageGroup : _otherGroup;
                if (d.IsStorage) storageCount++;
                item.SubItems.Add(SpeedText.Speed(d.Mbps));
                item.SubItems.Add(SpeedText.Link(d.Speed));
                item.SubItems.Add(SpeedText.Speed(_history.Best(d)));
                int target = _targets.Get(d);
                item.SubItems.Add(target > 0 ? SpeedText.Speed(target) : "off");
                item.SubItems.Add(verdict);
                item.ForeColor = sev == 1 ? Color.FromArgb(190, 80, 0) : Color.Black;
                _list.Items.Add(item);
            }
            _list.EndUpdate();
            _status.Text = storageCount + " storage, " + (_list.Items.Count - storageCount) + " other · updated " +
                           DateTime.Now.ToString("HH:mm:ss") + "  ·  right-click a storage device to auto-reconnect";
        }

        void ShowRowMenu(Point where)
        {
            ListViewItem item = _list.GetItemAt(where.X, where.Y);
            if (item == null) return;
            item.Selected = true;
            UsbDevice d = item.Tag as UsbDevice;
            if (d == null || !d.IsStorage) return;

            int current = _targets.Get(d);
            var menu = new ContextMenuStrip();
            int[] speeds = { 480, 5000, 10000 };
            foreach (int mbps in speeds)
            {
                int target = mbps;
                var mi = new ToolStripMenuItem("Reconnect until " + SpeedText.Speed(mbps), null,
                    delegate { if (d != null) _onTarget(d, target); });
                mi.Checked = current == mbps;
                menu.Items.Add(mi);
            }
            menu.Items.Add(new ToolStripSeparator());
            var off = new ToolStripMenuItem("Stop reconnecting", null, delegate { if (d != null) _onTarget(d, 0); });
            off.Checked = current == 0;
            menu.Items.Add(off);
            menu.Show(_list, where);
        }

        protected override void OnShown(EventArgs e) { base.OnShown(e); Reload(); }
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); }
            base.OnFormClosing(e);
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

        class RetryState
        {
            public int Attempts;
            public DateTime Last;
            public bool Done;
        }

        readonly NotifyIcon _tray = new NotifyIcon();
        readonly System.Windows.Forms.Timer _debounce = new System.Windows.Forms.Timer();
        readonly System.Windows.Forms.Timer _followup = new System.Windows.Forms.Timer();
        readonly System.Windows.Forms.Timer _verify = new System.Windows.Forms.Timer();
        readonly History _history = History.Load();
        readonly Targets _targets = Targets.Load();
        readonly HiddenWindow _window;
        readonly ViewerForm _viewer;

        readonly Dictionary<string, UsbDevice> _last = new Dictionary<string, UsbDevice>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, DateTime> _firstSeen = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, RetryState> _retry = new Dictionary<string, RetryState>(StringComparer.OrdinalIgnoreCase);
        int _followupsLeft;
        bool _startupDone;
        bool _muted;
        bool _exiting;

        readonly Dictionary<Color, Icon> _icons = new Dictionary<Color, Icon>();
        readonly ToolStripMenuItem _pauseItem = new ToolStripMenuItem("Pause notifications");
        readonly ToolStripMenuItem _autoRunItem = new ToolStripMenuItem("Start with Windows");

        public TrayContext(bool showViewerOnStart)
        {
            _viewer = new ViewerForm(_history, _targets, SetTarget);
            Log.Debug("elevated=" + Elevation.IsElevated);

            var menu = new ContextMenuStrip();
            var open = new ToolStripMenuItem("Show connected devices", null, delegate { ShowViewer(); });
            var rescan = new ToolStripMenuItem("Rescan now", null, delegate { Scan(true); ShowViewer(); });
            _pauseItem.Click += delegate { _muted = !_muted; _pauseItem.Checked = _muted; };
            _autoRunItem.Click += delegate { SetAutoStart(!_autoRunItem.Checked); _autoRunItem.Checked = IsAutoStart(); };
            menu.Items.Add(open);
            menu.Items.Add(rescan);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(_pauseItem);
            menu.Items.Add(_autoRunItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("Exit", null, delegate { ExitApp(); }));
            menu.Opening += delegate { _autoRunItem.Checked = IsAutoStart(); _pauseItem.Checked = _muted; };

            _tray.ContextMenuStrip = menu;
            _tray.Text = "USB Speed Watch";
            _tray.Visible = true;
            _tray.MouseDoubleClick += delegate { ShowViewer(); };
            SetTrayIcon(Color.FromArgb(120, 120, 130));

            _window = new HiddenWindow(OnDeviceChange);

            _debounce.Interval = 2000;
            _debounce.Tick += delegate { _debounce.Stop(); _followupsLeft = 2; Scan(true); _followup.Start(); };
            _followup.Interval = 3000;
            _followup.Tick += delegate { Scan(true); if (--_followupsLeft <= 0) _followup.Stop(); };

            // Runs only while a drive is being reconnected, to check the new speed.
            _verify.Interval = 4000;
            _verify.Tick += delegate { Scan(false); };

            // First scan happens after the message loop is alive: no notification flood.
            var startup = new System.Windows.Forms.Timer();
            startup.Interval = 800;
            startup.Tick += delegate
            {
                startup.Stop();
                startup.Dispose();
                Scan(false);
                _startupDone = true;
                if (showViewerOnStart) ShowViewer();
            };
            startup.Start();
        }

        void OnDeviceChange(int reason)
        {
            if (_exiting) return;
            Log.Debug("device change reason=0x" + reason.ToString("X"));
            if (reason == 0x8004 || reason == 0x8001)   // removal complete: rescan now so a fast replug counts as new
            {
                _debounce.Stop();
                Scan(false);
                return;
            }
            _debounce.Stop();
            _debounce.Start();   // arrival / nodes changed: let enumeration settle first
        }

        void Scan(bool notify)
        {
            try
            {
                List<UsbDevice> devices = UsbScanner.Scan();
                RegistryInfo info = RegistryInfo.Load();
                foreach (UsbDevice d in devices) info.Enrich(d);
                Log.Debug("scan: " + devices.Count + " port(s), notify=" + notify);

                var current = new Dictionary<string, UsbDevice>(StringComparer.OrdinalIgnoreCase);
                foreach (UsbDevice d in devices)
                {
                    if (d.IsHub || d.DeviceClass == 9) continue;    // skip hubs themselves
                    current[d.Key] = d;
                }

                DateTime now = DateTime.Now;
                foreach (var kv in current)
                {
                    UsbDevice d = kv.Value;
                    UsbDevice prev;
                    if (!_last.TryGetValue(kv.Key, out prev))
                    {
                        _firstSeen[kv.Key] = now;
                        if (d.IsStorage) _history.Record(d);
                        int target = _targets.Get(d);
                        bool retrying = d.IsStorage && target > 0 && d.Mbps < target;
                        if (notify && _startupDone && !_muted && d.IsStorage && !retrying)
                            Announce(d, false);
                        else if (!notify)
                            SetTrayFor(d);
                    }
                    else if (d.Mbps > prev.Mbps)
                    {
                        DateTime seen;
                        _firstSeen.TryGetValue(kv.Key, out seen);
                        if (d.IsStorage) _history.Record(d);
                        int target = _targets.Get(d);
                        bool retrying = d.IsStorage && target > 0 && d.Mbps < target;
                        if (notify && !_muted && d.IsStorage && !retrying && (now - seen).TotalSeconds < 20)
                            Announce(d, true);
                        SetTrayFor(d);
                    }
                }
                _last.Clear();
                foreach (var kv in current) _last[kv.Key] = kv.Value;

                ProcessTargets(current);

                if (_viewer.Visible) _viewer.Reload();
            }
            catch (Exception ex) { Log.Write("scan: " + ex.Message); }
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
        void ProcessTargets(Dictionary<string, UsbDevice> current)
        {
            DateTime now = DateTime.Now;

            foreach (var kv in current)
            {
                UsbDevice d = kv.Value;
                if (!d.IsStorage || _targets.Get(d) <= 0)
                {
                    _retry.Remove(kv.Key);
                    continue;
                }
                if (!_retry.ContainsKey(kv.Key))
                {
                    var created = new RetryState();
                    created.Last = now;   // let the first enumeration settle
                    _retry[kv.Key] = created;
                }
            }

            var drop = new List<string>();
            foreach (var kv in new List<KeyValuePair<string, RetryState>>(_retry))
            {
                string key = kv.Key;
                RetryState st = kv.Value;
                UsbDevice d;
                if (!current.TryGetValue(key, out d))
                {
                    // A reconnect of ours takes the device away for a few seconds.
                    // After a give-up / error (Done), any absence is a real unplug.
                    if (st.Done || (now - st.Last).TotalSeconds > 12) drop.Add(key);
                    continue;
                }
                int target = _targets.Get(d);
                if (target <= 0) { drop.Add(key); continue; }
                if (d.Mbps >= target)
                {
                    drop.Add(key);
                    if (st.Attempts > 0)
                    {
                        _history.Record(d);
                        Popup.Show(d, _history.Best(d), true);
                        SetTrayFor(d);
                    }
                    continue;
                }
                if (st.Done) continue;
                if ((now - st.Last).TotalSeconds < 8) continue;

                if (st.Attempts >= MaxAttempts)
                {
                    st.Done = true;
                    Popup.ShowMessage("Still " + SpeedText.Speed(d.Mbps),
                        d.Name + "\r\nGave up after " + MaxAttempts + " reconnects. Try another port or cable, ideally a USB 3 port directly on the PC.", true);
                    continue;
                }
                if (!Elevation.IsElevated)
                {
                    st.Done = true;
                    Log.Write("reconnect " + d.Name + " skipped: not elevated");
                    Popup.ShowMessage("Administrator needed",
                        "Auto-reconnect needs USB Speed Watch to run as administrator. Use the tray menu to exit, then start it as administrator.", true);
                    continue;
                }

                st.Attempts++;
                st.Last = now;
                string error;
                bool ok = DeviceControl.Reconnect(d, out error);
                Log.Debug("reconnect " + d.Name + " #" + st.Attempts + " ok=" + ok + " " + error);
                if (ok)
                {
                    if (!_verify.Enabled) _verify.Start();
                }
                else
                {
                    st.Done = true;
                    Popup.ShowMessage("Reconnect failed", error, true);
                }
            }

            foreach (string key in drop) _retry.Remove(key);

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
            if (!d.IsStorage) return;
            if (mbps > 0)
            {
                string warning = "Power-cycle this drive's USB port (it disappears for a few seconds) up to " + MaxAttempts +
                                 " times until it links at " + SpeedText.Speed(mbps) + "?\r\n\r\nDo not do this while files are open on the drive.";
                if (MessageBox.Show(warning, "USB Speed Watch", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK)
                    return;

                if (!Elevation.IsElevated)
                {
                    if (MessageBox.Show("Auto-reconnect needs administrator rights.\r\n\r\nUSB Speed Watch will restart elevated now, and start elevated at every login without a UAC prompt.\r\n\r\nContinue?",
                        "USB Speed Watch", MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK)
                        return;
                    int previous = _targets.Get(d);
                    _targets.Set(d, mbps);
                    try
                    {
                        Elevation.InstallAndRestart();
                        ExitApp();
                    }
                    catch (Exception ex)
                    {
                        _targets.Set(d, previous);
                        Log.Write("elevate: " + ex.Message);
                        MessageBox.Show("Administrator rights were not granted, so auto-reconnect is off.",
                            "USB Speed Watch", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    }
                    return;
                }
            }

            _targets.Set(d, mbps);
            _viewer.Reload();
            Scan(false);
        }

        void SetTrayIcon(Color color)
        {
            Icon icon;
            if (!_icons.TryGetValue(color, out icon))
            {
                var bmp = new Bitmap(16, 16);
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
                icon = Icon.FromHandle(bmp.GetHicon());
                _icons[color] = icon;
            }
            _tray.Icon = icon;
        }

        void ShowViewer()
        {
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
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                // Never keep both mechanisms: the task must win the login race.
                if (on && !elevated) k.SetValue(RunValue, "\"" + Application.ExecutablePath + "\"");
                else k.DeleteValue(RunValue, false);
            }
            if (on && elevated) Elevation.CreateTask(false);
            else if (!on && Elevation.TaskExists()) Elevation.DeleteTask();
        }

        void ExitApp()
        {
            _exiting = true;
            _tray.Visible = false;
            _viewer.Dispose();
            Application.Exit();
        }

        protected override void ExitThreadCore()
        {
            _exiting = true;
            _tray.Visible = false;
            _tray.Dispose();
            if (_window != null) _window.DestroyHandle();
            base.ExitThreadCore();
        }
    }

    class HiddenWindow : NativeWindow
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

        readonly Action<int> _onChange;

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
            IntPtr reg = RegisterDeviceNotification(Handle, ref filter, DEVICE_NOTIFY_WINDOW_HANDLE);
            Log.Debug("hidden window=" + Handle + " registration=" + reg + " err=" + Marshal.GetLastWin32Error());
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0219 && _onChange != null) _onChange(m.WParam.ToInt32());   // WM_DEVICECHANGE
            base.WndProc(ref m);
        }
    }

    // ------------------------------------------------------------------
    // Elevated start: power-cycling needs admin. A logon scheduled task
    // with highest privileges starts the app with no UAC prompt.
    // ------------------------------------------------------------------
    static class Elevation
    {
        public const string TaskName = "UsbSpeedWatch";
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunValue = "UsbSpeedWatch";

        public static bool IsElevated
        {
            get
            {
                try
                {
                    var id = System.Security.Principal.WindowsIdentity.GetCurrent();
                    return new System.Security.Principal.WindowsPrincipal(id).IsInRole(
                        System.Security.Principal.WindowsBuiltInRole.Administrator);
                }
                catch { return false; }
            }
        }

        public static bool TaskExists()
        {
            try
            {
                var psi = new ProcessStartInfo("schtasks.exe", "/Query /TN \"" + TaskName + "\"");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                using (Process p = Process.Start(psi))
                {
                    p.StandardOutput.ReadToEnd();
                    p.StandardError.ReadToEnd();
                    p.WaitForExit();
                    return p.ExitCode == 0;
                }
            }
            catch { return false; }
        }

        static void RunHidden(string fileName, string arguments)
        {
            var psi = new ProcessStartInfo(fileName, arguments);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            using (Process p = Process.Start(psi)) p.WaitForExit();
        }

        // Must be called from an elevated process.
        public static void CreateTask(bool startNow)
        {
            string cmd = Path.Combine(Path.GetTempPath(), "usb-speed-watch-task.cmd");
            var sb = new StringBuilder();
            sb.AppendLine("@echo off");
            sb.AppendLine("schtasks /Create /TN \"" + TaskName + "\" /TR \"\\\"" + Application.ExecutablePath + "\\\"\" /SC ONLOGON /RL HIGHEST /F >nul 2>&1");
            if (startNow) sb.AppendLine("ping -n 3 127.0.0.1 >nul & schtasks /Run /TN \"" + TaskName + "\" >nul 2>&1");
            File.WriteAllText(cmd, sb.ToString(), Encoding.ASCII);
            RunHidden("cmd.exe", "/c \"" + cmd + "\"");
        }

        // Must be called from an elevated process.
        public static void DeleteTask()
        {
            RunHidden("schtasks.exe", "/Delete /TN \"" + TaskName + "\" /F");
        }

        // Called from a non-elevated process: one UAC prompt creates the task,
        // removes the old Run-key entry, then starts the elevated instance.
        public static void InstallAndRestart()
        {
            string cmd = Path.Combine(Path.GetTempPath(), "usb-speed-watch-task.cmd");
            var sb = new StringBuilder();
            sb.AppendLine("@echo off");
            sb.AppendLine("schtasks /Create /TN \"" + TaskName + "\" /TR \"\\\"" + Application.ExecutablePath + "\\\"\" /SC ONLOGON /RL HIGHEST /F >nul 2>&1");
            sb.AppendLine("reg delete \"HKCU\\" + RunKey + "\" /v " + RunValue + " /f >nul 2>&1");
            sb.AppendLine("ping -n 3 127.0.0.1 >nul & schtasks /Run /TN \"" + TaskName + "\" >nul 2>&1");
            File.WriteAllText(cmd, sb.ToString(), Encoding.ASCII);

            var psi = new ProcessStartInfo("cmd.exe", "/c \"" + cmd + "\"");
            psi.UseShellExecute = true;
            psi.Verb = "runas";
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            Process.Start(psi);
        }
    }

    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "-dump")
            {
                var devices = UsbScanner.Scan();
                RegistryInfo info = RegistryInfo.Load();
                foreach (UsbDevice d in devices) info.Enrich(d);
                History history = History.Load();
                foreach (UsbDevice d in devices) if (!d.IsHub && d.IsStorage) history.Record(d);
                history.WriteDump(devices);
                return;
            }

            if (args.Length > 0 && args[0] == "-test")
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                var all = UsbScanner.Scan();
                RegistryInfo info = RegistryInfo.Load();
                UsbDevice sample = null;
                foreach (UsbDevice d in all)
                {
                    info.Enrich(d);
                    if (sample == null && d.IsStorage) sample = d;
                }
                if (sample == null)
                {
                    sample = new UsbDevice();
                    sample.Name = "Test USB Drive";
                    sample.Speed = 2;
                    sample.BcdUsb = 0x0300;
                    sample.Vid = 0x1234;
                    sample.Pid = 0x5678;
                    sample.IsStorage = true;
                }
                Popup.Show(sample, 0, false);
                var quit = new System.Windows.Forms.Timer();
                quit.Interval = 6000;
                quit.Tick += delegate { quit.Stop(); Application.Exit(); };
                quit.Start();
                Application.Run();
                return;
            }

            bool created;
            using (var mutex = new Mutex(true, "UsbSpeedWatch.SingleInstance", out created))
            {
                if (!created) return;
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new TrayContext(args.Length > 0 && args[0] == "-view"));
            }
        }
    }
}
