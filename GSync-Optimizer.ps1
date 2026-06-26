<#
====================================================================
 GSync-Optimizer.ps1
 --------------------------------------------------------------------
 Configura o "trio sagrado" do G-SYNC (Blur Busters G-SYNC 101) em
 qualquer maquina com GPU NVIDIA:

   1) G-SYNC ligado (fullscreen + janela)      -> 1x, persistente (NVCP)
   2) V-SYNC ON no painel da NVIDIA (NAO no jogo) -> rede de seguranca
   3) FPS limitado ABAIXO do refresh de cada monitor para nunca sair
      da faixa VRR.  Formula Blur Busters:  cap = Hz - (Hz*Hz/3600)
      Ex.: 144Hz -> 138 | 165Hz -> 158 | 240Hz -> 224 | 60Hz -> 59

 O que o script faz sozinho:
   - Confere se ha GPU NVIDIA.
   - Enumera CADA monitor e descobre o refresh MAXIMO real dele.
   - Calcula o cap ideal por monitor.
   - Aplica o limite de FPS via RTSS (RivaTuner) se estiver instalado
     (o limitador preferido pelo Blur Busters - menor input lag).
   - Mostra exatamente o numero pra colocar no "Max Frame Rate" da
     NVIDIA caso voce prefira o limitador do driver.

 G-SYNC e V-SYNC ON sao settings PERSISTENTES do driver (voce liga
 1 vez, ficam ligados pra sempre) - o script abre o painel certo e
 te diz o que marcar; nao da pra automatizar com seguranca sem
 ferramentas de terceiros cujos IDs mudam por versao de driver.

 USO:
   .\GSync-Optimizer.ps1            -> so detecta e mostra (nao muda nada)
   .\GSync-Optimizer.ps1 -Apply     -> aplica o cap via RTSS
   .\GSync-Optimizer.ps1 -OpenNvcp  -> abre os paineis de G-SYNC/V-SYNC
   .\GSync-Optimizer.ps1 -Apply -OpenNvcp
   .\GSync-Optimizer.ps1 -CapMode Lowest  (default: Primary)
====================================================================
#>

param(
    [switch]$Apply,
    [switch]$OpenNvcp,
    [ValidateSet('Primary','Lowest','Highest')]
    [string]$CapMode = 'Primary'
)

$ErrorActionPreference = 'Stop'

function Write-Head($t){ Write-Host "`n=== $t ===" -ForegroundColor Cyan }
function Write-Ok($t){ Write-Host "  [OK] $t" -ForegroundColor Green }
function Write-Warn2($t){ Write-Host "  [!]  $t" -ForegroundColor Yellow }
function Write-Info($t){ Write-Host "  $t" -ForegroundColor Gray }

# --- Formula Blur Busters: cap pra manter o jogo dentro da faixa VRR ---
function Get-VrrCap([int]$hz){
    if($hz -le 0){ return 0 }
    $cap = [math]::Round($hz - ($hz * $hz / 3600.0))
    # piso: pelo menos 3 fps abaixo (regra minima Blur Busters)
    if(($hz - $cap) -lt 3){ $cap = $hz - 3 }
    if($cap -lt 1){ $cap = 1 }
    return [int]$cap
}

# --- 1. GPU NVIDIA presente? ---
Write-Head "GPU"
$gpus = Get-CimInstance Win32_VideoController | Where-Object { $_.Name }
$nv = $gpus | Where-Object { $_.Name -match 'NVIDIA' }
if(-not $nv){
    Write-Warn2 "Nenhuma GPU NVIDIA detectada. G-SYNC requer GPU NVIDIA. Abortando."
    $gpus | ForEach-Object { Write-Info "GPU encontrada: $($_.Name)" }
    return
}
$nv | ForEach-Object { Write-Ok $_.Name }

