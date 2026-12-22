using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using VnTextRenderer.Core;

namespace VnTextRenderer.App;

public sealed class GameListItem : INotifyPropertyChanged
{
    private string _statusText = "未运行";
    private Brush _statusBrush = new SolidColorBrush(Color.FromRgb(120, 120, 130));

    public required IGameAdapter Adapter { get; init; }
    public required GameProfile Profile { get; init; }

    public string DisplayName => Profile.DisplayName;

    public bool Enabled
    {
        get => Profile.Enabled;
        set
        {
            if (Profile.Enabled == value) return;
            Profile.Enabled = value;
            OnPropertyChanged();
        }
    }

    public string StatusText
    {
        get => _statusText;
        set { if (_statusText != value) { _statusText = value; OnPropertyChanged(); } }
    }

    public Brush StatusBrush
    {
        get => _statusBrush;
        set { if (_statusBrush != value) { _statusBrush = value; OnPropertyChanged(); } }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public partial class MainWindow : Window
{
    private static readonly Brush BrushIdle = new SolidColorBrush(Color.FromRgb(120, 120, 130));
    private static readonly Brush BrushActive = new SolidColorBrush(Color.FromRgb(34, 197, 94));
    private static readonly Brush BrushError = new SolidColorBrush(Color.FromRgb(239, 68, 68));
    private static readonly Brush BrushMuted = new SolidColorBrush(Color.FromRgb(158, 160, 170));

    private readonly ConfigStore _configStore = new();
    private readonly AppConfig _config;
    private readonly List<IGameAdapter> _adapters;
    private readonly ObservableCollection<GameListItem> _gameItems = new();
    private readonly OverlayWindow _overlay = new();
    private readonly DispatcherTimer _scanTimer;
    private readonly DispatcherTimer _saveTimer;

    private List<LeProfileOption> _leProfiles = [LocaleEmulatorLauncher.DefaultOption];
    private bool _suppressUiEvents;

    public MainWindow()
    {
        InitializeComponent();

        _config = _configStore.Load();
        _adapters = AdapterRegistry.LoadAll();

        foreach (var adapter in _adapters)
        {
            var profile = ConfigStore.EnsureProfile(_config, adapter);
            _gameItems.Add(new GameListItem { Adapter = adapter, Profile = profile });
        }

        FontFamilyCombo.ItemsSource = Fonts.SystemFontFamilies
            .Select(f => f.Source)
            .OrderBy(s => s, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        GamesList.ItemsSource = _gameItems;
        if (_gameItems.Count > 0) GamesList.SelectedIndex = 0;

        _overlay.DetachedByGameExit += () => Dispatcher.BeginInvoke(ScanAndAttach);

        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _saveTimer.Tick += (_, _) =>
        {
            _saveTimer.Stop();
            SaveConfigSafe();
        };

        _scanTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _scanTimer.Tick += (_, _) => ScanAndAttach();

        Loaded += (_, _) =>
        {
            _suppressUiEvents = true;
            try
            {
                LeDirBox.Text = _config.LocaleEmulatorDirectory;
            }
            finally
            {
                _suppressUiEvents = false;
            }

            ReloadLeProfiles();
            LoadSelectedGameSettingsToUi();
            ScanAndAttach();
            _scanTimer.Start();
        };

        Closing += (_, _) =>
        {
            _scanTimer.Stop();
            _saveTimer.Stop();
            SaveConfigSafe();
            _overlay.Close();
            foreach (var adapter in _adapters) adapter.Dispose();
        };
    }

    private GameListItem? SelectedItem => GamesList.SelectedItem as GameListItem;

    private RenderSettings GetActiveEditingSettings()
    {
        var item = SelectedItem;
        if (item != null && item.Profile.UseCustomSettings)
        {
            item.Profile.Settings ??= _config.GlobalSettings.Clone();
            return item.Profile.Settings;
        }
        return _config.GlobalSettings;
    }

    private void ReloadLeProfiles()
    {
        string dir = _config.LocaleEmulatorDirectory;
        bool valid = LocaleEmulatorLauncher.ValidateDirectory(dir, out _, out string err);

        if (valid)
        {
            _leProfiles = LocaleEmulatorLauncher.LoadProfiles(dir);
            int customCount = _leProfiles.Count - 1;
            LeStatusText.Text = customCount > 0
                ? $"已检测到 LEProc.exe（{customCount} 个全局配置）"
                : "已检测到 LEProc.exe（将使用默认 ja-JP）";
            LeStatusText.Foreground = BrushActive;
        }
        else
        {
            _leProfiles = [LocaleEmulatorLauncher.DefaultOption];
            LeStatusText.Text = err;
            LeStatusText.Foreground = string.IsNullOrWhiteSpace(dir) ? BrushMuted : BrushError;
        }

        _suppressUiEvents = true;
        try
        {
            LeProfileCombo.ItemsSource = _leProfiles;
            SyncSelectedLeProfileToCombo(SelectedItem);
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private void SyncSelectedLeProfileToCombo(GameListItem? item)
    {
        if (item == null)
        {
            LeProfileCombo.SelectedIndex = 0;
            LeProfileCombo.IsEnabled = false;
            return;
        }

        string targetGuid = item.Profile.LocaleEmulatorProfileGuid ?? string.Empty;
        var match = _leProfiles.FirstOrDefault(p =>
            string.Equals(p.Guid, targetGuid, StringComparison.OrdinalIgnoreCase));

        LeProfileCombo.SelectedItem = match ?? LocaleEmulatorLauncher.DefaultOption;
        LeProfileCombo.IsEnabled = item.Profile.UseLocaleEmulator;
    }

    private void LoadSelectedGameSettingsToUi()
    {

        _suppressUiEvents = true;
        try
        {
            var item = SelectedItem;
            ExePathBox.Text = item?.Profile.ExecutablePath ?? string.Empty;
            UseLeCheck.IsEnabled = item != null;
            UseLeCheck.IsChecked = item?.Profile.UseLocaleEmulator ?? false;
            SyncSelectedLeProfileToCombo(item);

            UseCustomSettingsCheck.IsEnabled = item != null;
            UseCustomSettingsCheck.IsChecked = item?.Profile.UseCustomSettings ?? false;

            ConfigScopeLabel.Text = item != null && item.Profile.UseCustomSettings
                ? $"正在编辑：{item.DisplayName} 独立配置"
                : "正在编辑：全局默认配置";

            var s = GetActiveEditingSettings();
            FontFamilyCombo.Text = s.FontFamily;
            SelectComboItemByContent(FontWeightCombo, s.FontWeightName);
            SelectComboItemByContent(FormattingModeCombo, s.FormattingMode);

            FontScaleSlider.Value = s.FontSizeScale;
            OffsetXSlider.Value = s.OffsetX;
            OffsetYSlider.Value = s.OffsetY;
            ShowRubyCheck.IsChecked = s.ShowRuby;

            OverrideColorCheck.IsChecked = s.OverrideTextColor;
            TextColorBox.Text = s.TextColorHex;
            EnableShadowCheck.IsChecked = s.EnableShadow;
            ShadowColorBox.Text = s.ShadowColorHex;
            ShadowDepthSlider.Value = s.ShadowDepth;
            ShadowBlurSlider.Value = s.ShadowBlur;
            ShadowOpacitySlider.Value = s.ShadowOpacity;
            BgBoxOpacitySlider.Value = s.BackgroundBoxOpacity;
            SelectionColorBox.Text = s.SelectionColorHex;
            EnableSelectionCheck.IsChecked = s.EnableTextSelection;
            RightClickCopyCheck.IsEnabled = s.EnableTextSelection;
            AutoCopyOnDragCheck.IsEnabled = s.EnableTextSelection;
            ClearOnLeftClickCheck.IsEnabled = s.EnableTextSelection;
            SuppressOriginalCheck.IsChecked = s.SuppressOriginalText;
            RightClickCopyCheck.IsChecked = s.UseRightClickCopy;
            AutoCopyOnDragCheck.IsChecked = s.AutoCopyOnDrag;
            ClearOnLeftClickCheck.IsChecked = s.ClearSelectionOnLeftClick;

            UpdateSliderLabels(s);
        }
        finally
        {
            _suppressUiEvents = false;
        }

    }

    private void UpdateSliderLabels(RenderSettings s)
    {
        FontScaleVal.Text = $"{s.FontSizeScale:0.00}x";
        OffsetXVal.Text = $"{s.OffsetX:+0.0;-0.0;0.0}";
        OffsetYVal.Text = $"{s.OffsetY:+0.0;-0.0;0.0}";
        ShadowDepthVal.Text = $"{s.ShadowDepth:0.0}";
        ShadowBlurVal.Text = $"{s.ShadowBlur:0.0}";
        ShadowOpacityVal.Text = $"{s.ShadowOpacity:0.00}";
        BgBoxOpacityVal.Text = $"{s.BackgroundBoxOpacity:0.00}";
    }

    private void PushUiToSettings()
    {
        if (_suppressUiEvents || !IsLoaded) return;

        var s = GetActiveEditingSettings();
        s.FontFamily = string.IsNullOrWhiteSpace(FontFamilyCombo.Text) ? "MS Gothic" : FontFamilyCombo.Text.Trim();
        s.FontWeightName = (FontWeightCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Normal";
        s.FormattingMode = (FormattingModeCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Ideal";
        s.EnableTextSelection = EnableSelectionCheck.IsChecked == true;
        RightClickCopyCheck.IsEnabled = s.EnableTextSelection;
        AutoCopyOnDragCheck.IsEnabled = s.EnableTextSelection;
        ClearOnLeftClickCheck.IsEnabled = s.EnableTextSelection;
        s.FontSizeScale = FontScaleSlider.Value;
        s.OffsetX = OffsetXSlider.Value;
        s.OffsetY = OffsetYSlider.Value;
        s.ShowRuby = ShowRubyCheck.IsChecked == true;

        s.OverrideTextColor = OverrideColorCheck.IsChecked == true;
        s.TextColorHex = TextColorBox.Text;
        s.EnableShadow = EnableShadowCheck.IsChecked == true;
        s.ShadowColorHex = ShadowColorBox.Text;
        s.ShadowDepth = ShadowDepthSlider.Value;
        s.ShadowBlur = ShadowBlurSlider.Value;
        s.ShadowOpacity = ShadowOpacitySlider.Value;
        s.BackgroundBoxOpacity = BgBoxOpacitySlider.Value;
        s.SelectionColorHex = SelectionColorBox.Text;

        s.SuppressOriginalText = SuppressOriginalCheck.IsChecked == true;
        s.UseRightClickCopy = RightClickCopyCheck.IsChecked == true;
        s.AutoCopyOnDrag = AutoCopyOnDragCheck.IsChecked == true;
        s.ClearSelectionOnLeftClick = ClearOnLeftClickCheck.IsChecked == true;

        UpdateSliderLabels(s);

        if (_overlay.IsAttached && _overlay.AttachedAdapterId != null)
        {
            var attachedItem = _gameItems.FirstOrDefault(x => x.Adapter.Id == _overlay.AttachedAdapterId);
            if (attachedItem != null)
            {
                _overlay.UpdateSettings(ConfigStore.ResolveSettings(_config, attachedItem.Profile));
            }
        }

        ScheduleSave();
    }

    private void ScanAndAttach()
    {
        if (_overlay.IsAttached)
        {
            var active = _gameItems.FirstOrDefault(x => x.Adapter.Id == _overlay.AttachedAdapterId);
            if (active != null && !active.Profile.Enabled)
            {
                _overlay.Detach();
            }
        }

        foreach (var item in _gameItems)
        {
            if (_overlay.IsAttached && _overlay.AttachedAdapterId == item.Adapter.Id)
            {
                item.StatusText = "已挂载（绘制中）";
                item.StatusBrush = BrushActive;
                continue;
            }

            if (!item.Profile.Enabled)
            {
                item.StatusText = "已禁用";
                item.StatusBrush = BrushIdle;
                continue;
            }

            IntPtr hwnd = NativeMethods.FindWindow(item.Adapter.WindowClassName, null);
            if (hwnd == IntPtr.Zero)
            {
                item.StatusText = "未运行";
                item.StatusBrush = BrushIdle;
                continue;
            }

            if (_overlay.IsAttached)
            {
                item.StatusText = "已运行（等待切换）";
                item.StatusBrush = BrushIdle;
                continue;
            }

            NativeMethods.GetWindowThreadProcessId(hwnd, out int pid);
            var memory = ProcessMemory.Open(pid, out string openErr);
            if (memory == null)
            {
                item.StatusText = openErr;
                item.StatusBrush = BrushError;
                continue;
            }

            var settings = ConfigStore.ResolveSettings(_config, item.Profile);
            if (!item.Adapter.TryAttach(hwnd, memory, settings, out string attachErr))
            {
                memory.Dispose();
                item.StatusText = attachErr;
                item.StatusBrush = BrushError;
                continue;
            }

            _overlay.Attach(item.Adapter, memory, hwnd, settings);
            item.StatusText = "已挂载（绘制中）";
            item.StatusBrush = BrushActive;
        }
    }

    private void GamesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        LoadSelectedGameSettingsToUi();
    }

    private void UseCustomSettings_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || SelectedItem == null) return;

        bool useCustom = UseCustomSettingsCheck.IsChecked == true;
        SelectedItem.Profile.UseCustomSettings = useCustom;
        if (useCustom && SelectedItem.Profile.Settings == null)
        {
            SelectedItem.Profile.Settings = _config.GlobalSettings.Clone();
        }

        LoadSelectedGameSettingsToUi();

        if (_overlay.IsAttached && _overlay.AttachedAdapterId == SelectedItem.Adapter.Id)
        {
            _overlay.UpdateSettings(ConfigStore.ResolveSettings(_config, SelectedItem.Profile));
        }

        ScheduleSave();
    }

    private void GameEnabled_Click(object sender, RoutedEventArgs e)
    {
        ScanAndAttach();
        ScheduleSave();
    }

    private void LeDirBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressUiEvents || !IsLoaded) return;
        _config.LocaleEmulatorDirectory = LeDirBox.Text.Trim();
        ReloadLeProfiles();
        ScheduleSave();
    }

    private void BrowseLeDir_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "选择 Locale Emulator 所在目录（含 LEProc.exe）"
        };
        if (Directory.Exists(_config.LocaleEmulatorDirectory))
        {
            dlg.InitialDirectory = _config.LocaleEmulatorDirectory;
        }
        if (dlg.ShowDialog() == true)
        {
            LeDirBox.Text = dlg.FolderName;
        }
    }

