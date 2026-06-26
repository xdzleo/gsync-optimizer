using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace GSyncOptimizer
{
    public class MonitorInfo
    {
        public string Device;     // \\.\DISPLAY1
        public string Name;       // friendly
        public bool Primary;
        public int Width, Height;
        public int CurrentHz;
        public int MaxHz;
        public int Cap;           // Blur Busters VRR cap
    }

    /// <summary>
    /// Toda a logica de otimizacao. Sem UI aqui (usavel por GUI e por --selftest).
    /// Valores NVAPI verificados contra NVIDIA/nvapi NvApiDriverSettings.h.
    /// </summary>
    public static class Engine
    {
        // ---- IDs/valores NVAPI (verificados) ----
        const long VSYNCMODE_ID   = 0x00A879CF; // 11041231
        const long VSYNCMODE_FORCEON = 0x47814940;
        const long VRR_MODE_ID    = 0x1194F158; // G-Sync / VRR
        const long VRR_FULLSCREEN_AND_WINDOWED = 0x2;
        const long PRERENDERLIMIT_ID = 0x007BA09E;
        const long PRERENDER_ONE  = 0x1;        // 1 frame = baixa latencia
        const long FRL_ID         = 0x10834FEE; // Frame Rate Limiter (valor = fps)

        const string NPI_URL = "https://github.com/Orbmu2k/nvidiaProfileInspector/releases/latest/download/nvidiaProfileInspector.zip";

        public static string ToolsDir
        {
            get
            {
                // Persistente (single-file extrai pra temp, entao nao usamos BaseDirectory)
                string ad = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GSyncOptimizer", "tools");
                Directory.CreateDirectory(ad);
                return ad;
            }
        }

        // ---------- Blur Busters: cap pra ficar dentro da faixa VRR ----------
        public static int VrrCap(int hz)
        {
            if (hz <= 0) return 0;
            int cap = (int)Math.Round(hz - (hz * (double)hz) / 3600.0);
            if (hz - cap < 3) cap = hz - 3;   // piso minimo de 3 abaixo
            if (cap < 1) cap = 1;
            return cap;
        }

        // ---------- GPU NVIDIA presente? ----------
        public static List<string> GetNvidiaGpus()
        {
            var list = new List<string>();
            try
            {
                using (var s = new System.Management.ManagementObjectSearcher("SELECT Name FROM Win32_VideoController"))
                foreach (var o in s.Get())
                {
                    string n = o["Name"] as string;
                    if (!string.IsNullOrEmpty(n) && n.IndexOf("NVIDIA", StringComparison.OrdinalIgnoreCase) >= 0)
                        list.Add(n);
                }
            }
            catch { }
            return list;
        }

        // ---------- Enumera monitores e refresh maximo ----------
        public static List<MonitorInfo> DetectMonitors()
        {
            var result = new List<MonitorInfo>();
            var dd = new DISPLAY_DEVICE(); dd.cb = Marshal.SizeOf(typeof(DISPLAY_DEVICE));
            uint i = 0;
            while (EnumDisplayDevices(null, i, ref dd, 0))
            {
                if ((dd.StateFlags & 0x1) != 0) // attached to desktop
                {
                    string dev = dd.DeviceName;
                    bool primary = (dd.StateFlags & 0x4) != 0;

                    var mon = new DISPLAY_DEVICE(); mon.cb = Marshal.SizeOf(typeof(DISPLAY_DEVICE));
                    string friendly = dd.DeviceString;
                    if (EnumDisplayDevices(dev, 0, ref mon, 0) && !string.IsNullOrEmpty(mon.DeviceString))
                        friendly = mon.DeviceString;

                    var cur = new DEVMODE(); cur.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE));
                    EnumDisplaySettings(dev, -1, ref cur);
                    int w = cur.dmPelsWidth, h = cur.dmPelsHeight, hz = cur.dmDisplayFrequency, maxHz = hz;

                    var dm = new DEVMODE(); dm.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE));
                    int m = 0;
                    while (EnumDisplaySettings(dev, m, ref dm))
                    {
                        if (dm.dmPelsWidth == w && dm.dmPelsHeight == h && dm.dmDisplayFrequency > maxHz)
                            maxHz = dm.dmDisplayFrequency;
                        m++;
                    }

                    result.Add(new MonitorInfo {
                        Device = dev, Name = friendly, Primary = primary,
                        Width = w, Height = h, CurrentHz = hz, MaxHz = maxHz, Cap = VrrCap(maxHz)
                    });
                }
                i++;
                dd = new DISPLAY_DEVICE(); dd.cb = Marshal.SizeOf(typeof(DISPLAY_DEVICE));
            }

            // Fallback WMI (sessao sem desktop): pega o primario via refresh atual
            if (result.Count == 0)
            {
                try
                {
                    using (var s = new System.Management.ManagementObjectSearcher(
                        "SELECT Name,CurrentRefreshRate,CurrentHorizontalResolution,CurrentVerticalResolution FROM Win32_VideoController"))
                    foreach (var o in s.Get())
                    {
                        object rr = o["CurrentRefreshRate"];
                        if (rr == null) continue;
                        int hz = Convert.ToInt32(rr);
                        result.Add(new MonitorInfo {
                            Device = "WMI", Name = o["Name"] as string, Primary = true,
                            Width = o["CurrentHorizontalResolution"] == null ? 0 : Convert.ToInt32(o["CurrentHorizontalResolution"]),
                            Height = o["CurrentVerticalResolution"] == null ? 0 : Convert.ToInt32(o["CurrentVerticalResolution"]),
                            CurrentHz = hz, MaxHz = hz, Cap = VrrCap(hz)
                        });
                    }
                }
                catch { }
            }
            return result;
        }

        public static MonitorInfo PickTarget(List<MonitorInfo> mons, string mode)
        {
            if (mons == null || mons.Count == 0) return null;
            switch (mode)
            {
                case "Lowest":  return mons.OrderBy(x => x.MaxHz).First();
                case "Highest": return mons.OrderByDescending(x => x.MaxHz).First();
                default:        return mons.FirstOrDefault(x => x.Primary) ?? mons[0];
            }
        }

        // ---------- Garante o NVIDIA Profile Inspector ----------
        public static string EnsureNpi(Action<string> log)
        {
            string exe = Path.Combine(ToolsDir, "nvidiaProfileInspector.exe");
            if (File.Exists(exe)) return exe;
            log("Baixando NVIDIA Profile Inspector...");
            string zip = Path.Combine(ToolsDir, "npi.zip");
            try { ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | (SecurityProtocolType)3072; } catch { }
            using (var wc = new WebClient()) wc.DownloadFile(NPI_URL, zip);
            try { ZipFile.ExtractToDirectory(zip, ToolsDir, true); } catch { ZipFile.ExtractToDirectory(zip, ToolsDir); }
            try { File.Delete(zip); } catch { }
            if (!File.Exists(exe))
            {
                var found = Directory.GetFiles(ToolsDir, "nvidiaProfileInspector.exe", SearchOption.AllDirectories).FirstOrDefault();
                if (found != null) exe = found;
            }
            if (!File.Exists(exe)) throw new FileNotFoundException("Nao consegui obter o nvidiaProfileInspector.exe");
            log("Profile Inspector pronto.");
            return exe;
        }

        // ---------- Gera o .nip do Base Profile ----------
        // includeFrl: setar o limitador do driver (so quando NAO houver RTSS)
        public static string BuildNip(int capFps, bool includeFrl)
        {
            var sb = new StringBuilder();
            sb.AppendLine("<?xml version=\"1.0\" encoding=\"utf-16\"?>");
            sb.AppendLine("<ArrayOfProfile xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\">");
            sb.AppendLine("  <Profile>");
            sb.AppendLine("    <ProfileName>Base Profile</ProfileName>");
            sb.AppendLine("    <Executeables />");
            sb.AppendLine("    <Settings>");
            AppendSetting(sb, "Vertical Sync",        VSYNCMODE_ID,      VSYNCMODE_FORCEON);
            AppendSetting(sb, "VRR mode",             VRR_MODE_ID,       VRR_FULLSCREEN_AND_WINDOWED);
            AppendSetting(sb, "Maximum pre-rendered frames", PRERENDERLIMIT_ID, PRERENDER_ONE);
            if (includeFrl && capFps > 0)
                AppendSetting(sb, "Frame Rate Limiter", FRL_ID, capFps);
            sb.AppendLine("    </Settings>");
            sb.AppendLine("  </Profile>");
            sb.AppendLine("</ArrayOfProfile>");

            string path = Path.Combine(ToolsDir, "gsync_base.nip");
            File.WriteAllText(path, sb.ToString(), new UnicodeEncoding(false, true));
            return path;
        }

        static void AppendSetting(StringBuilder sb, string name, long id, long value)
        {
            sb.AppendLine("      <ProfileSetting>");
            sb.AppendLine("        <SettingNameInfo>" + name + "</SettingNameInfo>");
            sb.AppendLine("        <SettingID>" + ((uint)id).ToString() + "</SettingID>");
            sb.AppendLine("        <SettingValue>" + ((uint)value).ToString() + "</SettingValue>");
            sb.AppendLine("        <ValueType>Dword</ValueType>");
            sb.AppendLine("      </ProfileSetting>");
        }

        // ---------- Aplica o .nip silenciosamente ----------
        public static bool ApplyNip(string npiExe, string nipPath, Action<string> log)
        {
            var psi = new ProcessStartInfo(npiExe, "-silentImport \"" + nipPath + "\"")
            { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
            var p = Process.Start(psi);
            if (!p.WaitForExit(20000)) { try { p.Kill(); } catch { } log("Inspector demorou demais."); return false; }
            return p.ExitCode == 0;
        }

        // ---------- RTSS ----------
        public static string GetRtssDir()
        {
            string[] cands = {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "RivaTuner Statistics Server"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "RivaTuner Statistics Server"),
            };
            foreach (var c in cands) if (File.Exists(Path.Combine(c, "RTSS.exe"))) return c;
            try
            {
                using (var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Unwinder\RTSS"))
                {
                    string d = k?.GetValue("InstallDir") as string;
                    if (!string.IsNullOrEmpty(d) && File.Exists(Path.Combine(d, "RTSS.exe"))) return d;
                }
            }
            catch { }
            return null;
        }

        public static bool ApplyRtssCap(string rtssDir, int capFps, Action<string> log)
        {
            try
            {
                string profile = Path.Combine(rtssDir, "Profiles", "Global");
                Directory.CreateDirectory(Path.GetDirectoryName(profile));
                var lines = new List<string>();
                if (File.Exists(profile))
                    lines = File.ReadAllLines(profile)
                        .Where(l => !l.TrimStart().StartsWith("Limit", StringComparison.OrdinalIgnoreCase)
                                 && l.Trim() != "[Framerate]").ToList();
                var outl = new List<string> { "[Framerate]", "Limit=" + capFps, "LimitDenominator=1", "LimitFPS=1" };
                outl.AddRange(lines);
                File.WriteAllLines(profile, outl, Encoding.ASCII);

                // autostart com o Windows
                try
                {
                    using (var run = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                        run?.SetValue("RTSS", "\"" + Path.Combine(rtssDir, "RTSS.exe") + "\"");
                }
                catch { }

                foreach (var pr in Process.GetProcessesByName("RTSS")) { try { pr.Kill(); pr.WaitForExit(2000); } catch { } }
                try { Process.Start(new ProcessStartInfo(Path.Combine(rtssDir, "RTSS.exe")) { UseShellExecute = true }); } catch { }
                log("RTSS: cap global = " + capFps + " fps (+ autostart).");
                return true;
            }
            catch (Exception ex) { log("RTSS falhou: " + ex.Message); return false; }
        }

        public static void OpenWindowsVrr()
        {
            try { Process.Start(new ProcessStartInfo("ms-settings:display-advancedgraphics") { UseShellExecute = true }); } catch { }
        }

        public static void OpenGsyncSetup(string npiExe)
        {
            // abre o painel pra confirmacao visual do G-SYNC por monitor
            string nvcp = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "NVIDIA Corporation", "Control Panel Client", "nvcplui.exe");
            try
            {
                if (File.Exists(nvcp)) Process.Start(new ProcessStartInfo(nvcp) { UseShellExecute = true });
                else Process.Start(new ProcessStartInfo("nvcplui.exe") { UseShellExecute = true });
            }
            catch { }
        }

        // ======== P/Invoke ========
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct DISPLAY_DEVICE
        {
            public int cb;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
            public int StateFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct DEVMODE
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
            public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
            public int dmFields;
            public int dmPositionX, dmPositionY, dmDisplayOrientation, dmDisplayFixedOutput;
            public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
            public short dmLogPixels;
            public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
            public int dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2;
            public int dmPanningWidth, dmPanningHeight;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern bool EnumDisplayDevices(string lpDevice, uint iDevNum, ref DISPLAY_DEVICE lpDisplayDevice, uint dwFlags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern bool EnumDisplaySettings(string lpszDeviceName, int iModeNum, ref DEVMODE lpDevMode);
    }
}