# --- 2. Enumerar monitores e refresh maximo de cada um (Win32 API) ---
Add-Type -ErrorAction Stop @"
using System;
using System.Runtime.InteropServices;
public class Disp {
    [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)]
    public struct DISPLAY_DEVICE {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst=32)]  public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst=128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst=128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst=128)] public string DeviceKey;
    }
    [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)]
    public struct DEVMODE {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst=32)] public string dmDeviceName;
        public ushort dmSpecVersion; public ushort dmDriverVersion; public ushort dmSize;
        public ushort dmDriverExtra; public int dmFields;
        public int dmPositionX; public int dmPositionY;
        public int dmDisplayOrientation; public int dmDisplayFixedOutput;
        public short dmColor; public short dmDuplex; public short dmYResolution;
        public short dmTTOption; public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst=32)] public string dmFormName;
        public ushort dmLogPixels; public int dmBitsPerPel;
        public int dmPelsWidth; public int dmPelsHeight; public int dmDisplayFlags;
        public int dmDisplayFrequency; public int dmICMMethod; public int dmICMIntent;
        public int dmMediaType; public int dmDitherType; public int dmReserved1;
        public int dmReserved2; public int dmPanningWidth; public int dmPanningHeight;
    }
    [DllImport("user32.dll", CharSet=CharSet.Unicode)]
    public static extern bool EnumDisplayDevices(string lpDevice, uint iDevNum, ref DISPLAY_DEVICE lpDisplayDevice, uint dwFlags);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)]
    public static extern bool EnumDisplaySettings(string lpszDeviceName, int iModeNum, ref DEVMODE lpDevMode);
}
"@

$ENUM_CURRENT = -1
$ATTACHED = 0x1
$PRIMARY  = 0x4

$monitors = @()
$d = New-Object Disp+DISPLAY_DEVICE
$d.cb = [Runtime.InteropServices.Marshal]::SizeOf($d)
$i = 0
while([Disp]::EnumDisplayDevices($null, $i, [ref]$d, 0)){
    if(($d.StateFlags -band $ATTACHED) -ne 0){
        $devName = $d.DeviceName
        $isPrimary = (($d.StateFlags -band $PRIMARY) -ne 0)

        # nome amigavel do monitor
        $mon = New-Object Disp+DISPLAY_DEVICE
        $mon.cb = [Runtime.InteropServices.Marshal]::SizeOf($mon)
        $friendly = $d.DeviceString
        if([Disp]::EnumDisplayDevices($devName, 0, [ref]$mon, 0)){
            if($mon.DeviceString){ $friendly = $mon.DeviceString }
        }

        # modo atual
        $cur = New-Object Disp+DEVMODE
        $cur.dmSize = [uint16][Runtime.InteropServices.Marshal]::SizeOf($cur)
        [void][Disp]::EnumDisplaySettings($devName, $ENUM_CURRENT, [ref]$cur)
        $curW = $cur.dmPelsWidth; $curH = $cur.dmPelsHeight; $curHz = $cur.dmDisplayFrequency

        # refresh maximo na resolucao atual
        $maxHz = $curHz
        $m = 0
        $dm = New-Object Disp+DEVMODE
        $dm.dmSize = [uint16][Runtime.InteropServices.Marshal]::SizeOf($dm)
        while([Disp]::EnumDisplaySettings($devName, $m, [ref]$dm)){
            if($dm.dmPelsWidth -eq $curW -and $dm.dmPelsHeight -eq $curH){
                if($dm.dmDisplayFrequency -gt $maxHz){ $maxHz = $dm.dmDisplayFrequency }
            }
            $m++
            $dm = New-Object Disp+DEVMODE
            $dm.dmSize = [uint16][Runtime.InteropServices.Marshal]::SizeOf($dm)
        }

        $monitors += [pscustomobject]@{
            Device   = $devName
            Name     = $friendly
            Primary  = $isPrimary
            ResW     = $curW
            ResH     = $curH
            CurHz    = $curHz
            MaxHz    = $maxHz
            Cap      = (Get-VrrCap $maxHz)
        }
    }
    $i++
    $d = New-Object Disp+DISPLAY_DEVICE
    $d.cb = [Runtime.InteropServices.Marshal]::SizeOf($d)
}

# Fallback: se a API Win32 nao enxergou monitores (ex.: rodando sem desktop
# interativo / via servico/SSH), usa WMI pra pegar pelo menos o refresh atual.
if(-not $monitors){
    Write-Warn2 "API de display vazia (rodando sem sessao interativa?). Usando WMI como fallback."
    $nv | Where-Object { $_.CurrentRefreshRate } | ForEach-Object {
        $hz = [int]$_.CurrentRefreshRate
        $monitors += [pscustomobject]@{
            Device='WMI'; Name=$_.Name; Primary=$true
            ResW=$_.CurrentHorizontalResolution; ResH=$_.CurrentVerticalResolution
            CurHz=$hz; MaxHz=$hz; Cap=(Get-VrrCap $hz)
        }
    }
    Write-Info "Obs.: via WMI so vem o monitor primario e o refresh ATUAL (pode nao ser o max)."
    Write-Info "Rode numa janela normal do PowerShell pra detectar TODOS os monitores."
}

