using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml;
using WinForms = System.Windows.Forms;

namespace NadinePromptApp
{
    public static class NativeMethods
    {
        public const int WM_HOTKEY = 0x0312;
        public const int WM_NADINE_SHOW = 0x8001;

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr FindWindow(string lpClassName, string lpWindowName);

        [DllImport("user32.dll")]
        public static extern bool PostMessage(IntPtr hWnd, int Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(IntPtr hWnd);
    }

    public class AppConfig
    {
        public string Backend = "gemini";
        public string ApiKey = "";
        public string Model = "gemini-2.5-flash";
        public bool AlwaysOnTop = true;
        public double Left = -1.0;
        public double Top = -1.0;
    }

    public class Program
    {
        private const int HotkeyId = 9001;
        private static readonly string AppDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NadinePrompt"
        );
        private static readonly string ConfigPath = Path.Combine(AppDir, "config.json");
        private static readonly string LogPath = Path.Combine(AppDir, "app.log");
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };

        private static void Log(string msg)
        {
            try
            {
                if (!Directory.Exists(AppDir)) Directory.CreateDirectory(AppDir);
                File.AppendAllText(LogPath, DateTime.Now.ToString("HH:mm:ss.fff") + " " + msg + Environment.NewLine, Encoding.UTF8);
            }
            catch { }
        }

        private static Mutex _mutex;
        private static EventWaitHandle _showEvent;
        private static AppConfig _config;
        private static string _attachedImageBase64;
        private static readonly List<Dictionary<string, object>> _chatHistory = new List<Dictionary<string, object>>();
        private static bool _isBusy;

        private static Window _window;
        private static Border _dragHandle;
        private static TextBlock _promptPlaceholder;
        private static TextBox _promptBox;
        private static Button _btnAttach;
        private static Button _btnSend;
        private static Button _btnSettings;
        private static Button _btnHide;
        private static Button _btnClose;
        private static Border _attachmentBar;
        private static Button _btnRemoveImg;
        private static Border _settingsPanel;
        private static ComboBox _cmbBackend;
        private static Grid _rowApiKey;
        private static Grid _rowModel;
        private static PasswordBox _txtApiKey;
        private static TextBox _txtModel;
        private static CheckBox _chkTopmost;
        private static Button _btnSaveSettings;
        private static Border _responseDrawer;
        private static TextBlock _txtStatus;
        private static Button _btnCopy;
        private static Button _btnReset;
        private static Button _btnCollapse;
        private static TextBox _responseBox;

        private static WinForms.NotifyIcon _notifyIcon;
        private static Icon _trayIcon;
        private static HwndSource _hwndSource;
        private static System.Windows.Threading.DispatcherTimer _pollTimer;

        [STAThread]
        public static void Main()
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;

            bool createdNew;
            _mutex = new Mutex(true, "Local\\NadinePromptExeMutex", out createdNew);
            _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\NadinePromptExeShow");

            if (!createdNew)
            {
                Log("Second instance launched; signaling existing instance.");
                IntPtr existingHwnd = NativeMethods.FindWindow(null, "Nadine Prompt");
                if (existingHwnd != IntPtr.Zero)
                {
                    NativeMethods.PostMessage(existingHwnd, NativeMethods.WM_NADINE_SHOW, IntPtr.Zero, IntPtr.Zero);
                }
                _showEvent.Set();

                // Wait briefly to confirm an existing NadinePrompt window is actually visible
                Thread.Sleep(450);
                bool visibleNow = false;
                int selfId = Process.GetCurrentProcess().Id;
                Process[] others = Process.GetProcessesByName("NadinePrompt");
                foreach (Process p in others)
                {
                    if (p.Id == selfId) continue;
                    try
                    {
                        if (p.MainWindowHandle != IntPtr.Zero && NativeMethods.IsWindowVisible(p.MainWindowHandle))
                        {
                            visibleNow = true;
                            break;
                        }
                    }
                    catch { }
                }

                if (visibleNow)
                {
                    Log("Existing instance visible; exiting second instance.");
                    return;
                }

                Log("Existing instance did not become visible; taking over.");
                foreach (Process p in others)
                {
                    if (p.Id == selfId) continue;
                    try { p.Kill(); p.WaitForExit(1000); } catch { }
                }
                try { _mutex.Dispose(); } catch { }
                _mutex = new Mutex(true, "Local\\NadinePromptExeMutex", out createdNew);
            }

            try
            {
                Log("Main starting.");
                _config = LoadConfig();
                _trayIcon = CreateNadineIcon();
                BuildWindow();
                SetupTrayIcon();

                Application app = new Application();
                app.ShutdownMode = ShutdownMode.OnMainWindowClose;
                app.Run(_window);
                Log("Application.Run returned.");
            }
            catch (Exception ex)
            {
                Log("Main exception: " + ex);
                MessageBox.Show("Gagal menjalankan Nadine Prompt:\n" + ex.Message, "Nadine Prompt", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                Cleanup();
            }
        }

