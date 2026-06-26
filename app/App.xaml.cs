using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;

namespace GSyncOptimizer
{
    public partial class App : Application
    {
        [DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);
        [DllImport("kernel32.dll")] static extern bool AllocConsole();
        const int ATTACH_PARENT = -1;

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
            base.OnStartup(e);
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

            string rtss = Engine.GetRtssDir();
            Console.WriteLine("RTSS: " + (rtss ?? "nao instalado"));

            // gera o .nip (sem aplicar) e mostra
            string nip = Engine.BuildNip(cap, rtss == null);
            Console.WriteLine(".nip gerado em: " + nip);
            Console.WriteLine("--- conteudo ---");
            Console.WriteLine(System.IO.File.ReadAllText(nip));
            Console.WriteLine("=== OK (nada foi aplicado no driver) ===");
        }
    }
}
