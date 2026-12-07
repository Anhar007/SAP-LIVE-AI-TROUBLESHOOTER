# Nadine Floating Prompt Bar for Windows
# Requires STA apartment state for WPF & Clipboard operations.

if ([System.Threading.Thread]::CurrentThread.ApartmentState -ne 'STA') {
    $argsList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-STA', '-WindowStyle', 'Hidden', '-File', "`"$PSCommandPath`"")
    Start-Process -FilePath 'powershell.exe' -ArgumentList $argsList -WindowStyle Hidden
    exit
}

Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase, System.Windows.Forms, System.Drawing
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

# Single-instance guard + show signal
$createdNew = $false
$mutex = New-Object System.Threading.Mutex($true, 'Local\NadineFloatingPromptMutex', [ref]$createdNew)
$showEvent = New-Object System.Threading.EventWaitHandle($false, [System.Threading.EventResetMode]::AutoReset, 'Local\NadineFloatingPromptShowEvent')

if (-not $createdNew) {
    $showEvent.Set() | Out-Null
    exit
}

# Win32 Hotkey + Foreground helper (native C# WndProc to avoid PS scriptblock delegate issues)
Add-Type -ReferencedAssemblies @('PresentationCore', 'WindowsBase') -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
using System.Windows.Interop;

public static class NadineNative {
    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hWnd);
}

public class NadineHotkeyBridge {
    private HwndSource _source;
    private int _id;
    public volatile bool HotkeyTriggered = false;

    public bool Register(IntPtr hwnd, int id, uint modifiers, uint vk) {
        _id = id;
        _source = HwndSource.FromHwnd(hwnd);
        if (_source != null) {
            _source.AddHook(WndProc);
        }
        return NadineNative.RegisterHotKey(hwnd, id, modifiers, vk);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) {
        if (msg == 0x0312 && wParam.ToInt32() == _id) {
            handled = true;
            HotkeyTriggered = true;
        }
        return IntPtr.Zero;
    }

    public void Unregister(IntPtr hwnd) {
        try {
            if (_source != null) _source.RemoveHook(WndProc);
        } catch {}
        NadineNative.UnregisterHotKey(hwnd, _id);
    }
}
"@

# Config management
$AppDir = Join-Path $env:LOCALAPPDATA 'NadinePrompt'
if (-not (Test-Path $AppDir)) {
    New-Item -ItemType Directory -Path $AppDir -Force | Out-Null
}
$ConfigPath = Join-Path $AppDir 'config.json'

function Load-Config {
    $default = [PSCustomObject]@{
        Backend     = 'gemini'
        ApiKey      = ''
        Model       = 'gemini-2.5-flash'
        AlwaysOnTop = $true
        Left        = -1.0
        Top         = -1.0
    }
    if (Test-Path $ConfigPath) {
        try {
            $raw = Get-Content -Path $ConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($raw.Backend) { $default.Backend = [string]$raw.Backend }
            if ($null -ne $raw.ApiKey) { $default.ApiKey = [string]$raw.ApiKey }
            if ($raw.Model) { $default.Model = [string]$raw.Model }
            if ($null -ne $raw.AlwaysOnTop) { $default.AlwaysOnTop = [bool]$raw.AlwaysOnTop }
            if ($null -ne $raw.Left) { $default.Left = [double]$raw.Left }
            if ($null -ne $raw.Top) { $default.Top = [double]$raw.Top }
        } catch {}
    }
    return $default
}

function Save-Config($cfg) {
    $json = $cfg | ConvertTo-Json -Depth 4
    [System.IO.File]::WriteAllText($ConfigPath, $json, [System.Text.Encoding]::UTF8)
}

$script:Config = Load-Config
$script:AttachedImageBase64 = $null
$script:ChatHistory = New-Object System.Collections.ArrayList
$script:ActiveRunspace = $null
$script:ActivePowerShell = $null
$script:ActiveAsync = $null
$script:IsBusy = $false

# Create sleek "N" icon dynamically
function New-NadineIcon {
    $bmp = New-Object System.Drawing.Bitmap 64, 64
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.Clear([System.Drawing.Color]::Transparent)

    $bgBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        (New-Object System.Drawing.Point 0, 0),
        (New-Object System.Drawing.Point 64, 64),
        [System.Drawing.Color]::FromArgb(255, 79, 70, 229),
        [System.Drawing.Color]::FromArgb(255, 16, 185, 129)
    )
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $r = 14
    $path.AddArc(2, 2, $r*2, $r*2, 180, 90)
    $path.AddArc(62 - $r*2, 2, $r*2, $r*2, 270, 90)
    $path.AddArc(62 - $r*2, 62 - $r*2, $r*2, $r*2, 0, 90)
    $path.AddArc(2, 62 - $r*2, $r*2, $r*2, 90, 90)
    $path.CloseFigure()
    $g.FillPath($bgBrush, $path)

    $font = New-Object System.Drawing.Font('Segoe UI', 30, [System.Drawing.FontStyle]::Bold, [System.Drawing.GraphicsUnit]::Pixel)
    $sf = New-Object System.Drawing.StringFormat
    $sf.Alignment = [System.Drawing.StringAlignment]::Center
    $sf.LineAlignment = [System.Drawing.StringAlignment]::Center
    $g.DrawString('N', $font, [System.Drawing.Brushes]::White, (New-Object System.Drawing.RectangleF 0, 2, 64, 62), $sf)

    $hIcon = $bmp.GetHicon()
    $icon = [System.Drawing.Icon]::FromHandle($hIcon)
    $g.Dispose()
    return $icon
}