    private void UseLeCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || SelectedItem == null) return;
        SelectedItem.Profile.UseLocaleEmulator = UseLeCheck.IsChecked == true;
        LeProfileCombo.IsEnabled = SelectedItem.Profile.UseLocaleEmulator;
        ScheduleSave();
    }

    private void LeProfileCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || SelectedItem == null) return;
        if (LeProfileCombo.SelectedItem is LeProfileOption opt)
        {
            SelectedItem.Profile.LocaleEmulatorProfileGuid = opt.Guid;
            ScheduleSave();
        }
    }

    private void ExePathBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressUiEvents || SelectedItem == null) return;
        SelectedItem.Profile.ExecutablePath = ExePathBox.Text.Trim();
        ScheduleSave();
    }

    private void BrowseExe_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedItem == null) return;
        var dlg = new OpenFileDialog
        {
            Filter = "可执行文件 (*.exe)|*.exe|所有文件 (*.*)|*.*",
            Title = $"选择 {SelectedItem.DisplayName} 可执行文件"
        };
        if (dlg.ShowDialog() == true)
        {
            ExePathBox.Text = dlg.FileName;
        }
    }

    private void LaunchGame_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedItem;
        if (item == null) return;

        bool ok = LocaleEmulatorLauncher.Launch(
            item.Profile.ExecutablePath,
            item.Profile.UseLocaleEmulator,
            _config.LocaleEmulatorDirectory,
            item.Profile.LocaleEmulatorProfileGuid,
            out string err);

        if (ok)
        {
            StatusFooterText.Text = item.Profile.UseLocaleEmulator
                ? $"已通过 Locale Emulator 启动：{item.DisplayName}"
                : $"已启动：{item.DisplayName}";
        }
        else
        {
            StatusFooterText.Text = err;
        }
    }

    private void RetryAttach_Click(object sender, RoutedEventArgs e)
    {
        _overlay.Detach();
        ScanAndAttach();
    }

    private void OpenConfigDir_Click(object sender, RoutedEventArgs e)
    {
        string? dir = Path.GetDirectoryName(_configStore.FilePath);
        if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
        {
            Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
        }
    }

    private void SettingControl_Changed(object sender, EventArgs e) => PushUiToSettings();

    private void FontFamilyCombo_LostFocus(object sender, RoutedEventArgs e) => PushUiToSettings();

    private void FontFamilyCombo_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) PushUiToSettings();
    }

    private void ResetDefaults_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedItem;
        if (item != null && item.Profile.UseCustomSettings)
            item.Profile.Settings = new RenderSettings();
        else
            _config.GlobalSettings = new RenderSettings();

        LoadSelectedGameSettingsToUi();
        if (_overlay.IsAttached && _overlay.AttachedAdapterId != null)
        {
            var attachedItem = _gameItems.FirstOrDefault(x => x.Adapter.Id == _overlay.AttachedAdapterId);
            if (attachedItem != null)
                _overlay.UpdateSettings(ConfigStore.ResolveSettings(_config, attachedItem.Profile));
        }
        SaveConfigSafe();
        StatusFooterText.Text = "已恢复默认配置";
    }

    private void SaveNow_Click(object sender, RoutedEventArgs e)
    {
        _saveTimer.Stop();
        SaveConfigSafe();
        StatusFooterText.Text = $"已保存到 {_configStore.FilePath}";
    }

    private void ScheduleSave()
    {
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void SaveConfigSafe()
    {
        try { _configStore.Save(_config); } catch { }
    }

    private static void SelectComboItemByContent(ComboBox combo, string value)
    {
        foreach (ComboBoxItem item in combo.Items)
        {
            if (string.Equals(item.Content?.ToString(), value, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = item;
                return;
            }
        }
        combo.SelectedIndex = 0;
    }
}