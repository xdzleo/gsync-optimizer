using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;

namespace GSyncOptimizer
{
    public partial class App : Application
    {
        [DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);
        [DllImport("kernel32.dll")] static extern bool AllocConsole();
        const int ATTACH_PARENT = -1;

        static string LogPath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                         "GSyncOptimizer", "startup.log");

        static void WriteLog(string s)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath));
                File.AppendAllText(LogPath, DateTime.Now.ToString("HH:mm:ss") + "  " + s + Environment.NewLine);
            }
            catch { }
        }

        protected override void OnStartup(StartupEventArgs e)
        {
            // Modo console pra verificacao headless: GSyncOptimizer.exe --selftest
            if (e.Args.Contains("--selftest"))
            {
                if (!AttachConsole(ATTACH_PARENT)) AllocConsole();
                RunSelfTest();
                Shutdown(0);
                return;
            }

            // Modo watcher (background, sem janela): reaplica o cap ao trocar de monitor
            if (e.Args.Contains("--watch"))
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                AppDomain.CurrentDomain.UnhandledException += (s, ex) => WriteLog("watch FATAL: " + ex.ExceptionObject);
                WriteLog("watch: iniciado");
                base.OnStartup(e);
                StartWatch();
                return;
            }

            // Captura qualquer erro nao tratado e MOSTRA (em vez de sumir em silencio)
            DispatcherUnhandledException += (s, ex) =>
            {
                WriteLog("UI EXCEPTION: " + ex.Exception);
                MessageBox.Show(ex.Exception.Message, "G-SYNC Optimizer — erro", MessageBoxButton.OK, MessageBoxImage.Error);
                ex.Handled = true;
            };
            AppDomain.CurrentDomain.UnhandledException += (s, ex) =>
                WriteLog("FATAL: " + ex.ExceptionObject);

            WriteLog("OnStartup -> criando janela");
            base.OnStartup(e);

            try
            {
                var w = new MainWindow();
                MainWindow = w;
                w.Show();
                WriteLog("janela mostrada OK");
            }
            catch (Exception ex)
            {
                WriteLog("FALHA ao criar janela: " + ex);
                MessageBox.Show("Falha ao iniciar:\n\n" + ex.Message, "G-SYNC Optimizer", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(1);
            }
        }

        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")] static extern bool SetProcessWorkingSetSize(IntPtr h, IntPtr min, IntPtr max);
        // pede pro Windows liberar a RAM ociosa (working set cai pra poucos MB)
        static void Trim() { try { SetProcessWorkingSetSize(GetCurrentProcess(), (IntPtr)(-1), (IntPtr)(-1)); } catch { } }

        DispatcherTimer _debounce;
        void StartWatch()
        {
            Action<string> log = s => WriteLog("watch: " + s);
            Engine.WatchApply(log);   // aplica uma vez agora
            Trim();
            _debounce = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
            _debounce.Tick += (s, e) => { _debounce.Stop(); try { Engine.WatchApply(log); } catch (Exception ex) { WriteLog("watch err: " + ex.Message); } Trim(); };
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged += (s, e) => { WriteLog("watch: tela mudou"); _debounce.Stop(); _debounce.Start(); };
            Microsoft.Win32.SystemEvents.PowerModeChanged += (s, e) =>
            { if (e.Mode == Microsoft.Win32.PowerModes.Resume) { _debounce.Stop(); _debounce.Start(); } };
        }

        static void RunSelfTest()
        {
            Action<string> log = s => Console.WriteLine("  " + s);
            Console.WriteLine("=== G-SYNC Optimizer :: SELF TEST ===");
            var gpus = Engine.GetNvidiaGpus();
            Console.WriteLine("GPU NVIDIA: " + (gpus.Count > 0 ? string.Join(", ", gpus) : "NENHUMA"));

            var mons = Engine.DetectMonitors();
            Console.WriteLine("Monitores: " + mons.Count);
            foreach (var m in mons)
                Console.WriteLine(string.Format("  {0}{1} | {2}x{3} | max {4}Hz -> cap {5}fps",
                    m.Name, m.Primary ? " (PRIMARIO)" : "", m.Width, m.Height, m.MaxHz, m.Cap));

            var t = Engine.PickTarget(mons, "Primary");
            int cap = t != null ? t.Cap : 0;
            Console.WriteLine("Cap alvo (primario): " + cap);
            Console.WriteLine("RTSS: " + (Engine.GetRtssDir() ?? "nao instalado"));

            string w = Engine.ExtractWatcher(s => Console.WriteLine("  " + s));
            Console.WriteLine("watcher extraido: " + w + " (" +
                (File.Exists(w) ? (new FileInfo(w).Length / 1024) + " KB" : "FALHOU") + ")");

            string nip = Engine.BuildNip(cap, Engine.GetRtssDir() == null);
            Console.WriteLine(".nip gerado: " + nip);
            Console.WriteLine(File.ReadAllText(nip));
            Console.WriteLine("=== OK (nada aplicado) ===");
        }
    }
}