Write-Head "Monitores detectados"
if(-not $monitors){ Write-Warn2 "Nenhum monitor ativo encontrado."; return }
$monitors | ForEach-Object {
    $p = if($_.Primary){ " (PRIMARIO)" } else { "" }
    Write-Host ("  {0}{1}" -f $_.Name, $p) -ForegroundColor White
    Write-Info  ("    {0}x{1} | atual {2}Hz | maximo {3}Hz -> cap VRR ideal: {4} fps" -f $_.ResW,$_.ResH,$_.CurHz,$_.MaxHz,$_.Cap)
}

# --- 3. Escolher o cap global a aplicar ---
switch($CapMode){
    'Lowest'  { $target = ($monitors | Sort-Object MaxHz | Select-Object -First 1) }
    'Highest' { $target = ($monitors | Sort-Object MaxHz -Descending | Select-Object -First 1) }
    default   { $target = ($monitors | Where-Object Primary | Select-Object -First 1)
                if(-not $target){ $target = $monitors | Select-Object -First 1 } }
}
$globalCap = $target.Cap

Write-Head "Cap global recomendado"
Write-Info ("Modo de selecao: $CapMode -> monitor '{0}' ({1}Hz)" -f $target.Name,$target.MaxHz)
Write-Host ("  >>> LIMITE DE FPS = {0} <<<" -f $globalCap) -ForegroundColor Magenta
if(($monitors | Select-Object -Expand MaxHz -Unique).Count -gt 1){
    Write-Warn2 "Voce tem monitores com refresh DIFERENTE. Um cap GLOBAL nao e ideal pra todos:"
    Write-Info  "  - Cap = $globalCap mantem o(s) monitor(es) de mesmo/maior Hz na faixa VRR."
    Write-Info  "  - Em monitor de MENOR Hz, use um cap por-jogo = o cap daquele monitor (tabela acima)."
    Write-Info  "  - Regra pratica: limite o FPS pelo monitor onde voce REALMENTE joga."
}

# --- 4. Aplicar o cap via RTSS (se instalado e -Apply) ---
function Get-RtssDir {
    $cands = @(
        "${env:ProgramFiles(x86)}\RivaTuner Statistics Server",
        "${env:ProgramFiles}\RivaTuner Statistics Server"
    )
    foreach($c in $cands){ if(Test-Path (Join-Path $c 'RTSS.exe')){ return $c } }
    try {
        $k = Get-ItemProperty 'HKLM:\SOFTWARE\WOW6432Node\Unwinder\RTSS' -ErrorAction Stop
        if($k.InstallDir -and (Test-Path (Join-Path $k.InstallDir 'RTSS.exe'))){ return $k.InstallDir }
    } catch {}
    return $null
}

Write-Head "Limitador de FPS"
$rtss = Get-RtssDir
if($Apply){
    if($rtss){
        $globalProfile = Join-Path $rtss 'Profiles\Global'
        New-Item -ItemType Directory -Force -Path (Split-Path $globalProfile) | Out-Null
        $content = @()
        if(Test-Path $globalProfile){
            $content = Get-Content $globalProfile
            $content = $content | Where-Object { $_ -notmatch '^\s*Limit\s*=' -and $_ -notmatch '^\s*\[Framerate\]\s*$' }
        }
        $content = @('[Framerate]', "Limit=$globalCap", 'LimitDenominator=1', 'LimitFPS=1') + $content
        Set-Content -Path $globalProfile -Value $content -Encoding ASCII
        Write-Ok "RTSS Global profile -> Limit=$globalCap fps  ($globalProfile)"
        # recarrega o RTSS
        Get-Process RTSS -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
        Start-Sleep -Milliseconds 400
        Start-Process (Join-Path $rtss 'RTSS.exe') -ErrorAction SilentlyContinue
        Write-Ok "RTSS reiniciado com o novo limite."
    } else {
        Write-Warn2 "RTSS nao encontrado. Sem ele nao da pra automatizar o cap."
        Write-Info  "Instale com:  winget install Guru3D.RTSS    (ou MSI Afterburner)"
        Write-Info  "Ou use o limitador do driver: NVIDIA App/NVCP -> Max Frame Rate = $globalCap"
    }
} else {
    if($rtss){ Write-Info "RTSS detectado em: $rtss  (rode com -Apply pra setar Limit=$globalCap)" }
    else { Write-Info "RTSS nao instalado. Opcoes de cap:" }
    Write-Info "  - NVIDIA App  -> Graphics -> Global -> Max Frame Rate = $globalCap"
    Write-Info "  - NVCP        -> Gerenciar configuracoes 3D -> Taxa maxima de quadros = $globalCap"
}