$script:TrayIconImg = New-NadineIcon

# XAML UI
[xml]$xaml = @"
<Window xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
        Title="Nadine Prompt"
        Width="620"
        SizeToContent="Height"
        WindowStyle="None"
        AllowsTransparency="True"
        Background="Transparent"
        Topmost="True"
        ResizeMode="NoResize"
        ShowInTaskbar="True">
    <Window.Resources>
        <Style x:Key="IconBtn" TargetType="Button">
            <Setter Property="Background" Value="#252936"/>
            <Setter Property="Foreground" Value="#CBD5E1"/>
            <Setter Property="BorderThickness" Value="0"/>
            <Setter Property="Padding" Value="8,5"/>
            <Setter Property="FontSize" Value="12"/>
            <Setter Property="Cursor" Value="Hand"/>
            <Setter Property="Template">
                <Setter.Value>
                    <ControlTemplate TargetType="Button">
                        <Border x:Name="bd" Background="{TemplateBinding Background}" CornerRadius="8" Padding="{TemplateBinding Padding}">
                            <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center"/>
                        </Border>
                        <ControlTemplate.Triggers>
                            <Trigger Property="IsMouseOver" Value="True">
                                <Setter TargetName="bd" Property="Background" Value="#33394B"/>
                                <Setter Property="Foreground" Value="#FFFFFF"/>
                            </Trigger>
                            <Trigger Property="IsEnabled" Value="False">
                                <Setter TargetName="bd" Property="Opacity" Value="0.45"/>
                            </Trigger>
                        </ControlTemplate.Triggers>
                    </ControlTemplate>
                </Setter.Value>
            </Setter>
        </Style>

        <Style x:Key="PrimaryBtn" TargetType="Button" BasedOn="{StaticResource IconBtn}">
            <Setter Property="Background" Value="#4F46E5"/>
            <Setter Property="Foreground" Value="#FFFFFF"/>
            <Setter Property="FontWeight" Value="SemiBold"/>
            <Setter Property="Template">
                <Setter.Value>
                    <ControlTemplate TargetType="Button">
                        <Border x:Name="bd" Background="{TemplateBinding Background}" CornerRadius="8" Padding="{TemplateBinding Padding}">
                            <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center"/>
                        </Border>
                        <ControlTemplate.Triggers>
                            <Trigger Property="IsMouseOver" Value="True">
                                <Setter TargetName="bd" Property="Background" Value="#6366F1"/>
                            </Trigger>
                            <Trigger Property="IsEnabled" Value="False">
                                <Setter TargetName="bd" Property="Opacity" Value="0.45"/>
                            </Trigger>
                        </ControlTemplate.Triggers>
                    </ControlTemplate>
                </Setter.Value>
            </Setter>
        </Style>
    </Window.Resources>

    <Border Margin="10" Background="#161821" BorderBrush="#2E3446" BorderThickness="1" CornerRadius="14">
        <Border.Effect>
            <DropShadowEffect BlurRadius="18" ShadowDepth="3" Opacity="0.55" Color="#000000"/>
        </Border.Effect>

        <StackPanel Margin="10">
            <!-- Compact Prompt Bar -->
            <Grid>
                <Grid.ColumnDefinitions>
                    <ColumnDefinition Width="Auto"/>
                    <ColumnDefinition Width="*"/>
                    <ColumnDefinition Width="Auto"/>
                </Grid.ColumnDefinitions>

                <!-- Drag Handle + Nadine Badge -->
                <Border x:Name="DragHandle" Grid.Column="0" Background="#202432" CornerRadius="9" Padding="8,5" Margin="0,0,8,0" Cursor="SizeAll" VerticalAlignment="Center" ToolTip="Geser jendela Nadine">
                    <StackPanel Orientation="Horizontal" VerticalAlignment="Center">
                        <Ellipse Width="8" Height="8" Fill="#10B981" Margin="0,0,6,0"/>
                        <TextBlock Text="Nadine" Foreground="#E2E8F0" FontWeight="SemiBold" FontSize="12.5" FontFamily="Segoe UI"/>
                    </StackPanel>
                </Border>

                <!-- Prompt Input -->
                <Grid Grid.Column="1" Margin="0,0,8,0" VerticalAlignment="Center">
                    <TextBlock x:Name="PromptPlaceholder"
                               Text="Tanya Nadine (error SAP, T-Code, dll)... Enter kirim, Ctrl+V gambar"
                               Foreground="#64748B"
                               FontSize="13"
                               FontFamily="Segoe UI"
                               VerticalAlignment="Center"
                               Margin="4,0,0,0"
                               IsHitTestVisible="False"/>
                    <TextBox x:Name="PromptBox"
                             Background="Transparent"
                             Foreground="#F8FAFC"
                             CaretBrush="#818CF8"
                             BorderThickness="0"
                             FontSize="13"
                             FontFamily="Segoe UI"
                             AcceptsReturn="False"
                             TextWrapping="Wrap"
                             MaxHeight="100"
                             VerticalScrollBarVisibility="Auto"
                             VerticalContentAlignment="Center"
                             Padding="2,4"/>
                </Grid>

                <!-- Action Buttons -->
                <StackPanel Grid.Column="2" Orientation="Horizontal" VerticalAlignment="Center">
                    <Button x:Name="BtnAttach" Style="{StaticResource IconBtn}" Content="📷" Margin="0,0,4,0" ToolTip="Tempel screenshot dari Clipboard (Ctrl+V)"/>
                    <Button x:Name="BtnSend" Style="{StaticResource PrimaryBtn}" Content="Kirim" Padding="12,5" Margin="0,0,4,0" ToolTip="Kirim (Enter)"/>
                    <Button x:Name="BtnSettings" Style="{StaticResource IconBtn}" Content="⚙" Margin="0,0,4,0" ToolTip="Pengaturan"/>
                    <Button x:Name="BtnHide" Style="{StaticResource IconBtn}" Content="—" Margin="0,0,4,0" ToolTip="Sembunyikan ke Tray (Ctrl+Alt+N untuk buka lagi)"/>
                    <Button x:Name="BtnClose" Style="{StaticResource IconBtn}" Content="✕" ToolTip="Keluar"/>
                </StackPanel>
            </Grid>

            <!-- Screenshot Attachment Pill -->
            <Border x:Name="AttachmentBar" Visibility="Collapsed" Background="#1E293B" BorderBrush="#334155" BorderThickness="1" CornerRadius="8" Padding="8,4" Margin="0,8,0,0">
                <DockPanel>
                    <TextBlock Text="📷 Screenshot terlampir (siap dikirim ke Nadine)" Foreground="#93C5FD" FontSize="11.5" VerticalAlignment="Center"/>
                    <Button x:Name="BtnRemoveImg" DockPanel.Dock="Right" HorizontalAlignment="Right" Style="{StaticResource IconBtn}" Content="Hapus" Padding="6,2" FontSize="11"/>
                </DockPanel>
            </Border>

            <!-- Settings Panel -->
            <Border x:Name="SettingsPanel" Visibility="Collapsed" Background="#1D202C" BorderBrush="#2E3446" BorderThickness="1" CornerRadius="10" Padding="10" Margin="0,8,0,0">
                <StackPanel>
                    <TextBlock Text="Pengaturan Nadine Prompt" Foreground="#F1F5F9" FontWeight="SemiBold" FontSize="12.5" Margin="0,0,0,8"/>
                    <Grid Margin="0,0,0,6">
                        <Grid.ColumnDefinitions>
                            <ColumnDefinition Width="120"/>
                            <ColumnDefinition Width="*"/>
                        </Grid.ColumnDefinitions>
                        <TextBlock Text="Koneksi" Foreground="#94A3B8" FontSize="12" VerticalAlignment="Center"/>
                        <ComboBox x:Name="CmbBackend" Grid.Column="1" FontSize="12" Padding="6,4">
                            <ComboBoxItem Content="Gemini API (Cepat + Support Screenshot)" Tag="gemini"/>
                            <ComboBoxItem Content="Antigravity CLI (agy)" Tag="agy"/>
                        </ComboBox>
                    </Grid>
                    <Grid x:Name="RowApiKey" Margin="0,0,0,6">
                        <Grid.ColumnDefinitions>
                            <ColumnDefinition Width="120"/>
                            <ColumnDefinition Width="*"/>
                        </Grid.ColumnDefinitions>
                        <TextBlock Text="Gemini API Key" Foreground="#94A3B8" FontSize="12" VerticalAlignment="Center"/>
                        <PasswordBox x:Name="TxtApiKey" Grid.Column="1" Background="#11131B" Foreground="#F8FAFC" BorderBrush="#334155" Padding="6,4" FontSize="12"/>
                    </Grid>
                    <Grid x:Name="RowModel" Margin="0,0,0,6">
                        <Grid.ColumnDefinitions>
                            <ColumnDefinition Width="120"/>
                            <ColumnDefinition Width="*"/>
                        </Grid.ColumnDefinitions>
                        <TextBlock Text="Model Gemini" Foreground="#94A3B8" FontSize="12" VerticalAlignment="Center"/>
                        <TextBox x:Name="TxtModel" Grid.Column="1" Background="#11131B" Foreground="#F8FAFC" BorderBrush="#334155" Padding="6,4" FontSize="12"/>
                    </Grid>
                    <DockPanel Margin="0,4,0,0">
                        <CheckBox x:Name="ChkTopmost" Content="Selalu di atas aplikasi lain (Always on Top)" Foreground="#CBD5E1" FontSize="12" VerticalAlignment="Center"/>
                        <Button x:Name="BtnSaveSettings" DockPanel.Dock="Right" HorizontalAlignment="Right" Style="{StaticResource PrimaryBtn}" Content="Simpan" Padding="12,5"/>
                    </DockPanel>
                </StackPanel>
            </Border>

            <!-- Expandable Response Drawer -->
            <Border x:Name="ResponseDrawer" Visibility="Collapsed" Background="#1D202C" BorderBrush="#2E3446" BorderThickness="1" CornerRadius="10" Padding="10" Margin="0,8,0,0">
                <StackPanel>
                    <DockPanel Margin="0,0,0,6">
                        <TextBlock x:Name="TxtStatus" Text="Nadine" Foreground="#94A3B8" FontSize="11.5" VerticalAlignment="Center"/>
                        <StackPanel DockPanel.Dock="Right" Orientation="Horizontal" HorizontalAlignment="Right">
                            <Button x:Name="BtnCopy" Style="{StaticResource IconBtn}" Content="Copy" Padding="7,3" FontSize="11" Margin="0,0,4,0"/>
                            <Button x:Name="BtnReset" Style="{StaticResource IconBtn}" Content="Reset Chat" Padding="7,3" FontSize="11" Margin="0,0,4,0"/>
                            <Button x:Name="BtnCollapse" Style="{StaticResource IconBtn}" Content="Tutup" Padding="7,3" FontSize="11"/>
                        </StackPanel>
                    </DockPanel>
                    <TextBox x:Name="ResponseBox"
                             Background="#11131B"
                             Foreground="#E2E8F0"
                             BorderBrush="#293042"
                             BorderThickness="1"
                             Padding="8"
                             FontSize="12.5"
                             FontFamily="Segoe UI"
                             IsReadOnly="True"
                             TextWrapping="Wrap"
                             MaxHeight="300"
                             VerticalScrollBarVisibility="Auto"/>
                </StackPanel>
            </Border>
        </StackPanel>
    </Border>
