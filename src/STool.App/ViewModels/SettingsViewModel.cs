using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using STool.App.DesignSystem.Controls;
using STool.Core.AI;
using STool.Core.Configuration;
using STool.Core.Diagnostics;
using STool.Core.Security;
using STool.Platform.Windows;

namespace STool.App.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly ConfigStore _configStore;
    private readonly PortableSecretProtector _protector;
    private readonly DiagnosticLogger _logger;
    private readonly AiConnectionClient _aiClient;
    private readonly GlobalHotkeyService _hotkeyService;
    private readonly Action<bool> _onTrayVisibilityChanged;

    private bool _suppressAutoSave;
    private Action? _pendingGuardAction;

    public event Action<string, FeedbackTone>? FeedbackRequested;

    public SettingsViewModel(
        ConfigStore configStore,
        PortableSecretProtector protector,
        DiagnosticLogger logger,
        AiConnectionClient aiClient,
        GlobalHotkeyService hotkeyService,
        Action<bool> onTrayVisibilityChanged)
    {
        _configStore = configStore;
        _protector = protector;
        _logger = logger;
        _aiClient = aiClient;
        _hotkeyService = hotkeyService;
        _onTrayVisibilityChanged = onTrayVisibilityChanged;

        TabTitles = ["通用", "剪贴板", "识别与翻译", "AI 连接"];
        OcrEngineOptions = ["Windows 本地", "AI 视觉"];
        TranslationEngineOptions = ["Bing 翻译", "AI 翻译"];
        MaxHistoryOptions =
        [
            new("500", "500 条"),
            new("1000", "1000 条"),
            new("3000", "3000 条"),
            new("5000", "5000 条")
        ];
        DefaultLanguageOptions =
        [
            new(nameof(TranslationLanguageMode.AutoZhEn), "中英互译"),
            new(nameof(TranslationLanguageMode.ToZh), "译为中文"),
            new(nameof(TranslationLanguageMode.ToEn), "译为英文"),
            new(nameof(TranslationLanguageMode.ToJa), "译为日文"),
            new(nameof(TranslationLanguageMode.ToKo), "译为韩文")
        ];

        LoadFromConfig(_configStore.Current);
    }

    public IReadOnlyList<string> TabTitles { get; }
    public IReadOnlyList<string> OcrEngineOptions { get; }
    public IReadOnlyList<string> TranslationEngineOptions { get; }
    public IReadOnlyList<SelectOption> MaxHistoryOptions { get; }
    public IReadOnlyList<SelectOption> DefaultLanguageOptions { get; }

    public ObservableCollection<string> ExcludedApps { get; } = [];
    public ObservableCollection<AiConnectionItemViewModel> AiConnections { get; } = [];
    public ObservableCollection<SelectOption> VisionConnectionOptions { get; } = [];
    public ObservableCollection<SelectOption> TranslationConnectionOptions { get; } = [];

    [ObservableProperty] private int _selectedTabIndex;

    // Tab 1: General
    [ObservableProperty] private bool _autoStart;
    [ObservableProperty] private bool _hideTrayIcon;
    [ObservableProperty] private bool _enableDiagnosticLog;

    [ObservableProperty] private HotkeyBinding _hotkeyScreenshot = new(HotkeyModifiers.Alt, 0x31);
    [ObservableProperty] private HotkeyBinding _hotkeyTranslate = new(HotkeyModifiers.Alt, 0x32);
    [ObservableProperty] private HotkeyBinding _hotkeyClipboard = new(HotkeyModifiers.Alt, 0x33);
    [ObservableProperty] private HotkeyBinding _hotkeyLanTransfer = new(HotkeyModifiers.Alt, 0x34);
    [ObservableProperty] private HotkeyBinding _hotkeySettings = new(HotkeyModifiers.Alt, 0x35);

    [ObservableProperty] private bool _hotkeyScreenshotConflict;
    [ObservableProperty] private bool _hotkeyTranslateConflict;
    [ObservableProperty] private bool _hotkeyClipboardConflict;
    [ObservableProperty] private bool _hotkeyLanTransferConflict;
    [ObservableProperty] private bool _hotkeySettingsConflict;

    // Tab 2: Clipboard
    [ObservableProperty] private bool _clipboardEnabled = true;
    [ObservableProperty] private string? _selectedMaxHistory = "1000";
    [ObservableProperty] private string _newExcludedAppInput = string.Empty;
    public bool HasNoExcludedApps => ExcludedApps.Count == 0;

    // Tab 3: Recognition & Translation
    [ObservableProperty] private int _ocrEngineIndex;
    [ObservableProperty] private string? _selectedOcrConnectionId;
    [ObservableProperty] private bool _fallbackToLocalOcr = true;
    [ObservableProperty] private int _translationEngineIndex;
    [ObservableProperty] private string? _selectedTranslationConnectionId;
    [ObservableProperty] private string? _selectedDefaultLanguage = nameof(TranslationLanguageMode.AutoZhEn);

    public bool IsAiOcrSelected => OcrEngineIndex == 1;
    public bool IsAiTranslationSelected => TranslationEngineIndex == 1;

    // Tab 4: AI Connections
    public bool HasNoAiConnections => AiConnections.Count == 0;

    public bool CanSwitchTab(int targetTabIndex)
    {
        if (targetTabIndex == SelectedTabIndex) return true;
        var dirty = AiConnections.FirstOrDefault(c => c.IsDirty);
        if (dirty is null) return true;

        dirty.IsExpanded = true;
        dirty.ShowUnsavedGuard = true;
        _pendingGuardAction = () => SelectedTabIndex = targetTabIndex;
        RaiseFeedback("连接有未保存修改", FeedbackTone.Warning);
        return false;
    }

    public bool CanCloseWindow(Action continueClose)
    {
        var dirty = AiConnections.FirstOrDefault(c => c.IsDirty);
        if (dirty is null) return true;

        SelectedTabIndex = 3;
        dirty.IsExpanded = true;
        dirty.ShowUnsavedGuard = true;
        _pendingGuardAction = continueClose;
        RaiseFeedback("连接有未保存修改", FeedbackTone.Warning);
        return false;
    }

    public void ClearPendingGuardAction()
    {
        _pendingGuardAction = null;
    }

    public void LoadFromConfig(AppConfig config)
    {
        _suppressAutoSave = true;
        try
        {
            AutoStart = config.General.AutoStart;
            HideTrayIcon = config.General.HideTrayIcon;
            EnableDiagnosticLog = config.General.EnableDiagnosticLog;

            HotkeyScreenshot = config.General.Hotkeys.Screenshot.Clone();
            HotkeyTranslate = config.General.Hotkeys.Translate.Clone();
            HotkeyClipboard = config.General.Hotkeys.Clipboard.Clone();
            HotkeyLanTransfer = config.General.Hotkeys.LanTransfer.Clone();
            HotkeySettings = config.General.Hotkeys.Settings.Clone();

            ClipboardEnabled = config.Clipboard.Enabled;
            SelectedMaxHistory = config.Clipboard.MaxHistoryItems.ToString(System.Globalization.CultureInfo.InvariantCulture);

            ExcludedApps.Clear();
            foreach (var app in config.Clipboard.ExcludedApps)
            {
                if (!string.IsNullOrWhiteSpace(app))
                {
                    ExcludedApps.Add(app.Trim());
                }
            }
            OnPropertyChanged(nameof(HasNoExcludedApps));

            OcrEngineIndex = config.RecognitionTranslation.OcrEngine == OcrEngineKind.AiVision ? 1 : 0;
            FallbackToLocalOcr = config.RecognitionTranslation.FallbackToLocalOcr;
            TranslationEngineIndex = config.RecognitionTranslation.TranslationEngine == TranslationEngineKind.Ai ? 1 : 0;
            SelectedDefaultLanguage = config.RecognitionTranslation.DefaultLanguage.ToString();

            AiConnections.Clear();
            foreach (var conn in config.AiConnections)
            {
                AiConnections.Add(CreateConnectionVm(conn));
            }
            UpdateDeletePermissions();
            RebuildBindingOptions(
                config.RecognitionTranslation.OcrConnectionId,
                config.RecognitionTranslation.TranslationConnectionId);
            OnPropertyChanged(nameof(HasNoAiConnections));
        }
        finally
        {
            _suppressAutoSave = false;
        }
    }

    public void UpdateHotkeyConflictStates(IReadOnlyDictionary<HotkeyAction, HotkeyRegistrationResult> results)
    {
        HotkeyScreenshotConflict = results.TryGetValue(HotkeyAction.Screenshot, out var r1) && !r1.Success;
        HotkeyTranslateConflict = results.TryGetValue(HotkeyAction.Translate, out var r2) && !r2.Success;
        HotkeyClipboardConflict = results.TryGetValue(HotkeyAction.Clipboard, out var r3) && !r3.Success;
        HotkeyLanTransferConflict = results.TryGetValue(HotkeyAction.LanTransfer, out var r4) && !r4.Success;
        HotkeySettingsConflict = results.TryGetValue(HotkeyAction.Settings, out var r5) && !r5.Success;
    }

    public void UpdateHotkey(HotkeyAction action, HotkeyBinding binding)
    {
        var all = new Dictionary<HotkeyAction, HotkeyBinding>
        {
            [HotkeyAction.Screenshot] = HotkeyScreenshot,
            [HotkeyAction.Translate] = HotkeyTranslate,
            [HotkeyAction.Clipboard] = HotkeyClipboard,
            [HotkeyAction.LanTransfer] = HotkeyLanTransfer,
            [HotkeyAction.Settings] = HotkeySettings
        };

        if (all.Any(kv => kv.Key != action && kv.Value.ValueEquals(binding)))
        {
            RaiseFeedback("快捷键冲突", FeedbackTone.Warning);
            // Restore only hotkey properties from saved config so unsaved AI connection drafts are preserved.
            var saved = _configStore.Current.General.Hotkeys;
            HotkeyScreenshot = saved.Screenshot.Clone();
            HotkeyTranslate = saved.Translate.Clone();
            HotkeyClipboard = saved.Clipboard.Clone();
            HotkeyLanTransfer = saved.LanTransfer.Clone();
            HotkeySettings = saved.Settings.Clone();
            return;
        }

        switch (action)
        {
            case HotkeyAction.Screenshot: HotkeyScreenshot = binding; break;
            case HotkeyAction.Translate: HotkeyTranslate = binding; break;
            case HotkeyAction.Clipboard: HotkeyClipboard = binding; break;
            case HotkeyAction.LanTransfer: HotkeyLanTransfer = binding; break;
            case HotkeyAction.Settings: HotkeySettings = binding; break;
        }

        SaveAndApplyHotkeys();
    }

    partial void OnAutoStartChanged(bool value)
    {
        if (_suppressAutoSave) return;
        var res = AutoStartManager.Sync(value);
        if (!res.Success)
        {
            RaiseFeedback(res.ErrorMessage ?? "开机自启设置失败", FeedbackTone.Danger);
            _suppressAutoSave = true;
            AutoStart = !value;
            _suppressAutoSave = false;
            return;
        }

        PersistConfig("已自动保存");
    }

    partial void OnHideTrayIconChanged(bool value)
    {
        if (_suppressAutoSave) return;
        _onTrayVisibilityChanged(!value);
        PersistConfig(value
            ? $"按 {HotkeySettings.ToDisplayString()} 可打开设置"
            : "已自动保存");
    }

    partial void OnEnableDiagnosticLogChanged(bool value)
    {
        if (_suppressAutoSave) return;
        _logger.IsEnabled = value;
        PersistConfig("已自动保存");
    }

    partial void OnClipboardEnabledChanged(bool value)
    {
        if (_suppressAutoSave) return;
        PersistConfig("已自动保存");
    }

    partial void OnSelectedMaxHistoryChanged(string? value)
    {
        if (_suppressAutoSave) return;
        PersistConfig("已自动保存");
    }

    partial void OnOcrEngineIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsAiOcrSelected));
        if (_suppressAutoSave) return;
        PersistConfig("已自动保存");
    }

    partial void OnSelectedOcrConnectionIdChanged(string? value)
    {
        if (_suppressAutoSave) return;
        PersistConfig("已自动保存");
    }

    partial void OnFallbackToLocalOcrChanged(bool value)
    {
        if (_suppressAutoSave) return;
        PersistConfig("已自动保存");
    }

    partial void OnTranslationEngineIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsAiTranslationSelected));
        if (_suppressAutoSave) return;
        PersistConfig("已自动保存");
    }

    partial void OnSelectedTranslationConnectionIdChanged(string? value)
    {
        if (_suppressAutoSave) return;
        PersistConfig("已自动保存");
    }

    partial void OnSelectedDefaultLanguageChanged(string? value)
    {
        if (_suppressAutoSave) return;
        PersistConfig("已自动保存");
    }

    [RelayCommand]
    private void ResetHotkeys()
    {
        var defaults = STool.Core.Configuration.HotkeySettings.CreateDefaults();
        HotkeyScreenshot = defaults.Screenshot;
        HotkeyTranslate = defaults.Translate;
        HotkeyClipboard = defaults.Clipboard;
        HotkeyLanTransfer = defaults.LanTransfer;
        HotkeySettings = defaults.Settings;
        SaveAndApplyHotkeys("已恢复默认快捷键");
    }

    [RelayCommand]
    private void AddExcludedApp()
    {
        var raw = NewExcludedAppInput.Trim();
        if (string.IsNullOrWhiteSpace(raw)) return;

        if (!raw.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            raw += ".exe";
        }

        if (ExcludedApps.Any(a => string.Equals(a, raw, StringComparison.OrdinalIgnoreCase)))
        {
            RaiseFeedback("该应用已存在", FeedbackTone.Warning);
            return;
        }

        ExcludedApps.Add(raw);
        NewExcludedAppInput = string.Empty;
        OnPropertyChanged(nameof(HasNoExcludedApps));
        PersistConfig("已自动保存");
    }

    [RelayCommand]
    private void RemoveExcludedApp(string appName)
    {
        if (ExcludedApps.Remove(appName))
        {
            OnPropertyChanged(nameof(HasNoExcludedApps));
            PersistConfig("已自动保存");
        }
    }

    [RelayCommand]
    private void NavigateToAiConnections()
    {
        SelectedTabIndex = 3;
    }

    [RelayCommand]
    private void AddAiConnection()
    {
        var dirty = AiConnections.FirstOrDefault(c => c.IsDirty);
        if (dirty is not null)
        {
            dirty.IsExpanded = true;
            dirty.ShowUnsavedGuard = true;
            _pendingGuardAction = AddAiConnectionInternal;
            RaiseFeedback("连接有未保存修改", FeedbackTone.Warning);
            return;
        }

        AddAiConnectionInternal();
    }

    private void AddAiConnectionInternal()
    {
        foreach (var item in AiConnections)
        {
            item.IsExpanded = false;
        }

        var preset = AiPresetCatalog.GetById(AiPresetCatalog.ZhipuId);
        var profile = new AiConnectionProfile
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            PresetId = preset.Id,
            Name = preset.Name,
            BaseUrl = preset.DefaultBaseUrl,
            TranslationModel = preset.DefaultTranslationModel,
            VisionModel = preset.DefaultVisionModel
        };

        var vm = CreateConnectionVm(profile);
        vm.IsExpanded = true;
        AiConnections.Add(vm);
        UpdateDeletePermissions();
        OnPropertyChanged(nameof(HasNoAiConnections));
        RebuildBindingOptions(SelectedOcrConnectionId, SelectedTranslationConnectionId);
        PersistConfig("已添加连接");
    }

    private AiConnectionItemViewModel CreateConnectionVm(AiConnectionProfile profile) =>
        new(
            profile,
            _aiClient,
            _protector,
            OnConnectionToggleRequested,
            OnConnectionSaved,
            OnConnectionDeleteRequested,
            OnGuardContinued,
            OnGuardContinued,
            RaiseFeedback);

    private void OnConnectionToggleRequested(AiConnectionItemViewModel target)
    {
        var dirty = AiConnections.FirstOrDefault(c => c.IsDirty);
        if (dirty is not null)
        {
            if (dirty == target && target.IsExpanded)
            {
                dirty.ShowUnsavedGuard = true;
                _pendingGuardAction = () => target.IsExpanded = false;
                return;
            }

            if (dirty != target)
            {
                dirty.IsExpanded = true;
                dirty.ShowUnsavedGuard = true;
                _pendingGuardAction = () => ExpandExclusive(target);
                return;
            }
        }

        if (target.IsExpanded)
        {
            target.IsExpanded = false;
        }
        else
        {
            ExpandExclusive(target);
        }
    }

    private void ExpandExclusive(AiConnectionItemViewModel target)
    {
        foreach (var item in AiConnections)
        {
            item.IsExpanded = item == target;
        }
    }

    private void OnConnectionSaved(AiConnectionItemViewModel _)
    {
        RebuildBindingOptions(SelectedOcrConnectionId, SelectedTranslationConnectionId);
        PersistConfig(feedbackMessage: null);
    }

    private void OnConnectionDeleteRequested(AiConnectionItemViewModel target)
    {
        if (AiConnections.Remove(target))
        {
            UpdateDeletePermissions();
            OnPropertyChanged(nameof(HasNoAiConnections));
            RebuildBindingOptions(SelectedOcrConnectionId, SelectedTranslationConnectionId);
            PersistConfig("已删除连接");
        }
    }

    private void OnGuardContinued(AiConnectionItemViewModel _)
    {
        var next = _pendingGuardAction;
        _pendingGuardAction = null;
        next?.Invoke();
    }

    private void UpdateDeletePermissions()
    {
        for (var i = 0; i < AiConnections.Count; i++)
        {
            AiConnections[i].CanDelete = true;
            AiConnections[i].ShowTopDivider = i > 0;
        }
    }

    private void RebuildBindingOptions(string? preferredOcrId, string? preferredTransId)
    {
        var prevSuppress = _suppressAutoSave;
        _suppressAutoSave = true;
        try
        {
            VisionConnectionOptions.Clear();
            TranslationConnectionOptions.Clear();

            foreach (var conn in AiConnections)
            {
                if (conn.HasVisionModel)
                {
                    VisionConnectionOptions.Add(new SelectOption(
                        conn.Id,
                        $"{conn.DisplayName} · {conn.SavedProfile.VisionModel}"));
                }

                if (conn.HasTranslationModel)
                {
                    TranslationConnectionOptions.Add(new SelectOption(
                        conn.Id,
                        $"{conn.DisplayName} · {conn.SavedProfile.TranslationModel}"));
                }
            }

            SelectedOcrConnectionId = VisionConnectionOptions.Any(o => o.Value == preferredOcrId)
                ? preferredOcrId
                : VisionConnectionOptions.FirstOrDefault()?.Value;

            SelectedTranslationConnectionId = TranslationConnectionOptions.Any(o => o.Value == preferredTransId)
                ? preferredTransId
                : TranslationConnectionOptions.FirstOrDefault()?.Value;
        }
        finally
        {
            _suppressAutoSave = prevSuppress;
        }
    }

    private void SaveAndApplyHotkeys(string successMessage = "已自动保存")
    {
        PersistConfig(feedbackMessage: null);
        var results = _hotkeyService.ApplyBindings(_configStore.Current.General.Hotkeys);
        UpdateHotkeyConflictStates(results);

        var failed = results.Values.FirstOrDefault(r => !r.Success);
        if (failed is not null)
        {
            RaiseFeedback(failed.ErrorMessage ?? "快捷键注册失败", FeedbackTone.Warning);
        }
        else
        {
            RaiseFeedback(successMessage, FeedbackTone.Normal);
        }
    }

    private void PersistConfig(string? feedbackMessage)
    {
        var existing = _configStore.Current;
        var maxItems = int.TryParse(SelectedMaxHistory, out var parsedMax) ? parsedMax : 1000;
        var defaultLang = Enum.TryParse<TranslationLanguageMode>(SelectedDefaultLanguage, out var parsedLang)
            ? parsedLang
            : TranslationLanguageMode.AutoZhEn;

        var updated = new AppConfig
        {
            SchemaVersion = 2,
            General = new GeneralSettings
            {
                AutoStart = AutoStart,
                HideTrayIcon = HideTrayIcon,
                EnableDiagnosticLog = EnableDiagnosticLog,
                Hotkeys = new HotkeySettings
                {
                    Screenshot = HotkeyScreenshot.Clone(),
                    Translate = HotkeyTranslate.Clone(),
                    Clipboard = HotkeyClipboard.Clone(),
                    LanTransfer = HotkeyLanTransfer.Clone(),
                    Settings = HotkeySettings.Clone()
                }
            },
            Clipboard = new ClipboardSettings
            {
                Enabled = ClipboardEnabled,
                MaxHistoryItems = maxItems,
                ExcludedApps = [.. ExcludedApps]
            },
            RecognitionTranslation = new RecognitionTranslationSettings
            {
                OcrEngine = OcrEngineIndex == 1 ? OcrEngineKind.AiVision : OcrEngineKind.WindowsLocal,
                OcrConnectionId = SelectedOcrConnectionId,
                FallbackToLocalOcr = FallbackToLocalOcr,
                TranslationEngine = TranslationEngineIndex == 1 ? TranslationEngineKind.Ai : TranslationEngineKind.Bing,
                TranslationConnectionId = SelectedTranslationConnectionId,
                DefaultLanguage = defaultLang
            },
            AiConnections = AiConnections.Select(c => c.SavedProfile.Clone()).ToList(),
            Lan = existing.Lan
        };

        try
        {
            _configStore.Save(updated);
            if (!string.IsNullOrWhiteSpace(feedbackMessage))
            {
                RaiseFeedback(feedbackMessage, FeedbackTone.Normal);
            }
        }
        catch (Exception ex)
        {
            _logger.Error("Config", "Failed to save config.json", ex);
            RaiseFeedback($"保存配置失败：{ex.Message}", FeedbackTone.Danger);
        }
    }

    private void RaiseFeedback(string message, FeedbackTone tone) =>
        FeedbackRequested?.Invoke(message, tone);
}
