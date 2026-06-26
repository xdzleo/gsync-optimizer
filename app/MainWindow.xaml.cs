using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace GSyncOptimizer
{
    public partial class MainWindow : Window
    {
        List<MonitorInfo> _mons = new List<MonitorInfo>();
        string _capMode = "Primary";
        bool _busy;

        public class MonRow
        {
            public string Name { get; set; }
            public string Sub { get; set; }
            public string HzText { get; set; }
            public string CapText { get; set; }
        }

        public MainWindow()
        {
            InitializeComponent();
            TitleBar.MouseLeftButtonDown += (s, e) => { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); };
            Loaded += (s, e) => Refresh();
        }

        void Refresh()
        {
            var gpus = Engine.GetNvidiaGpus();
            TxtGpu.Text = gpus.Count > 0 ? gpus[0] : "Nenhuma GPU NVIDIA detectada";
            if (gpus.Count == 0) { TxtGpu.Foreground = (Brush)FindResource("bWarn"); BtnApply.IsEnabled = false; }

            _mons = Engine.DetectMonitors();
            MonList.ItemsSource = _mons.Select(m => new MonRow
            {
                Name = m.Primary ? m.Name + "  ★" : m.Name,
                Sub = (m.Width > 0 ? m.Width + "×" + m.Height : "") + (m.Device == "WMI" ? "  (via WMI)" : ""),
                HzText = m.MaxHz + " Hz",
                CapText = "cap " + m.Cap
            }).ToList();

            UpdateSeg();
            BuildChecklist();
            UpdateAuto();
        }

        void UpdateAuto()
        {
            bool on = Engine.IsAutoRegistered();
            TxtAuto.Text = on ? "ligado — reaplica sozinho" : "desligado";
            TxtAuto.Foreground = on ? (Brush)FindResource("bGood") : (Brush)FindResource("bMuted");
            BtnAuto.Content = on ? "DESATIVAR" : "ATIVAR";
        }

        void Auto_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;
            Engine.SaveMode(_capMode);
            bool on = Engine.IsAutoRegistered();
            if (on) { Engine.UnregisterAuto(s => Log(s)); Log("Auto DESLIGADO."); }
            else { Engine.RegisterAuto(s => Log(s)); Log("Auto LIGADO — reaplico o cap sozinho ao trocar de monitor."); }
            UpdateAuto();
        }

        void UpdateSeg()
        {
            foreach (var b in new[] { SegPrimary, SegHighest, SegLowest })
            {
                bool sel = (string)b.Tag == _capMode;
                b.Foreground = sel ? (Brush)FindResource("bAccent") : (Brush)FindResource("bText");
                b.FontWeight = sel ? FontWeights.Bold : FontWeights.SemiBold;
            }
            var t = Engine.PickTarget(_mons, _capMode);
            if (t != null)
            {
                TxtCap.Text = t.Cap.ToString();
                TxtCapWhy.Text = "monitor '" + t.Name + "' (" + t.MaxHz + "Hz). Formula Blur Busters: Hz − Hz²/3600.";
            }
        }

        // ---- checklist rows ----
        Dictionary<string, TextBlock> _dots = new Dictionary<string, TextBlock>();
        Dictionary<string, Ellipse> _dotsE = new Dictionary<string, Ellipse>();

        void BuildChecklist()
        {
            // limpa (mantem o header = primeiro filho)
            while (Checklist.Children.Count > 1) Checklist.Children.RemoveAt(1);
            _dots.Clear(); _dotsE.Clear();
            AddRow("gsync", "G-SYNC / VRR ligado (fullscreen + janela)");
            AddRow("vsync", "V-SYNC ON no driver (rede anti-tearing, sem lag)");
            AddRow("prerender", "Pre-render = 1 (menos latencia)");
            AddRow("cap", "FPS travado abaixo do refresh");
            AddRow("vrr", "VRR do Windows");
        }

        void AddRow(string key, string label)
        {
            var g = new Grid { Margin = new Thickness(0, 4, 0, 0) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var dot = new Ellipse { Width = 9, Height = 9, VerticalAlignment = VerticalAlignment.Center,
                Fill = (Brush)FindResource("bMuted"), Margin = new Thickness(2, 0, 12, 0) };
            Grid.SetColumn(dot, 0);
            var txt = new TextBlock { Text = label, Foreground = (Brush)FindResource("bText"), FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(txt, 1);
            var st = new TextBlock { Text = "—", Foreground = (Brush)FindResource("bMuted"), FontSize = 11.5,
                FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(st, 2);

            g.Children.Add(dot); g.Children.Add(txt); g.Children.Add(st);
            Checklist.Children.Add(g);
            _dots[key] = st; _dotsE[key] = dot;
        }

        void SetStatus(string key, string state, string text)
        {
            Dispatcher.Invoke(() =>
            {
                if (!_dots.ContainsKey(key)) return;
                Brush b = state == "ok" ? (Brush)FindResource("bGood")
                        : state == "warn" ? (Brush)FindResource("bWarn")
                        : (Brush)FindResource("bMuted");
                _dotsE[key].Fill = b;
                _dots[key].Text = text;
                _dots[key].Foreground = b;
            });
        }

        void Log(string s)
        {
            Dispatcher.Invoke(() =>
            {
                TxtLog.Text += "\n" + s;
                LogScroll.ScrollToEnd();
            });
        }

        // ---- handlers ----
        void Seg_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;
            _capMode = (string)((Button)sender).Tag;
            UpdateSeg();
        }

        async void Apply_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;
            _busy = true; BtnApply.IsEnabled = false; BtnApply.Content = "APLICANDO...";
            TxtLog.Text = "Iniciando otimizacao...";

            Engine.SaveMode(_capMode);   // o watcher usa esse modo
            var target = Engine.PickTarget(_mons, _capMode);
            int cap = target != null ? target.Cap : 0;
            bool multi = _mons.Select(m => m.MaxHz).Distinct().Count() > 1;

            await Task.Run(() =>
            {
                try
                {
                    string rtss = Engine.GetRtssDir();
                    bool useFrl = rtss == null;

                    // 1) Driver settings via Profile Inspector
                    Log("Preparando NVIDIA Profile Inspector...");
                    string npi = Engine.EnsureNpi(Log);
                    string nip = Engine.BuildNip(cap, useFrl);
                    Log("Aplicando perfil no driver (silencioso)...");
                    bool ok = Engine.ApplyNip(npi, nipPath: nip, log: Log);
                    if (ok)
                    {
                        SetStatus("gsync", "ok", "LIGADO");
                        SetStatus("vsync", "ok", "ON");
                        SetStatus("prerender", "ok", "1");
                        Log("Driver: G-SYNC + V-SYNC + pre-render aplicados.");
                    }
                    else
                    {
                        SetStatus("gsync", "warn", "verificar");
                        SetStatus("vsync", "warn", "verificar");
                        SetStatus("prerender", "warn", "verificar");
                        Log("Inspector retornou erro — confira no painel.");
                    }

                    // 2) FPS cap
                    if (rtss != null)
                    {
                        if (Engine.ApplyRtssCap(rtss, cap, Log)) SetStatus("cap", "ok", cap + " (RTSS)");
                        else SetStatus("cap", "warn", "falhou");
                    }
                    else if (useFrl && ok)
                    {
                        SetStatus("cap", "ok", cap + " (driver)");
                        Log("Cap aplicado pelo limitador do driver (" + cap + " fps).");
                    }
                    else SetStatus("cap", "warn", "manual");

                    // 3) VRR do Windows (abre a tela — toggle final do usuario)
                    Engine.OpenWindowsVrr();
                    SetStatus("vrr", "warn", "confirme ON");
                    Log("Abri Configuracoes do Windows: ligue 'Taxa de atualizacao variavel'.");

                    if (multi)
                        Log("Obs.: monitores com Hz diferentes — o cap global usa '" + _capMode + "'. Pra outro monitor, cap por-jogo.");

                    Log("");
                    Log("PRONTO. Isso fica salvo no driver — nao precisa rodar por jogo.");
                    Log("Lembrete: ligue NVIDIA Reflex = On dentro de cada jogo (input lag minimo).");
                }
                catch (Exception ex)
                {
                    Log("ERRO: " + ex.Message);
                }
            });

            BtnApply.Content = "OTIMIZAR NOVAMENTE";
            BtnApply.IsEnabled = true;
            _busy = false;
        }

        void Min_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
        void Close_Click(object sender, RoutedEventArgs e) => Close();
    }
}