</Window>
"@

$reader = New-Object System.Xml.XmlNodeReader $xaml
$Window = [Windows.Markup.XamlReader]::Load($reader)

# Controls
$DragHandle        = $Window.FindName('DragHandle')
$PromptPlaceholder = $Window.FindName('PromptPlaceholder')
$PromptBox         = $Window.FindName('PromptBox')
$BtnAttach         = $Window.FindName('BtnAttach')
$BtnSend           = $Window.FindName('BtnSend')
$BtnSettings       = $Window.FindName('BtnSettings')
$BtnHide           = $Window.FindName('BtnHide')
$BtnClose          = $Window.FindName('BtnClose')
$AttachmentBar     = $Window.FindName('AttachmentBar')
$BtnRemoveImg      = $Window.FindName('BtnRemoveImg')
$SettingsPanel     = $Window.FindName('SettingsPanel')
$CmbBackend        = $Window.FindName('CmbBackend')
$RowApiKey         = $Window.FindName('RowApiKey')
$RowModel          = $Window.FindName('RowModel')
$TxtApiKey         = $Window.FindName('TxtApiKey')
$TxtModel          = $Window.FindName('TxtModel')
$ChkTopmost        = $Window.FindName('ChkTopmost')
$BtnSaveSettings   = $Window.FindName('BtnSaveSettings')
$ResponseDrawer    = $Window.FindName('ResponseDrawer')
$TxtStatus         = $Window.FindName('TxtStatus')
$BtnCopy           = $Window.FindName('BtnCopy')
$BtnReset          = $Window.FindName('BtnReset')
$BtnCollapse       = $Window.FindName('BtnCollapse')
$ResponseBox       = $Window.FindName('ResponseBox')