# --- 5. G-SYNC + V-SYNC ON (persistente, 1 vez no painel) ---
Write-Head "G-SYNC + V-SYNC (configurar 1x - fica salvo no driver)"
Write-Info "1) NVIDIA App/NVCP -> Display -> 'Set up G-SYNC':"
Write-Info "     [x] Enable G-SYNC, G-SYNC Compatible"
Write-Info "     ( ) modo: 'windowed and full screen'  (nao so fullscreen)"
Write-Info "     [x] Enable settings for the selected display model  (marque pra CADA monitor)"
Write-Info "2) NVCP -> Manage 3D settings -> Global:"
Write-Info "     Vertical sync           = ON   (NAO 'Use the 3D app setting')"
Write-Info "     Low Latency Mode        = On   (so ajuda jogos DX9/DX11 sem Reflex; Reflex sobrepoe)"
Write-Info "     Monitor Technology      = G-SYNC Compatible"
Write-Info "3) DENTRO de cada jogo: V-Sync = OFF  +  NVIDIA Reflex = ON / On+Boost"
Write-Info "4) Ative VRR no Windows: Settings -> Display -> Graphics -> Variable refresh rate = ON"

# --- 6. Reflex faz o cap sozinho: quando usar RTSS x deixar o Reflex ---
Write-Head "Reflex x cap manual (IMPORTANTE)"
Write-Info "Com G-SYNC + V-SYNC(painel) + Reflex ON, o PROPRIO Reflex trava o FPS abaixo"
Write-Info "do refresh automaticamente (~$globalCap p/ este monitor). Nesses jogos:"
Write-Info "  -> NAO empilhe um 2o cap (RTSS/in-game). Dois caps brigam = stutter."
Write-Info "  -> O cap do RTSS (deste script) e pra jogos SEM Reflex e apps fullscreen."
Write-Info "Menor input lag possivel (com tearing leve): tudo OFF + FPS bem acima do refresh."

# --- 7. DLSS 4 Multi Frame Generation (MFG 2x/3x/4x) ---
Write-Head "MFG (Frame Generation) - regras de ouro"
Write-Info "- Reflex e OBRIGATORIO com MFG (liga sozinho). Latencia 2x->4x quase nao muda"
Write-Info "  (~6ms na 5090); quem manda na latencia e o FPS BASE -> mantenha base 60+."
Write-Info "- O cap (NVIDIA App/in-game) conta os frames GERADOS (saida = base x N), nao a base."
Write-Info "- Headroom: base_necessario = (refresh - margem) / N. Por monitor:"
$monitors | ForEach-Object {
    $util = [int]($_.MaxHz - 3)
    $b2 = [int]($util/2); $b4 = [int]($util/4)
    $ok4 = if($b4 -ge 50){ 'OK' } elseif($b4 -ge 40){ 'limite' } else { 'EVITAR (base baixa demais)' }
    Write-Info ("    {0} ({1}Hz): MFG 2x precisa base ~{2}fps | 4x precisa base ~{3}fps -> 4x: {4}" -f $_.Name,$_.MaxHz,$b2,$b4,$ok4)
}
Write-Info "- TV 144Hz: use 2x (4x derruba a base p/ ~34fps = lag ruim). 4x/6x so em 240/360Hz."
Write-Info "- DLSS 4.5 'Dynamic MFG': NAO use V-Sync nem limitador (incompativel). Use 'Max refresh rate'."

if($OpenNvcp){
    Write-Info "Abrindo paineis..."
    Start-Process "ms-settings:display-advancedgraphics" -ErrorAction SilentlyContinue   # VRR do Windows
    $nvcp = "$env:ProgramFiles\NVIDIA Corporation\Control Panel Client\nvcplui.exe"
    if(Test-Path $nvcp){ Start-Process $nvcp -ErrorAction SilentlyContinue }
    else { Start-Process "nvcplui.exe" -ErrorAction SilentlyContinue }
}

Write-Host "`nPronto. Resumo:" -ForegroundColor Cyan
$monitors | Select-Object Name, @{n='Hz';e={$_.MaxHz}}, @{n='CapVRR';e={$_.Cap}}, Primary | Format-Table -AutoSize
Write-Host "Cap global aplicado/recomendado: $globalCap fps`n" -ForegroundColor Magenta