        private static AppConfig LoadConfig()
        {
            AppConfig cfg = new AppConfig();
            try
            {
                if (!Directory.Exists(AppDir)) Directory.CreateDirectory(AppDir);
                if (File.Exists(ConfigPath))
                {
                    string raw = File.ReadAllText(ConfigPath, Encoding.UTF8);
                    AppConfig loaded = Json.Deserialize<AppConfig>(raw);
                    if (loaded != null)
                    {
                        if (!string.IsNullOrEmpty(loaded.Backend)) cfg.Backend = loaded.Backend;
                        if (loaded.ApiKey != null) cfg.ApiKey = loaded.ApiKey;
                        if (!string.IsNullOrEmpty(loaded.Model)) cfg.Model = loaded.Model;
                        cfg.AlwaysOnTop = loaded.AlwaysOnTop;
                        cfg.Left = loaded.Left;
                        cfg.Top = loaded.Top;
                    }
                }
            }
            catch { }
            return cfg;
        }

        private static void SaveConfig()
        {
            try
            {
                if (!Directory.Exists(AppDir)) Directory.CreateDirectory(AppDir);
                File.WriteAllText(ConfigPath, Json.Serialize(_config), Encoding.UTF8);
            }
            catch { }
        }

        private static Icon CreateNadineIcon()
        {
            Bitmap bmp = new Bitmap(64, 64);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(System.Drawing.Color.Transparent);
                using (System.Drawing.Drawing2D.LinearGradientBrush bgBrush = new System.Drawing.Drawing2D.LinearGradientBrush(
                    new System.Drawing.Point(0, 0),
                    new System.Drawing.Point(64, 64),
                    System.Drawing.Color.FromArgb(255, 79, 70, 229),
                    System.Drawing.Color.FromArgb(255, 16, 185, 129)))
                using (GraphicsPath path = new GraphicsPath())
                {
                    int r = 14;
                    path.AddArc(2, 2, r * 2, r * 2, 180, 90);
                    path.AddArc(62 - r * 2, 2, r * 2, r * 2, 270, 90);
                    path.AddArc(62 - r * 2, 62 - r * 2, r * 2, r * 2, 0, 90);
                    path.AddArc(2, 62 - r * 2, r * 2, r * 2, 90, 90);
                    path.CloseFigure();
                    g.FillPath(bgBrush, path);
                }
                using (Font font = new Font("Segoe UI", 32, System.Drawing.FontStyle.Bold, GraphicsUnit.Pixel))
                using (StringFormat sf = new StringFormat())
                {
                    sf.Alignment = StringAlignment.Center;
                    sf.LineAlignment = StringAlignment.Center;
                    g.DrawString("N", font, System.Drawing.Brushes.White, new RectangleF(0, 2, 64, 62), sf);
                }
            }
            IntPtr hIcon = bmp.GetHicon();
            return Icon.FromHandle(hIcon);
        }

        private static void BuildWindow()
        {
            string xaml = @"
<Window xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
        xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'
        Title='Nadine Prompt'
        Width='620'
        SizeToContent='Height'
        WindowStyle='None'
        AllowsTransparency='True'
        Background='Transparent'
        Topmost='True'
        ResizeMode='NoResize'
        ShowInTaskbar='True'>
    <Window.Resources>
        <Style x:Key='IconBtn' TargetType='Button'>
            <Setter Property='Background' Value='#252936'/>
            <Setter Property='Foreground' Value='#CBD5E1'/>
            <Setter Property='BorderThickness' Value='0'/>
            <Setter Property='Padding' Value='8,5'/>
            <Setter Property='FontSize' Value='12'/>
            <Setter Property='Cursor' Value='Hand'/>
            <Setter Property='Template'>
                <Setter.Value>
                    <ControlTemplate TargetType='Button'>
                        <Border x:Name='bd' Background='{TemplateBinding Background}' CornerRadius='8' Padding='{TemplateBinding Padding}'>
                            <ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/>
                        </Border>
                        <ControlTemplate.Triggers>
                            <Trigger Property='IsMouseOver' Value='True'>
                                <Setter TargetName='bd' Property='Background' Value='#33394B'/>
                                <Setter Property='Foreground' Value='#FFFFFF'/>
                            </Trigger>
                            <Trigger Property='IsEnabled' Value='False'>
                                <Setter TargetName='bd' Property='Opacity' Value='0.45'/>
                            </Trigger>
                        </ControlTemplate.Triggers>
                    </ControlTemplate>
                </Setter.Value>
            </Setter>
        </Style>

        <Style x:Key='PrimaryBtn' TargetType='Button' BasedOn='{StaticResource IconBtn}'>
            <Setter Property='Background' Value='#4F46E5'/>
            <Setter Property='Foreground' Value='#FFFFFF'/>
            <Setter Property='FontWeight' Value='SemiBold'/>
            <Setter Property='Template'>
                <Setter.Value>
                    <ControlTemplate TargetType='Button'>
                        <Border x:Name='bd' Background='{TemplateBinding Background}' CornerRadius='8' Padding='{TemplateBinding Padding}'>
                            <ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/>
                        </Border>
                        <ControlTemplate.Triggers>
                            <Trigger Property='IsMouseOver' Value='True'>
                                <Setter TargetName='bd' Property='Background' Value='#6366F1'/>
                            </Trigger>
                            <Trigger Property='IsEnabled' Value='False'>
                                <Setter TargetName='bd' Property='Opacity' Value='0.45'/>
                            </Trigger>
                        </ControlTemplate.Triggers>
                    </ControlTemplate>
                </Setter.Value>
            </Setter>
        </Style>
    </Window.Resources>

    <Border Margin='10' Background='#161821' BorderBrush='#2E3446' BorderThickness='1' CornerRadius='14'>
        <Border.Effect>
            <DropShadowEffect BlurRadius='18' ShadowDepth='3' Opacity='0.55' Color='#000000'/>
        </Border.Effect>

        <StackPanel Margin='10'>
            <Grid>
                <Grid.ColumnDefinitions>
                    <ColumnDefinition Width='Auto'/>
                    <ColumnDefinition Width='*'/>
                    <ColumnDefinition Width='Auto'/>
                </Grid.ColumnDefinitions>

                <Border x:Name='DragHandle' Grid.Column='0' Background='#202432' CornerRadius='9' Padding='8,5' Margin='0,0,8,0' Cursor='SizeAll' VerticalAlignment='Center' ToolTip='Geser jendela Nadine'>
                    <StackPanel Orientation='Horizontal' VerticalAlignment='Center'>
                        <Ellipse Width='8' Height='8' Fill='#10B981' Margin='0,0,6,0'/>
                        <TextBlock Text='Nadine' Foreground='#E2E8F0' FontWeight='SemiBold' FontSize='12.5' FontFamily='Segoe UI'/>
                    </StackPanel>
                </Border>

                <Grid Grid.Column='1' Margin='0,0,8,0' VerticalAlignment='Center'>
                    <TextBlock x:Name='PromptPlaceholder'
                               Text='Tanya Nadine (error SAP, T-Code, dll)... Enter kirim, Ctrl+V gambar'
                               Foreground='#64748B'
                               FontSize='13'
                               FontFamily='Segoe UI'
                               VerticalAlignment='Center'
                               Margin='4,0,0,0'
                               IsHitTestVisible='False'/>
                    <TextBox x:Name='PromptBox'
                             Background='Transparent'
                             Foreground='#F8FAFC'
                             CaretBrush='#818CF8'
                             BorderThickness='0'
                             FontSize='13'
                             FontFamily='Segoe UI'
                             AcceptsReturn='False'
                             TextWrapping='Wrap'
                             MaxHeight='100'
                             VerticalScrollBarVisibility='Auto'
                             VerticalContentAlignment='Center'
                             Padding='2,4'/>
                </Grid>

                <StackPanel Grid.Column='2' Orientation='Horizontal' VerticalAlignment='Center'>
                    <Button x:Name='BtnAttach' Style='{StaticResource IconBtn}' Content='📷' Margin='0,0,4,0' ToolTip='Tempel screenshot dari Clipboard (Ctrl+V)'/>
                    <Button x:Name='BtnSend' Style='{StaticResource PrimaryBtn}' Content='Kirim' Padding='12,5' Margin='0,0,4,0' ToolTip='Kirim (Enter)'/>
                    <Button x:Name='BtnSettings' Style='{StaticResource IconBtn}' Content='⚙' Margin='0,0,4,0' ToolTip='Pengaturan'/>
                    <Button x:Name='BtnHide' Style='{StaticResource IconBtn}' Content='—' Margin='0,0,4,0' ToolTip='Sembunyikan ke Tray (Ctrl+Alt+N untuk buka lagi)'/>
                    <Button x:Name='BtnClose' Style='{StaticResource IconBtn}' Content='✕' ToolTip='Keluar'/>
                </StackPanel>
            </Grid>

            <Border x:Name='AttachmentBar' Visibility='Collapsed' Background='#1E293B' BorderBrush='#334155' BorderThickness='1' CornerRadius='8' Padding='8,4' Margin='0,8,0,0'>
                <DockPanel>
                    <TextBlock Text='📷 Screenshot terlampir (siap dikirim ke Nadine)' Foreground='#93C5FD' FontSize='11.5' VerticalAlignment='Center'/>
                    <Button x:Name='BtnRemoveImg' DockPanel.Dock='Right' HorizontalAlignment='Right' Style='{StaticResource IconBtn}' Content='Hapus' Padding='6,2' FontSize='11'/>
                </DockPanel>
            </Border>

            <Border x:Name='SettingsPanel' Visibility='Collapsed' Background='#1D202C' BorderBrush='#2E3446' BorderThickness='1' CornerRadius='10' Padding='10' Margin='0,8,0,0'>
                <StackPanel>
                    <TextBlock Text='Pengaturan Nadine Prompt' Foreground='#F1F5F9' FontWeight='SemiBold' FontSize='12.5' Margin='0,0,0,8'/>
                    <Grid Margin='0,0,0,6'>
                        <Grid.ColumnDefinitions>
                            <ColumnDefinition Width='120'/>
                            <ColumnDefinition Width='*'/>
                        </Grid.ColumnDefinitions>
                        <TextBlock Text='Koneksi' Foreground='#94A3B8' FontSize='12' VerticalAlignment='Center'/>
                        <ComboBox x:Name='CmbBackend' Grid.Column='1' FontSize='12' Padding='6,4'>
                            <ComboBoxItem Content='Gemini API (Cepat + Support Screenshot)' Tag='gemini'/>
                            <ComboBoxItem Content='Antigravity CLI (agy)' Tag='agy'/>
                        </ComboBox>
                    </Grid>
                    <Grid x:Name='RowApiKey' Margin='0,0,0,6'>
                        <Grid.ColumnDefinitions>
                            <ColumnDefinition Width='120'/>
                            <ColumnDefinition Width='*'/>
                        </Grid.ColumnDefinitions>
                        <TextBlock Text='Gemini API Key' Foreground='#94A3B8' FontSize='12' VerticalAlignment='Center'/>
                        <PasswordBox x:Name='TxtApiKey' Grid.Column='1' Background='#11131B' Foreground='#F8FAFC' BorderBrush='#334155' Padding='6,4' FontSize='12'/>
                    </Grid>
                    <Grid x:Name='RowModel' Margin='0,0,0,6'>
                        <Grid.ColumnDefinitions>
                            <ColumnDefinition Width='120'/>
                            <ColumnDefinition Width='*'/>
                        </Grid.ColumnDefinitions>
                        <TextBlock Text='Model Gemini' Foreground='#94A3B8' FontSize='12' VerticalAlignment='Center'/>
                        <TextBox x:Name='TxtModel' Grid.Column='1' Background='#11131B' Foreground='#F8FAFC' BorderBrush='#334155' Padding='6,4' FontSize='12'/>
                    </Grid>
                    <DockPanel Margin='0,4,0,0'>
                        <CheckBox x:Name='ChkTopmost' Content='Selalu di atas aplikasi lain (Always on Top)' Foreground='#CBD5E1' FontSize='12' VerticalAlignment='Center'/>
                        <Button x:Name='BtnSaveSettings' DockPanel.Dock='Right' HorizontalAlignment='Right' Style='{StaticResource PrimaryBtn}' Content='Simpan' Padding='12,5'/>
                    </DockPanel>
                </StackPanel>
            </Border>

            <Border x:Name='ResponseDrawer' Visibility='Collapsed' Background='#1D202C' BorderBrush='#2E3446' BorderThickness='1' CornerRadius='10' Padding='10' Margin='0,8,0,0'>
                <StackPanel>
                    <DockPanel Margin='0,0,0,6'>
                        <TextBlock x:Name='TxtStatus' Text='Nadine' Foreground='#94A3B8' FontSize='11.5' VerticalAlignment='Center'/>
                        <StackPanel DockPanel.Dock='Right' Orientation='Horizontal' HorizontalAlignment='Right'>
                            <Button x:Name='BtnCopy' Style='{StaticResource IconBtn}' Content='Copy' Padding='7,3' FontSize='11' Margin='0,0,4,0'/>
                            <Button x:Name='BtnReset' Style='{StaticResource IconBtn}' Content='Reset Chat' Padding='7,3' FontSize='11' Margin='0,0,4,0'/>
                            <Button x:Name='BtnCollapse' Style='{StaticResource IconBtn}' Content='Tutup' Padding='7,3' FontSize='11'/>
                        </StackPanel>
                    </DockPanel>
                    <TextBox x:Name='ResponseBox'
                             Background='#11131B'
                             Foreground='#E2E8F0'
                             BorderBrush='#293042'
                             BorderThickness='1'
                             Padding='8'
                             FontSize='12.5'
                             FontFamily='Segoe UI'
                             IsReadOnly='True'
                             TextWrapping='Wrap'
                             MaxHeight='300'
                             VerticalScrollBarVisibility='Auto'/>
                </StackPanel>
            </Border>
        </StackPanel>
    </Border>
</Window>";

            using (StringReader sr = new StringReader(xaml))
            using (XmlReader xr = XmlReader.Create(sr))
            {
                _window = (Window)XamlReader.Load(xr);
            }

            _dragHandle = (Border)_window.FindName("DragHandle");
            _promptPlaceholder = (TextBlock)_window.FindName("PromptPlaceholder");
            _promptBox = (TextBox)_window.FindName("PromptBox");
            _btnAttach = (Button)_window.FindName("BtnAttach");
            _btnSend = (Button)_window.FindName("BtnSend");
            _btnSettings = (Button)_window.FindName("BtnSettings");
            _btnHide = (Button)_window.FindName("BtnHide");
            _btnClose = (Button)_window.FindName("BtnClose");
            _attachmentBar = (Border)_window.FindName("AttachmentBar");
            _btnRemoveImg = (Button)_window.FindName("BtnRemoveImg");
            _settingsPanel = (Border)_window.FindName("SettingsPanel");
            _cmbBackend = (ComboBox)_window.FindName("CmbBackend");
            _rowApiKey = (Grid)_window.FindName("RowApiKey");
            _rowModel = (Grid)_window.FindName("RowModel");
            _txtApiKey = (PasswordBox)_window.FindName("TxtApiKey");
            _txtModel = (TextBox)_window.FindName("TxtModel");
            _chkTopmost = (CheckBox)_window.FindName("ChkTopmost");
            _btnSaveSettings = (Button)_window.FindName("BtnSaveSettings");
            _responseDrawer = (Border)_window.FindName("ResponseDrawer");
            _txtStatus = (TextBlock)_window.FindName("TxtStatus");
            _btnCopy = (Button)_window.FindName("BtnCopy");
            _btnReset = (Button)_window.FindName("BtnReset");
            _btnCollapse = (Button)_window.FindName("BtnCollapse");
            _responseBox = (TextBox)_window.FindName("ResponseBox");

            _window.Icon = Imaging.CreateBitmapSourceFromHIcon(
                _trayIcon.Handle,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions()
            );

            Rect workArea = SystemParameters.WorkArea;
            if (_config.Left >= 0 && _config.Top >= 0 &&
                _config.Left < workArea.Right - 100 && _config.Top < workArea.Bottom - 50)
            {
                _window.Left = _config.Left;
                _window.Top = _config.Top;
            }
            else
            {
                _window.Left = (workArea.Width - 620) / 2 + workArea.Left;
                _window.Top = workArea.Top + 40;
            }
            _window.Topmost = _config.AlwaysOnTop;
            SyncSettingsUI();

            _dragHandle.MouseLeftButtonDown += (s, e) =>
            {
                _window.DragMove();
                _config.Left = _window.Left;
                _config.Top = _window.Top;
                SaveConfig();
            };

            _promptBox.TextChanged += (s, e) =>
            {
                _promptPlaceholder.Visibility = string.IsNullOrEmpty(_promptBox.Text) ? Visibility.Visible : Visibility.Collapsed;
            };

            _promptBox.PreviewKeyDown += (s, e) =>
            {
                if (e.Key == Key.Return || e.Key == Key.Enter)
                {
                    if ((Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift)
                    {
                        int idx = _promptBox.CaretIndex;
                        _promptBox.Text = _promptBox.Text.Insert(idx, "\r\n");
                        _promptBox.CaretIndex = idx + 2;
                        e.Handled = true;
                    }
                    else
                    {
                        e.Handled = true;
                        SubmitPrompt();
                    }
                }
                else if (e.Key == Key.V && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
                {
                    if (AttachScreenshotFromClipboard())
                    {
                        e.Handled = true;
                    }
                }
                else if (e.Key == Key.Escape)
                {
                    _window.Hide();
                    e.Handled = true;
                }
            };

            _btnAttach.Click += (s, e) =>
            {
                if (!AttachScreenshotFromClipboard())
                {
                    _responseDrawer.Visibility = Visibility.Visible;
                    _txtStatus.Text = "Nadine • Info";
                    _responseBox.Text = "Clipboard belum berisi gambar. Ambil screenshot error SAP dulu (misal tekan Win+Shift+S), lalu klik ikon 📷 atau tekan Ctrl+V di kotak prompt.";
                }
                _promptBox.Focus();
            };

            _btnRemoveImg.Click += (s, e) => ClearAttachment();
            _btnSend.Click += (s, e) => SubmitPrompt();

            _btnSettings.Click += (s, e) =>
            {
                if (_settingsPanel.Visibility == Visibility.Visible)
                {
                    _settingsPanel.Visibility = Visibility.Collapsed;
                }
                else
                {
                    SyncSettingsUI();
                    _settingsPanel.Visibility = Visibility.Visible;
                }
            };

            _cmbBackend.SelectionChanged += (s, e) =>
            {
                bool isGemini = _cmbBackend.SelectedIndex == 0;
                _rowApiKey.Visibility = isGemini ? Visibility.Visible : Visibility.Collapsed;
                _rowModel.Visibility = isGemini ? Visibility.Visible : Visibility.Collapsed;
            };

            _btnSaveSettings.Click += (s, e) =>
            {
                _config.Backend = _cmbBackend.SelectedIndex == 1 ? "agy" : "gemini";
                _config.ApiKey = _txtApiKey.Password.Trim();
                _config.Model = string.IsNullOrWhiteSpace(_txtModel.Text) ? "gemini-2.5-flash" : _txtModel.Text.Trim();
                _config.AlwaysOnTop = _chkTopmost.IsChecked == true;
                _window.Topmost = _config.AlwaysOnTop;
                SaveConfig();
                _settingsPanel.Visibility = Visibility.Collapsed;
                _promptBox.Focus();
            };

            _btnCopy.Click += (s, e) =>
            {
                if (!string.IsNullOrEmpty(_responseBox.Text))
                {
                    WinForms.Clipboard.SetText(_responseBox.Text);
                    _txtStatus.Text = "Tersalin ke Clipboard ✓";
                }
            };

            _btnReset.Click += (s, e) =>
            {
                _chatHistory.Clear();
                _responseBox.Text = "";
                _responseDrawer.Visibility = Visibility.Collapsed;
                ClearAttachment();
                _promptBox.Focus();
            };

            _btnCollapse.Click += (s, e) =>
            {
                _responseDrawer.Visibility = Visibility.Collapsed;
                _promptBox.Focus();
            };

            _btnHide.Click += (s, e) => _window.Hide();
            _btnClose.Click += (s, e) => _window.Close();

            _window.SourceInitialized += (s, e) =>
            {
                IntPtr hwnd = new WindowInteropHelper(_window).Handle;
                _hwndSource = HwndSource.FromHwnd(hwnd);
                if (_hwndSource != null)
                {
                    _hwndSource.AddHook(WndProc);
                }
                NativeMethods.RegisterHotKey(hwnd, HotkeyId, 3, 0x4E);
            };

            _window.Loaded += (s, e) =>
            {
                Log("Window loaded.");
                ShowAndFocusWindow();
            };

            _window.Closing += (s, e) =>
            {
                Log("Window closing.");
                Cleanup();
            };

            _pollTimer = new System.Windows.Threading.DispatcherTimer();
            _pollTimer.Interval = TimeSpan.FromMilliseconds(150);
            _pollTimer.Tick += (s, e) =>
            {
                if (_showEvent.WaitOne(0))
                {
                    ShowAndFocusWindow();
                }
            };
            _pollTimer.Start();
        }

        private static IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == NativeMethods.WM_HOTKEY && wParam.ToInt32() == HotkeyId)
            {
                handled = true;
                if (_window.Visibility == Visibility.Visible && _window.IsActive)
                {
                    _window.Hide();
                }
                else
                {
                    ShowAndFocusWindow();
                }
            }
            else if (msg == NativeMethods.WM_NADINE_SHOW)
            {
                handled = true;
                ShowAndFocusWindow();
            }
            return IntPtr.Zero;
        }

        private static void SetupTrayIcon()
        {
            _notifyIcon = new WinForms.NotifyIcon();
            _notifyIcon.Icon = _trayIcon;
            _notifyIcon.Text = "Nadine Prompt (Ctrl+Alt+N)";
            _notifyIcon.Visible = true;

            WinForms.ContextMenuStrip menu = new WinForms.ContextMenuStrip();
            menu.Items.Add("Tampilkan Prompt (Ctrl+Alt+N)", null, (s, e) => ShowAndFocusWindow());
            menu.Items.Add("Keluar", null, (s, e) => _window.Close());
            _notifyIcon.ContextMenuStrip = menu;

            _notifyIcon.MouseClick += (s, e) =>
            {
                if (e.Button == WinForms.MouseButtons.Left)
                {
                    if (_window.Visibility == Visibility.Visible)
                    {
                        _window.Hide();
                    }
                    else
                    {
                        ShowAndFocusWindow();
                    }
                }
            };
        }

        private static void SyncSettingsUI()
        {
            int idx = _config.Backend == "agy" ? 1 : 0;
            _cmbBackend.SelectedIndex = idx;
            _txtApiKey.Password = _config.ApiKey ?? "";
            _txtModel.Text = string.IsNullOrEmpty(_config.Model) ? "gemini-2.5-flash" : _config.Model;
            _chkTopmost.IsChecked = _config.AlwaysOnTop;
            bool isGemini = idx == 0;
            _rowApiKey.Visibility = isGemini ? Visibility.Visible : Visibility.Collapsed;
            _rowModel.Visibility = isGemini ? Visibility.Visible : Visibility.Collapsed;
        }

        private static void ShowAndFocusWindow()
        {
            if (_window.Visibility != Visibility.Visible)
            {
                _window.Show();
            }
            if (_window.WindowState == WindowState.Minimized)
            {
                _window.WindowState = WindowState.Normal;
            }
            _window.Topmost = false;
            _window.Topmost = _config.AlwaysOnTop;
            _window.Activate();
            IntPtr hwnd = new WindowInteropHelper(_window).Handle;
            if (hwnd != IntPtr.Zero)
            {
                NativeMethods.SetForegroundWindow(hwnd);
            }
            _promptBox.Focus();
        }

        private static bool AttachScreenshotFromClipboard()
        {
            try
            {
                if (WinForms.Clipboard.ContainsImage())
                {
                    using (System.Drawing.Image img = WinForms.Clipboard.GetImage())
                    {
                        if (img != null)
                        {
                            using (MemoryStream ms = new MemoryStream())
                            {
                                img.Save(ms, ImageFormat.Png);
                                _attachedImageBase64 = Convert.ToBase64String(ms.ToArray());
                            }
                            _attachmentBar.Visibility = Visibility.Visible;
                            return true;
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        private static void ClearAttachment()
        {
            _attachedImageBase64 = null;
            _attachmentBar.Visibility = Visibility.Collapsed;
        }

        private static void SetBusy(bool busy, string status)
        {
            _isBusy = busy;
            _btnSend.IsEnabled = !busy;
            _promptBox.IsReadOnly = busy;
            if (status != null) _txtStatus.Text = status;
        }

        private static void SubmitPrompt()
        {
            if (_isBusy) return;
            string userText = _promptBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(userText) && _attachedImageBase64 == null) return;
            if (string.IsNullOrWhiteSpace(userText) && _attachedImageBase64 != null)
            {
                userText = "Tolong jelaskan error pada screenshot SAP ini dan langkah penanganannya.";
            }

            string backend = _config.Backend ?? "gemini";
            if (backend == "gemini" && string.IsNullOrWhiteSpace(_config.ApiKey))
            {
                _responseDrawer.Visibility = Visibility.Visible;
                _txtStatus.Text = "Nadine • Perlu Setup";
                _responseBox.Text = "Halo! Aku Nadine. Supaya field prompt ini bisa langsung menjawab pertanyaanmu tanpa membuka Antigravity:\r\n\r\n1. Klik ikon ⚙ (Pengaturan) di atas.\r\n2. Masukkan Gemini API Key kamu (dari Google AI Studio), lalu klik Simpan.\r\n\r\nAtau jika kamu sudah install Antigravity CLI (agy), ubah pilihan Koneksi ke 'Antigravity CLI (agy)'.";
                _settingsPanel.Visibility = Visibility.Visible;
                return;
            }

            string imgB64 = _attachedImageBase64;
            _promptBox.Text = "";
            ClearAttachment();
            _settingsPanel.Visibility = Visibility.Collapsed;
            _responseDrawer.Visibility = Visibility.Visible;
            _responseBox.Text = "";
            SetBusy(true, "Nadine sedang berpikir...");

            List<Dictionary<string, object>> parts = new List<Dictionary<string, object>>();
            Dictionary<string, object> textPart = new Dictionary<string, object>();
            textPart["text"] = userText;
            parts.Add(textPart);

            if (imgB64 != null)
            {
                Dictionary<string, object> inlineData = new Dictionary<string, object>();
                inlineData["mimeType"] = "image/png";
                inlineData["data"] = imgB64;
                Dictionary<string, object> imgPart = new Dictionary<string, object>();
                imgPart["inlineData"] = inlineData;
                parts.Add(imgPart);
            }

            Dictionary<string, object> turn = new Dictionary<string, object>();
            turn["role"] = "user";
            turn["parts"] = parts;
            _chatHistory.Add(turn);

            List<Dictionary<string, object>> historySnapshot = new List<Dictionary<string, object>>(_chatHistory);
            string apiKey = _config.ApiKey;
            string model = string.IsNullOrEmpty(_config.Model) ? "gemini-2.5-flash" : _config.Model;

            ThreadPool.QueueUserWorkItem(_ =>
            {
                bool ok = false;
                string resultText = "";
                try
                {
                    if (backend == "agy")
                    {
                        ok = CallAgyCli(userText, out resultText);
                    }
                    else
                    {
                        ok = CallGeminiApi(apiKey, model, historySnapshot, out resultText);
                    }
                }
                catch (Exception ex)
                {
                    ok = false;
                    resultText = "Terjadi kesalahan: " + ex.Message;
                }

                _window.Dispatcher.BeginInvoke(new Action(() =>
                {
                    _responseBox.Text = resultText;
                    if (ok)
                    {
                        _txtStatus.Text = backend == "agy" ? "Nadine • agy CLI" : "Nadine • " + model;
                        if (backend == "gemini")
                        {
                            Dictionary<string, object> replyTurn = new Dictionary<string, object>();
                            replyTurn["role"] = "model";
                            Dictionary<string, object> rp = new Dictionary<string, object>();
                            rp["text"] = resultText;
                            replyTurn["parts"] = new List<Dictionary<string, object>> { rp };
                            _chatHistory.Add(replyTurn);
                        }
                    }
                    else
                    {
                        _txtStatus.Text = "Nadine • Perhatian";
                        if (_chatHistory.Count > 0)
                        {
                            _chatHistory.RemoveAt(_chatHistory.Count - 1);
                        }
                    }
                    SetBusy(false, null);
                    _promptBox.Focus();
                }));
            });
        }

        private static bool CallAgyCli(string promptText, out string output)
        {
            string agyPath = FindAgyPath();
            if (agyPath == null)
            {
                output = "Antigravity CLI ('agy') belum terpasang.\r\nUbah koneksi di ⚙ ke Gemini API, atau pasang agy terlebih dahulu.";
                return false;
            }

            string fullPrompt = "Namamu Nadine. Jawab singkat dan praktis dalam bahasa Indonesia.\nPertanyaan user: " + promptText;
            string escaped = fullPrompt.Replace("\"", "\\\"");

            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = agyPath;
            psi.Arguments = "-p \"" + escaped + "\" --output-format text";
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;

            using (Process proc = Process.Start(psi))
            {
                string stdout = proc.StandardOutput.ReadToEnd();
                string stderr = proc.StandardError.ReadToEnd();
                proc.WaitForExit();
                if (proc.ExitCode == 0 && !string.IsNullOrWhiteSpace(stdout))
                {
                    output = stdout.Trim();
                    return true;
                }
                output = "Gagal menjalankan agy CLI: " + (string.IsNullOrWhiteSpace(stderr) ? "Exit code " + proc.ExitCode : stderr.Trim());
                return false;
            }
        }

        private static string FindAgyPath()
        {
            string localAgy = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy\\bin\\agy.exe");
            if (File.Exists(localAgy)) return localAgy;

            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            string[] dirs = pathEnv.Split(';');
            foreach (string d in dirs)
            {
                if (string.IsNullOrWhiteSpace(d)) continue;
                string exe = Path.Combine(d.Trim(), "agy.exe");
                if (File.Exists(exe)) return exe;
                string cmd = Path.Combine(d.Trim(), "agy.cmd");
                if (File.Exists(cmd)) return cmd;
            }
            return null;
        }

        private static bool CallGeminiApi(string apiKey, string model, List<Dictionary<string, object>> history, out string output)
        {
            string systemText =
                "Namamu adalah Nadine. Kamu adalah asisten AI yang ramah, ringkas, dan praktis.\n" +
                "Saat membantu pengguna dengan error SAP (SAP GUI, T-Code, pesan error ABAP/MM/SD/FI/Basis, atau screenshot error), berikan:\n" +
                "1. Arti singkat penyebab error-nya.\n" +
                "2. Langkah pengecekan/solusi praktis (sertakan T-Code yang relevan jika ada).\n" +
                "Jawab dalam bahasa Indonesia yang jelas dan langsung ke inti masalah.";

            Dictionary<string, object> sysPart = new Dictionary<string, object>();
            sysPart["text"] = systemText;
            Dictionary<string, object> sysInstr = new Dictionary<string, object>();
            sysInstr["parts"] = new List<Dictionary<string, object>> { sysPart };

            Dictionary<string, object> payload = new Dictionary<string, object>();
            payload["systemInstruction"] = sysInstr;
            payload["contents"] = history;

            string json = Json.Serialize(payload);
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            string uri = "https://generativelanguage.googleapis.com/v1beta/models/" + model + ":generateContent?key=" + apiKey;

            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(uri);
            req.Method = "POST";
            req.ContentType = "application/json; charset=utf-8";
            req.ContentLength = bytes.Length;
            req.Timeout = 60000;

            using (Stream reqStream = req.GetRequestStream())
            {
                reqStream.Write(bytes, 0, bytes.Length);
            }

            try
            {
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    string body = sr.ReadToEnd();
                    Dictionary<string, object> parsed = Json.Deserialize<Dictionary<string, object>>(body);
                    object candidatesObj;
                    if (parsed != null && parsed.TryGetValue("candidates", out candidatesObj))
                    {
                        IList candidates = candidatesObj as IList;
                        if (candidates != null && candidates.Count > 0)
                        {
                            Dictionary<string, object> c0 = candidates[0] as Dictionary<string, object>;
                            object contentObj;
                            if (c0 != null && c0.TryGetValue("content", out contentObj))
                            {
                                Dictionary<string, object> content = contentObj as Dictionary<string, object>;
                                object partsObj;
                                if (content != null && content.TryGetValue("parts", out partsObj))
                                {
                                    IEnumerable parts = partsObj as IEnumerable;
                                    if (parts != null)
                                    {
                                        StringBuilder sb = new StringBuilder();
                                        foreach (object pObj in parts)
                                        {
                                            Dictionary<string, object> p = pObj as Dictionary<string, object>;
                                            object tObj;
                                            if (p != null && p.TryGetValue("text", out tObj) && tObj != null)
                                            {
                                                if (sb.Length > 0) sb.AppendLine();
                                                sb.Append(tObj.ToString());
                                            }
                                        }
                                        output = sb.ToString().Trim();
                                        if (!string.IsNullOrEmpty(output)) return true;
                                    }
                                }
                            }
                        }
                    }
                    output = "Tidak ada teks respons dari Gemini API.";
                    return false;
                }
            }
            catch (WebException wex)
            {
                string errMsg = wex.Message;
                if (wex.Response != null)
                {
                    try
                    {
                        using (StreamReader sr = new StreamReader(wex.Response.GetResponseStream(), Encoding.UTF8))
                        {
                            string rawErr = sr.ReadToEnd();
                            Dictionary<string, object> errDict = Json.Deserialize<Dictionary<string, object>>(rawErr);
                            object errObj;
                            if (errDict != null && errDict.TryGetValue("error", out errObj))
                            {
                                Dictionary<string, object> errInner = errObj as Dictionary<string, object>;
                                object msgObj;
                                if (errInner != null && errInner.TryGetValue("message", out msgObj) && msgObj != null)
                                {
                                    errMsg = msgObj.ToString();
                                }
                            }
                        }
                    }
                    catch { }
                }
                output = "Error Gemini API: " + errMsg;
                return false;
            }
        }

        private static void Cleanup()
        {
            try { if (_pollTimer != null) _pollTimer.Stop(); } catch { }
            try
            {
                if (_window != null)
                {
                    IntPtr hwnd = new WindowInteropHelper(_window).Handle;
                    if (hwnd != IntPtr.Zero)
                    {
                        NativeMethods.UnregisterHotKey(hwnd, HotkeyId);
                    }
                }
            }
            catch { }
            try
            {
                if (_notifyIcon != null)
                {
                    _notifyIcon.Visible = false;
                    _notifyIcon.Dispose();
                }
            }
            catch { }
            try { if (_mutex != null) { _mutex.ReleaseMutex(); _mutex.Dispose(); } } catch { }
            try { if (_showEvent != null) _showEvent.Dispose(); } catch { }
            Environment.Exit(0);
        }
    }
}