$Window.Icon = [System.Windows.Interop.Imaging]::CreateBitmapSourceFromHIcon(
    $script:TrayIconImg.Handle,
    [System.Windows.Int32Rect]::Empty,
    [System.Windows.Media.Imaging.BitmapSizeOptions]::FromEmptyOptions()
)

# Position window (remember last position or top-center)
$workArea = [System.Windows.SystemParameters]::WorkArea
if ($script:Config.Left -ge 0 -and $script:Config.Top -ge 0 -and
    $script:Config.Left -lt ($workArea.Right - 100) -and $script:Config.Top -lt ($workArea.Bottom - 50)) {
    $Window.Left = $script:Config.Left
    $Window.Top  = $script:Config.Top
} else {
    $Window.Left = ($workArea.Width - 620) / 2 + $workArea.Left
    $Window.Top  = $workArea.Top + 40
}
$Window.Topmost = [bool]$script:Config.AlwaysOnTop

# Helper functions
function Sync-SettingsUI {
    $idx = if ($script:Config.Backend -eq 'agy') { 1 } else { 0 }
    $CmbBackend.SelectedIndex = $idx
    $TxtApiKey.Password = $script:Config.ApiKey
    $TxtModel.Text = $script:Config.Model
    $ChkTopmost.IsChecked = [bool]$script:Config.AlwaysOnTop
    $isGemini = ($idx -eq 0)
    $RowApiKey.Visibility = if ($isGemini) { 'Visible' } else { 'Collapsed' }
    $RowModel.Visibility  = if ($isGemini) { 'Visible' } else { 'Collapsed' }
}
Sync-SettingsUI

function Show-AndFocusWindow {
    if ($Window.Visibility -ne 'Visible') {
        $Window.Show()
    }
    if ($Window.WindowState -eq 'Minimized') {
        $Window.WindowState = 'Normal'
    }
    $Window.Topmost = $false
    $Window.Topmost = [bool]$script:Config.AlwaysOnTop
    $Window.Activate() | Out-Null
    $hwnd = (New-Object System.Windows.Interop.WindowInteropHelper $Window).Handle
    if ($hwnd -ne [IntPtr]::Zero) {
        [NadineNative]::SetForegroundWindow($hwnd) | Out-Null
    }
    $PromptBox.Focus() | Out-Null
}

function Set-AttachedScreenshotFromClipboard {
    try {
        if ([System.Windows.Forms.Clipboard]::ContainsImage()) {
            $img = [System.Windows.Forms.Clipboard]::GetImage()
            if ($null -ne $img) {
                $ms = New-Object System.IO.MemoryStream
                $img.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
                $script:AttachedImageBase64 = [Convert]::ToBase64String($ms.ToArray())
                $ms.Dispose()
                $img.Dispose()
                $AttachmentBar.Visibility = 'Visible'
                return $true
            }
        }
    } catch {}
    return $false
}

function Clear-AttachedScreenshot {
    $script:AttachedImageBase64 = $null
    $AttachmentBar.Visibility = 'Collapsed'
}

function Set-BusyState([bool]$busy, [string]$statusText) {
    $script:IsBusy = $busy
    $BtnSend.IsEnabled = -not $busy
    $PromptBox.IsReadOnly = $busy
    if ($statusText) {
        $TxtStatus.Text = $statusText
    }
}

# Submit prompt asynchronously
function Submit-Prompt {
    if ($script:IsBusy) { return }
    $userText = $PromptBox.Text.Trim()
    if ([string]::IsNullOrWhiteSpace($userText) -and -not $script:AttachedImageBase64) { return }
    if ([string]::IsNullOrWhiteSpace($userText) -and $script:AttachedImageBase64) {
        $userText = 'Tolong jelaskan error pada screenshot SAP ini dan langkah penanganannya.'
    }

    $backend = $script:Config.Backend
    if ($backend -eq 'gemini' -and [string]::IsNullOrWhiteSpace($script:Config.ApiKey)) {
        $ResponseDrawer.Visibility = 'Visible'
        $TxtStatus.Text = 'Nadine • Perlu Setup'
        $ResponseBox.Text = "Halo! Aku Nadine. Supaya field prompt ini bisa langsung menjawab pertanyaanmu tanpa membuka Antigravity:`r`n`r`n1. Klik ikon ⚙ (Pengaturan) di atas.`r`n2. Masukkan Gemini API Key kamu (bisa dibuat di Google AI Studio), lalu klik Simpan.`r`n`r`nAtau jika kamu sudah install Antigravity CLI (agy), ubah pilihan Koneksi ke 'Antigravity CLI (agy)'."
        $SettingsPanel.Visibility = 'Visible'
        return
    }

    $imgB64 = $script:AttachedImageBase64
    $PromptBox.Text = ''
    Clear-AttachedScreenshot
    $SettingsPanel.Visibility = 'Collapsed'
    $ResponseDrawer.Visibility = 'Visible'
    $ResponseBox.Text = ''
    Set-BusyState $true 'Nadine sedang berpikir...'

    # Build user parts for history
    $parts = New-Object System.Collections.ArrayList
    $parts.Add(@{ text = $userText }) | Out-Null
    if ($imgB64) {
        $parts.Add(@{
            inlineData = @{
                mimeType = 'image/png'
                data     = $imgB64
            }
        }) | Out-Null
    }
    $script:ChatHistory.Add(@{ role = 'user'; parts = @($parts) }) | Out-Null

    # Snapshot history & config for background thread
    $historySnapshot = @($script:ChatHistory | ForEach-Object { $_ })
    $apiKeySnapshot  = $script:Config.ApiKey
    $modelSnapshot   = if ($script:Config.Model) { $script:Config.Model } else { 'gemini-2.5-flash' }
    $backendSnapshot = $backend
    $promptSnapshot  = $userText

    $rs = [runspacefactory]::CreateRunspace()
    $rs.Open()
    $ps = [powershell]::Create()
    $ps.Runspace = $rs

    [void]$ps.AddScript({
        param($backend, $apiKey, $model, $history, $promptText)
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

        $systemText = @"
Namamu adalah Nadine. Kamu adalah asisten AI yang ramah, ringkas, dan praktis.
Saat membantu pengguna dengan error SAP (SAP GUI, T-Code, pesan error ABAP/MM/SD/FI/Basis, atau screenshot error), berikan:
1. Arti singkat penyebab error-nya.
2. Langkah pengecekan/solusi praktis (sertakan T-Code yang relevan jika ada).
Jawab dalam bahasa Indonesia yang jelas dan langsung ke inti masalah.
"@

        if ($backend -eq 'agy') {
            $agyCmd = Get-Command 'agy' -ErrorAction SilentlyContinue
            if (-not $agyCmd) {
                return @{
                    ok = $false
                    text = "Antigravity CLI ('agy') belum terpasang atau belum ada di PATH Windows.`r`nKamu bisa install lewat PowerShell: irm https://antigravity.google/cli/install.ps1 | iex`r`nAtau ubah koneksi di ⚙ ke Gemini API."
                }
            }
            $fullPrompt = "Namamu Nadine. Jawab singkat dan praktis dalam bahasa Indonesia.`nPertanyaan user: $promptText"
            $psi = New-Object System.Diagnostics.ProcessStartInfo
            $escaped = $fullPrompt.Replace('"', '\"')
            if ($agyCmd.Source -like '*.ps1') {
                $psi.FileName = 'powershell.exe'
                $psi.Arguments = "-NoProfile -ExecutionPolicy Bypass -File `"$($agyCmd.Source)`" -p `"$escaped`" --output-format text"
            } else {
                $psi.FileName = $agyCmd.Source
                $psi.Arguments = "-p `"$escaped`" --output-format text"
            }
            $psi.RedirectStandardOutput = $true
            $psi.RedirectStandardError = $true
            $psi.StandardOutputEncoding = [System.Text.Encoding]::UTF8
            $psi.StandardErrorEncoding  = [System.Text.Encoding]::UTF8
            $psi.UseShellExecute = $false
            $psi.CreateNoWindow = $true

            $proc = [System.Diagnostics.Process]::Start($psi)
            $stdout = $proc.StandardOutput.ReadToEnd()
            $stderr = $proc.StandardError.ReadToEnd()
            $proc.WaitForExit()
            if ($proc.ExitCode -eq 0 -and -not [string]::IsNullOrWhiteSpace($stdout)) {
                return @{ ok = $true; text = $stdout.Trim() }
            }
            $errMsg = if ($stderr) { $stderr.Trim() } else { "Exit code $($proc.ExitCode)" }
            return @{ ok = $false; text = "Gagal menjalankan agy CLI: $errMsg" }
        }

        # Gemini API
        $uri = "https://generativelanguage.googleapis.com/v1beta/models/${model}:generateContent?key=${apiKey}"
        $payload = @{
            systemInstruction = @{
                parts = @(@{ text = $systemText })
            }
            contents = $history
        }
        $json = $payload | ConvertTo-Json -Depth 10 -Compress
        $bytes = [System.Text.Encoding]::UTF8.GetBytes($json)

        try {
            $req = [System.Net.HttpWebRequest]::Create($uri)
            $req.Method = 'POST'
            $req.ContentType = 'application/json; charset=utf-8'
            $req.ContentLength = $bytes.Length
            $req.Timeout = 60000
            $reqStream = $req.GetRequestStream()
            $reqStream.Write($bytes, 0, $bytes.Length)
            $reqStream.Close()

            $resp = $req.GetResponse()
            $sr = New-Object System.IO.StreamReader($resp.GetResponseStream(), [System.Text.Encoding]::UTF8)
            $respText = $sr.ReadToEnd()
            $sr.Close()
            $resp.Close()

            $parsed = $respText | ConvertFrom-Json
            $replyParts = @()
            if ($parsed.candidates -and $parsed.candidates.Count -gt 0) {
                foreach ($p in $parsed.candidates[0].content.parts) {
                    if ($p.text) { $replyParts += $p.text }
                }
            }
            $reply = ($replyParts -join "`r`n").Trim()
            if ([string]::IsNullOrWhiteSpace($reply)) {
                return @{ ok = $false; text = 'Tidak ada teks respons dari Gemini API.' }
            }
            return @{ ok = $true; text = $reply }
        } catch [System.Net.WebException] {
            $errBody = $_.Exception.Message
            if ($_.Exception.Response) {
                try {
                    $sr = New-Object System.IO.StreamReader($_.Exception.Response.GetResponseStream(), [System.Text.Encoding]::UTF8)
                    $rawErr = $sr.ReadToEnd()
                    $sr.Close()
                    $errJson = $rawErr | ConvertFrom-Json
                    if ($errJson.error.message) { $errBody = $errJson.error.message }
                } catch {}
            }
            return @{ ok = $false; text = "Error Gemini API: $errBody" }
        } catch {
            return @{ ok = $false; text = "Terjadi kesalahan: $($_.Exception.Message)" }
        }
    }).AddArgument($backendSnapshot).AddArgument($apiKeySnapshot).AddArgument($modelSnapshot).AddArgument($historySnapshot).AddArgument($promptSnapshot) | Out-Null

    $script:ActiveRunspace = $rs
    $script:ActivePowerShell = $ps
    $script:ActiveAsync = $ps.BeginInvoke()
}

# Event handlers
$DragHandle.Add_MouseLeftButtonDown({
    $Window.DragMove()
    $script:Config.Left = $Window.Left
    $script:Config.Top  = $Window.Top
    Save-Config $script:Config
})

$PromptBox.Add_TextChanged({
    $PromptPlaceholder.Visibility = if ([string]::IsNullOrEmpty($PromptBox.Text)) { 'Visible' } else { 'Collapsed' }
})

$PromptBox.Add_PreviewKeyDown({
    param($sender, $e)
    if ($e.Key -eq 'Return' -or $e.Key -eq 'Enter') {
        $mods = [System.Windows.Input.Keyboard]::Modifiers
        if ($mods -band [System.Windows.Input.ModifierKeys]::Shift) {
            $idx = $PromptBox.CaretIndex
            $PromptBox.Text = $PromptBox.Text.Insert($idx, "`r`n")
            $PromptBox.CaretIndex = $idx + 2
            $e.Handled = $true
        } else {
            $e.Handled = $true
            Submit-Prompt
        }
    } elseif ($e.Key -eq 'V' -and ([System.Windows.Input.Keyboard]::Modifiers -band [System.Windows.Input.ModifierKeys]::Control)) {
        if (Set-AttachedScreenshotFromClipboard) {
            $e.Handled = $true
        }
    } elseif ($e.Key -eq 'Escape') {
        $Window.Hide()
        $e.Handled = $true
    }
})

$BtnAttach.Add_Click({
    if (-not (Set-AttachedScreenshotFromClipboard)) {
        $ResponseDrawer.Visibility = 'Visible'
        $TxtStatus.Text = 'Nadine • Info'
        $ResponseBox.Text = 'Clipboard belum berisi gambar. Ambil screenshot error SAP dulu (misal tekan Win+Shift+S), lalu klik ikon 📷 atau tekan Ctrl+V di kotak prompt.'
    }
    $PromptBox.Focus() | Out-Null
})

$BtnRemoveImg.Add_Click({ Clear-AttachedScreenshot })
$BtnSend.Add_Click({ Submit-Prompt })

$BtnSettings.Add_Click({
    if ($SettingsPanel.Visibility -eq 'Visible') {
        $SettingsPanel.Visibility = 'Collapsed'
    } else {
        Sync-SettingsUI
        $SettingsPanel.Visibility = 'Visible'
    }
})

$CmbBackend.Add_SelectionChanged({
    $isGemini = ($CmbBackend.SelectedIndex -eq 0)
    $RowApiKey.Visibility = if ($isGemini) { 'Visible' } else { 'Collapsed' }
    $RowModel.Visibility  = if ($isGemini) { 'Visible' } else { 'Collapsed' }
})

$BtnSaveSettings.Add_Click({
    $script:Config.Backend     = if ($CmbBackend.SelectedIndex -eq 1) { 'agy' } else { 'gemini' }
    $script:Config.ApiKey      = $TxtApiKey.Password.Trim()
    $script:Config.Model       = if ([string]::IsNullOrWhiteSpace($TxtModel.Text)) { 'gemini-2.5-flash' } else { $TxtModel.Text.Trim() }
    $script:Config.AlwaysOnTop = [bool]$ChkTopmost.IsChecked
    $Window.Topmost = $script:Config.AlwaysOnTop
    Save-Config $script:Config
    $SettingsPanel.Visibility = 'Collapsed'
    $PromptBox.Focus() | Out-Null
})

$BtnCopy.Add_Click({
    if (-not [string]::IsNullOrEmpty($ResponseBox.Text)) {
        [System.Windows.Forms.Clipboard]::SetText($ResponseBox.Text)
        $TxtStatus.Text = 'Tersalin ke Clipboard ✓'
    }
})

$BtnReset.Add_Click({
    $script:ChatHistory.Clear()
    $ResponseBox.Text = ''
    $ResponseDrawer.Visibility = 'Collapsed'
    Clear-AttachedScreenshot
    $PromptBox.Focus() | Out-Null
})

$BtnCollapse.Add_Click({
    $ResponseDrawer.Visibility = 'Collapsed'
    $PromptBox.Focus() | Out-Null
})

$BtnHide.Add_Click({ $Window.Hide() })
$BtnClose.Add_Click({ $Window.Close() })

# System Tray setup
$notifyIcon = New-Object System.Windows.Forms.NotifyIcon
$notifyIcon.Icon = $script:TrayIconImg
$notifyIcon.Text = 'Nadine Prompt (Ctrl+Alt+N)'
$notifyIcon.Visible = $true

$trayMenu = New-Object System.Windows.Forms.ContextMenuStrip
$miShow = $trayMenu.Items.Add('Tampilkan Prompt (Ctrl+Alt+N)')
$miShow.Add_Click({ Show-AndFocusWindow })
$miExit = $trayMenu.Items.Add('Keluar')
$miExit.Add_Click({ $Window.Close() })
$notifyIcon.ContextMenuStrip = $trayMenu
$notifyIcon.Add_MouseClick({
    param($s, $e)
    if ($e.Button -eq [System.Windows.Forms.MouseButtons]::Left) {
        if ($Window.Visibility -eq 'Visible') {
            $Window.Hide()
        } else {
            Show-AndFocusWindow
        }
    }
})

# Poll timer for async API calls & external show signals
$timer = New-Object System.Windows.Threading.DispatcherTimer
$timer.Interval = [TimeSpan]::FromMilliseconds(120)
$timer.Add_Tick({
    if ($showEvent.WaitOne(0)) {
        Show-AndFocusWindow
    }
    if ($script:HotkeyBridge -and $script:HotkeyBridge.HotkeyTriggered) {
        $script:HotkeyBridge.HotkeyTriggered = $false
        if ($Window.Visibility -eq 'Visible' -and $Window.IsActive) {
            $Window.Hide()
        } else {
            Show-AndFocusWindow
        }
    }

    if ($script:IsBusy -and $script:ActiveAsync -and $script:ActiveAsync.IsCompleted) {
        try {
            $res = $script:ActivePowerShell.EndInvoke($script:ActiveAsync)
            $out = if ($res -and $res.Count -gt 0) { $res[$res.Count - 1] } else { $null }
            if ($out -and $out.ok) {
                $ResponseBox.Text = $out.text
                $TxtStatus.Text = if ($script:Config.Backend -eq 'agy') { 'Nadine • agy CLI' } else { "Nadine • $($script:Config.Model)" }
                if ($script:Config.Backend -eq 'gemini') {
                    $script:ChatHistory.Add(@{ role = 'model'; parts = @(@{ text = $out.text }) }) | Out-Null
                }
            } elseif ($out) {
                $ResponseBox.Text = $out.text
                $TxtStatus.Text = 'Nadine • Perhatian'
                if ($script:ChatHistory.Count -gt 0) {
                    $script:ChatHistory.RemoveAt($script:ChatHistory.Count - 1)
                }
            }
        } catch {
            $ResponseBox.Text = "Error internal: $($_.Exception.Message)"
            $TxtStatus.Text = 'Nadine • Error'
        } finally {
            try { $script:ActivePowerShell.Dispose() } catch {}
            try { $script:ActiveRunspace.Close(); $script:ActiveRunspace.Dispose() } catch {}
            $script:ActivePowerShell = $null
            $script:ActiveRunspace = $null
            $script:ActiveAsync = $null
            Set-BusyState $false $null
            $PromptBox.Focus() | Out-Null
        }
    }
})
$timer.Start()

# Register Global Hotkey Ctrl+Alt+N (MOD_ALT=1, MOD_CONTROL=2, VK_N=0x4E)
$script:HotkeyId = 9001
$script:HotkeyBridge = New-Object NadineHotkeyBridge
$Window.Add_SourceInitialized({
    $hwnd = (New-Object System.Windows.Interop.WindowInteropHelper $Window).Handle
    $script:HotkeyBridge.Register($hwnd, $script:HotkeyId, 3, 0x4E) | Out-Null
})

$Window.Add_Closing({
    $timer.Stop()
    try {
        $hwnd = (New-Object System.Windows.Interop.WindowInteropHelper $Window).Handle
        if ($hwnd -ne [IntPtr]::Zero -and $script:HotkeyBridge) {
            $script:HotkeyBridge.Unregister($hwnd)
        }
    } catch {}
    $notifyIcon.Visible = $false
    $notifyIcon.Dispose()
    try { $mutex.ReleaseMutex() } catch {}
    $mutex.Dispose()
    $showEvent.Dispose()
})

# Start visible and focused
$Window.Add_Loaded({
    $PromptBox.Focus() | Out-Null
})
$app = New-Object System.Windows.Application
$app.Run($Window) | Out-Null
